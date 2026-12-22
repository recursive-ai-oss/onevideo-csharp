namespace RecursiveAI.OneVideo.H264;

/// <summary>The syntax elements of the macroblock layer in both entropy codings (clauses 9.1 to 9.3).</summary>
internal sealed unsafe partial class SliceDecoder
{
    // CABAC context inputs around the current macroblock, per list, in the same 8-wide layout as the motion cache:
    // whether the reference index of a block counts as non-zero, and its clipped absolute motion vector differences.
    private readonly byte[] _referenceContext = new byte[2 * CacheSize];
    private readonly byte[] _differenceContext = new byte[2 * CacheSize * 2];

    /// <summary>mb_field_decoding_flag, whose context counts the field pairs to the left and above.</summary>
    private bool ReadFieldFlag(int address)
    {
        if (!_isCabac)
        {
            return _bits.Bit();
        }

        FindPairs(address);
        int increment = (_pairA >= 0 && IsField(_pairA) ? 1 : 0) + (_pairB >= 0 && IsField(_pairB) ? 1 : 0);
        return _cabac.Decision(70 + increment) != 0;
    }

    private bool ReadSkipFlag()
    {
        int increment = (_mbA >= 0 && (_state.Info[_mbA].Flags & MbFlags.Skip) == 0 ? 1 : 0)
            + (_mbB >= 0 && (_state.Info[_mbB].Flags & MbFlags.Skip) == 0 ? 1 : 0);
        return _cabac.Decision((_header.Type == SliceType.P ? 11 : 24) + increment) != 0;
    }

    /// <summary>mb_type as numbered for the slice type (Tables 7-11, 7-13 and 7-14).</summary>
    private int ReadMacroblockType()
    {
        if (!_isCabac)
        {
            int max = _header.Type switch { SliceType.I => 25, SliceType.P => 30, _ => 48 };
            return _bits.Ue(max, "mb_type");
        }

        switch (_header.Type)
        {
            case SliceType.I:
                return ReadIntraMacroblockType(3, inIntraSlice: true);
            case SliceType.P:
                if (_cabac.Decision(14) != 0)
                {
                    return 5 + ReadIntraMacroblockType(17, inIntraSlice: false);
                }

                if (_cabac.Decision(15) == 0)
                {
                    return _cabac.Decision(16) != 0 ? 3 : 0;
                }

                return _cabac.Decision(17) != 0 ? 1 : 2;
            default:
            {
                int increment = (_mbA >= 0 && (_state.Info[_mbA].Flags & MbFlags.Direct) == 0 ? 1 : 0)
                    + (_mbB >= 0 && (_state.Info[_mbB].Flags & MbFlags.Direct) == 0 ? 1 : 0);
                if (_cabac.Decision(27 + increment) == 0)
                {
                    return 0;
                }

                if (_cabac.Decision(30) == 0)
                {
                    return 1 + _cabac.Decision(32);
                }

                if (_cabac.Decision(31) == 0)
                {
                    int low = _cabac.Decision(32) << 2;
                    low |= _cabac.Decision(32) << 1;
                    return 3 + (low | _cabac.Decision(32));
                }

                int value = _cabac.Decision(32) << 2;
                value |= _cabac.Decision(32) << 1;
                value |= _cabac.Decision(32);
                return value switch
                {
                    6 => 11,
                    7 => 22,
                    5 => 23 + ReadIntraMacroblockType(32, inIntraSlice: false),
                    _ => 12 + ((value << 1) | _cabac.Decision(32)),
                };
            }
        }
    }

