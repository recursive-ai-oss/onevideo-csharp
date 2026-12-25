namespace RecursiveAI.OneVideo.MacOS;

/// <summary>Where the picture to show lies in the decoded one.</summary>
internal readonly record struct AvcGeometry(int Left, int Top, int Width, int Height, int CodedWidth, int CodedHeight)
{
    /// <summary>The place in a decoded buffer of this size, which holds the picture cropped or not.</summary>
    public (int Left, int Top, int Width, int Height) Region(int bufferWidth, int bufferHeight)
    {
        if (bufferWidth == Width && bufferHeight == Height)
        {
            return (0, 0, Width, Height);
        }

        return bufferWidth == CodedWidth && bufferHeight == CodedHeight
            ? (Left, Top, Width, Height)
            : throw new VideoDataException($"The decoder gives a {bufferWidth}x{bufferHeight} picture for a {Width}x{Height} stream.");
    }
}

/// <summary>What one access unit holds, as far as the system's decoder has to be told.</summary>
internal struct AvcPictureInfo
{
    public bool HasSlice;
    public bool Idr;

    /// <summary>Every picture before this one is output before it: an IDR picture, or one that resets the order count.</summary>
    public bool Resets;

    /// <summary>The picture order count (ITU-T H.264, section 8.2.1).</summary>
    public int Order;

    /// <summary>One field of a pair, the other not being in the unit.</summary>
    public bool Field;

    public bool Bottom;
    public int FrameNumber;
    public VideoFieldOrder FieldOrder;

    /// <summary>How many pictures may wait to be output (section C.4).</summary>
    public int Reorder;

    public int SpsId;
    public AvcGeometry Geometry;

    /// <summary>Changes when a parameter set the picture uses may have changed.</summary>
    public int Version;
}

/// <summary>
/// Reads, from access units in Annex B, what a decoder that gives pictures in decoding order leaves to its user: the
/// parameter sets, the NAL units of each picture behind their lengths, and the output order (ITU-T H.264, sections 7.3,
/// 8.2.1 and C.4). The sequence parameter sets must already have been checked for size.
/// </summary>
internal sealed class AvcPictures
{
    private const int MaxHeader = 4096;

    private readonly Sps?[] _sps = new Sps?[32];
    private readonly Pps?[] _pps = new Pps?[256];
    private readonly byte[] _header = new byte[MaxHeader];
    private byte[] _sample = new byte[4096];
    private int _version;
    private int _payloadLength;

    // The state of the order count, of the previous reference picture and of the previous picture.
    private int _previousMsb;
    private int _previousLsb;
    private int _previousFrameNumber;
    private int _previousOffset;

    private sealed class Sps(byte[] data)
    {
        public byte[] Data { get; } = data;

        /// <summary>The set the system is given: without cropping where that would be at the left or top.</summary>
        public byte[] ForSystem = data;

        public int FrameNumberBits;
        public int OrderType;
        public int OrderBits;
        public bool DeltaAlwaysZero;
        public int OffsetForNonReference;
        public int OffsetForBottomField;
        public int[] CycleOffsets = [];
        public bool FramesOnly;
        public int Reorder;
        public bool FullRange;
        public int Left;
        public int Top;
        public int Width;
        public int Height;
        public int CodedWidth;
        public int CodedHeight;
    }

    private sealed record Pps(byte[] Data, int SpsId, bool BottomOrder, int References0, int References1, bool WeightedP, int WeightedB, bool Redundant);

    /// <summary>The slices, SEI messages and picture parameter sets of the units read since <see cref="Begin"/>, behind four-byte lengths.</summary>
    public ReadOnlySpan<byte> Sample => _sample.AsSpan(0, Length);

    public int Length { get; private set; }

    public void Begin() => Length = 0;

    /// <summary>Lets go of the sample before <paramref name="from"/>.</summary>
    public void Keep(int from)
    {
        _sample.AsSpan(from, Length - from).CopyTo(_sample);
        Length -= from;
    }

