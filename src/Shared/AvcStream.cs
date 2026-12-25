// Compiled into each package that hands H.264 to a platform's decoder; it needs only the decoder interface's package.
namespace RecursiveAI.OneVideo;

/// <summary>
/// What a sequence parameter set says of its stream. The size is that of the picture after cropping; the colour description
/// and aspect ratio are the stream's own, completed from the container's. Whether a decoder takes it is the caller's to say.
/// </summary>
internal sealed record AvcSequence(
    int Profile,
    int Level,
    int Width,
    int Height,
    int CodedWidth,
    int CodedHeight,
    int BitDepth,
    int ChromaFormat,
    bool Interlaced,
    int MaxReferenceFrames,
    VideoColorDescription Color,
    PixelAspectRatio PixelAspectRatio);

/// <summary>
/// An access unit as the codec takes it: NAL units behind start codes, with the parameter sets in front where decoding can
/// start. <see cref="Start"/> describes the stream there and is null elsewhere. <see cref="Idr"/> says that nothing before the
/// unit is referred to after it.
/// </summary>
internal readonly ref struct AvcAccessUnit(ReadOnlySpan<byte> data, AvcSequence? start, bool idr)
{
    public ReadOnlySpan<byte> Data { get; } = data;

    public AvcSequence? Start { get; } = start;

    public bool Idr { get; } = idr;
}

/// <summary>
/// Reads H.264 packets (ITU-T H.264, sections 7.3 and Annex E) far enough to hand them to a codec: the framing, the
/// parameter sets and where decoding can start. It decodes nothing.
/// </summary>
internal sealed class AvcStream
{
    private const int MaxParameterSet = 4096;

    private readonly VideoCodecConfiguration _configuration;
    private readonly int _lengthSize; // 0 for Annex B
    private readonly Sps?[] _sps = new Sps?[32];
    private readonly Pps?[] _pps = new Pps?[256];
    private readonly Action<AvcSequence>? _check;
    private byte[] _out = new byte[4096];
    private int _length;

    private sealed record Sps(byte[] Data, AvcSequence Info);

    private sealed record Pps(byte[] Data, int SpsId);

    /// <exception cref="VideoDataException">The <c>avcC</c> record is damaged.</exception>
    public AvcStream(VideoCodecConfiguration configuration, Action<AvcSequence>? check = null)
    {
        _configuration = configuration;
        _check = check; // sees every sequence parameter set before it is kept or handed on, and throws to refuse it
        ReadOnlySpan<byte> data = configuration.Data.Span;
        if (data.IsEmpty || data[0] != 1)
        {
            return; // Annex B, or parameter sets with start codes, which are read as a packet would be
        }

        if (data.Length < 7)
        {
            throw new VideoDataException("The avcC record is truncated.");
        }

        _lengthSize = (data[4] & 3) + 1;
        int at = 5;
        for (int list = 0; list < 2; list++)
        {
            if (at >= data.Length)
            {
                throw new VideoDataException("The avcC record is truncated.");
            }

            int count = data[at++] & (list == 0 ? 31 : 255);
            for (int i = 0; i < count; i++)
            {
                int size = at + 2 <= data.Length ? (data[at] << 8) | data[at + 1] : -1;
                if (size <= 0 || size > data.Length - at - 2)
                {
                    throw new VideoDataException("The avcC record is truncated.");
                }

                Store(data.Slice(at + 2, size));
                at += 2 + size;
            }
        }
    }

    /// <summary>The parameter sets to configure a codec with, each with its start code; empty when none are known yet.</summary>
    public (byte[] Sps, byte[] Pps) ParameterSets()
    {
        static byte[] Framed(byte[]? data) => data is null ? [] : [0, 0, 0, 1, .. data];
        return (Framed(Array.Find(_sps, s => s is not null)?.Data), Framed(Array.Find(_pps, p => p is not null)?.Data));
    }