    /// <summary>The I macroblock type binarisation of Table 9-36, alone or as the suffix in P and B slices.</summary>
    private int ReadIntraMacroblockType(int offset, bool inIntraSlice)
    {
        int first = offset;
        if (inIntraSlice)
        {
            first += (_mbA >= 0 && (_state.Info[_mbA].Flags & MbFlags.IntraNxN) == 0 ? 1 : 0)
                + (_mbB >= 0 && (_state.Info[_mbB].Flags & MbFlags.IntraNxN) == 0 ? 1 : 0);
        }

        if (_cabac.Decision(first) == 0)
        {
            return 0;
        }

        if (_cabac.Terminate() != 0)
        {
            return 25;
        }

        // Intra slices give each bin its own context; the suffix in other slices shares them.
        int luma = _cabac.Decision(offset + (inIntraSlice ? 3 : 1));
        int chroma = _cabac.Decision(offset + (inIntraSlice ? 4 : 2));
        if (chroma != 0)
        {
            chroma += _cabac.Decision(offset + (inIntraSlice ? 5 : 2));
        }

        int mode = _cabac.Decision(offset + (inIntraSlice ? 6 : 3)) << 1;
        mode |= _cabac.Decision(offset + (inIntraSlice ? 7 : 3));
        return 1 + mode + (4 * chroma) + (12 * luma);
    }

    private int ReadSubMacroblockType()
    {
        bool isB = _header.Type == SliceType.B;
        if (!_isCabac)
        {
            return _bits.Ue(isB ? 12 : 3, "sub_mb_type");
        }

        if (!isB)
        {
            if (_cabac.Decision(21) != 0)
            {
                return 0;
            }

            if (_cabac.Decision(22) == 0)
            {
                return 1;
            }

            return _cabac.Decision(23) != 0 ? 2 : 3;
        }

        if (_cabac.Decision(36) == 0)
        {
            return 0;
        }

        if (_cabac.Decision(37) == 0)
        {
            return 1 + _cabac.Decision(39);
        }

        int type = 3;
        if (_cabac.Decision(38) != 0)
        {
            if (_cabac.Decision(39) != 0)
            {
                return 11 + _cabac.Decision(39);
            }

            type = 7;
        }

        type += _cabac.Decision(39) << 1;
        return type + _cabac.Decision(39);
    }

    private bool ReadTransformSizeFlag()
    {
        if (!_isCabac)
        {
            return _bits.Bit();
        }

        int increment = (_mbA >= 0 && (_state.Info[_mbA].Flags & MbFlags.Transform8x8) != 0 ? 1 : 0)
            + (_mbB >= 0 && (_state.Info[_mbB].Flags & MbFlags.Transform8x8) != 0 ? 1 : 0);
        return _cabac.Decision(399 + increment) != 0;
    }

    /// <summary>rem_intra4x4_pred_mode, or -1 when prev_intra4x4_pred_mode_flag says to use the prediction.</summary>
    private int ReadIntraModeSyntax()
    {
        if (!_isCabac)
        {
            return _bits.Bit() ? -1 : (int)_bits.Bits(3);
        }

        if (_cabac.Decision(68) != 0)
        {
            return -1;
        }

        int value = _cabac.Decision(69);
        value |= _cabac.Decision(69) << 1;
        return value | (_cabac.Decision(69) << 2);
    }

    private int ReadChromaPredMode()
    {
        if (_monochrome)
        {
            return 0;
        }

        if (!_isCabac)
        {
            return _bits.Ue(3, "intra_chroma_pred_mode");
        }

        int increment = (_mbA >= 0 && _state.Info[_mbA].ChromaMode != 0 ? 1 : 0)
            + (_mbB >= 0 && _state.Info[_mbB].ChromaMode != 0 ? 1 : 0);
        if (_cabac.Decision(64 + increment) == 0)
        {
            return 0;
        }

        if (_cabac.Decision(67) == 0)
        {
            return 1;
        }

        return 2 + _cabac.Decision(67);
    }

