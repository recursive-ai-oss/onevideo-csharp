using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;

namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// The H.264 decoder: NAL units in Annex B or length-prefixed form, parameter sets, pictures and concealment. A packet is one
/// access unit.
/// </summary>
internal sealed class H264Decoder : IVideoDecoder
{
    private const int MaxParameterSetSize = 1 << 16;

    private readonly VideoDecoderOptions _options;
    private readonly VideoColorDescription _containerColor;
    private readonly PixelAspectRatio _containerAspect;
    private readonly int _lengthSize; // 0 for Annex B.
    private readonly VideoFramePool _pool;
    private readonly Queue<VideoFrame> _output = new(64);
    private readonly DecodedPictureBuffer _dpb;
    private readonly PictureState _state = new();
    private readonly SliceDecoder _slices = new();
    private readonly Func<DecodedPicture> _newMissingFrame;

    private readonly Sps?[] _sps = new Sps?[32];
    private readonly Pps?[] _pps = new Pps?[256];
    private readonly byte[]?[] _spsBytes = new byte[32][];
    private readonly byte[]?[] _ppsBytes = new byte[256][];

    private readonly DecodedPicture?[] _list0 = new DecodedPicture?[33];
    private readonly DecodedPicture?[] _list1 = new DecodedPicture?[33];
    private readonly DecodedPicture[] _entries0 = new DecodedPicture[32];
    private readonly DecodedPicture[] _entries1 = new DecodedPicture[32];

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

        ReadOnlySpan<byte> data = configuration.Data.Span;
        if (data.IsEmpty)
        {
            return;
        }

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