    /// <exception cref="VideoDataException">The packet is damaged, or starts a stream without its parameter sets.</exception>
    public AvcAccessUnit Read(ReadOnlySpan<byte> packet, bool isKeyframe)
    {
        _length = 0;
        bool idr = false;
        bool recovery = false;
        int ppsId = -1;
        ulong spsSeen = 0;
        Span<ulong> ppsSeen = stackalloc ulong[4];
        ppsSeen.Clear();
        int insert = 0; // after an access unit delimiter, before everything else
        ReadOnlySpan<byte> rest = packet;
        while (Next(ref rest, out ReadOnlySpan<byte> unit))
        {
            if (unit.IsEmpty)
            {
                continue;
            }

            int type = unit[0] & 31;
            if (type > 12)
            {
                continue; // extensions, which no decoder here is given
            }

            switch (type)
            {
                case 1 or 5 when ppsId < 0:
                    ppsId = SlicePps(unit);
                    idr = type == 5;
                    break;
                case 6:
                    recovery |= HasRecoveryPoint(unit[1..]);
                    break;
                case 7:
                    spsSeen |= 1UL << Store(unit);
                    break;
                case 8:
                    int id = Store(unit);
                    ppsSeen[id >> 6] |= 1UL << (id & 63);
                    break;
            }

            Append(unit);
            if (type == 9 && _length == unit.Length + 4)
            {
                insert = _length;
            }
        }

        if (_length == 0)
        {
            throw new VideoDataException("The packet holds no NAL unit.");
        }

        if (ppsId < 0 || !(idr || recovery || isKeyframe))
        {
            return new AvcAccessUnit(_out.AsSpan(0, _length), null, false);
        }

        Pps pps = _pps[ppsId] ?? throw new VideoDataException("A picture parameter set was not received.");
        Sps sps = _sps[pps.SpsId] ?? throw new VideoDataException("A sequence parameter set was not received.");

        // The sets the packet does not bring itself: a new or flushed codec has none.
        int end = _length;
        if ((spsSeen & (1UL << pps.SpsId)) == 0)
        {
            Append(sps.Data);
        }

        for (int id = 0; id < _pps.Length; id++)
        {
            if (_pps[id] is { } other && other.SpsId == pps.SpsId && (ppsSeen[id >> 6] & (1UL << (id & 63))) == 0)
            {
                Append(other.Data);
            }
        }

        if (_length > end)
        {
            byte[] added = _out.AsSpan(end, _length - end).ToArray();
            _out.AsSpan(insert, end - insert).CopyTo(_out.AsSpan(insert + added.Length));
            added.CopyTo(_out.AsSpan(insert));
        }

        return new AvcAccessUnit(_out.AsSpan(0, _length), sps.Info, idr);
    }

    private bool Next(ref ReadOnlySpan<byte> rest, out ReadOnlySpan<byte> unit)
    {
        unit = default;
        if (rest.IsEmpty)
        {
            return false;
        }

        if (_lengthSize > 0)
        {
            uint length = 0;
            for (int i = 0; i < _lengthSize && i < rest.Length; i++)
            {
                length = (length << 8) | rest[i];
            }

            if (rest.Length < _lengthSize || length > (uint)(rest.Length - _lengthSize))
            {
                throw new VideoDataException("A NAL unit length runs past the packet.");
            }

            unit = rest.Slice(_lengthSize, (int)length);

            // Behind start codes, one inside a unit would start a unit nothing here has read (section 7.4.1 forbids it).
            ReadOnlySpan<byte> forbidden = [0, 0, 1];
            if (unit.IndexOf(forbidden) >= 0)
            {
                throw new VideoDataException("A NAL unit holds a start code.");
            }

            rest = rest[(_lengthSize + (int)length)..];
            return true;
        }

        ReadOnlySpan<byte> startCode = [0, 0, 1];
        int start = rest.IndexOf(startCode);
        if (start < 0)
        {
            rest = default;
            return false;
        }

        rest = rest[(start + 3)..];
        int next = rest.IndexOf(startCode);
        unit = (next < 0 ? rest : rest[..next]).TrimEnd((byte)0);
        rest = next < 0 ? default : rest[next..];
        return true;
    }

    private void Append(ReadOnlySpan<byte> unit)
    {
        int needed = checked(_length + unit.Length + 4);
        if (needed > _out.Length)
        {
            Array.Resize(ref _out, Math.Max(needed, _out.Length * 2));
        }

        _out[_length] = _out[_length + 1] = _out[_length + 2] = 0;
        _out[_length + 3] = 1;
        unit.CopyTo(_out.AsSpan(_length + 4));
        _length = needed;
    }

