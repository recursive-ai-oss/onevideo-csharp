namespace RecursiveAI.OneVideo.Vp8;

/// <summary>
/// Decodes one VP8 stream: it holds the state that carries from frame to frame and reconstructs each frame into a pooled
/// <see cref="VideoFrame"/> of whole macroblocks. The frame header is in this file, macroblocks in <c>FrameDecoder.Macroblock.cs</c>
/// and the passes over a finished picture in <c>FrameDecoder.Filter.cs</c>.
/// </summary>
internal sealed partial class FrameDecoder(VideoFramePool pool, VideoDecoderOptions options)
{
    private const int Border = 32;
    private const int Intra = 0;
    private const int Last = 1;
    private const int Golden = 2;
    private const int AltRef = 3;

    private BoolDecoder _header;
    private readonly BoolDecoder[] _partitions = new BoolDecoder[8];
    private int _partitionCount;
    private byte[] _data = [];

    private VideoFrame? _last;
    private VideoFrame? _golden;
    private VideoFrame? _altRef;
    private bool _hasKeyFrame;
    private bool _damaged;

    private int _width;
    private int _height;
    private int _columns; // in macroblocks
    private int _rows;

    // Probabilities that persist between frames, and the copy restored after a frame that does not keep its updates.
    private readonly Probabilities _probabilities = new();
    private readonly Probabilities _saved = new();

    private bool _segmentation;
    private bool _updateSegmentMap;
    private bool _segmentValuesAbsolute;
    private readonly int[] _segmentQuantizer = new int[4];
    private readonly int[] _segmentFilterLevel = new int[4];
    private readonly byte[] _segmentProbabilities = new byte[3];

    private bool _simpleFilter;
    private int _filterLevel;
    private int _sharpness;
    private bool _filterDeltas;
    private readonly int[] _referenceDelta = new int[4];
    private readonly int[] _modeDelta = new int[4];

    // Per segment: luma DC and AC, second-order DC and AC, chroma DC and AC.
    private readonly short[] _dequantize = new short[4 * 6];

    private bool _keyFrame;
    private int _version;
    private bool _refreshLast;
    private bool _refreshGolden;
    private bool _refreshAltRef;
    private int _copyToGolden;
    private int _copyToAltRef;
    private bool _goldenSignBias;
    private bool _altRefSignBias;
    private bool _keepProbabilities;
    private bool _skipEnabled;
    private int _skipProbability;
    private int _intraProbability;
    private int _lastProbability;
    private int _goldenProbability;

    /// <summary>Forgets the references; the next frame must be a key frame.</summary>
    public void Reset()
    {
        _last?.Dispose();
        _golden?.Dispose();
        _altRef?.Dispose();
        _last = _golden = _altRef = null;
        _hasKeyFrame = false;
        _damaged = false;
    }

    /// <summary>Decodes one frame and returns it with a reference for the caller.</summary>
    /// <param name="packet">The compressed frame.</param>
    /// <param name="hasAlpha">Whether the frame needs an alpha plane, which the caller fills.</param>
    /// <param name="show">Whether the frame is meant to be displayed.</param>
    public VideoFrame Decode(ReadOnlySpan<byte> packet, bool hasAlpha, out bool show)
    {
        try
        {
            return DecodeFrame(packet, hasAlpha, out show);
        }
        catch
        {
            // What follows predicts from a picture that was never decoded.
            _damaged = true;
            throw;
        }
    }

    private VideoFrame DecodeFrame(ReadOnlySpan<byte> packet, bool hasAlpha, out bool show)
    {
        // Section 9.1.
        if (packet.Length < 3)
        {
            throw new VideoDataException("Truncated VP8 frame tag.");
        }

        int tag = packet[0] | (packet[1] << 8) | (packet[2] << 16);
        bool keyFrame = (tag & 1) == 0;
        int version = (tag >> 1) & 7;
        show = (tag & 0x10) != 0;
        int firstSize = tag >> 5;
        if (version > 3)
        {
            throw new UnsupportedVideoException($"VP8 bitstream version {version}");
        }

        int start = 3;
        int width = _width;
        int height = _height;
        if (keyFrame)
        {
            if (packet.Length < 10 || packet[3] != 0x9d || packet[4] != 0x01 || packet[5] != 0x2a)
            {
                throw new VideoDataException("Invalid VP8 key frame header.");
            }

            // The two high bits ask for upscaling at display time, which does not affect decoding.
            width = (packet[6] | (packet[7] << 8)) & 0x3fff;
            height = (packet[8] | (packet[9] << 8)) & 0x3fff;
            options.CheckPictureSize(width, height);
            start = 10;
        }
        else if (!_hasKeyFrame)
        {
            throw new VideoDataException("A VP8 inter frame without a key frame before it.");
        }

        if (firstSize > packet.Length - start)
        {
            throw new VideoDataException("The first VP8 partition runs past the end of the frame.");
        }

        if (_data.Length < packet.Length)
        {
            _data = new byte[Math.Max(packet.Length, 2 * _data.Length)];
        }

        packet.CopyTo(_data);
        _keyFrame = keyFrame;
        _version = version;
        if (keyFrame)
        {
            _hasKeyFrame = false;
            SetSize(width, height);
            ResetForKeyFrame();
        }

        _header.Initialize(_data, start, start + firstSize);
        bool restore = false;
        VideoFrame? frame = null;
        try
        {
            ReadHeader();
            restore = !_keepProbabilities;
            SetPartitions(start + firstSize, packet.Length);
            ReadHeaderTail();

            VideoFrameFormat format = new(_columns * 16, _rows * 16, Border: Border, HasAlpha: hasAlpha);
            frame = pool.Rent(format, clear: false);
            frame.SetVisible(new VideoRect(0, 0, _width, _height));
            DecodeMacroblocks(frame);
            ApplyLoopFilter(frame);
            ExtendBorders(frame);
            UpdateReferences(frame);
            _hasKeyFrame = true;
            _damaged &= !keyFrame;
            frame.IsCorrupt = _damaged;
            return frame;
        }
        catch
        {
            frame?.Dispose();
            throw;
        }
        finally
        {
            if (restore)
            {
                _probabilities.CopyFrom(_saved);
            }
        }
    }