    /// <summary>Starts the order count afresh, for a decoder that begins at a keyframe.</summary>
    public void Reset()
    {
        _previousMsb = _previousLsb = _previousFrameNumber = _previousOffset = 0;
        Length = 0;
    }

    /// <summary>The parameter sets for pictures that use this sequence parameter set, it first.</summary>
    public List<byte[]> Sets(int spsId)
    {
        List<byte[]> sets = [_sps[spsId]!.ForSystem];
        foreach (Pps? pps in _pps)
        {
            if (pps?.SpsId == spsId)
            {
                sets.Add(pps.Data);
            }
        }

        return sets;
    }

    public bool FullRange(int spsId) => _sps[spsId]!.FullRange;

    /// <summary>Adds an access unit, or the second field of a pair, to the sample.</summary>
    /// <exception cref="VideoDataException">A parameter set or slice header is damaged or missing.</exception>
    public AvcPictureInfo Read(ReadOnlySpan<byte> unit)
    {
        AvcPictureInfo picture = default;
        ReadOnlySpan<byte> startCode = [0, 0, 1];
        int start = unit.IndexOf(startCode);
        while (start >= 0)
        {
            unit = unit[(start + 3)..];
            start = unit.IndexOf(startCode);
            ReadOnlySpan<byte> nal = (start < 0 ? unit : unit[..start]).TrimEnd((byte)0);
            if (nal.IsEmpty)
            {
                continue;
            }

            switch (nal[0] & 31)
            {
                case 1 or 5:
                    ReadSlice(nal, ref picture);
                    Add(nal);
                    break;
                case 6:
                    Add(nal);
                    break;
                case 7:
                    ReadSps(nal);
                    break;
                case 8:
                    // Also in the sample: a set redefined in the stream is not always taken up from the format description.
                    ReadPps(nal);
                    Add(nal);
                    break;
            }
        }

        picture.Version = _version;
        return picture;
    }

    private void Add(ReadOnlySpan<byte> nal)
    {
        int needed = checked(Length + 4 + nal.Length);
        if (needed > _sample.Length)
        {
            Array.Resize(ref _sample, Math.Max(needed, 2 * _sample.Length));
        }

        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(_sample.AsSpan(Length), nal.Length);
        nal.CopyTo(_sample.AsSpan(Length + 4));
        Length = needed;
    }

    // The payload without emulation prevention bytes (section 7.4.1), as much of it as fits.
    private BitReader Payload(ReadOnlySpan<byte> nal)
    {
        int count = 0;
        int zeros = 0;
        for (int i = 1; i < nal.Length && count < _header.Length; i++)
        {
            byte b = nal[i];
            if (zeros >= 2 && b == 3)
            {
                zeros = 0;
                continue;
            }

            zeros = b == 0 ? zeros + 1 : 0;
            _header[count++] = b;
        }

        _payloadLength = count;
        return new BitReader(_header.AsSpan(0, count));
    }

    private static int Limited(ref BitReader r, int max, string what)
    {
        uint value = r.ReadUnsignedExpGolomb();
        return value <= (uint)max ? (int)value : throw new VideoDataException($"Invalid {what}.");
    }

