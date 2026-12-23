using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.ExceptionServices;

namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// The H.264 decoder: NAL units in Annex B or length-prefixed form, parameter sets, pictures and concealment. A packet is one
/// access unit.
/// </summary>
/// <remarks>
/// The calling thread reads headers, keeps the decoded picture buffer and builds a <see cref="PictureJob"/> for each picture.
/// With more than one thread several pictures are decoded side by side, each waiting for the rows of its references that it
/// reads; up to that many pictures are then accepted before one must be received.
/// </remarks>
internal sealed class H264Decoder : IVideoDecoder, IDecodeWork<H264Unit>
{
    private const int MaxParameterSetSize = 1 << 16;
    private const int MaxDepth = 16;

    private readonly VideoDecoderOptions _options;
    private readonly VideoColorDescription _containerColor;
    private readonly PixelAspectRatio _containerAspect;
    private readonly int _lengthSize; // 0 for Annex B.
    private readonly VideoFramePool _pool;
    private readonly Queue<(VideoFrame Frame, DecodedPicture Picture)> _output = new(64);
    private readonly DecodedPictureBuffer _dpb;
    private readonly DecodeThreads<H264Unit> _threads;

    // Guarded by the threads' lock: the pictures being decoded, oldest first.
    private readonly List<PictureJob> _jobs = new(MaxDepth + 1);
    // Reused oldest first, so that all of them grow to what the stream needs early rather than when one is first needed.
    private readonly Queue<PictureJob> _freeJobs = new(MaxDepth + 1);
    private readonly Queue<Exception> _errors = new();
    private int _depth;
    private PictureJob? _job;
    private int _sliceCapacity;
    private readonly Func<DecodedPicture> _newMissingFrame;

    private readonly Sps?[] _sps = new Sps?[32];
    private readonly Pps?[] _pps = new Pps?[256];
    private readonly byte[]?[] _spsBytes = new byte[32][];
    private readonly byte[]?[] _ppsBytes = new byte[256][];

    private readonly RefEntry[] _list0 = new RefEntry[32];
    private readonly RefEntry[] _list1 = new RefEntry[32];

    // A first field whose second may follow. It is in the buffer already; its job waits to be submitted.
    private DecodedPicture? _firstField;

    private byte[] _rbsp = new byte[1 << 16];
    private SliceHeader _header = new();
    private SliceHeader _pictureHeader = new();
    private DecodedPicture? _current;
    private DecodedPicture? _missing;
    private Sps? _activeSps;
    private int _lastFirstMb;
    private int _nextId;
    private TimeSpan _timestamp;
    private TimeSpan _duration;
    private bool _drained;
    private bool _disposed;