    private int ReadCodedBlockPattern(bool intra)
    {
        if (!_isCabac)
        {
            int code = _bits.Ue(_monochrome ? 15 : 47, "coded_block_pattern");
            if (_monochrome)
            {
                return intra ? Tables.LumaOnlyPatternIntra[code] : Tables.LumaOnlyPatternInter[code];
            }

            return intra ? Tables.CodedBlockPatternIntra[code] : Tables.CodedBlockPatternInter[code];
        }

        // A bit's context counts the neighbouring 8x8 blocks that are available and have no coefficients.
        int left = -1;
        if (_mbA >= 0)
        {
            // Each 8x8 row may have its own neighbour to the left; its bit is put where this row's would be.
            left = _state.Info[_mbA].Cbp & 0x30;
            for (int row = 0; row < 2; row++)
            {
                int mb = _leftMb[2 * row];
                int bits = mb >= 0 ? _state.Info[mb].Cbp >> (1 + (_leftRow[2 * row] & 2)) : 1;
                left |= (bits & 1) << (1 + (2 * row));
            }
        }

        int above = _mbB >= 0 ? _state.Info[_mbB].Cbp : -1;
        int cbp = 0;
        for (int i = 0; i < 4; i++)
        {
            int a = (i & 1) != 0 ? cbp >> (i - 1) : left >= 0 ? left >> (i + 1) : 1;
            int b = (i & 2) != 0 ? cbp >> (i - 2) : above >= 0 ? above >> (i + 2) : 1;
            cbp |= _cabac.Decision(73 + ((a & 1) ^ 1) + (2 * ((b & 1) ^ 1))) << i;
        }

        if (_monochrome)
        {
            return cbp;
        }

        int chromaA = left >= 0 ? left >> 4 : 0;
        int chromaB = above >= 0 ? above >> 4 : 0;
        if (_cabac.Decision(77 + (chromaA != 0 ? 1 : 0) + (chromaB != 0 ? 2 : 0)) != 0)
        {
            int two = _cabac.Decision(81 + (chromaA == 2 ? 1 : 0) + (chromaB == 2 ? 2 : 0));
            cbp |= (1 + two) << 4;
        }

        return cbp;
    }

    private int ReadQpDelta()
    {
        if (!_isCabac)
        {
            return _bits.Se(-26 - (_qpOffset / 2), 25 + (_qpOffset / 2), "mb_qp_delta");
        }

        if (_cabac.Decision(60 + (_lastQpDelta != 0 ? 1 : 0)) == 0)
        {
            return 0;
        }

        int code = 1;
        int context = 62;
        while (_cabac.Decision(context) != 0)
        {
            context = 63;
            if (++code > 52 + _qpOffset)
            {
                throw new VideoDataException("mb_qp_delta is out of range.");
            }
        }

        return (code & 1) != 0 ? (code + 1) >> 1 : -(code >> 1);
    }

    private void LoadSyntaxNeighbors()
    {
        if (!_isCabac)
        {
            return;
        }

        _referenceContext.AsSpan().Clear();
        _differenceContext.AsSpan().Clear();
        for (int list = 0; list < 2; list++)
        {
            sbyte[] references = _picture.RefIndex[list];
            byte[] differences = _state.Mvd[list];
            for (int i = 0; i < 4; i++)
            {
                if (_mbB >= 0)
                {
                    LoadSyntaxNeighbor(references, differences, list, CacheIndex(i, -1), _mbB, 2 + (i >> 1), 12 + i);
                }

                if (_leftMb[i] >= 0)
                {
                    int row = _leftRow[i];
                    LoadSyntaxNeighbor(references, differences, list, CacheIndex(-1, i), _leftMb[i], 1 + (row & 2), (row * 4) + 3);
                }
            }
        }
    }