    // slice_header() (section 7.3.3), up to the marking of reference pictures.
    private void ReadSlice(ReadOnlySpan<byte> nal, ref AvcPictureInfo picture)
    {
        int referenceIdc = (nal[0] >> 5) & 3;
        bool idr = (nal[0] & 31) == 5;
        BitReader r = Payload(nal);
        r.ReadUnsignedExpGolomb(); // first_mb_in_slice
        int type = Limited(ref r, 9, "slice type") % 5;
        Pps pps = _pps[Limited(ref r, 255, "picture parameter set id")] ?? throw new VideoDataException("A picture parameter set was not received.");
        Sps sps = _sps[pps.SpsId] ?? throw new VideoDataException("A sequence parameter set was not received.");
        int frameNumber = (int)r.ReadBits(sps.FrameNumberBits);
        bool field = !sps.FramesOnly && r.ReadBit();
        bool bottom = field && r.ReadBit();
        bool second = picture.HasSlice && field && picture.Field && bottom != picture.Bottom;
        if (picture.HasSlice && !second)
        {
            return; // the other slices of a picture say the same of it
        }

        if (idr)
        {
            r.ReadUnsignedExpGolomb(); // idr_pic_id
        }

        int lsb = 0;
        int deltaBottom = 0;
        int delta0 = 0;
        int delta1 = 0;
        if (sps.OrderType == 0)
        {
            lsb = (int)r.ReadBits(sps.OrderBits);
            if (pps.BottomOrder && !field)
            {
                deltaBottom = r.ReadSignedExpGolomb();
            }
        }
        else if (sps.OrderType == 1 && !sps.DeltaAlwaysZero)
        {
            delta0 = r.ReadSignedExpGolomb();
            if (pps.BottomOrder && !field)
            {
                delta1 = r.ReadSignedExpGolomb();
            }
        }

        bool reset = referenceIdc != 0 && !idr && ResetsOrder(ref r, pps, type);

        // Section 8.2.1.
        unchecked
        {
            int top;
            int under;
            int msb = 0;
            int offset = 0;
            if (idr)
            {
                _previousMsb = _previousLsb = _previousOffset = 0;
            }

            if (sps.OrderType == 0)
            {
                int max = 1 << sps.OrderBits;
                msb = lsb < _previousLsb && _previousLsb - lsb >= max / 2 ? _previousMsb + max
                    : lsb > _previousLsb && lsb - _previousLsb > max / 2 ? _previousMsb - max
                    : _previousMsb;
                top = msb + lsb;
                under = field ? msb + lsb : top + deltaBottom;
            }
            else
            {
                offset = idr ? 0 : _previousFrameNumber > frameNumber ? _previousOffset + (1 << sps.FrameNumberBits) : _previousOffset;
                if (sps.OrderType == 2)
                {
                    top = under = idr ? 0 : (2 * (offset + frameNumber)) - (referenceIdc == 0 ? 1 : 0);
                }
                else
                {
                    int cycle = sps.CycleOffsets.Length;
                    int absolute = cycle != 0 ? offset + frameNumber : 0;
                    if (referenceIdc == 0 && absolute > 0)
                    {
                        absolute--;
                    }

                    int expected = 0;
                    if (absolute > 0)
                    {
                        int perCycle = 0;
                        foreach (int step in sps.CycleOffsets)
                        {
                            perCycle += step;
                        }

                        expected = (absolute - 1) / cycle * perCycle;
                        for (int i = 0; i <= (absolute - 1) % cycle; i++)
                        {
                            expected += sps.CycleOffsets[i];
                        }
                    }

                    if (referenceIdc == 0)
                    {
                        expected += sps.OffsetForNonReference;
                    }

                    top = expected + delta0;
                    under = field ? expected + sps.OffsetForBottomField + delta0 : top + sps.OffsetForBottomField + delta1;
                }
            }

            int order = !field ? Math.Min(top, under) : bottom ? under : top;
            if (reset)
            {
                // The picture's counts become relative to itself once decoded.
                int rest = !field ? top - order : 0;
                _previousMsb = 0;
                _previousLsb = !field || !bottom ? rest : 0;
                _previousOffset = 0;
                _previousFrameNumber = 0;
                order = 0;
            }
            else
            {
                if (referenceIdc != 0 && sps.OrderType == 0)
                {
                    _previousMsb = msb;
                    _previousLsb = lsb;
                }

                _previousOffset = offset;
                _previousFrameNumber = frameNumber;
            }

            if (second)
            {
                picture.Order = Math.Min(picture.Order, order);
                picture.Field = false;
                return;
            }

            picture = new AvcPictureInfo
            {
                HasSlice = true,
                Idr = idr,
                Resets = idr || reset,
                Order = order,
                Field = field,
                Bottom = bottom,
                FrameNumber = frameNumber,
                FieldOrder = sps.FramesOnly ? VideoFieldOrder.Progressive
                    : (field ? bottom : under < top) ? VideoFieldOrder.BottomFieldFirst : VideoFieldOrder.TopFieldFirst,
                Reorder = sps.Reorder,
                SpsId = pps.SpsId,
                Geometry = new AvcGeometry(sps.Left, sps.Top, sps.Width, sps.Height, sps.CodedWidth, sps.CodedHeight),
            };
        }
    }