    private void SetSize(int width, int height)
    {
        _width = width;
        _height = height;
        int columns = (width + 15) >> 4;
        int rows = (height + 15) >> 4;
        if (columns != _columns || rows != _rows)
        {
            AllocateMacroblocks(columns, rows);
            _columns = columns;
            _rows = rows;
        }
    }

    private void ResetForKeyFrame()
    {
        _probabilities.Reset();
        _segmentation = false;
        _segmentValuesAbsolute = false;
        Array.Clear(_segmentQuantizer);
        Array.Clear(_segmentFilterLevel);
        Array.Clear(_referenceDelta);
        Array.Clear(_modeDelta);
        _goldenSignBias = false;
        _altRefSignBias = false;
    }

    // Sections 9.2 to 9.5 and 19.2.
    private void ReadHeader()
    {
        ref BoolDecoder header = ref _header;
        if (_keyFrame)
        {
            // Color space and clamping type: there is one of the former, and clamping is harmless when not needed.
            header.ReadLiteral(2);
        }

        _segmentation = header.ReadFlag();
        _updateSegmentMap = false;
        if (_segmentation)
        {
            _updateSegmentMap = header.ReadFlag();
            bool updateValues = header.ReadFlag();
            if (updateValues)
            {
                _segmentValuesAbsolute = header.ReadFlag();
                for (int i = 0; i < 4; i++)
                {
                    _segmentQuantizer[i] = header.ReadOptionalSigned(7);
                }

                for (int i = 0; i < 4; i++)
                {
                    _segmentFilterLevel[i] = header.ReadOptionalSigned(6);
                }
            }

            if (_updateSegmentMap)
            {
                for (int i = 0; i < 3; i++)
                {
                    _segmentProbabilities[i] = (byte)(header.ReadFlag() ? header.ReadLiteral(8) : 255);
                }
            }
        }

        _simpleFilter = header.ReadFlag();
        _filterLevel = header.ReadLiteral(6);
        _sharpness = header.ReadLiteral(3);
        _filterDeltas = header.ReadFlag();
        if (_filterDeltas && header.ReadFlag())
        {
            for (int i = 0; i < 4; i++)
            {
                if (header.ReadFlag())
                {
                    _referenceDelta[i] = header.ReadSigned(6);
                }
            }

            for (int i = 0; i < 4; i++)
            {
                if (header.ReadFlag())
                {
                    _modeDelta[i] = header.ReadSigned(6);
                }
            }
        }

        _partitionCount = 1 << header.ReadLiteral(2);
        ReadQuantizers();

        // Sections 9.7 and 9.8.
        _refreshGolden = _refreshAltRef = _refreshLast = true;
        _copyToGolden = _copyToAltRef = 0;
        if (!_keyFrame)
        {
            _refreshGolden = header.ReadFlag();
            _refreshAltRef = header.ReadFlag();
            if (!_refreshGolden)
            {
                _copyToGolden = header.ReadLiteral(2);
            }

            if (!_refreshAltRef)
            {
                _copyToAltRef = header.ReadLiteral(2);
            }

            _goldenSignBias = header.ReadFlag();
            _altRefSignBias = header.ReadFlag();
        }

        _keepProbabilities = header.ReadFlag();
        if (!_keepProbabilities)
        {
            _saved.CopyFrom(_probabilities);
        }

        if (!_keyFrame)
        {
            _refreshLast = header.ReadFlag();
        }
    }