    private void LoadSyntaxNeighbor(sbyte[] references, byte[] differences, int list, int at, int macroblock, int quadrant, int block)
    {
        // A frame macroblock counts a field neighbour's indices and vertical differences in frame units, and the other way round.
        at += list * CacheSize;
        bool field = _mbaff && IsField(macroblock);
        bool direct = (_state.Info[macroblock].Direct8x8 & (1 << quadrant)) != 0;
        int least = field && !_field ? 1 : 0;
        _referenceContext[at] = (byte)(!direct && references[(macroblock * 4) + quadrant] > least ? 1 : 0);
        differences.AsSpan((macroblock * 32) + (block * 2), 2).CopyTo(_differenceContext.AsSpan(at * 2));
        if (_mbaff && field != _field)
        {
            ref byte vertical = ref _differenceContext[(at * 2) + 1];
            vertical = (byte)(_field ? vertical / 2 : vertical * 2);
        }
    }

    private void SetReferenceContext(int list, int x, int y, int width, int height, int reference)
    {
        if (!_isCabac || reference <= 0)
        {
            return;
        }

        for (int row = y; row < y + height; row++)
        {
            _referenceContext.AsSpan((list * CacheSize) + CacheIndex(x, row), width).Fill(1);
        }
    }

    private int ReadReferenceIndex(int list, int x, int y, int count)
    {
        if (!_isCabac)
        {
            // te(v), clause 9.1.
            return count == 2 ? 1 - (int)_bits.Bits(1) : _bits.Ue(count - 1, "ref_idx");
        }

        int at = (list * CacheSize) + CacheIndex(x, y);
        int context = 54 + _referenceContext[at - 1] + (2 * _referenceContext[at - CacheStride]);
        int value = 0;
        while (_cabac.Decision(context) != 0)
        {
            context = value == 0 ? 58 : 59;
            if (++value >= count)
            {
                throw new VideoDataException("ref_idx is out of range.");
            }
        }

        return value;
    }

    private Mv ReadMotionDifference(int list, int x, int y, int width, int height)
    {
        if (!_isCabac)
        {
            int dx = _bits.Se(-32768, 32767, "mvd");
            int dy = _bits.Se(-32768, 32767, "mvd");
            return new Mv((short)dx, (short)dy);
        }

        int at = ((list * CacheSize) + CacheIndex(x, y)) * 2;
        Span<int> value = stackalloc int[2];
        for (int component = 0; component < 2; component++)
        {
            int sum = _differenceContext[at - 2 + component] + _differenceContext[at - (2 * CacheStride) + component];
            int offset = component == 0 ? 40 : 47;

            // UEG3 with signedValFlag and uCoff 9 (clause 9.3.2.3).
            int magnitude = 0;
            int context = offset + (sum < 3 ? 0 : sum <= 32 ? 1 : 2);
            while (magnitude < 9 && _cabac.Decision(context) != 0)
            {
                magnitude++;
                context = offset + Math.Min(magnitude + 2, 6);
            }

            if (magnitude == 9)
            {
                magnitude += _cabac.ExpGolombBypass(3);
            }

            value[component] = magnitude != 0 && _cabac.Bypass() != 0 ? -magnitude : magnitude;
        }

        byte clippedX = (byte)Math.Min(Math.Abs(value[0]), 64);
        byte clippedY = (byte)Math.Min(Math.Abs(value[1]), 70); // Still over 32 when halved for a frame neighbour.
        for (int row = y; row < y + height; row++)
        {
            for (int column = x; column < x + width; column++)
            {
                int cell = ((list * CacheSize) + CacheIndex(column, row)) * 2;
                _differenceContext[cell] = clippedX;
                _differenceContext[cell + 1] = clippedY;
            }
        }

        return new Mv((short)value[0], (short)value[1]);
    }

    private void StoreMotionDifferences()
    {
        if (!_isCabac)
        {
            return;
        }

        for (int list = 0; list < 2; list++)
        {
            for (int y = 0; y < 4; y++)
            {
                _differenceContext.AsSpan(((list * CacheSize) + CacheIndex(0, y)) * 2, 8).CopyTo(_state.Mvd[list].AsSpan((_address * 32) + (y * 8)));
            }
        }
    }
}