    // Whether memory_management_control_operation 5 is among the marking (sections 7.3.3.1 to 7.3.3.3).
    private static bool ResetsOrder(ref BitReader r, Pps pps, int type)
    {
        if (pps.Redundant)
        {
            r.ReadUnsignedExpGolomb(); // redundant_pic_cnt
        }

        bool b = type == 1;
        bool p = type is 0 or 3;
        int count0 = pps.References0;
        int count1 = pps.References1;
        if (b)
        {
            r.SkipBits(1); // direct_spatial_mv_pred_flag
        }

        if ((p || b) && r.ReadBit())
        {
            count0 = 1 + Limited(ref r, 31, "reference count");
            if (b)
            {
                count1 = 1 + Limited(ref r, 31, "reference count");
            }
        }

        // ref_pic_list_modification()
        for (int list = 0; list < (b ? 2 : p ? 1 : 0); list++)
        {
            if (!r.ReadBit())
            {
                continue;
            }

            for (int i = 0; Limited(ref r, 3, "list modification") != 3; i++)
            {
                r.ReadUnsignedExpGolomb();
                if (i > 64)
                {
                    throw new VideoDataException("A reference list is modified without end.");
                }
            }
        }

        // pred_weight_table(), for 4:2:0.
        if ((pps.WeightedP && p) || (pps.WeightedB == 1 && b))
        {
            r.ReadUnsignedExpGolomb();
            r.ReadUnsignedExpGolomb();
            for (int list = 0; list < (b ? 2 : 1); list++)
            {
                for (int i = list == 0 ? count0 : count1; i > 0; i--)
                {
                    if (r.ReadBit())
                    {
                        r.ReadSignedExpGolomb();
                        r.ReadSignedExpGolomb();
                    }

                    if (r.ReadBit())
                    {
                        for (int j = 0; j < 4; j++)
                        {
                            r.ReadSignedExpGolomb();
                        }
                    }
                }
            }
        }

        // dec_ref_pic_marking()
        if (!r.ReadBit())
        {
            return false;
        }

        for (int i = 0; i < 100; i++)
        {
            int operation = Limited(ref r, 6, "marking operation");
            if (operation == 0)
            {
                return false;
            }

            if (operation == 5)
            {
                return true;
            }

            r.ReadUnsignedExpGolomb();
            if (operation == 3)
            {
                r.ReadUnsignedExpGolomb();
            }
        }

        throw new VideoDataException("Reference pictures are marked without end.");
    }

    // pic_parameter_set_rbsp() (section 7.3.2.2), as far as the slice header depends on it.
    private void ReadPps(ReadOnlySpan<byte> nal)
    {
        BitReader r = Payload(nal);
        int id = Limited(ref r, 255, "picture parameter set id");
        if (_pps[id] is { } old && nal.SequenceEqual(old.Data))
        {
            return;
        }

        int spsId = Limited(ref r, 31, "sequence parameter set id");
        r.SkipBits(1); // entropy_coding_mode_flag
        bool bottomOrder = r.ReadBit();
        if (Limited(ref r, 7, "slice group count") != 0)
        {
            throw new UnsupportedVideoException("H.264 flexible macroblock ordering (FMO)");
        }

        int references0 = 1 + Limited(ref r, 31, "reference count");
        int references1 = 1 + Limited(ref r, 31, "reference count");
        bool weightedP = r.ReadBit();
        int weightedB = (int)r.ReadBits(2);
        r.ReadSignedExpGolomb(); // pic_init_qp
        r.ReadSignedExpGolomb(); // pic_init_qs
        r.ReadSignedExpGolomb(); // chroma_qp_index_offset
        r.SkipBits(2);
        bool redundant = r.ReadBit();
        _pps[id] = new Pps(nal.ToArray(), spsId, bottomOrder, references0, references1, weightedP, weightedB, redundant);
        _version++;
    }

