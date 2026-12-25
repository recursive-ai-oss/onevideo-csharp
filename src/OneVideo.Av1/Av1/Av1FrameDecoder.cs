using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using static RecursiveAI.OneVideo.Av1.Av1Constants;

namespace RecursiveAI.OneVideo.Av1;

/// <summary>The AV1 decoder: OBUs in (section 5.3), shown frames out.</summary>
/// <remarks>
/// The calling thread reads the OBUs and frame headers and keeps the reference slots; the rest of each frame is an
/// <see cref="Av1FrameJob"/>. With more than one thread a few pictures are in flight, and errors in a frame's data arrive
/// from <see cref="TryReceive"/> instead of <see cref="TrySend"/>. The pictures are the same at every thread count.
/// </remarks>
internal sealed partial class Av1FrameDecoder : IVideoDecoder, IDecodeWork<Av1Unit>
{
    private const int ObuSequenceHeader = 1;
    private const int ObuTemporalDelimiter = 2;
    private const int ObuFrameHeader = 3;
    private const int ObuTileGroup = 4;
    private const int ObuFrame = 6;
    private const int ObuRedundantFrameHeader = 7;
    private const int ObuTileList = 8;

    // Pictures accepted before one must be received when the calling thread does the decoding, and the most in flight
    // when threads do.
    private const int QueueCapacity = 4;
    private const int MaxDepth = 8;

    // Frames put off while skipping: the pictures the reference slots lead back to, more than a pyramid of 32 keeps.
    private const int MaxDeferred = 32;
    private const int MaxThreads = 16;

    private readonly VideoCodecConfiguration _configuration;
    private readonly VideoDecoderOptions _options;
    private readonly VideoFramePool _pool;
    private readonly DecodeThreads<Av1Unit> _threads;
    private readonly Queue<Av1Output> _outputs = new(32);
    private readonly Stack<Av1Output> _freeOutputs = new(32);
    private readonly Av1ChunkPool _chunks = new();
    private readonly TileDecoder?[] _reconstructors;

    // Guarded by the threads' lock: the frames being decoded, oldest first, and what they are built from.
    private readonly List<Av1FrameJob> _jobs = new(32);
    private readonly Stack<Av1FrameJob> _freeJobs = new(32);
    private readonly Stack<TileDecoder> _freeParsers = new();
    private readonly Stack<RefPicture> _freePictures = new();

    public readonly RefPicture?[] Slots = new RefPicture?[8];
    private readonly bool[] RefValid = new bool[8];
    private readonly int[] RefOrderHint = new int[8];

    public SequenceHeader Sequence = null!;
    public readonly FrameHeader Header = new();
    public readonly ushort[] FrameCdfs = new ushort[Av1Cdf.Length];

    private byte[] _data = new byte[1 << 16];
    private byte[] _sequenceBytes = [];
    // The frame whose tile groups are arriving, the temporal unit's picture to show, and the pictures queued to show.
    private Av1FrameJob? _job;
    private Av1Output? _pending;
    private TimeSpan? _skipTo;
    private Av1Output? _held; // the latest frame over by _skipTo, until the next shows whether it is the one wanted
    private int _queued;
    private long _packet;
    private long _serial;
    private int _depth;
    private bool _seenFrameHeader;
    private bool _skippingFrame;
    private bool _deferFrame; // the frame whose tiles are being read may be put off
    private readonly List<RefPicture> _deferred = new(MaxDeferred + 1); // oldest first
    private bool _needKeyframe = true;
    private int _nextTile;
    private int _operatingPointIdc;
    private bool _draining;
    private long _keyPacket; // the packet of the last key frame decoded, whether or not it has an entry in the queue
    private bool _disposed;

    public Av1FrameDecoder(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        _configuration = configuration;
        _options = options;
        _pool = new VideoFramePool(options.MaxFrameMemory);
        int threads = Math.Min(options.EffectiveThreadCount, MaxThreads);
        _threads = new DecodeThreads<Av1Unit>(this, threads);
        _reconstructors = new TileDecoder?[threads];
        _depth = threads == 1 ? QueueCapacity : Math.Min(MaxDepth, 2 + (threads / 2));
        ReadConfiguration(configuration.Data.Span);
    }

    /// <summary>Output every shown frame, not only the last of each temporal unit; the Argon streams are checked so.</summary>
    public bool OutputAllLayers { get; set; }