        if (_output.Count > 0)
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
            (_header, _pictureHeader) = (_pictureHeader, _header);
            StartPicture(sps, pps);
        }
        else if (header.FirstMb <= _lastFirstMb)
        {
            throw new UnsupportedVideoException("H.264 arbitrary slice order");
        }

        _lastFirstMb = header.FirstMb;
        DecodedPicture current = _current!;
        _dpb.BuildReferenceLists(header, _activeSps!, current.Poc, _list0, _list1);
        DecodedPicture missing = Missing(current);
        for (int i = 0; i < 32; i++)
        {
            _entries0[i] = _list0[i] ?? missing;
            _entries1[i] = _list1[i] ?? missing;
        }

        _slices.SetReferences(_entries0, header.NumRefIdxL0, _entries1, header.NumRefIdxL1, missing, current.Poc);
        try
        {
            _slices.Decode(header, r);
        }
        catch (VideoDataException)
        {
            // What the macroblock in hand left behind is not to be trusted; concealment covers it.
            current.Corrupt = true;
            int address = _slices.CurrentAddress;
            if (address < _state.Info.Length && _state.Info[address].Slice == _state.Slices.Count - 1)
            {
                _state.Info[address].Slice = -1;
            }

            _slices.ClearResidual();
            throw;
        }
    }

    /// <summary>The first VCL NAL unit of a primary picture (clause 7.4.1.2.4).</summary>
    private static bool StartsNewPicture(SliceHeader next, SliceHeader previous) =>
        next.FrameNum != previous.FrameNum
        || next.PpsId != previous.PpsId
        || (next.NalRefIdc == 0) != (previous.NalRefIdc == 0)
        || next.IsIdr != previous.IsIdr
        || next.IdrPicId != previous.IdrPicId
        || next.PocLsb != previous.PocLsb
        || next.DeltaPocBottom != previous.DeltaPocBottom
        || next.DeltaPoc0 != previous.DeltaPoc0
        || next.DeltaPoc1 != previous.DeltaPoc1;

    private void StartPicture(Sps sps, Pps pps)
    {
        SliceHeader header = _pictureHeader;
        bool resized = _activeSps is not null && (_activeSps.WidthInMbs != sps.WidthInMbs || _activeSps.HeightInMbs != sps.HeightInMbs);
        _options.CheckPictureSize(sps.WidthInMbs * 16, sps.HeightInMbs * 16);
        if (resized && !header.IsIdr)
        {
            // Only an IDR picture may change the size; keep nothing of the old one.
            _dpb.OutputAll();
            _dpb.Clear();
        }

        _activeSps = sps;
        _dpb.Configure(sps);
        if (header.IsIdr)
        {
            // Nothing earlier is a reference any more, whatever a damaged stream's IDR slices go on to ask for.
            _dpb.UnmarkAll();
        }

        bool complete = _dpb.FillFrameNumGap(header, sps, _newMissingFrame);

        DecodedPicture picture = NewPicture(clear: false);
        picture.Poc = _dpb.ComputePoc(header, sps);
        picture.FrameNum = header.FrameNum;
        picture.Corrupt = !complete;

        VideoFrame frame = picture.Frame!;
        frame.SetVisible(sps.Crop);
        frame.PixelAspectRatio = sps.AspectRatio ?? _containerAspect;
        VideoColorDescription color = sps.Color ?? _containerColor;
        frame.Color = sps.ChromaLocation == ChromaLocation.Unspecified ? color : color with { ChromaLocation = sps.ChromaLocation };
        frame.Timestamp = _timestamp;
        frame.Duration = _duration;

        _state.Reset(sps.WidthInMbs, sps.HeightInMbs);
        try
        {
            _slices.StartPicture(_state, picture, sps, pps);
        }
        catch (VideoException)
        {
            _dpb.Recycle(picture);
            throw;
        }

        // Only now: a picture is current once the slice decoder is ready for its slices.
        _current = picture;
        _lastFirstMb = -1;
    }

    /// <summary>A picture of the active size, outside the buffer. Cleared, it serves as a stand-in for a missing frame.</summary>
    private DecodedPicture NewPicture(bool clear)
    {
        Sps sps = _activeSps!;
        DecodedPicture picture = _dpb.Take();
        try
        {
            VideoFrameFormat format = new(sps.WidthInMbs * 16, sps.HeightInMbs * 16, Border: DecodedPicture.Border);
            picture.Attach(_pool.Rent(format, clear));
        }
        catch
        {
            _dpb.Recycle(picture);
            throw;
        }

        picture.Allocate(sps.WidthInMbs * sps.HeightInMbs);
        picture.Id = ++_nextId;
        if (clear)
        {
            picture.ClearMotion();
            picture.Corrupt = true;
        }

        return picture;
    }

    private DecodedPicture Missing(DecodedPicture current)
    {
        if (_missing is null || _missing.Width != current.Width || _missing.Height != current.Height)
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

    private void FinishPicture()
    {
        DecodedPicture? current = _current;
        if (current is null)
        {
            return;
        }

        _current = null;
        Conceal(current);
        Deblocker.FilterRows(_state, current, _state.HeightInMbs, _slices.ChromaQpOffsetCb, _slices.ChromaQpOffsetCr);
        if (_pictureHeader.NalRefIdc != 0)
        {
            current.PadBorders();
        }

        current.Frame!.IsCorrupt = current.Corrupt;
        _dpb.Store(current, _pictureHeader, _activeSps!);
    }

    /// <summary>Fills the macroblocks no slice delivered from the latest reference, or with black.</summary>
    private unsafe void Conceal(DecodedPicture current)
    {
        int slice = -1;
        DecodedPicture? source = null;
        for (int address = 0; address < _state.Info.Length; address++)
        {
            if (_state.Info[address].Slice >= 0)
            {
                continue;
            }

            if (slice < 0)
            {
                slice = _state.Slices.Count;
                _state.Slices.Add(new SliceParameters(1, 0, 0));
                source = _dpb.LatestReference(current.Width, current.Height);
                current.Corrupt = true;
            }

            _state.Info[address] = new MacroblockInfo { Slice = slice, Flags = MbFlags.Intra16x16 };
            _state.NonZero.AsSpan(address * PictureState.BlocksPerMb, PictureState.BlocksPerMb).Clear();
            for (int list = 0; list < 2; list++)
            {
                current.Motion[list].AsSpan(address * 16, 16).Clear();
                current.RefIndex[list].AsSpan(address * 4, 4).Fill(-1);
                current.RefId[list].AsSpan(address * 4, 4).Fill(-1);
            }

            current.Intra[address] = true;

            int x = address % _state.WidthInMbs;
            int y = address / _state.WidthInMbs;
            for (int plane = 0; plane < 3; plane++)
            {
                int size = plane == 0 ? 16 : 8;
                int stride = plane == 0 ? current.StrideY : current.StrideC;
                byte* to = (plane == 0 ? current.Y : plane == 1 ? current.U : current.V) + (y * size * stride) + (x * size);
                byte* from = source is null ? null : (plane == 0 ? source.Y : plane == 1 ? source.U : source.V) + (y * size * stride) + (x * size);
                for (int row = 0; row < size; row++, to += stride)
                {
                    Span<byte> line = new(to, size);
                    if (from is null)
                    {
                        line.Fill(plane == 0 ? (byte)0 : (byte)128);
                    }
                    else
                    {
                        new ReadOnlySpan<byte>(from + (row * stride), size).CopyTo(line);
                    }
                }
            }
        }
    }

    public bool TryReceive([NotNullWhen(true)] out VideoFrame? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _output.TryDequeue(out frame);
    }

    public void Drain()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _drained = true;
        _dpb.OutputAll();
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _drained = false;
        _current = null;
        _dpb.Clear();
        while (_output.TryDequeue(out VideoFrame? frame))
        {
            frame.Dispose();
        }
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

        _pool.Dispose();
        _disposed = true;
    }
}