    // The sequence parameter set with frame_cropping_flag 0 and no offsets; <c>from</c> and <c>to</c> bound them in the payload.
    private byte[] WithoutCropping(ReadOnlySpan<byte> nal, long from, long to)
    {
        Payload(nal); // into _header
        var written = new List<byte> { nal[0] };
        int pending = 0;
        int bits = 0;
        int zeros = 0;
        void Put(int bit)
        {
            pending = (pending << 1) | bit;
            if (++bits == 8)
            {
                if (zeros >= 2 && pending <= 3)
                {
                    written.Add(3); // emulation prevention (section 7.4.1)
                    zeros = 0;
                }

                written.Add((byte)pending);
                zeros = pending == 0 ? zeros + 1 : 0;
                pending = bits = 0;
            }
        }

        int Bit(long at) => (_header[at >> 3] >> (7 - (int)(at & 7))) & 1;

        // Up to the stop bit, which is the last 1.
        long end = (8L * _payloadLength) - 1;
        while (end > to && Bit(end) == 0)
        {
            end--;
        }

        for (long at = 0; at < from; at++)
        {
            Put(Bit(at));
        }

        Put(0);
        for (long at = to; at <= end; at++)
        {
            Put(Bit(at));
        }

        while (bits != 0)
        {
            Put(0);
        }

        return [.. written];
    }

    // seq_parameter_set_data() (section 7.3.2.1.1) and vui_parameters() (Annex E).
    private void ReadSps(ReadOnlySpan<byte> nal)
    {
        BitReader r = Payload(nal);
        int profile = (int)r.ReadBits(8);
        int constraints = (int)r.ReadBits(8);
        int level = (int)r.ReadBits(8);
        int id = Limited(ref r, 31, "sequence parameter set id");
        if (_sps[id] is { } old && nal.SequenceEqual(old.Data))
        {
            return;
        }

        var sps = new Sps(nal.ToArray());
        if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            int chroma = Limited(ref r, 3, "chroma format");
            if (chroma == 3)
            {
                r.SkipBits(1);
            }

            r.ReadUnsignedExpGolomb(); // bit depths
            r.ReadUnsignedExpGolomb();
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

        sps.FrameNumberBits = 4 + Limited(ref r, 12, "frame number length");
        sps.OrderType = Limited(ref r, 2, "picture order count type");
        if (sps.OrderType == 0)
        {
            sps.OrderBits = 4 + Limited(ref r, 12, "picture order count length");
        }
        else if (sps.OrderType == 1)
        {
            sps.DeltaAlwaysZero = r.ReadBit();
            sps.OffsetForNonReference = r.ReadSignedExpGolomb();
            sps.OffsetForBottomField = r.ReadSignedExpGolomb();
            sps.CycleOffsets = new int[Limited(ref r, 255, "picture order count cycle")];
            for (int i = 0; i < sps.CycleOffsets.Length; i++)
            {
                sps.CycleOffsets[i] = r.ReadSignedExpGolomb();
            }
        }

        r.ReadUnsignedExpGolomb(); // max_num_ref_frames
        r.SkipBits(1);
        int across = 1 + Limited(ref r, 4095, "picture width");
        int mapUnits = 1 + Limited(ref r, 4095, "picture height");
        sps.FramesOnly = r.ReadBit();
        int down = mapUnits * (sps.FramesOnly ? 1 : 2);
        sps.CodedWidth = sps.Width = 16 * across;
        sps.CodedHeight = sps.Height = 16 * down;
        if (!sps.FramesOnly)
        {
            r.SkipBits(1);
        }

        r.SkipBits(1); // direct_8x8_inference_flag
        long croppingAt = r.BitPosition;
        if (r.ReadBit())
        {
            // Cropping (equations 7-19 to 7-22), for 4:2:0.
            int unitY = sps.FramesOnly ? 2 : 4;
            int left = 2 * Limited(ref r, 32767, "cropping");
            int right = 2 * Limited(ref r, 32767, "cropping");
            int top = unitY * Limited(ref r, 16383, "cropping");
            int bottom = unitY * Limited(ref r, 16383, "cropping");
            if (left + right >= sps.Width || top + bottom >= sps.Height)
            {
                throw new VideoDataException("The cropping leaves no picture.");
            }

            (sps.Left, sps.Top) = (left, top);
            sps.Width -= left + right;
            sps.Height -= top + bottom;
            if (left != 0 || top != 0)
            {
                // The system gives the top left corner of the decoded picture whatever the offsets say.
                sps.ForSystem = WithoutCropping(nal, croppingAt, r.BitPosition);
            }
        }

        // Table A-1, MaxDpbMbs, and section A.3.1.
        int mostMacroblocks = level switch
        {
            <= 10 => 396,
            11 => (constraints & 0x10) != 0 && profile is 66 or 77 or 88 ? 396 : 900,
            12 or 13 or 20 => 2376,
            21 => 4752,
            22 or 30 => 8100,
            31 => 18000,
            32 => 20480,
            40 or 41 => 32768,
            42 => 34816,
            50 => 110400,
            51 or 52 => 184320,
            _ => 696320,
        };
        sps.Reorder = sps.OrderType == 2 ? 0 : (int)Math.Clamp(mostMacroblocks / ((long)across * down), 1, 16);

        if (r.ReadBit())
        {
            ReadVui(ref r, sps);
        }

        _sps[id] = sps;
        _version++;
    }

