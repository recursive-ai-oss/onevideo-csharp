using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.ExceptionServices;
using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

internal enum Vp9Stage
{
    /// <summary>The probabilities and the compressed header.</summary>
    Begin,

    /// <summary>One superblock row of one tile column.</summary>
    Parse,

    /// <summary>Probability adaptation and what the next frame's parsing needs.</summary>
    End,

    /// <summary>One superblock row of one tile column.</summary>
    Reconstruct,

    /// <summary>One chunk of a superblock row.</summary>
    Filter,
}

internal readonly record struct Vp9Unit(Vp9Stage Stage, Vp9FrameJob Job, int Row, int Column);

/// <summary>
/// Decodes one packet at a time, a frame or a superframe (VP9 specification annex B), into at most one output picture.
/// Frame level order follows specification 6.1 and 8.1.
/// </summary>
/// <remarks>
/// <para>
/// The calling thread reads the uncompressed headers and keeps the reference slots. The rest of each frame is a
/// <see cref="Vp9FrameJob"/>: entropy parsing, then reconstruction, then the loop filter, each by superblock row. Parsing takes
/// frames one after another, because each needs the probabilities and motion vectors of the one before; its tile columns run
/// side by side. Reconstruction and filtering of several frames overlap, each waiting for the rows of its references that it
/// reads. With more than one thread up to <see cref="Depth"/> pictures are in flight.
/// </para>
/// <para>
/// A tile column that cannot be parsed is grey from the damaged superblock row on, at every thread count.
/// </para>
/// </remarks>
internal sealed partial class Vp9Decoder : IVideoDecoder, IDecodeWork<Vp9Unit>
{
    private const int MaxDepth = 4;

    private readonly VideoCodecConfiguration _configuration;
    private readonly VideoDecoderOptions _options;
    private readonly VideoFramePool _pool;
    private readonly DecodeThreads<Vp9Unit> _threads;

    // The calling thread's.
    private readonly Vp9FrameHeader _header = new();
    private readonly VideoFrame?[] _slots = new VideoFrame?[ReferenceSlots];
    private readonly Vp9FrameJob?[] _slotJobs = new Vp9FrameJob?[ReferenceSlots];
    private readonly int[] _slotGenerations = new int[ReferenceSlots];
    private readonly Queue<Vp9OutputEntry> _outputs = new(16);
    private readonly Stack<Vp9OutputEntry> _freeEntries = new(16);

    // Guarded by the threads' lock: the frames being decoded, oldest first.
    private readonly List<Vp9FrameJob> _jobs = new(16);
    private readonly Stack<Vp9FrameJob> _freeJobs = new(16);
    private int _largestData;

    // The parsing's, which one frame at a time has.
    private readonly Vp9ParseState _parse = new();
    private readonly Vp9Probabilities[] _savedProbabilities = [new(), new(), new(), new()];
    private readonly List<Vp9TileDecoder> _tiles = [];
    private readonly Vp9TokenPool _tokens = new();

    private readonly Vp9Reconstructor?[] _reconstructors;

    // Of the last decoded frame: what decides whether its motion vectors and segment map carry over.
    private int _lastWidth;
    private int _lastHeight;
    private bool _lastShown;

    // Packets are numbered, to mark as corrupt the pictures between a damaged one and the next key frame.
    private long _packet;
    private long _keyPacket;

    // Damaged packets not yet behind a key frame's output. One found in a header is noted ahead of pictures still in flight.
    private readonly List<long> _damagedPackets = new(16);

    private bool _draining;

    // Of the packet whose error Receive last threw.
    private TimeSpan _errorTimestamp;
    private bool _disposed;

    public Vp9Decoder(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        _configuration = configuration;
        _options = options;
        _pool = new VideoFramePool(options.MaxFrameMemory);
        int threads = options.EffectiveThreadCount;
        _threads = new DecodeThreads<Vp9Unit>(this, threads);
        _reconstructors = new Vp9Reconstructor?[threads];
        Depth = threads == 1 ? 1 : Math.Min(MaxDepth, 1 + (threads / 2));
        Reset();
    }

    /// <summary>Pictures accepted before one must be received: a delay of one frame less than this.</summary>
    public int Depth { get; }

    private bool Full
    {
        get
        {
            int pictures = 0;
            foreach (Vp9OutputEntry entry in _outputs)
            {
                pictures += entry.Frame is null ? 0 : 1;
            }

            return pictures >= Depth;
        }
    }