    // The NAL unit's payload without emulation prevention bytes (section 7.4.1), as much of it as fits.
    private static int Unescape(ReadOnlySpan<byte> unit, Span<byte> to)
    {
        int count = 0;
        int zeros = 0;
        for (int i = 1; i < unit.Length && count < to.Length; i++)
        {
            byte b = unit[i];
            if (zeros >= 2 && b == 3)
            {
                zeros = 0;
                continue;
            }

            zeros = b == 0 ? zeros + 1 : 0;
            to[count++] = b;
        }

        return count;
    }

    private static int SlicePps(ReadOnlySpan<byte> unit)
    {
        Span<byte> payload = stackalloc byte[16];
        BitReader r = new(payload[..Unescape(unit, payload)]);
        r.ReadUnsignedExpGolomb(); // first_mb_in_slice
        r.ReadUnsignedExpGolomb(); // slice_type
        return (int)Limited(ref r, 255, "picture parameter set id");
    }

    // sei_message()s (section 7.3.2.3.1), looking for recovery_point, payload type 6.
    private static bool HasRecoveryPoint(ReadOnlySpan<byte> sei)
    {
        int at = 0;
        while (at + 1 < sei.Length)
        {
            int type = 0;
            int size = 0;
            while (at < sei.Length && sei[at] == 255)
            {
                type += sei[at++];
            }

            type += at < sei.Length ? sei[at++] : 0;
            while (at < sei.Length && sei[at] == 255)
            {
                size += sei[at++];
            }

            size += at < sei.Length ? sei[at++] : 0;
            if (type == 6)
            {
                return true;
            }

            if (size > sei.Length - at)
            {
                break;
            }

            at += size;
        }

        return false;
    }

    // Keeps a parameter set and returns its id.
    private int Store(ReadOnlySpan<byte> unit)
    {
        int type = unit[0] & 31;
        if (type is not (7 or 8))
        {
            return 0;
        }

        if (unit.Length > MaxParameterSet)
        {
            throw new VideoDataException("A parameter set is too long.");
        }

        Span<byte> payload = stackalloc byte[MaxParameterSet];
        BitReader r = new(payload[..Unescape(unit, payload)]);
        if (type == 8)
        {
            int id = (int)Limited(ref r, 255, "picture parameter set id");
            int spsId = (int)Limited(ref r, 31, "sequence parameter set id");
            if (_pps[id] is not { } old || !unit.SequenceEqual(old.Data))
            {
                _pps[id] = new Pps(unit.ToArray(), spsId);
            }

            return id;
        }

        (int sps, AvcSequence info) = ReadSps(ref r);
        _check?.Invoke(info);
        if (_sps[sps] is not { } kept || !unit.SequenceEqual(kept.Data))
        {
            _sps[sps] = new Sps(unit.ToArray(), info);
        }

        return sps;
    }

    private static uint Limited(ref BitReader r, uint max, string what)
    {
        uint value = r.ReadUnsignedExpGolomb();
        return value <= max ? value : throw new VideoDataException($"Invalid {what}.");
    }

    // seq_parameter_set_data() (section 7.3.2.1.1) as far as the colour description of vui_parameters() (Annex E).
    private (int Id, AvcSequence Info) ReadSps(ref BitReader r)
    {
        int profile = (int)r.ReadBits(8);
        r.SkipBits(8); // constraint flags
        int level = (int)r.ReadBits(8);
        int id = (int)Limited(ref r, 31, "sequence parameter set id");
        int chroma = 1;
        int depth = 8;
        if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            chroma = (int)Limited(ref r, 3, "chroma format");
            if (chroma == 3)
            {
                r.SkipBits(1);
            }

            depth = 8 + (int)Math.Max(Limited(ref r, 6, "bit depth"), Limited(ref r, 6, "bit depth"));
            r.SkipBits(1);
            if (r.ReadBit())
            {
                for (int list = 0; list < (chroma == 3 ? 12 : 8); list++)
                {
                    if (!r.ReadBit())
                    {
                        continue;
                    }

                    // scaling_list()
                    int size = list < 6 ? 16 : 64;
                    for (int j = 0, last = 8, next = 8; j < size && next != 0; j++)
                    {
                        next = (last + r.ReadSignedExpGolomb() + 256) & 255;
                        last = next == 0 ? last : next;
                    }
                }
            }
        }

