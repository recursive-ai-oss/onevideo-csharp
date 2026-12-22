using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using static RecursiveAI.OneVideo.Av1.Av1Constants;

namespace RecursiveAI.OneVideo.Av1;

/// <summary>The AV1 decoder: OBUs in (section 5.3), shown frames out.</summary>
internal sealed partial class Av1FrameDecoder : IVideoDecoder
{
    private const int ObuSequenceHeader = 1;
    private const int ObuTemporalDelimiter = 2;
    private const int ObuFrameHeader = 3;
    private const int ObuTileGroup = 4;
    private const int ObuFrame = 6;
    private const int ObuRedundantFrameHeader = 7;
    private const int ObuTileList = 8;

    private const int QueueCapacity = 4;

    private readonly VideoCodecConfiguration _configuration;
    private readonly VideoDecoderOptions _options;
    private readonly VideoFramePool _pool;
    private readonly Queue<VideoFrame> _ready = new(QueueCapacity + 4);
    private readonly Stack<RefPicture> _freePictures = new();
    private readonly TileDecoder _tile = new();

    public readonly RefPicture?[] Slots = new RefPicture?[8];
    private readonly bool[] RefValid = new bool[8];
    private readonly int[] RefOrderHint = new int[8];

    public SequenceHeader Sequence = null!;
    public readonly FrameHeader Header = new();
    public readonly FrameBlocks Blocks = new();
    public readonly ushort[] FrameCdfs = new ushort[Av1Cdf.Length];
    private readonly ushort[] _savedCdfs = new ushort[Av1Cdf.Length];

    private byte[] _data = new byte[1 << 16];
    private byte[] _sequenceBytes = [];
    private VideoFrame? _current;
    private VideoFrame? _pending;
    private bool _seenFrameHeader;
    private bool _skippingFrame;
    private bool _needKeyframe = true;
    private int _nextTile;
    private int _operatingPointIdc;
    private bool _draining;
    private bool _disposed;

    public Av1FrameDecoder(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        _configuration = configuration;
        _options = options;
        _pool = new VideoFramePool(options.MaxFrameMemory);
        ReadConfiguration(configuration.Data.Span);
    }

    public VideoFrame Current => _current!;

    public RefPicture Reference(int refFrame) => Slots[Header.RefFrameIdx[refFrame - LastFrame]]!;

    public int RelativeDistanceTo(int refFrame) => RelativeDistance(Header.OrderHints[refFrame], Header.OrderHint);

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

        if (record[1] >> 5 != 0)
        {
            throw new UnsupportedVideoException("AV1 High or Professional profile");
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
        SequenceHeader? previous = Sequence;
        Sequence = parsed;
        _sequenceBytes = payload.ToArray();
        _operatingPointIdc = parsed.OperatingPointIdc[0];
        if (previous is not null)
        {
            // A new coded video sequence.
            ResetReferences();
        }
    }