    public bool TrySend(in VideoPacket packet)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_draining)
        {
            throw new InvalidOperationException("Flush the decoder before sending after Drain.");
        }

        if (Full)
        {
            return false;
        }

        if (packet.Data.Length == 0)
        {
            return true;
        }

        // Packets that show nothing leave jobs behind without filling the output.
        _threads.WaitUntil(this, static decoder => decoder._jobs.Count < 2 * MaxDepth);

        Vp9OutputEntry output = _freeEntries.Count > 0 ? _freeEntries.Pop() : new Vp9OutputEntry();
        output.Packet = ++_packet;
        output.KeyPacket = _keyPacket;
        output.Timestamp = packet.Timestamp;
        _outputs.Enqueue(output);

        // First, so that the alpha stream stays whole when the colour one is damaged.
        if (_alpha is not null || _configuration.HasAlpha || !packet.AlphaData.IsEmpty)
        {
            SendAlpha(packet.AlphaData, output.Packet);
            output.HasAlpha = true;
            output.AlphaKey = _alphaKey;
        }

        try
        {
            DecodePacket(packet.Data, output);
        }
        catch (VideoException)
        {
            // Frames of this packet already under way finish, but give nothing.
            output.Discard = true;
            output.Frame?.Dispose();
            output.Frame = null;
            output.Waits = null;
            _damagedPackets.Add(output.Packet);
            throw;
        }

        if (output.Frame is { } shown)
        {
            shown.Timestamp = packet.Timestamp;
            shown.Duration = packet.Duration;
        }

        // On the calling thread the frames are decoded by now, so their errors belong to this call.
        if (_threads.Count == 1 && output.Error is { } error)
        {
            output.Discard = true;
            output.Frame?.Dispose();
            output.Frame = null;
            _damagedPackets.Add(output.Packet);
            ExceptionDispatchInfo.Throw(error);
        }

        return true;
    }

    public bool TryReceive([NotNullWhen(true)] out VideoFrame? frame) => Receive(wait: false, out frame);

    private bool Receive(bool wait, [NotNullWhen(true)] out VideoFrame? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = null;
        while (_outputs.TryPeek(out Vp9OutputEntry? head))
        {
            bool ready;
            lock (_threads.Sync)
            {
                ready = head.Ready;
            }

            if (!ready)
            {
                if (!wait && !_draining && !Full)
                {
                    return false;
                }

                _threads.WaitUntil(head, static entry => entry.Ready);
            }

            _outputs.Dequeue();
            frame = head.Frame;
            Exception? error = head.Discard ? null : head.Error;
            bool corrupt = IsCorrupt(head);
            long number = head.Packet;
            (bool hasAlpha, long alphaKey, bool repeat, TimeSpan timestamp) = (head.HasAlpha, head.AlphaKey, head.Repeat, head.Timestamp);
            Recycle(head);
            if (error is not null)
            {
                frame?.Dispose();
                frame = null;
                _damagedPackets.Add(number);
                _errorTimestamp = timestamp;
                ExceptionDispatchInfo.Throw(error);
            }

            if (frame is not null)
            {
                frame.IsCorrupt = corrupt;
                if (hasAlpha)
                {
                    frame = AddAlpha(frame, number, alphaKey, repeat);
                }

                return true;
            }
        }

        return false;
    }

    public void Drain()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _draining = true;
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Reset();
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            Reset();
            _alpha?.Dispose();
            _threads.Dispose();
            _pool.Dispose();
            _disposed = true;
        }
    }

    // Whether a packet before this one and not before its key frame was damaged.
    private bool IsCorrupt(Vp9OutputEntry entry)
    {
        bool corrupt = false;
        for (int i = _damagedPackets.Count - 1; i >= 0; i--)
        {
            long damaged = _damagedPackets[i];
            if (damaged < entry.KeyPacket)
            {
                _damagedPackets.RemoveAt(i);
            }
            else
            {
                corrupt |= damaged < entry.Packet;
            }
        }

        return corrupt;
    }

    private void Recycle(Vp9OutputEntry entry)
    {
        entry.Frame = null;
        entry.Error = null;
        entry.Waits = null;
        entry.Discard = false;
        entry.Pending = 0;
        entry.HasAlpha = false;
        entry.Repeat = false;
        _freeEntries.Push(entry);
    }

    private void Reset()
    {
        // No unit is running while the frames are taken apart.
        _threads.Pause();
        lock (_threads.Sync)
        {
            foreach (Vp9FrameJob job in _jobs)
            {
                Release(job);
            }

            _jobs.Clear();
        }

        while (_outputs.TryDequeue(out Vp9OutputEntry? entry))
        {
            entry.Frame?.Dispose();
            Recycle(entry);
        }

        for (int i = 0; i < _slots.Length; i++)
        {
            _slots[i]?.Dispose();
            _slots[i] = null;
            _slotJobs[i] = null;
        }

        foreach (Vp9Probabilities probabilities in _savedProbabilities)
        {
            probabilities.Reset();
        }

        _parse.Forget();
        _lastWidth = 0;
        _lastHeight = 0;
        _lastShown = false;
        _damagedPackets.Clear();
        ResetAlpha();
        _draining = false;
        _threads.Resume();
    }

    // Only the last picture a packet shows is output: the earlier ones share its presentation time.
    private void DecodePacket(ReadOnlySpan<byte> data, Vp9OutputEntry output)
    {
        int length = data.Length;
        int marker = data[length - 1];
        if ((marker & 0xe0) == 0xc0)
        {
            int sizeBytes = ((marker >> 3) & 3) + 1;
            int frames = (marker & 7) + 1;
            int index = 2 + (sizeBytes * frames);
            if (length >= index && data[length - index] == marker)
            {
                int start = 0;
                for (int i = 0; i < frames; i++)
                {
                    long size = 0;
                    for (int b = 0; b < sizeBytes; b++)
                    {
                        size |= (long)data[length - index + 1 + (i * sizeBytes) + b] << (8 * b);
                    }

                    if (size == 0 || size > length - index - start)
                    {
                        throw new VideoDataException("Invalid superframe index.");
                    }

                    SubmitFrame(data.Slice(start, (int)size), output);
                    start += (int)size;
                }

                return;
            }
        }

        SubmitFrame(data, output);
    }

    // Reads the uncompressed header, settles the reference slots and hands the rest of the frame to the threads.
    private void SubmitFrame(ReadOnlySpan<byte> data, Vp9OutputEntry output)
    {
        Vp9FrameHeader header = _header;
        BitReader reader = new(data);
        header.ReadUncompressed(ref reader, _slots);
        if (header.ShowExistingFrame)
        {
            int slot = header.ExistingSlot;
            VideoFrame existing = _slots[slot] ?? throw new VideoDataException("A request to show a picture that was never decoded.");
            Show(output, existing.ShareBuffer(), _slotJobs[slot], _slotGenerations[slot]);
            output.Repeat = true;
            return;
        }

        _options.CheckPictureSize(header.Width, header.Height);
        reader.ByteAlign();
        int compressedStart = (int)(reader.BitPosition / 8);
        if (header.CompressedSize >= data.Length - compressedStart)
        {
            throw new VideoDataException("Truncated VP9 frame.");
        }

        if (header.KeyFrame)
        {
            _keyPacket = output.Packet;
            output.KeyPacket = output.Packet;
        }

        Vp9FrameJob job;
        lock (_threads.Sync)
        {
            job = _freeJobs.Count > 0 ? _freeJobs.Pop() : new Vp9FrameJob();
        }

        VideoFrame? frame = null;
        try
        {
            job.Header.CopyFrom(header);
            job.Prepare();
            // Which job gets which frame depends on timing, so a job that must grow takes the largest size any has needed.
            _largestData = Math.Max(_largestData, data.Length);
            if (job.Data.Length < data.Length)
            {
                job.Data = new byte[Math.Max(_largestData, 2 * job.Data.Length)];
            }

            data.CopyTo(job.Data);
            job.CompressedStart = compressedStart;
            FindTiles(job, compressedStart + header.CompressedSize, data.Length);

            bool sizeChanged = header.Width != _lastWidth || header.Height != _lastHeight;
            job.UsePreviousMvs = !sizeChanged && _lastShown && !header.ErrorResilient;
            job.ClearSegments = sizeChanged || header.FrameIsIntra || header.ErrorResilient;
            Vp9LoopFilter.BuildLevels(job.Header, job.FilterLevels);

            frame = RentFrame(header);
            SetUp(job, frame);
        }
        catch
        {
            frame?.Dispose();
            lock (_threads.Sync)
            {
                _freeJobs.Push(job);
            }

            throw;
        }

        job.Target = frame;
        job.Entry = output;
        for (int i = 0; i < ReferenceSlots; i++)
        {
            if ((header.RefreshFlags & (1 << i)) != 0)
            {
                _slots[i]?.Dispose();
                _slots[i] = frame.AddRef();
                _slotJobs[i] = job;
                _slotGenerations[i] = job.Generation;
            }
        }

        _lastWidth = header.Width;
        _lastHeight = header.Height;
        _lastShown = header.ShowFrame;
        if (header.ShowFrame)
        {
            Show(output, frame.ShareBuffer(), null, 0);
            output.Repeat = false;
        }

        lock (_threads.Sync)
        {
            output.Pending++;
            _jobs.Add(job);
        }

        _threads.Run();
    }

    private void Show(Vp9OutputEntry output, VideoFrame picture, Vp9FrameJob? waits, int generation)
    {
        output.Frame?.Dispose();
        lock (_threads.Sync)
        {
            output.Frame = picture;
            output.Waits = waits;
            output.WaitsGeneration = generation;
        }
    }

    // Every tile but the last is preceded by its size (6.4).
    private static void FindTiles(Vp9FrameJob job, int position, int end)
    {
        Vp9FrameHeader header = job.Header;
        int rows = 1 << header.TileRowsLog2;
        int columns = job.TileColumns;
        if (job.TileStarts.Length < rows * columns)
        {
            job.TileStarts = new int[rows * columns];
            job.TileSizes = new int[rows * columns];
        }

        for (int tile = 0; tile < rows * columns; tile++)
        {
            int size = end - position;
            if (tile != (rows * columns) - 1)
            {
                if (size < 4)
                {
                    throw new VideoDataException("Truncated VP9 tile size.");
                }

                uint coded = BinaryPrimitives.ReadUInt32BigEndian(job.Data.AsSpan(position));
                position += 4;
                if (coded > (uint)(end - position))
                {
                    throw new VideoDataException("A VP9 tile larger than its frame.");
                }

                size = (int)coded;
            }

            job.TileStarts[tile] = position;
            job.TileSizes[tile] = size;
            position += size;
        }
    }

    private VideoFrame RentFrame(Vp9FrameHeader header)
    {
        // Whole superblocks: prediction and reconstruction write past the edges of the picture.
        VideoFrameFormat format = new(
            (header.Width + 63) & ~63, (header.Height + 63) & ~63, BitDepth: header.BitDepth, HasAlpha: _alpha is not null);
        // Every sample of the picture is written, a damaged one included.
        VideoFrame frame = _pool.Rent(format);
        frame.SetVisible(new VideoRect(0, 0, header.Width, header.Height));
        frame.Color = DescribeColor(header);
        frame.PixelAspectRatio = _configuration.PixelAspectRatio;
        return frame;
    }

    // The stream gives the matrix and range; what it does not give comes from the container.
    private VideoColorDescription DescribeColor(Vp9FrameHeader header)
    {
        (ColorPrimaries primaries, TransferCharacteristics transfer, MatrixCoefficients matrix) = header.ColorSpace switch
        {
            1 or 3 => (ColorPrimaries.Smpte170M, TransferCharacteristics.Smpte170M, MatrixCoefficients.Smpte170M),
            2 => (ColorPrimaries.Bt709, TransferCharacteristics.Bt709, MatrixCoefficients.Bt709),
            4 => (ColorPrimaries.Smpte240M, TransferCharacteristics.Smpte240M, MatrixCoefficients.Smpte240M),
            5 => (ColorPrimaries.Bt2020, header.BitDepth == 12 ? TransferCharacteristics.Bt2020TwelveBit : TransferCharacteristics.Bt2020TenBit, MatrixCoefficients.Bt2020NonConstant),
            _ => (ColorPrimaries.Unspecified, TransferCharacteristics.Unspecified, MatrixCoefficients.Unspecified),
        };

        VideoColorDescription container = _configuration.Color;
        return new VideoColorDescription(
            container.Primaries == ColorPrimaries.Unspecified ? primaries : container.Primaries,
            container.Transfer == TransferCharacteristics.Unspecified ? transfer : container.Transfer,
            matrix == MatrixCoefficients.Unspecified ? container.Matrix : matrix,
            header.FullRange,
            container.ChromaLocation);
    }

    private void SetUp(Vp9FrameJob job, VideoFrame frame)
    {
        Vp9FrameHeader header = job.Header;
        for (int plane = 0; plane < 3; plane++)
        {
            job.Planes[plane] = new Vp9Plane(frame, (VideoPlane)plane);
        }

        if (header.FrameIsIntra)
        {
            return;
        }

        for (int i = 0; i < 3; i++)
        {
            int slot = header.RefSlot[i];
            VideoFrame picture = _slots[slot]!;
            Vp9Reference reference = job.References[i];
            reference.Width = picture.Visible.Width;
            reference.Height = picture.Visible.Height;
            reference.Usable = picture.Format.BitDepth == header.BitDepth && 2L * header.Width >= reference.Width && 2L * header.Height >= reference.Height
                && header.Width <= 16L * reference.Width && header.Height <= 16L * reference.Height;
            reference.XScale = reference.Usable ? (int)(((long)reference.Width << 14) / header.Width) : 0;
            reference.YScale = reference.Usable ? (int)(((long)reference.Height << 14) / header.Height) : 0;
            for (int plane = 0; plane < 3; plane++)
            {
                reference.Planes[plane] = new Vp9Plane(picture, (VideoPlane)plane);
            }

            job.ReferenceFrames[i] = picture.AddRef();
            job.ReferenceJobs[i] = _slotJobs[slot];
            job.ReferenceGenerations[i] = _slotGenerations[slot];
        }
    }

    bool IDecodeWork<Vp9Unit>.TryTake(out Vp9Unit unit)
    {
        // Parsing is what only one frame at a time can do, so threads see to it first. A single thread instead takes each
        // superblock row as far as it can, while it is in the cache.
        bool single = _threads.Count == 1;
        if (!single && TryTakeParse(out unit))
        {
            return true;
        }

        foreach (Vp9FrameJob job in _jobs)
        {
            if (job.Begun && (TryTakeFilter(job, out unit) || TryTakeReconstruct(job, out unit)))
            {
                return true;
            }
        }

        if (single)
        {
            return TryTakeParse(out unit);
        }

        unit = default;
        return false;
    }

    private bool TryTakeParse(out Vp9Unit unit)
    {
        unit = default;
        foreach (Vp9FrameJob job in _jobs)
        {
            if (job.Parsed)
            {
                continue;
            }

            if (!job.Begun)
            {
                if (job.BeginTaken)
                {
                    return false;
                }

                job.BeginTaken = true;
                job.Running++;
                unit = new Vp9Unit(Vp9Stage.Begin, job, 0, 0);
                return true;
            }

            // The column furthest behind, so that rows complete across the picture.
            int column = -1;
            bool finished = true;
            for (int i = 0; i < job.TileColumns; i++)
            {
                finished &= job.ParsedRows[i] == job.SuperblockRows;
                if (!job.ParseBusy[i] && job.ParsedRows[i] < job.SuperblockRows && (column < 0 || job.ParsedRows[i] < job.ParsedRows[column]))
                {
                    column = i;
                }
            }

            if (column >= 0)
            {
                job.ParseBusy[column] = true;
                job.Running++;
                unit = new Vp9Unit(Vp9Stage.Parse, job, job.ParsedRows[column], column);
                return true;
            }

            if (finished && !job.EndTaken)
            {
                job.EndTaken = true;
                job.Running++;
                unit = new Vp9Unit(Vp9Stage.End, job, 0, 0);
                return true;
            }

            return false;
        }

        return false;
    }

    private static bool TryTakeReconstruct(Vp9FrameJob job, out Vp9Unit unit)
    {
        int column = -1;
        for (int i = 0; i < job.TileColumns; i++)
        {
            int row = job.ReconstructedRows[i];
            if (!job.ReconstructBusy[i] && row < job.ParsedRows[i] && (column < 0 || row < job.ReconstructedRows[column])
                && ReferencesReady(job, row, i))
            {
                column = i;
            }
        }

        if (column < 0)
        {
            unit = default;
            return false;
        }

        job.ReconstructBusy[column] = true;
        job.Running++;
        unit = new Vp9Unit(Vp9Stage.Reconstruct, job, job.ReconstructedRows[column], column);
        return true;
    }

    private static bool ReferencesReady(Vp9FrameJob job, int row, int column)
    {
        for (int i = 0; i < 3; i++)
        {
            int rows = job.ReferenceRow(row, column, i);
            if (rows > 0 && job.ReferenceJobs[i] is { } producer && producer.Generation == job.ReferenceGenerations[i] && producer.FinalRows < rows)
            {
                return false;
            }
        }

        return true;
    }

    // Filtering a superblock row follows the reconstruction of the next, whose intra prediction reads this row's samples
    // unfiltered.
    private static bool TryTakeFilter(Vp9FrameJob job, out Vp9Unit unit)
    {
        unit = default;
        if (job.Header.LoopFilterLevel == 0)
        {
            return false;
        }

        int reconstructed = ReconstructedRows(job);
        for (int row = job.FinalRows; row < job.SuperblockRows; row++)
        {
            if (reconstructed < Math.Min(row + 2, job.SuperblockRows))
            {
                break;
            }

            int chunk = job.FilteredChunks[row];
            if (chunk < job.FilterChunks && !job.FilterBusy[row]
                && (row == 0 || job.FilteredChunks[row - 1] >= Math.Min(chunk + 2, job.FilterChunks)))
            {
                job.FilterBusy[row] = true;
                job.Running++;
                unit = new Vp9Unit(Vp9Stage.Filter, job, row, chunk);
                return true;
            }
        }

        return false;
    }

    private static int ReconstructedRows(Vp9FrameJob job)
    {
        int rows = job.SuperblockRows;
        for (int i = 0; i < job.TileColumns; i++)
        {
            rows = Math.Min(rows, job.ReconstructedRows[i]);
        }

        return rows;
    }

    void IDecodeWork<Vp9Unit>.Run(in Vp9Unit unit, int worker)
    {
        Vp9FrameJob job = unit.Job;
        try
        {
            switch (unit.Stage)
            {
                case Vp9Stage.Begin:
                    Begin(job);
                    break;
                case Vp9Stage.Parse:
                    Parse(job, unit.Row, unit.Column);
                    break;
                case Vp9Stage.End:
                    End(job);
                    break;
                case Vp9Stage.Reconstruct:
                    (_reconstructors[worker] ??= new Vp9Reconstructor()).ReconstructRow(job, unit.Row, unit.Column);
                    break;
                default:
                    Vp9LoopFilter.FilterChunk(job, unit.Row, unit.Column);
                    break;
            }
        }
#pragma warning disable CA1031 // A worker must not die with its unit unfinished: the error goes to the caller with the frame.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            Interlocked.CompareExchange(ref job.Fault, exception, null);
        }
    }

    void IDecodeWork<Vp9Unit>.Complete(in Vp9Unit unit)
    {
        Vp9FrameJob job = unit.Job;
        switch (unit.Stage)
        {
            case Vp9Stage.Begin:
                job.Begun = true;
                break;
            case Vp9Stage.Parse:
                job.ParseBusy[unit.Column] = false;
                job.ParsedRows[unit.Column]++;
                break;
            case Vp9Stage.End:
                job.Parsed = true;
                break;
            case Vp9Stage.Reconstruct:
                job.ReconstructBusy[unit.Column] = false;
                job.ReconstructedRows[unit.Column]++;
                if (job.Header.LoopFilterLevel == 0)
                {
                    job.FinalRows = ReconstructedRows(job);
                }

                break;
            default:
                job.FilterBusy[unit.Row] = false;
                job.FilteredChunks[unit.Row]++;
                while (job.FinalRows < job.SuperblockRows && job.FilteredChunks[job.FinalRows] == job.FilterChunks)
                {
                    job.FinalRows++;
                }

                break;
        }

        if (--job.Running == 0 && job.Parsed && job.FinalRows == job.SuperblockRows && ReconstructedRows(job) == job.SuperblockRows)
        {
            Vp9OutputEntry output = job.Entry!;
            output.Pending--;
            output.Error ??= job.Error ?? job.Fault;
            _jobs.Remove(job);
            Release(job);
        }
    }

    // Gives up the job's frames and keeps it for another. Under the lock.
    private void Release(Vp9FrameJob job)
    {
        job.Target?.Dispose();
        job.Target = null;
        job.Entry = null;
        for (int i = 0; i < 3; i++)
        {
            job.ReferenceFrames[i]?.Dispose();
            job.ReferenceFrames[i] = null;
            job.ReferenceJobs[i] = null;
        }

        foreach (Vp9Segment segment in job.Segments)
        {
            segment.Clear(_tokens);
        }

        job.Generation++;
        _freeJobs.Push(job);
    }

    // The probabilities the frame starts from and its compressed header.
    private void Begin(Vp9FrameJob job)
    {
        Vp9FrameHeader header = job.Header;
        _parse.Start(job.MiColumns, job.MiRows);
        while (_tiles.Count < job.TileColumns)
        {
            _tiles.Add(new Vp9TileDecoder(_parse, _tokens));
        }

        for (int i = 0; i < job.TileColumns; i++)
        {
            _tiles[i].Start(job, i);
        }

        if (job.ClearSegments)
        {
            Array.Clear(_parse.PreviousSegmentIds);
        }

        try
        {
            Vp9Probabilities probabilities = _parse.Probabilities;
            if (header.FrameIsIntra || header.ErrorResilient)
            {
                // The rest of setup_past_independence.
                probabilities.Reset();
                if (header.KeyFrame || header.ErrorResilient || header.ResetFrameContext == 3)
                {
                    foreach (Vp9Probabilities saved in _savedProbabilities)
                    {
                        saved.CopyFrom(probabilities);
                    }
                }
                else if (header.ResetFrameContext == 2)
                {
                    _savedProbabilities[header.FrameContextIndex].CopyFrom(probabilities);
                }

                header.FrameContextIndex = 0;
            }

            probabilities.CopyFrom(_savedProbabilities[header.FrameContextIndex]);
            header.ReadCompressed(new Vp9BoolDecoder(job.Data, job.CompressedStart, header.CompressedSize), probabilities);
        }
        catch (VideoException exception)
        {
            job.Errors.AsSpan(0, job.TileColumns).Fill(exception);
        }
    }

    private void Parse(Vp9FrameJob job, int row, int column)
    {
        Vp9TileDecoder tile = _tiles[column];
        if (job.Errors[column] is null)
        {
            try
            {
                tile.ParseRow(row);
                return;
            }
#pragma warning disable CA1031 // Whatever stops a column, the rest of it has to be blanked.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                job.Errors[column] = exception;
            }
        }

        tile.BlankRow(row);
    }

    private void End(Vp9FrameJob job)
    {
        for (int i = 0; i < job.TileColumns; i++)
        {
            if (job.Errors[i] is { } error)
            {
                job.Error = error;
                return;
            }
        }

        RefreshProbabilities(job.Header);
        SaveForNextFrame(job);
    }

    // refresh_probs (6.1.2).
    private void RefreshProbabilities(Vp9FrameHeader header)
    {
        Vp9Probabilities probabilities = _parse.Probabilities;
        Vp9Probabilities saved = _savedProbabilities[header.FrameContextIndex];
        if (!header.ErrorResilient && !header.FrameParallel)
        {
            Vp9Counts counts = _tiles[0].Counts;
            for (int i = 1; i < 1 << header.TileColumnsLog2; i++)
            {
                counts.Add(_tiles[i].Counts);
            }

            probabilities.Load(saved);
            int updateFactor = !header.FrameIsIntra && header.LastKeyFrame ? 128 : 112;
            Vp9Adaptation.AdaptCoefficients(probabilities, counts, updateFactor);
            if (!header.FrameIsIntra)
            {
                probabilities.LoadTxAndSkip(saved);
                Vp9Adaptation.AdaptModes(
                    probabilities,
                    counts,
                    header.InterpFilter == SwitchableFilter,
                    header.TxMode == TxModeSelect,
                    header.HighPrecisionMv);
            }
        }

        if (header.RefreshFrameContext)
        {
            saved.CopyFrom(probabilities);
        }
    }

    private void SaveForNextFrame(Vp9FrameJob job)
    {
        Vp9FrameHeader header = job.Header;
        bool saveSegments = header.SegmentationEnabled && header.SegmentationUpdateMap;
        int blocks = job.MiColumns * job.MiRows;
        for (int i = 0; i < blocks; i++)
        {
            ref readonly Vp9ModeInfo block = ref job.Info[i];
            _parse.PreviousMvs[i] = new Vp9PreviousMv { Mv0 = block.Mvs0[3], Mv1 = block.Mvs1[3], Ref0 = block.Ref0, Ref1 = block.Ref1 };
            if (saveSegments)
            {
                _parse.PreviousSegmentIds[i] = block.SegmentId;
            }
        }
    }
}