    // Sections 9.9 to 9.11.
    private void ReadHeaderTail()
    {
        ref BoolDecoder header = ref _header;
        ReadOnlySpan<byte> update = Tables.CoefficientUpdateProbabilities;
        byte[] coefficients = _probabilities.Coefficients;
        for (int i = 0; i < coefficients.Length; i++)
        {
            if (header.ReadBool(update[i]) != 0)
            {
                coefficients[i] = (byte)header.ReadLiteral(8);
            }
        }

        _skipEnabled = header.ReadFlag();
        _skipProbability = _skipEnabled ? header.ReadLiteral(8) : 0;
        if (_keyFrame)
        {
            return;
        }

        _intraProbability = header.ReadLiteral(8);
        _lastProbability = header.ReadLiteral(8);
        _goldenProbability = header.ReadLiteral(8);
        if (header.ReadFlag())
        {
            for (int i = 0; i < 4; i++)
            {
                _probabilities.YModes[i] = (byte)header.ReadLiteral(8);
            }
        }

        if (header.ReadFlag())
        {
            for (int i = 0; i < 3; i++)
            {
                _probabilities.UvModes[i] = (byte)header.ReadLiteral(8);
            }
        }

        // Section 17.2.
        ReadOnlySpan<byte> motionUpdate = Tables.MotionVectorUpdateProbabilities;
        for (int i = 0; i < motionUpdate.Length; i++)
        {
            if (header.ReadBool(motionUpdate[i]) != 0)
            {
                int value = header.ReadLiteral(7);
                _probabilities.MotionVectors[i] = (byte)(value != 0 ? value << 1 : 1);
            }
        }
    }

    // Sections 9.6 and 14.1.
    private void ReadQuantizers()
    {
        ref BoolDecoder header = ref _header;
        int baseIndex = header.ReadLiteral(7);
        int yDc = header.ReadOptionalSigned(4);
        int y2Dc = header.ReadOptionalSigned(4);
        int y2Ac = header.ReadOptionalSigned(4);
        int uvDc = header.ReadOptionalSigned(4);
        int uvAc = header.ReadOptionalSigned(4);
        for (int segment = 0; segment < 4; segment++)
        {
            int q = !_segmentation ? baseIndex
                : _segmentValuesAbsolute ? _segmentQuantizer[segment]
                : baseIndex + _segmentQuantizer[segment];
            Span<short> factors = _dequantize.AsSpan(segment * 6, 6);
            factors[0] = Dc(q + yDc);
            factors[1] = Ac(q);
            factors[2] = (short)(Dc(q + y2Dc) * 2);
            factors[3] = (short)Math.Max(Ac(q + y2Ac) * 155 / 100, 8);
            factors[4] = Math.Min(Dc(q + uvDc), (short)132);
            factors[5] = Ac(q + uvAc);
        }

        static short Dc(int index) => Tables.DcQuantizer[Math.Clamp(index, 0, 127)];
        static short Ac(int index) => Tables.AcQuantizer[Math.Clamp(index, 0, 127)];
    }

    // Section 9.5: the sizes of all partitions but the last precede them.
    private void SetPartitions(int start, int end)
    {
        int data = start + (3 * (_partitionCount - 1));
        if (data > end)
        {
            throw new VideoDataException("Truncated VP8 partition sizes.");
        }

        for (int i = 0; i < _partitionCount; i++)
        {
            int size = end - data;
            if (i < _partitionCount - 1)
            {
                int at = start + (3 * i);
                size = _data[at] | (_data[at + 1] << 8) | (_data[at + 2] << 16);
                if (size > end - data)
                {
                    throw new VideoDataException("A VP8 partition runs past the end of the frame.");
                }
            }

            _partitions[i].Initialize(_data, data, data + size);
            data += size;
        }
    }

    // Section 9.7: the copies are of the references as they were before this frame.
    private void UpdateReferences(VideoFrame frame)
    {
        VideoFrame golden = (_refreshGolden ? frame : _copyToGolden == 1 ? _last! : _copyToGolden == 2 ? _altRef! : _golden!).AddRef();
        VideoFrame altRef = (_refreshAltRef ? frame : _copyToAltRef == 1 ? _last! : _copyToAltRef == 2 ? _golden! : _altRef!).AddRef();
        VideoFrame last = (_refreshLast ? frame : _last!).AddRef();
        _golden?.Dispose();
        _altRef?.Dispose();
        _last?.Dispose();
        _golden = golden;
        _altRef = altRef;
        _last = last;
    }

    private sealed class Probabilities
    {
        public byte[] Coefficients { get; } = new byte[4 * 8 * 3 * 11];

        public byte[] MotionVectors { get; } = new byte[2 * 19];

        public byte[] YModes { get; } = new byte[4];

        public byte[] UvModes { get; } = new byte[3];

        public void Reset()
        {
            Tables.DefaultCoefficientProbabilities.CopyTo(Coefficients);
            Tables.DefaultMotionVectorProbabilities.CopyTo(MotionVectors);
            Tables.DefaultYModeProbabilities.CopyTo(YModes);
            Tables.DefaultUvModeProbabilities.CopyTo(UvModes);
        }

        public void CopyFrom(Probabilities other)
        {
            other.Coefficients.CopyTo(Coefficients, 0);
            other.MotionVectors.CopyTo(MotionVectors, 0);
            other.YModes.CopyTo(YModes, 0);
            other.UvModes.CopyTo(UvModes, 0);
        }
    }
}
