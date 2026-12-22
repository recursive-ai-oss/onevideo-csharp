using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// Decodes one packet at a time, a frame or a superframe (VP9 specification annex B), into at most one output picture.
/// Frame level order follows specification 6.1 and 8.1.
/// </summary>
internal sealed class Vp9Decoder : IVideoDecoder
{
    private readonly VideoCodecConfiguration _configuration;
    private readonly VideoDecoderOptions _options;
    private readonly VideoFramePool _pool;
    private readonly Vp9FrameState _state = new();
    private readonly Vp9TileDecoder _tiles;
    private readonly Vp9Probabilities[] _savedProbabilities = [new(), new(), new(), new()];
    private readonly VideoFrame?[] _slots = new VideoFrame?[ReferenceSlots];
    private byte[] _data = [];
    private VideoFrame? _pending;

    // Of the last decoded frame: what decides whether its motion vectors and segment map carry over.
    private int _lastWidth;
    private int _lastHeight;
    private bool _lastShown;

    private bool _damaged;
    private bool _draining;
    private bool _disposed;

    public Vp9Decoder(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        _configuration = configuration;
        _options = options;
        _pool = new VideoFramePool(options.MaxFrameMemory);
        _tiles = new Vp9TileDecoder(_state);
        Reset();
    }

    public bool TrySend(in VideoPacket packet)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_draining)
        {
            throw new InvalidOperationException("Flush the decoder before sending after Drain.");
        }

        if (_pending is not null)
        {
            return false;
        }

        int length = packet.Data.Length;
        if (length == 0)
        {
            return true;
        }

        if (_data.Length < length)
        {
            _data = new byte[Math.Max(length, (int)Math.Min(2L * _data.Length, Array.MaxLength))];
        }

        packet.Data.CopyTo(_data);
        VideoFrame? shown = null;
        try
        {
            DecodePacket(length, ref shown);
        }
        catch (VideoException)
        {
            shown?.Dispose();
            _damaged = true;
            throw;
        }

        if (shown is not null)
        {
            shown.Timestamp = packet.Timestamp;
            shown.Duration = packet.Duration;
            _pending = shown;
        }

        return true;
    }

    public bool TryReceive([NotNullWhen(true)] out VideoFrame? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = _pending;
        _pending = null;
        return frame is not null;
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
            _pool.Dispose();
            _disposed = true;
        }
    }

    private void Reset()
    {
        _pending?.Dispose();
        _pending = null;
        for (int i = 0; i < _slots.Length; i++)
        {
            _slots[i]?.Dispose();
            _slots[i] = null;
        }

        foreach (Vp9Probabilities probabilities in _savedProbabilities)
        {
            probabilities.Reset();
        }

        _lastWidth = 0;
        _lastHeight = 0;
        _lastShown = false;
        _damaged = false;
        _draining = false;
    }

    // Only the last picture a packet shows is output: the earlier ones share its presentation time.
    private void DecodePacket(int length, ref VideoFrame? shown)
    {
        int marker = _data[length - 1];
        if ((marker & 0xe0) == 0xc0)
        {
            int sizeBytes = ((marker >> 3) & 3) + 1;
            int frames = (marker & 7) + 1;
            int index = 2 + (sizeBytes * frames);
            if (length >= index && _data[length - index] == marker)
            {
                int start = 0;
                for (int i = 0; i < frames; i++)
                {
                    long size = 0;
                    for (int b = 0; b < sizeBytes; b++)
                    {
                        size |= (long)_data[length - index + 1 + (i * sizeBytes) + b] << (8 * b);
                    }

                    if (size == 0 || size > length - index - start)
                    {
                        throw new VideoDataException("Invalid superframe index.");
                    }

                    Show(DecodeFrame(start, (int)size), ref shown);
                    start += (int)size;
                }

                return;
            }
        }

        Show(DecodeFrame(0, length), ref shown);

        static void Show(VideoFrame? frame, ref VideoFrame? shown)
        {
            if (frame is not null)
            {
                shown?.Dispose();
                shown = frame;
            }
        }
    }

    // Returns the picture to show, which the caller owns.
    private VideoFrame? DecodeFrame(int start, int length)
    {
        Vp9FrameHeader header = _state.Header;
        BitReader reader = new(_data.AsSpan(start, length));
        header.ReadUncompressed(ref reader, _slots);
        if (header.ShowExistingFrame)
        {
            VideoFrame existing = _slots[header.ExistingSlot] ?? throw new VideoDataException("A request to show a picture that was never decoded.");
            VideoFrame again = existing.ShareBuffer();
            again.IsCorrupt |= _damaged;
            return again;
        }

        _options.CheckPictureSize(header.Width, header.Height);
        reader.ByteAlign();
        int compressedStart = start + (int)(reader.BitPosition / 8);
        int end = start + length;
        if (header.CompressedSize >= end - compressedStart)
        {
            throw new VideoDataException("Truncated VP9 frame.");
        }

        bool sizeChanged = header.Width != _lastWidth || header.Height != _lastHeight;
        _state.Resize(header.MiColumns, header.MiRows);
        _state.UsePreviousMvs = !sizeChanged && _lastShown && !header.ErrorResilient;
        if (sizeChanged || header.FrameIsIntra || header.ErrorResilient)
        {
            Array.Clear(_state.PreviousSegmentIds);
        }

        if (header.KeyFrame)
        {
            _damaged = false;
        }

        Vp9Probabilities probabilities = _state.Probabilities;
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
        _tiles.Counts.Clear();
        header.ReadCompressed(new Vp9BoolDecoder(_data, compressedStart, header.CompressedSize), probabilities);

        VideoFrame frame = RentFrame(header);
        bool keep = false;
        try
        {
            SetUpPlanes(frame);
            DecodeTiles(compressedStart + header.CompressedSize, end);
            if (header.LoopFilterLevel != 0)
            {
                Vp9LoopFilter.Apply(_state);
            }

            RefreshProbabilities();
            SaveForNextFrame();
            for (int i = 0; i < ReferenceSlots; i++)
            {
                if ((header.RefreshFlags & (1 << i)) != 0)
                {
                    _slots[i]?.Dispose();
                    _slots[i] = frame.AddRef();
                }
            }

            _lastWidth = header.Width;
            _lastHeight = header.Height;
            _lastShown = header.ShowFrame;
            keep = header.ShowFrame;
            return keep ? frame : null;
        }
        finally
        {
            if (!keep)
            {
                frame.Dispose();
            }
        }
    }

    private VideoFrame RentFrame(Vp9FrameHeader header)
    {
        // Whole superblocks: prediction and reconstruction write past the edges of the picture.
        VideoFrameFormat format = new((header.Width + 63) & ~63, (header.Height + 63) & ~63);
        VideoFrame frame = _pool.Rent(format);
        frame.SetVisible(new VideoRect(0, 0, header.Width, header.Height));
        frame.Color = DescribeColor(header);
        frame.PixelAspectRatio = _configuration.PixelAspectRatio;
        frame.IsCorrupt = _damaged;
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
            5 => (ColorPrimaries.Bt2020, TransferCharacteristics.Bt2020TenBit, MatrixCoefficients.Bt2020NonConstant),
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

    private void SetUpPlanes(VideoFrame frame)
    {
        Vp9FrameHeader header = _state.Header;
        for (int plane = 0; plane < 3; plane++)
        {
            _state.Planes[plane] = new Vp9Plane(frame, (VideoPlane)plane);
        }

        if (header.FrameIsIntra)
        {
            return;
        }

        for (int i = 0; i < 3; i++)
        {
            VideoFrame picture = _slots[header.RefSlot[i]]!;
            Vp9Reference reference = _state.References[i];
            reference.Width = picture.Visible.Width;
            reference.Height = picture.Visible.Height;
            reference.Usable = 2L * header.Width >= reference.Width && 2L * header.Height >= reference.Height
                && header.Width <= 16L * reference.Width && header.Height <= 16L * reference.Height;
            reference.XScale = reference.Usable ? (int)(((long)reference.Width << 14) / header.Width) : 0;
            reference.YScale = reference.Usable ? (int)(((long)reference.Height << 14) / header.Height) : 0;
            for (int plane = 0; plane < 3; plane++)
            {
                reference.Planes[plane] = new Vp9Plane(picture, (VideoPlane)plane);
            }

            _damaged |= picture.IsCorrupt;
        }

        frame.IsCorrupt = _damaged;
    }

    private void DecodeTiles(int position, int end)
    {
        Vp9FrameHeader header = _state.Header;
        int columns = 1 << header.TileColumnsLog2;
        int rows = 1 << header.TileRowsLog2;
        _state.ClearAboveContexts();
        for (int row = 0; row < rows; row++)
        {
            for (int column = 0; column < columns; column++)
            {
                int size = end - position;
                if (row != rows - 1 || column != columns - 1)
                {
                    if (size < 4)
                    {
                        throw new VideoDataException("Truncated VP9 tile size.");
                    }

                    uint coded = BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(position));
                    position += 4;
                    if (coded > (uint)(end - position))
                    {
                        throw new VideoDataException("A VP9 tile larger than its frame.");
                    }

                    size = (int)coded;
                }

                _tiles.Decode(
                    _data,
                    position,
                    size,
                    TileOffset(row, _state.MiRows, header.TileRowsLog2),
                    TileOffset(row + 1, _state.MiRows, header.TileRowsLog2),
                    TileOffset(column, _state.MiColumns, header.TileColumnsLog2),
                    TileOffset(column + 1, _state.MiColumns, header.TileColumnsLog2));
                position += size;
            }
        }
    }

    private static int TileOffset(int tile, int blocks, int log2) => Math.Min(((tile * ((blocks + 7) >> 3)) >> log2) << 3, blocks);

    // refresh_probs (6.1.2).
    private void RefreshProbabilities()
    {
        Vp9FrameHeader header = _state.Header;
        Vp9Probabilities probabilities = _state.Probabilities;
        Vp9Probabilities saved = _savedProbabilities[header.FrameContextIndex];
        if (!header.ErrorResilient && !header.FrameParallel)
        {
            probabilities.Load(saved);
            int updateFactor = !header.FrameIsIntra && header.LastKeyFrame ? 128 : 112;
            Vp9Adaptation.AdaptCoefficients(probabilities, _tiles.Counts, updateFactor);
            if (!header.FrameIsIntra)
            {
                probabilities.LoadTxAndSkip(saved);
                Vp9Adaptation.AdaptModes(
                    probabilities,
                    _tiles.Counts,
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

    private void SaveForNextFrame()
    {
        Vp9FrameHeader header = _state.Header;
        bool saveSegments = header.SegmentationEnabled && header.SegmentationUpdateMap;
        int blocks = _state.MiColumns * _state.MiRows;
        for (int i = 0; i < blocks; i++)
        {
            ref readonly Vp9ModeInfo block = ref _state.Info[i];
            _state.PreviousMvs[i] = new Vp9PreviousMv { Mv0 = block.Mvs0[3], Mv1 = block.Mvs1[3], Ref0 = block.Ref0, Ref1 = block.Ref1 };
            if (saveSegments)
            {
                _state.PreviousSegmentIds[i] = block.SegmentId;
            }
        }
    }
}