    private static void ReadVui(ref BitReader r, Sps sps)
    {
        if (r.ReadBit() && r.ReadBits(8) == 255)
        {
            r.SkipBits(32); // sample aspect ratio
        }

        if (r.ReadBit())
        {
            r.SkipBits(1); // overscan_appropriate_flag
        }

        if (r.ReadBit())
        {
            r.SkipBits(3); // video_format
            sps.FullRange = r.ReadBit();
            if (r.ReadBit())
            {
                r.SkipBits(24); // colour description
            }
        }

        if (r.ReadBit())
        {
            r.ReadUnsignedExpGolomb(); // chroma sample locations
            r.ReadUnsignedExpGolomb();
        }

        if (r.ReadBit())
        {
            r.SkipBits(65); // timing
        }

        bool nal = r.ReadBit();
        if (nal)
        {
            SkipHrd(ref r);
        }

        bool vcl = r.ReadBit();
        if (vcl)
        {
            SkipHrd(ref r);
        }

        if (nal || vcl)
        {
            r.SkipBits(1); // low_delay_hrd_flag
        }

        r.SkipBits(1); // pic_struct_present_flag
        if (r.ReadBit())
        {
            r.SkipBits(1); // motion_vectors_over_pic_boundaries_flag
            for (int i = 0; i < 4; i++)
            {
                r.ReadUnsignedExpGolomb();
            }

            sps.Reorder = Limited(ref r, 16, "reorder depth");
        }
    }

    // hrd_parameters() (section E.1.2).
    private static void SkipHrd(ref BitReader r)
    {
        int count = 1 + Limited(ref r, 31, "buffer count");
        r.SkipBits(8);
        for (int i = 0; i < count; i++)
        {
            r.ReadUnsignedExpGolomb();
            r.ReadUnsignedExpGolomb();
            r.SkipBits(1);
        }

        r.SkipBits(20);
    }
}