        r.ReadUnsignedExpGolomb(); // log2_max_frame_num_minus4
        uint order = Limited(ref r, 2, "picture order count type");
        if (order == 0)
        {
            r.ReadUnsignedExpGolomb();
        }
        else if (order == 1)
        {
            r.SkipBits(1);
            r.ReadSignedExpGolomb();
            r.ReadSignedExpGolomb();
            for (uint i = Limited(ref r, 255, "picture order count cycle"); i > 0; i--)
            {
                r.ReadSignedExpGolomb();
            }
        }

        int references = (int)Limited(ref r, 16, "reference frame count");
        r.SkipBits(1);
        int width = 16 * (1 + (int)Limited(ref r, 4095, "picture width"));
        int mapUnits = 1 + (int)Limited(ref r, 4095, "picture height");
        bool framesOnly = r.ReadBit();
        int height = 16 * mapUnits * (framesOnly ? 1 : 2);
        (int codedWidth, int codedHeight) = (width, height);
        if (!framesOnly)
        {
            r.SkipBits(1);
        }

        r.SkipBits(1); // direct_8x8_inference_flag
        if (r.ReadBit())
        {
            // Cropping, in chroma samples across and, for fields, twice that down (equations 7-19 to 7-22).
            int unitX = chroma is 1 or 2 ? 2 : 1;
            int unitY = (chroma == 1 ? 2 : 1) * (framesOnly ? 1 : 2);
            long across = (long)Limited(ref r, 65535, "cropping") + Limited(ref r, 65535, "cropping");
            long down = (long)Limited(ref r, 65535, "cropping") + Limited(ref r, 65535, "cropping");
            if (across * unitX >= width || down * unitY >= height)
            {
                throw new VideoDataException("The cropping leaves no picture.");
            }

            width -= (int)across * unitX;
            height -= (int)down * unitY;
        }

        VideoColorDescription container = _configuration.Color;
        VideoColorDescription color = container;
        PixelAspectRatio aspect = _configuration.PixelAspectRatio;
        if (r.ReadBit())
        {
            if (r.ReadBit())
            {
                int idc = (int)r.ReadBits(8);
                (int n, int d) = idc == 255 ? ((int)r.ReadBits(16), (int)r.ReadBits(16)) : AspectRatio(idc);
                if (n > 0 && d > 0)
                {
                    aspect = new PixelAspectRatio(n, d);
                }
            }

            if (r.ReadBit())
            {
                r.SkipBits(1); // overscan_appropriate_flag
            }

            if (r.ReadBit())
            {
                r.SkipBits(3); // video_format
                bool full = r.ReadBit();
                int primaries = 2, transfer = 2, matrix = 2;
                if (r.ReadBit())
                {
                    primaries = (int)r.ReadBits(8);
                    transfer = (int)r.ReadBits(8);
                    matrix = (int)r.ReadBits(8);
                }

                color = new VideoColorDescription(
                    primaries == 2 ? container.Primaries : (ColorPrimaries)primaries,
                    transfer == 2 ? container.Transfer : (TransferCharacteristics)transfer,
                    matrix == 2 ? container.Matrix : (MatrixCoefficients)matrix,
                    full,
                    container.ChromaLocation);
            }

            if (r.ReadBit())
            {
                uint location = r.ReadUnsignedExpGolomb();
                if (location <= 2)
                {
                    color = color with { ChromaLocation = location == 0 ? ChromaLocation.Left : location == 1 ? ChromaLocation.Center : ChromaLocation.TopLeft };
                }
            }
        }

        return (id, new AvcSequence(profile, level, width, height, codedWidth, codedHeight, depth, chroma, !framesOnly, references, color, aspect));
    }

    // Table E-1.
    private static (int, int) AspectRatio(int idc) => idc switch
    {
        1 => (1, 1),
        2 => (12, 11),
        3 => (10, 11),
        4 => (16, 11),
        5 => (40, 33),
        6 => (24, 11),
        7 => (20, 11),
        8 => (32, 11),
        9 => (80, 33),
        10 => (18, 11),
        11 => (15, 11),
        12 => (64, 33),
        13 => (160, 99),
        14 => (4, 3),
        15 => (3, 2),
        16 => (2, 1),
        _ => (0, 0),
    };
}