    // AV1CodecConfigurationRecord: four bytes, then OBUs.
    private void ReadConfiguration(ReadOnlySpan<byte> record)
    {
        if (record.IsEmpty)
        {
            return;
        }

        if (record.Length < 4 || record[0] != 0x81)
        {
            throw new VideoDataException("Invalid av1C record.");
        }

        if (record[1] >> 5 > 2)
        {
            throw new UnsupportedVideoException("AV1 reserved profile");
        }

        if (record[1] >> 5 == 2 && (record[2] & 0x20) != 0)
        {
            throw new UnsupportedVideoException("AV1 12-bit");
        }

        ReadOnlySpan<byte> obus = record[4..];
        while (!obus.IsEmpty)
        {
            int type = ReadObuHeader(obus, out int header, out int size, out _, out _);
            if (type == ObuSequenceHeader)
            {
                SetSequence(obus.Slice(header, size));
            }

            obus = obus[(header + size)..];
        }
    }

    private static int ReadObuHeader(ReadOnlySpan<byte> data, out int headerSize, out int size, out int temporalId, out int spatialId)
    {
        byte first = data[0];
        if ((first & 0x80) != 0)
        {
            throw new VideoDataException("AV1 obu_forbidden_bit is set.");
        }

        int type = (first >> 3) & 15;
        headerSize = 1;
        temporalId = -1;
        spatialId = 0;
        if ((first & 4) != 0)
        {
            if (data.Length < 2)
            {
                throw new VideoDataException("Truncated AV1 OBU header.");
            }

            temporalId = data[1] >> 5;
            spatialId = (data[1] >> 3) & 3;
            headerSize = 2;
        }

        if ((first & 2) == 0)
        {
            size = data.Length - headerSize;
            return type;
        }

        ulong value = 0;
        for (int i = 0; ; i++)
        {
            if (i == 8 || headerSize >= data.Length)
            {
                throw new VideoDataException("Truncated or invalid AV1 OBU size.");
            }

            byte b = data[headerSize++];
            value |= (ulong)(b & 0x7F) << (i * 7);
            if ((b & 0x80) == 0)
            {
                break;
            }
        }

        if (value > (ulong)(data.Length - headerSize))
        {
            throw new VideoDataException("AV1 OBU is longer than its data.");
        }

        size = (int)value;
        return type;
    }

    private void SetSequence(ReadOnlySpan<byte> payload)
    {
        if (payload.SequenceEqual(_sequenceBytes))
        {
            return;
        }

        SequenceHeader parsed = SequenceHeader.Parse(payload);
        _options.CheckPictureSize(parsed.MaxFrameWidth, parsed.MaxFrameHeight);
        // References of a different format or unusable size are refused frame by frame, so none are dropped here.
        Sequence = parsed;
        _sequenceBytes = payload.ToArray();
        _operatingPointIdc = parsed.OperatingPointIdc[0];
    }

    /// <summary>Frames put through decoding and through film grain, for tests of what a skip leaves out.</summary>
    internal int DecodedFrames { get; private set; }

    internal int GrainedFrames { get; private set; }