    public bool TrySend(in VideoPacket packet)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_draining)
        {
            throw new InvalidOperationException("Flush the decoder before sending after Drain.");
        }

        if (_ready.Count >= QueueCapacity)
        {
            return false;
        }

        ReadOnlySpan<byte> source = packet.Data;
        if (_data.Length < source.Length)
        {
            _data = new byte[Math.Max(source.Length, _data.Length * 2)];
        }

        source.CopyTo(_data);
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
            StartFrame();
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
            _ready.Enqueue(_pending);
            _pending = null;
        }
    }

    private void StartFrame()
    {
        FrameHeader h = Header;
        SequenceHeader s = Sequence;
        _current?.Dispose();
        _current = null;
        VideoFrameFormat format = new(
            (h.FrameWidth + 127) & ~127,
            (h.FrameHeight + 127) & ~127,
            s.MonoChrome ? ChromaSubsampling.Monochrome : ChromaSubsampling.Yuv420,
            s.BitDepth);
        _current = _pool.Rent(format, clear: false);
        _nextTile = 0;
        Blocks.Prepare(h.MiCols, h.MiRows);
        for (int plane = 0; plane < s.NumPlanes; plane++)
        {
            if (h.FrameRestorationType[plane] != RestoreNone)
            {
                int subX = plane == 0 ? 0 : s.SubsamplingX;
                int subY = plane == 0 ? 0 : s.SubsamplingY;
                int unit = h.LoopRestorationSize[plane];
                int rows = Math.Max((((h.FrameHeight + subY) >> subY) + (unit >> 1)) / unit, 1);
                int cols = Math.Max((((h.UpscaledWidth + subX) >> subX) + (unit >> 1)) / unit, 1);
                Blocks.LrUnitRows[plane] = rows;
                Blocks.LrUnitCols[plane] = cols;
                if (Blocks.LrUnits[plane].Length < rows * cols)
                {
                    Blocks.LrUnits[plane] = new RestorationUnit[rows * cols];
                }
            }
        }

        if (h.UseRefFrameMvs)
        {
            EstimateMotionField();
        }

        _tile.StartFrame(this);
    }

    private void LoadPreviousSegmentIds(RefPicture? primary)
    {
        FrameHeader h = Header;
        _previousSegments = primary is not null && h.SegmentationEnabled && primary.MiCols == h.MiCols && primary.MiRows == h.MiRows
            ? primary
            : null;
    }

    private RefPicture? _previousSegments;

    private void TileGroup(int offset, int size, TimeSpan timestamp, TimeSpan duration)
    {
        if (_skippingFrame)
        {
            return;
        }

        if (_current is null || !_seenFrameHeader)
        {
            throw new VideoDataException("AV1 tile group without a frame header.");
        }

        FrameHeader h = Header;
        if (_nextTile == 0)
        {
            int count = h.MiCols * h.MiRows;
            Blocks.Prepare(h.MiCols, h.MiRows);
            if (_previousSegments is null)
            {
                Array.Clear(Blocks.PrevSegmentIds, 0, count);
            }
            else
            {
                Array.Copy(_previousSegments.SegmentIds, Blocks.PrevSegmentIds, count);
            }
        }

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

            _tile.Decode(tile / h.TileCols, tile % h.TileCols, _data, offset, tileSize);
            offset += tileSize;
            if (!h.DisableFrameEndUpdateCdf && tile == h.ContextUpdateTileId)
            {
                _tile.Cdfs.CopyTo(_savedCdfs, 0);
            }
        }

        _nextTile = last + 1;
        if (_nextTile == tiles)
        {
            if (!h.DisableFrameEndUpdateCdf)
            {
                _savedCdfs.CopyTo(FrameCdfs, 0);
            }

            FinishFrame(timestamp, duration);
            _seenFrameHeader = false;
        }
    }

    // decode_frame_wrapup() for a decoded frame (section 7.4).
    private void FinishFrame(TimeSpan timestamp, TimeSpan duration)
    {
        FrameHeader h = Header;
        SequenceHeader s = Sequence;
        VideoFrame frame = _current!;
        if (h.LoopFilterLevel[0] != 0 || h.LoopFilterLevel[1] != 0)
        {
            if (s.BitDepth > 8)
            {
                LoopFilter.Apply<ushort>(h, s, Blocks, frame);
            }
            else
            {
                LoopFilter.Apply<byte>(h, s, Blocks, frame);
            }
        }

        CheckPostFilters();
        frame.SetVisible(new VideoRect(0, 0, h.UpscaledWidth, h.FrameHeight));
        frame.Color = s.ColorDescription.Matrix == MatrixCoefficients.Unspecified && s.ColorDescription.Primaries == ColorPrimaries.Unspecified
            && _configuration.Color != VideoColorDescription.Unspecified
            ? _configuration.Color
            : s.ColorDescription;
        frame.PixelAspectRatio = _configuration.PixelAspectRatio;

        if (h.RefreshFrameFlags != 0)
        {
            SaveReference(frame);
        }

        if (h.ShowFrame)
        {
            Output(frame, timestamp, duration);
        }

        _current = null;
        frame.Dispose();
    }

    // CDEF, super-resolution, loop restoration and film grain are not implemented yet.
    private void CheckPostFilters()
    {
        FrameHeader h = Header;
        if (SkipPostFilters)
        {
            return;
        }

        if (h.CdefBits != 0 || h.CdefYPriStrength[0] != 0 || h.CdefYSecStrength[0] != 0 || h.CdefUvPriStrength[0] != 0
            || h.CdefUvSecStrength[0] != 0)
        {
            throw new UnsupportedVideoException("AV1 CDEF");
        }

        if (h.UseSuperres)
        {
            throw new UnsupportedVideoException("AV1 super-resolution");
        }

        if (h.UsesLr)
        {
            throw new UnsupportedVideoException("AV1 loop restoration");
        }

        if (h.FilmGrain.ApplyGrain)
        {
            throw new UnsupportedVideoException("AV1 film grain");
        }
    }

    internal bool SkipPostFilters { get; set; }

    // The reference frame update process (section 7.20).
    private void SaveReference(VideoFrame frame)
    {
        FrameHeader h = Header;
        SequenceHeader s = Sequence;
        RefPicture picture = _freePictures.Count > 0 ? _freePictures.Pop() : new RefPicture();
        picture.Size(h.MiCols, h.MiRows);
        picture.Holders = 0;
        picture.Frame = frame.AddRef();
        picture.FrameType = h.FrameType;
        picture.ShowableFrame = h.ShowableFrame;
        picture.CurrentFrameId = h.CurrentFrameId;
        picture.UpscaledWidth = h.UpscaledWidth;
        picture.FrameWidth = h.FrameWidth;
        picture.FrameHeight = h.FrameHeight;
        picture.RenderWidth = h.RenderWidth;
        picture.RenderHeight = h.RenderHeight;
        picture.BitDepth = s.BitDepth;
        picture.MonoChrome = s.MonoChrome;
        picture.OrderHint = h.OrderHint;
        h.OrderHints.CopyTo(picture.SavedOrderHints, 0);
        h.GmParams.CopyTo(picture.GmParams, 0);
        h.LoopFilterRefDeltas.CopyTo(picture.LoopFilterRefDeltas, 0);
        h.LoopFilterModeDeltas.CopyTo(picture.LoopFilterModeDeltas, 0);
        h.FeatureEnabled.CopyTo(picture.FeatureEnabled, 0);
        h.FeatureData.CopyTo(picture.FeatureData, 0);
        picture.FilmGrain = h.FilmGrain;
        FrameCdfs.CopyTo(picture.Cdfs, 0);
        StoreMotionField(picture);
        byte[] segments = h.SegmentationEnabled && !h.SegmentationUpdateMap ? Blocks.PrevSegmentIds : Blocks.SegmentIds;
        int stride = segments == Blocks.SegmentIds ? Blocks.Stride : h.MiCols;
        for (int row = 0; row < h.MiRows; row++)
        {
            segments.AsSpan(row * stride, h.MiCols).CopyTo(picture.SegmentIds.AsSpan(row * h.MiCols));
        }

        for (int i = 0; i < NumRefFrames; i++)
        {
            if (((h.RefreshFrameFlags >> i) & 1) != 0)
            {
                SetSlot(i, picture);
                RefValid[i] = true;
                RefOrderHint[i] = h.OrderHint;
            }
        }
    }

    private void SetSlot(int index, RefPicture? picture)
    {
        RefPicture? old = Slots[index];
        if (old == picture)
        {
            return;
        }

        if (picture is not null)
        {
            picture.Holders++;
        }

        Slots[index] = picture;
        if (old is not null && --old.Holders == 0)
        {
            old.Frame?.Dispose();
            old.Frame = null;
            _freePictures.Push(old);
        }
    }

    private void ShowExisting(TimeSpan timestamp, TimeSpan duration)
    {
        FrameHeader h = Header;
        RefPicture shown = Slots[h.FrameToShowMapIdx]!;
        CheckPostFilters();
        Output(shown.Frame!, timestamp, duration);
        if (h.FrameType == KeyFrame)
        {
            // Reference frame loading followed by the update of every slot (sections 7.21 and 7.20).
            for (int i = 0; i < NumRefFrames; i++)
            {
                SetSlot(i, shown);
                RefValid[i] = true;
                RefOrderHint[i] = shown.OrderHint;
            }
        }
    }

    private void Output(VideoFrame frame, TimeSpan timestamp, TimeSpan duration)
    {
        VideoFrame output = frame.ShareBuffer();
        output.Timestamp = timestamp;
        output.Duration = duration;
        if (_operatingPointIdc != 0)
        {
            _pending?.Dispose();
            _pending = output;
        }
        else
        {
            _ready.Enqueue(output);
        }
    }

    public bool TryReceive([NotNullWhen(true)] out VideoFrame? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _ready.TryDequeue(out frame);
    }

    public void Drain()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _draining = true;
    }

    private void AbandonFrame()
    {
        _current?.Dispose();
        _current = null;
        _pending?.Dispose();
        _pending = null;
        _seenFrameHeader = false;
    }

    private void ResetReferences()
    {
        for (int i = 0; i < NumRefFrames; i++)
        {
            SetSlot(i, null);
        }

        Array.Clear(RefValid);
        Array.Clear(RefOrderHint);
        _needKeyframe = true;
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AbandonFrame();
        ResetReferences();
        while (_ready.TryDequeue(out VideoFrame? frame))
        {
            frame.Dispose();
        }

        _draining = false;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            Flush();
            _pool.Dispose();
            _disposed = true;
        }
    }
}