    public H264Decoder(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        _options = options;
        _containerColor = configuration.Color;
        _containerAspect = configuration.PixelAspectRatio;
        _pool = new VideoFramePool(Math.Max(options.MaxFrameMemory, 1));
        _dpb = new DecodedPictureBuffer(_output);
        _newMissingFrame = () => NewPicture(clear: true);
        int threads = Math.Min(options.EffectiveThreadCount, MaxDepth);
        _threads = new DecodeThreads<H264Unit>(this, threads);
        _depth = Depth(threads);

        ReadOnlySpan<byte> data = configuration.Data.Span;
        if (data.IsEmpty)
        {
            return;
        }

        try
        {
            if (data[0] == 1)
            {
                _lengthSize = ReadConfigurationRecord(data);
            }
            else
            {
                // Parameter sets in Annex B form ahead of an Annex B stream.
                DecodeUnits(data);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>AVCDecoderConfigurationRecord (ISO/IEC 14496-15). Returns the size of the NAL unit length fields.</summary>
    private int ReadConfigurationRecord(ReadOnlySpan<byte> data)
    {
        if (data.Length < 7)
        {
            throw new VideoDataException("The avcC record is truncated.");
        }

        int lengthSize = (data[4] & 3) + 1;
        int position = 5;
        for (int kind = 0; kind < 2; kind++)
        {
            if (position >= data.Length)
            {
                throw new VideoDataException("The avcC record is truncated.");
            }

            int count = data[position++] & (kind == 0 ? 0x1f : 0xff);
            for (int i = 0; i < count; i++)
            {
                if (data.Length - position < 2)
                {
                    throw new VideoDataException("The avcC record is truncated.");
                }

                int length = BinaryPrimitives.ReadUInt16BigEndian(data[position..]);
                position += 2;
                if (length > data.Length - position)
                {
                    throw new VideoDataException("The avcC record is truncated.");
                }

                DecodeUnit(data.Slice(position, length));
                position += length;
            }
        }

        // A sequence this decoder cannot handle is refused at once, so a host can try another.
        foreach (Sps? sps in _sps)
        {
            sps?.CheckSupported();
        }

        foreach (Pps? pps in _pps)
        {
            if (pps?.SliceGroups > 1)
            {
                throw new UnsupportedVideoException("H.264 flexible macroblock ordering (FMO)");
            }
        }

        return lengthSize;
    }

    public bool TrySend(in VideoPacket packet)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_drained)
        {
            throw new InvalidOperationException("The decoder was drained; call Flush before sending again.");
        }

        Reap();
        if (_output.Count >= _depth)
        {
            return false;
        }

        _timestamp = packet.Timestamp;
        _duration = packet.Duration;
        Exception? error;
        try
        {
            error = DecodeUnits(packet.Data);
        }
        finally
        {
            FinishPicture();
        }

        // On the calling thread the picture is decoded by now, so its errors belong to this call.
        if (_threads.Count == 1)
        {
            Reap();
            if (_errors.TryDequeue(out Exception? decoding))
            {
                _errors.Clear();
                error ??= decoding;
            }
        }

        if (error is not null)
        {
            ExceptionDispatchInfo.Throw(error);
        }

        return true;
    }

    /// <summary>Decodes each NAL unit. An error spoils one unit, not those after it; the first is returned.</summary>
    private VideoException? DecodeUnits(ReadOnlySpan<byte> data)
    {
        VideoException? first = null;
        if (_lengthSize == 0)
        {
            ReadOnlySpan<byte> startCode = [0, 0, 1];
            int start = data.IndexOf(startCode);
            if (start < 0)
            {
                return data.IndexOfAnyExcept((byte)0) < 0 ? null : new VideoDataException("No start code in an Annex B packet.");
            }

            while (start >= 0)
            {
                data = data[(start + 3)..];
                start = data.IndexOf(startCode);
                ReadOnlySpan<byte> unit = start < 0 ? data : data[..start];
                first = TryDecodeUnit(unit.TrimEnd((byte)0)) ?? first;
            }

            return first;
        }

        while (!data.IsEmpty)
        {
            uint length = 0;
            if (data.Length >= _lengthSize)
            {
                for (int i = 0; i < _lengthSize; i++)
                {
                    length = (length << 8) | data[i];
                }
            }

            if (data.Length < _lengthSize || length > (uint)(data.Length - _lengthSize))
            {
                return first ?? new VideoDataException("A NAL unit length runs past the packet.");
            }

            first = TryDecodeUnit(data.Slice(_lengthSize, (int)length)) ?? first;
            data = data[(_lengthSize + (int)length)..];
        }

        return first;
    }

    private VideoException? TryDecodeUnit(ReadOnlySpan<byte> unit)
    {
        try
        {
            DecodeUnit(unit);
            return null;
        }
        catch (VideoException error)
        {
            return error;
        }
    }

    private void DecodeUnit(ReadOnlySpan<byte> unit)
    {
        if (unit.IsEmpty)
        {
            return;
        }

        if ((unit[0] & 0x80) != 0)
        {
            throw new VideoDataException("forbidden_zero_bit is set.");
        }

        int refIdc = unit[0] >> 5;
        int type = unit[0] & 0x1f;
        switch (type)
        {
            case 1:
            case 5:
                DecodeSlice(Unescape(unit[1..]), type, refIdc);
                break;
            case 2:
            case 3:
            case 4:
                throw new UnsupportedVideoException("H.264 slice data partitioning");
            case 7:
                if (unit.Length <= MaxParameterSetSize)
                {
                    ReadSps(Unescape(unit[1..]));
                }

                break;
            case 8:
                if (unit.Length <= MaxParameterSetSize)
                {
                    ReadPps(Unescape(unit[1..]));
                }

                break;
            case 10:
            case 11:
                // End of sequence or stream: nothing later precedes what is waiting.
                FinishPicture();
                SubmitFirstField();
                _dpb.OutputAll();
                break;
        }
    }

    // Streams repeat their parameter sets; only a changed one is parsed again.
    private void ReadSps(RbspReader r)
    {
        ReadOnlySpan<byte> bytes = r.Data.AsSpan(0, r.Length);
        RbspReader probe = r;
        probe.Skip(24); // profile_idc, constraint flags, level_idc
        int id = probe.Ue(31, "seq_parameter_set_id");
        if (!bytes.SequenceEqual(_spsBytes[id]))
        {
            _sps[id] = Sps.Parse(ref r);
            _spsBytes[id] = bytes.ToArray();
        }
    }

    private void ReadPps(RbspReader r)
    {
        ReadOnlySpan<byte> bytes = r.Data.AsSpan(0, r.Length);
        RbspReader probe = r;
        int id = probe.Ue(255, "pic_parameter_set_id");
        if (!bytes.SequenceEqual(_ppsBytes[id]))
        {
            _pps[id] = Pps.Parse(ref r);
            _ppsBytes[id] = bytes.ToArray();
        }
    }

    /// <summary>Removes the emulation prevention bytes (clause 7.4.1.1) into the scratch buffer.</summary>
    private RbspReader Unescape(ReadOnlySpan<byte> payload)
    {
        if (_rbsp.Length < payload.Length + RbspReader.Padding)
        {
            _rbsp = new byte[Math.Max(payload.Length + RbspReader.Padding, _rbsp.Length * 2)];
        }

        int length = 0;
        while (true)
        {
            int at = payload.IndexOf([(byte)0, (byte)0, (byte)3]);
            if (at < 0)
            {
                break;
            }

            payload[..(at + 2)].CopyTo(_rbsp.AsSpan(length));
            length += at + 2;
            payload = payload[(at + 3)..];
        }

        payload.CopyTo(_rbsp.AsSpan(length));
        length += payload.Length;
        _rbsp.AsSpan(length, RbspReader.Padding).Clear();
        return new RbspReader(_rbsp, length);
    }

    private void DecodeSlice(RbspReader r, int nalType, int refIdc)
    {
        SliceHeader header = _header;
        header.ParseStart(ref r, nalType, refIdc);
        Pps pps = _pps[header.PpsId] ?? throw new VideoDataException("A slice names a picture parameter set that was not received.");
        Sps sps = _sps[pps.SpsId] ?? throw new VideoDataException("A sequence parameter set was not received.");
        if (pps.SliceGroups > 1)
        {
            throw new UnsupportedVideoException("H.264 flexible macroblock ordering (FMO)");
        }

        sps.CheckSupported();
        header.ParseRest(ref r, sps, pps);
        if (header.RedundantPicCount > 0)
        {
            // The primary picture is decoded; redundant copies only help when it is lost.
            return;
        }

        if (_current is null || StartsNewPicture(header, _pictureHeader))
        {
            FinishPicture();
            _pictureHeader.CopyFrom(header);
            StartPicture(sps, pps);
        }
        else if (header.FirstMb <= _lastFirstMb)
        {
            throw new UnsupportedVideoException("H.264 arbitrary slice order");
        }

        _lastFirstMb = header.FirstMb;
        AddSlice(header, r, sps, pps);
    }

    // Keeps the slice for the threads: its bytes, its header and its reference lists.
    private void AddSlice(SliceHeader header, RbspReader r, Sps sps, Pps pps)
    {
        DecodedPicture current = _current!;
        PictureJob job = _job!;
        _dpb.BuildReferenceLists(header, sps, current, current.Poc, _list0, _list1);
        DecodedPicture missing = Missing(current);

        // Whatever can fail comes before the record exists.
        ScalingMatrices scaling = pps.ResolveScaling(sps, out int offsetCr);
        SliceRecord record = job.AddSlice();
        record.Parity = ParityOf(header);
        record.Sps = sps;
        record.Pps = pps;
        record.Scaling = scaling;
        record.ChromaQpOffsetCr = offsetCr;
        record.Poc = current.Poc;
        record.TopPoc = current.TopPoc;
        record.BottomPoc = current.BottomPoc;
        job.IsReference |= header.NalRefIdc != 0 || header.IsIdr;
        for (int i = 0; i < 32; i++)
        {
            Keep(job, _list0[i], missing, header, ref record.List0[i]);
            Keep(job, _list1[i], missing, header, ref record.List1[i]);
        }

        // Every record grows to the largest slice seen, so that each grows once rather than as large slices happen to reach it.
        if (r.Length + RbspReader.Padding > _sliceCapacity)
        {
            _sliceCapacity = (int)BitOperations.RoundUpToPowerOf2((uint)(r.Length + RbspReader.Padding));
        }

        if (record.Data.Length < r.Length + RbspReader.Padding)
        {
            record.Data = new byte[_sliceCapacity];
        }

        r.Data.AsSpan(0, r.Length + RbspReader.Padding).CopyTo(record.Data);
        record.Length = r.Length;
        record.BitPosition = r.BitPosition;
        (record.Header, _header) = (_header, record.Header);
    }

    private static void Keep(PictureJob job, in RefEntry entry, DecodedPicture missing, SliceHeader header, ref RefEntry kept)
    {
        kept = entry;
        if (kept.Picture is null)
        {
            kept = new RefEntry { Picture = missing, Field = header.FieldPic ? FieldsOf(header) : 0 };
        }

        if (kept.Picture != job.Picture && job.Retained.Add(kept.Picture!))
        {
            kept.Picture!.Holders++;
        }
    }

    /// <summary>The first VCL NAL unit of a primary picture (clause 7.4.1.2.4).</summary>
    private static bool StartsNewPicture(SliceHeader next, SliceHeader previous) =>
        next.FrameNum != previous.FrameNum
        || next.PpsId != previous.PpsId
        || (next.NalRefIdc == 0) != (previous.NalRefIdc == 0)
        || next.IsIdr != previous.IsIdr
        || next.IdrPicId != previous.IdrPicId
        || next.FieldPic != previous.FieldPic
        || next.BottomField != previous.BottomField
        || next.PocLsb != previous.PocLsb
        || next.DeltaPocBottom != previous.DeltaPocBottom
        || next.DeltaPoc0 != previous.DeltaPoc0
        || next.DeltaPoc1 != previous.DeltaPoc1;

    private void StartPicture(Sps sps, Pps pps)
    {
        SliceHeader header = _pictureHeader;
        // A change of size, of sample depth or between colour and monochrome: the pictures held are of no use to what follows.
        bool resized = _activeSps is not null && (_activeSps.WidthInMbs != sps.WidthInMbs || _activeSps.HeightInMbs != sps.HeightInMbs
            || _activeSps.ChromaFormatIdc != sps.ChromaFormatIdc || _activeSps.BitDepthLuma != sps.BitDepthLuma);
        if (IsSecondField(header, resized))
        {
            StartSecondField(sps);
            return;
        }

        SubmitFirstField();
        _options.CheckPictureSize(sps.WidthInMbs * 16, sps.HeightInMbs * 16);
        if (resized && !header.IsIdr)
        {
            // Only an IDR picture may change the size; keep nothing of the old one.
            _dpb.OutputAll();
            _dpb.Clear();
        }

        // Pictures being decoded hold frames of their own, so the memory allowed bounds how many there may be.
        long frameBytes = ((sps.WidthInMbs * 16L) + 64) * ((sps.HeightInMbs * 16L) + 64) * 3 / 2 * (sps.BitDepthLuma > 8 ? 2 : 1);
        _depth = (int)Math.Clamp(_options.MaxFrameMemory / 4 / frameBytes, 1, Depth(_threads.Count));
        MakeRoomForJob();

        _activeSps = sps;
        _dpb.Configure(sps);
        if (header.IsIdr)
        {
            // Nothing earlier is a reference any more, whatever a damaged stream's IDR slices go on to ask for.
            _dpb.UnmarkAll();
        }

        bool complete = _dpb.FillFrameNumGap(header, sps, _newMissingFrame);

        DecodedPicture picture = NewPicture(clear: false);
        picture.Interlaced = !sps.FrameMbsOnly;
        picture.CodedFields = header.FieldPic;
        picture.Fields = FieldsOf(header);
        picture.Poc = _dpb.ComputePoc(header, sps, picture);
        picture.FrameNum = header.FrameNum;
        picture.Corrupt = !complete;

        VideoFrame frame = picture.Frame!;
        frame.SetVisible(sps.Crop);
        frame.PixelAspectRatio = sps.AspectRatio ?? _containerAspect;
        VideoColorDescription color = sps.Color ?? _containerColor;
        frame.Color = sps.ChromaLocation == ChromaLocation.Unspecified ? color : color with { ChromaLocation = sps.ChromaLocation };
        frame.Timestamp = _timestamp;
        frame.Duration = _duration;

        PictureJob job = _freeJobs.Count > 0 ? _freeJobs.Dequeue() : new PictureJob();
        job.Start(picture);
        job.State.Reset(sps.WidthInMbs, sps.HeightInMbs, ParityOf(header), sps.MbAdaptiveFrameField && !header.FieldPic);
        try
        {
            ScalingMatrices scaling = pps.ResolveScaling(sps, out int offsetCr);
            job.Slices.StartPicture(job.State, picture, sps, pps, scaling, offsetCr);
        }
        catch (VideoException)
        {
            _freeJobs.Enqueue(job);
            _dpb.Recycle(picture);
            throw;
        }

        // Only now: a picture is current once the slice decoder is ready for its slices.
        _job = job;
        _current = picture;
        _lastFirstMb = -1;
    }

    private static int FieldsOf(SliceHeader header) => !header.FieldPic ? 3 : header.BottomField ? 2 : 1;

    private static int ParityOf(SliceHeader header) => !header.FieldPic ? -1 : header.BottomField ? 1 : 0;

    /// <summary>Whether a picture is the other field of the first field waiting (clause 7.4.1.2.4).</summary>
    private bool IsSecondField(SliceHeader header, bool resized) =>
        _firstField is { } first && !resized && header.FieldPic && !header.IsIdr && (first.Fields & FieldsOf(header)) == 0
        && header.FrameNum == first.FrameNum;

    private void StartSecondField(Sps sps)
    {
        SliceHeader header = _pictureHeader;
        DecodedPicture picture = _firstField!;
        _activeSps = sps;
        picture.Fields |= FieldsOf(header);
        picture.Poc = _dpb.ComputePoc(header, sps, picture);
        _current = picture;
        _lastFirstMb = -1;
    }

    /// <summary>Submits the job of a first field that no second followed.</summary>
    private void SubmitFirstField()
    {
        if (_firstField is not { } picture || _current is not null)
        {
            return;
        }

        _firstField = null;
        Submit(_job!);
        _dpb.Complete(picture);
    }

    /// <summary>A picture of the active size, outside the buffer. Cleared, it serves as a stand-in for a missing frame.</summary>
    private DecodedPicture NewPicture(bool clear)
    {
        Sps sps = _activeSps!;
        DecodedPicture picture = _dpb.Take();
        try
        {
            ChromaSubsampling subsampling = sps.ChromaFormatIdc == 0 ? ChromaSubsampling.Monochrome : ChromaSubsampling.Yuv420;
            VideoFrameFormat format = new(sps.WidthInMbs * 16, sps.HeightInMbs * 16, subsampling, sps.BitDepthLuma, Border: DecodedPicture.Border);
            picture.Attach(_pool.Rent(format, clear));
        }
        catch
        {
            _dpb.Recycle(picture);
            throw;
        }

        picture.Allocate(sps.WidthInMbs * sps.HeightInMbs);
        picture.Id = ++_nextId;

        // Pictures are recycled in an order that depends on the thread count, so nothing may be left from the last use:
        // the stand-in for a missing frame keeps what is set here, and direct prediction and weighting read its order count.
        picture.Poc = picture.TopPoc = picture.BottomPoc = picture.FrameNum = picture.LongTermFrameIdx = 0;
        picture.Interlaced = !sps.FrameMbsOnly;
        if (clear)
        {
            picture.Fields = 3;
            picture.ClearMotion();
            picture.Corrupt = true;
            picture.Progress = int.MaxValue;
            picture.Decoded = true;
        }

        return picture;
    }

    private DecodedPicture Missing(DecodedPicture current)
    {
        if (_missing is null || _missing.Width != current.Width || _missing.Height != current.Height || _missing.Frame!.Format.Subsampling != current.Frame!.Format.Subsampling || _missing.BitDepth != current.BitDepth)
        {
            if (_missing is not null)
            {
                _dpb.Recycle(_missing);
                _missing = null;
            }

            _missing = NewPicture(clear: true);
        }

        return _missing;
    }

    /// <summary>
    /// Ends the current frame or field, its slices all there: marks and stores it, and hands a picture that is whole to the
    /// threads.
    /// </summary>
    private void FinishPicture()
    {
        DecodedPicture? current = _current;
        if (current is null)
        {
            return;
        }

        _current = null;
        if (_pictureHeader.FieldPic && _firstField is null)
        {
            // The job holds the picture as the buffer does.
            _firstField = current;
            current.Holders++;
            _job!.ConcealSource = null;
            Conceals(_job);
            _dpb.Store(current, _pictureHeader, _activeSps!);
            return;
        }

        if (_firstField is null)
        {
            current.Holders++;
            Conceals(_job!);
        }

        _firstField = null;
        Submit(_job!);
        _dpb.Store(current, _pictureHeader, _activeSps!);
    }

    // Chooses what missing macroblocks are copied from, before the picture itself becomes a reference.
    private void Conceals(PictureJob job)
    {
        job.ConcealSource = _dpb.LatestReference(job.Picture.Width, job.Picture.Height);
        if (job.ConcealSource is { } source && job.Retained.Add(source))
        {
            source.Holders++;
        }
    }

    private void Submit(PictureJob job)
    {
        _job = null;
        // As the marking decides it: an IDR picture becomes a reference even where a damaged stream says otherwise, and
        // what is predicted from must have its borders.
        job.IsReference |= _pictureHeader.NalRefIdc != 0 || _pictureHeader.IsIdr;
        lock (_threads.Sync)
        {
            _jobs.Add(job);
        }

        _threads.Run();
    }

    // Damaged packets can hold many pictures; no more than the usual number are decoded at once.
    private void MakeRoomForJob()
    {
        if (_jobs.Count >= _depth)
        {
            _threads.WaitUntil(this, static decoder => decoder.Unfinished() < decoder._depth);
            Reap();
        }
    }

    private int Unfinished()
    {
        int count = 0;
        foreach (PictureJob job in _jobs)
        {
            count += job.Done ? 0 : 1;
        }

        return count;
    }

    // Lets go of what finished jobs held and keeps their errors.
    private void Reap()
    {
        lock (_threads.Sync)
        {
            for (int i = 0; i < _jobs.Count; i++)
            {
                PictureJob job = _jobs[i];
                if (job.Done)
                {
                    if (job.Error is { } error)
                    {
                        _errors.Enqueue(error);
                    }

                    _jobs.RemoveAt(i--);
                    Release(job);
                }
            }
        }
    }

    private void Release(PictureJob job)
    {
        foreach (DecodedPicture picture in job.Retained)
        {
            _dpb.Recycle(picture);
        }

        job.Retained.Clear();
        job.ConcealSource = null;
        job.WaitOn = null;
        _dpb.Recycle(job.Picture);
        _freeJobs.Enqueue(job);
    }

    public bool TryReceive([NotNullWhen(true)] out VideoFrame? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = null;
        Reap();
        ThrowDecodingError();
        if (!_output.TryPeek(out (VideoFrame Frame, DecodedPicture Picture) head))
        {
            if (_drained && _jobs.Count > 0)
            {
                // Pictures that are never output still report their damage.
                _threads.WaitUntil(this, static decoder => decoder.Unfinished() == 0);
                Reap();
                ThrowDecodingError();
            }

            return false;
        }

        bool decoded;
        lock (_threads.Sync)
        {
            decoded = head.Picture.Decoded;
        }

        if (!decoded)
        {
            if (!_drained && _output.Count < _depth)
            {
                return false;
            }

            _threads.WaitUntil(head.Picture, static picture => picture.Decoded);
            Reap();
            ThrowDecodingError();
        }

        _output.Dequeue();
        frame = head.Frame;
        frame.IsCorrupt = head.Picture.Corrupt;
        _dpb.Recycle(head.Picture);
        return true;
    }

    private void ThrowDecodingError()
    {
        if (_errors.TryDequeue(out Exception? error))
        {
            ExceptionDispatchInfo.Throw(error);
        }
    }

    public void Drain()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _drained = true;
        SubmitFirstField();
        _dpb.OutputAll();
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // No unit is running while the pictures are taken apart.
        _threads.Pause();
        lock (_threads.Sync)
        {
            foreach (PictureJob job in _jobs)
            {
                Release(job);
            }

            _jobs.Clear();
        }

        if (_job is { } unfinished)
        {
            // Its picture is released with it.
            Release(unfinished);
            _job = null;
        }

        _drained = false;
        _current = null;
        _firstField = null;
        _errors.Clear();
        _dpb.Clear();
        while (_output.TryDequeue(out (VideoFrame Frame, DecodedPicture Picture) entry))
        {
            entry.Frame.Dispose();
            _dpb.Recycle(entry.Picture);
        }

        _threads.Resume();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Flush();
        if (_missing is not null)
        {
            _dpb.Recycle(_missing);
            _missing = null;
        }

        _threads.Dispose();
        _pool.Dispose();
        _disposed = true;
    }

    // With threads, pictures wait in the pipeline for one another, so more are taken than there are threads.
    private static int Depth(int threads) => threads == 1 ? 1 : Math.Min(MaxDepth, threads + (threads / 2));

    bool IDecodeWork<H264Unit>.TryTake(out H264Unit unit)
    {
        foreach (PictureJob job in _jobs)
        {
            if (job.CanRun)
            {
                job.Taken = true;
                unit = new H264Unit(job);
                return true;
            }
        }

        unit = default;
        return false;
    }

    void IDecodeWork<H264Unit>.Run(in H264Unit unit, int worker)
    {
        try
        {
            unit.Job.Advance();
        }
#pragma warning disable CA1031 // A picture must not be left unfinished: the error goes to the caller.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            unit.Job.Fail(exception);
        }
    }

    void IDecodeWork<H264Unit>.Complete(in H264Unit unit)
    {
        PictureJob job = unit.Job;
        job.Taken = false;
        if (job.Finished)
        {
            job.Done = true;
            job.Picture.Decoded = true;
        }
    }
}

/// <summary>The unit of work of the threads: the next stretch of a picture.</summary>
internal readonly record struct H264Unit(PictureJob Job);