    public void SkipTo(TimeSpan time)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _skipTo = time;
    }

    public bool TrySend(in VideoPacket packet)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_draining)
        {
            throw new InvalidOperationException("Flush the decoder before sending after Drain.");
        }

        if (_queued >= _depth)
        {
            return false;
        }

        ReadOnlySpan<byte> source = packet.Data;
        if (_data.Length < source.Length)
        {
            _data = new byte[Math.Max(source.Length, _data.Length * 2)];
        }

        source.CopyTo(_data);
        _packet++;
        bool complete = false;
        try
        {
            DecodeTemporalUnit(source.Length, packet.Timestamp, packet.Duration);
            complete = true;
        }
        catch (Exception exception) when (exception is IndexOutOfRangeException or ArgumentException)
        {
            // Every access is bounds checked; this is how damage not caught by a specific check shows up.
            throw new VideoDataException("Invalid AV1 data.");
        }
        finally
        {
            if (!complete)
            {
                // A frame held back came before the damage.
                AbandonJob();
                GiveOutHeld();
                AbandonFrame();
                ResetReferences();
            }
        }

        return true;
    }

    private void DecodeTemporalUnit(int length, TimeSpan timestamp, TimeSpan duration)
    {
        int position = 0;
        while (position < length)
        {
            ReadOnlySpan<byte> rest = _data.AsSpan(position, length - position);
            int type = ReadObuHeader(rest, out int header, out int size, out int temporalId, out int spatialId);
            int payload = position + header;
            position = payload + size;
            if (type == ObuSequenceHeader)
            {
                // It outlasts a reset: one thread would not have read it after a damaged frame.
                if (_threads.Count > 1 && FailedInThisPacket())
                {
                    // Nor would it have kept a shown frame still waiting for the end of the packet.
                    AbandonFrame();
                    return;
                }

                SetSequence(_data.AsSpan(payload, size));
                continue;
            }

            if (type == ObuTemporalDelimiter)
            {
                _seenFrameHeader = false;
                continue;
            }

            if (type is not (ObuFrameHeader or ObuTileGroup or ObuFrame or ObuRedundantFrameHeader or ObuTileList))
            {
                continue;
            }

            if (_operatingPointIdc != 0 && temporalId >= 0
                && (((_operatingPointIdc >> temporalId) & 1) == 0 || ((_operatingPointIdc >> (spatialId + 8)) & 1) == 0))
            {
                continue;
            }

            if (type == ObuTileList)
            {
                throw new UnsupportedVideoException("AV1 large scale tile decoding");
            }

            if (Sequence is null)
            {
                throw new VideoDataException("AV1 frame data before any sequence header.");
            }

            if (type == ObuTileGroup)
            {
                TileGroup(payload, size, timestamp, duration);
                continue;
            }

            if (_seenFrameHeader)
            {
                // A copy of the frame header.
                continue;
            }

            if (type == ObuRedundantFrameHeader)
            {
                continue;
            }

            if (size == 0)
            {
                throw new VideoDataException("Empty AV1 frame header.");
            }

            _skippingFrame = false;

            // A key frame that is not shown leaves some reference slots as they are.
            if (_threads.Count > 1 && _outputs.Count > 0 && !Sequence.ReducedStillPictureHeader && (_data[payload] & 0xF0) == 0)
            {
                ResetIfDamaged();
            }

            if (_needKeyframe && !Sequence.ReducedStillPictureHeader && (_data[payload] & 0xE0) != 0)
            {
                // Not a new key frame: its references are gone.
                _skippingFrame = true;
                continue;
            }

            _needKeyframe = false;
            BitReader reader = new(_data.AsSpan(payload, size));
            ParseUncompressedHeader(ref reader, Math.Max(temporalId, 0), spatialId);
            if (Header.ShowExistingFrame)
            {
                ShowExisting(timestamp, duration);
                continue;
            }

            _seenFrameHeader = true;
            StartFrame(timestamp, duration);
            if (type == ObuFrame)
            {
                reader.ByteAlign();
                int used = (int)(reader.BitPosition >> 3);
                TileGroup(payload + used, size - used, timestamp, duration);
            }
        }

        // With scalable streams only the last shown frame of the temporal unit is output.
        if (_pending is not null)
        {
            Enqueue(_pending);
            _pending = null;
        }
    }

    private void TileGroup(int offset, int size, TimeSpan timestamp, TimeSpan duration)
    {
        if (_skippingFrame)
        {
            return;
        }

        if (_job is null || !_seenFrameHeader)
        {
            throw new VideoDataException("AV1 tile group without a frame header.");
        }

        FrameHeader h = Header;
        Av1FrameJob job = _job;
        int tiles = h.TileCols * h.TileRows;
        int end = offset + size;
        int start = 0;
        int last = tiles - 1;
        if (tiles > 1)
        {
            BitReader reader = new(_data.AsSpan(offset, size));
            int used = 1;
            if (reader.ReadBit())
            {
                int bits = h.TileColsLog2 + h.TileRowsLog2;
                start = (int)reader.ReadBits(bits);
                last = (int)reader.ReadBits(bits);
                used = (1 + (2 * bits) + 7) >> 3;
            }

            offset += used;
        }

        if (start != _nextTile || last < start || last >= tiles)
        {
            throw new VideoDataException("AV1 tile group is out of order.");
        }

        if (job.Data.Length < job.DataLength + size)
        {
            byte[] data = job.Data;
            Array.Resize(ref data, Math.Max(job.DataLength + size, data.Length * 2));
            job.Data = data;
        }

        // Where the group's bytes go in the job's copy, relative to where they are now.
        int moved = job.DataLength - (end - size);
        _data.AsSpan(end - size, size).CopyTo(job.Data.AsSpan(job.DataLength));
        job.DataLength += size;
        for (int tile = start; tile <= last; tile++)
        {
            int tileSize = end - offset;
            if (tile != last)
            {
                if (tileSize < h.TileSizeBytes)
                {
                    throw new VideoDataException("Truncated AV1 tile group.");
                }

                uint minusOne = 0;
                for (int i = 0; i < h.TileSizeBytes; i++)
                {
                    minusOne |= (uint)_data[offset + i] << (i * 8);
                }

                offset += h.TileSizeBytes;
                if (minusOne >= (uint)(end - offset))
                {
                    throw new VideoDataException("AV1 tile is longer than its group.");
                }

                tileSize = (int)minusOne + 1;
            }

            if (tileSize <= 0)
            {
                throw new VideoDataException("Empty AV1 tile.");
            }

            job.TileOffsets[tile] = offset + moved;
            job.TileSizes[tile] = tileSize;
            offset += tileSize;
        }

        _nextTile = last + 1;
        if (_nextTile == tiles)
        {
            _seenFrameHeader = false;
            Submit(timestamp, duration);
        }
    }

}
