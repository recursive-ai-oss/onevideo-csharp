namespace RecursiveAI.OneVideo.H264;

/// <summary>residual() (clause 7.3.5.3) in both entropy codings.</summary>
internal sealed unsafe partial class SliceDecoder
{
    private enum BlockCategory
    {
        LumaDc,
        LumaAc,
        Luma4x4,
        ChromaDc,
        ChromaAc,
        Luma8x8,
    }

    private static ReadOnlySpan<byte> ChromaDcScan => [0, 1, 2, 3];

    // The positions of the four interleaved 4x4 scans of an 8x8 block in CAVLC, in frame and in field macroblocks.
    private static readonly byte[] InterleavedScan = CreateInterleavedScan(Tables.ZigZag8x8);
    private static readonly byte[] InterleavedFieldScan = CreateInterleavedScan(Tables.FieldScan8x8);

    private ReadOnlySpan<byte> Scan4x4 => _field ? Tables.FieldScan4x4 : Tables.ZigZag4x4;

    private ReadOnlySpan<byte> Scan8x8 => _field ? Tables.FieldScan8x8 : Tables.ZigZag8x8;

    private static byte[] CreateInterleavedScan(ReadOnlySpan<byte> whole)
    {
        byte[] scan = new byte[64];
        for (int part = 0; part < 4; part++)
        {
            for (int i = 0; i < 16; i++)
            {
                scan[(part * 16) + i] = whole[(4 * i) + part];
            }
        }

        return scan;
    }

    private void ParseResidual(ref MacroblockInfo info)
    {
        Span<byte> counts = _state.NonZero.AsSpan(_address * PictureState.BlocksPerMb, PictureState.BlocksPerMb);
        bool intra16 = (info.Flags & MbFlags.Intra16x16) != 0;
        if (intra16)
        {
            _lumaDc.AsSpan().Clear();
            if (_isCabac)
            {
                if (ReadCabacBlock(BlockCategory.LumaDc, DcCodedContext(1), 16, Scan4x4, _lumaDc) != 0)
                {
                    info.DcCoded |= 1;
                }
            }
            else
            {
                Cavlc.ReadBlock(ref _bits, PredictedCount(counts, 0), 16, Scan4x4, _lumaDc);
            }
        }

        for (int quadrant = 0; quadrant < 4; quadrant++)
        {
            if ((info.Cbp & (1 << quadrant)) == 0)
            {
                continue;
            }

            int corner = ((quadrant >> 1) * 8) + ((quadrant & 1) * 2);
            if ((info.Flags & MbFlags.Transform8x8) != 0)
            {
                Span<int> block = _coefficients.AsSpan(quadrant * 64, 64);
                if (_isCabac)
                {
                    byte count = (byte)ReadCabacBlock(BlockCategory.Luma8x8, -1, 64, Scan8x8, block);
                    counts[corner] = counts[corner + 1] = counts[corner + 4] = counts[corner + 5] = count;
                }
                else
                {
                    for (int part = 0; part < 4; part++)
                    {
                        int raster = corner + ((part >> 1) * 4) + (part & 1);
                        counts[raster] = (byte)Cavlc.ReadBlock(ref _bits, PredictedCount(counts, raster), 16, (_field ? InterleavedFieldScan : InterleavedScan).AsSpan(part * 16, 16), block);
                    }
                }

                continue;
            }

            for (int part = 0; part < 4; part++)
            {
                int raster = corner + ((part >> 1) * 4) + (part & 1);
                Span<int> block = _coefficients.AsSpan(raster * 16, 16);
                int first = intra16 ? 1 : 0;
                ReadOnlySpan<byte> scan = Scan4x4[first..];
                counts[raster] = (byte)(_isCabac
                    ? ReadCabacBlock(intra16 ? BlockCategory.LumaAc : BlockCategory.Luma4x4, CodedContext(raster), 16 - first, scan, block)
                    : Cavlc.ReadBlock(ref _bits, PredictedCount(counts, raster), 16 - first, scan, block));
            }
        }

        // A damaged 4:0:0 stream can still name chroma in an Intra_16x16 type; nothing is there to read.
        int chroma = _monochrome ? 0 : info.Cbp >> 4;
        if (chroma == 0)
        {
            return;
        }

        _chromaDc.AsSpan().Clear();
        for (int component = 0; component < 2; component++)
        {
            Span<int> block = _chromaDc.AsSpan(component * 4, 4);
            if (_isCabac)
            {
                if (ReadCabacBlock(BlockCategory.ChromaDc, DcCodedContext(2 << component), 4, ChromaDcScan, block) != 0)
                {
                    info.DcCoded |= (byte)(2 << component);
                }
            }
            else
            {
                Cavlc.ReadBlock(ref _bits, -1, 4, ChromaDcScan, block);
            }
        }

        if (chroma != 2)
        {
            return;
        }

        for (int i = 0; i < 8; i++)
        {
            Span<int> block = _coefficients.AsSpan(LumaCoefficients + (i * 16), 16);
            ReadOnlySpan<byte> scan = Scan4x4[1..];
            counts[16 + i] = (byte)(_isCabac
                ? ReadCabacBlock(BlockCategory.ChromaAc, CodedContext(16 + i), 15, scan, block)
                : Cavlc.ReadBlock(ref _bits, PredictedCount(counts, 16 + i), 15, scan, block));
        }
    }

    /// <summary>The count of the block to the left or above <paramref name="block"/> (0 to 23), or -1 when unavailable.</summary>
    private int NeighborCount(ReadOnlySpan<byte> counts, int block, bool above)
    {
        // Luma blocks are 4 wide; the two chroma components are 2 wide.
        int width = block < 16 ? 4 : 2;
        int start = block < 16 ? 0 : block & ~3;
        int index = block - start;
        bool inside = above ? index >= width : index % width != 0;
        if (inside)
        {
            return counts[block - (above ? width : 1)];
        }

        int neighbor = _mbB;
        int wrapped = index + (width * (width - 1));
        if (!above)
        {
            int row = index / width;
            neighbor = block < 16 ? _leftMb[row] : _leftChromaMb[row];
            wrapped = ((block < 16 ? _leftRow[row] : _leftChromaRow[row]) * width) + width - 1;
        }

        if (neighbor < 0)
        {
            return -1;
        }

        return _state.NonZero[(neighbor * PictureState.BlocksPerMb) + start + wrapped];
    }

    /// <summary>nC of clause 9.2.1.</summary>
    private int PredictedCount(ReadOnlySpan<byte> counts, int block)
    {
        int left = NeighborCount(counts, block, above: false);
        int above = NeighborCount(counts, block, above: true);
        return left >= 0 && above >= 0 ? (left + above + 1) >> 1 : left >= 0 ? left : above >= 0 ? above : 0;
    }

    /// <summary>ctxIdxInc of coded_block_flag (clause 9.3.3.1.1.9) for a block of 0 to 23.</summary>
    private int CodedContext(int block)
    {
        ReadOnlySpan<byte> counts = _state.NonZero.AsSpan(_address * PictureState.BlocksPerMb, PictureState.BlocksPerMb);
        int unavailable = (_state.Info[_address].Flags & MbFlags.Intra) != 0 ? 1 : 0;
        int left = NeighborCount(counts, block, above: false);
        int above = NeighborCount(counts, block, above: true);
        return (left < 0 ? unavailable : left != 0 ? 1 : 0) + (2 * (above < 0 ? unavailable : above != 0 ? 1 : 0));
    }

    /// <summary>The same for a DC block, named by its bit in <see cref="MacroblockInfo.DcCoded"/>.</summary>
    private int DcCodedContext(int bit)
    {
        int unavailable = (_state.Info[_address].Flags & MbFlags.Intra) != 0 ? 1 : 0;
        int left = _mbA < 0 ? unavailable : (_state.Info[_mbA].DcCoded & bit) != 0 ? 1 : 0;
        int above = _mbB < 0 ? unavailable : (_state.Info[_mbB].DcCoded & bit) != 0 ? 1 : 0;
        return left + (2 * above);
    }

    /// <summary>residual_block_cabac() (clause 7.3.5.3.3). Returns the number of non-zero levels.</summary>
    private int ReadCabacBlock(BlockCategory category, int codedContext, int maxCoefficients, ReadOnlySpan<byte> scan, Span<int> block)
    {
        bool is8x8 = category == BlockCategory.Luma8x8;
        int kind = (int)category;
        CabacDecoder cabac = _cabac;
        ulong value = cabac.Engine.Value;
        uint range = cabac.Engine.Range;
        int bits = cabac.Engine.Bits;
        if (!is8x8 && cabac.Decision(ref value, ref range, ref bits, 85 + (4 * kind) + codedContext) == 0)
        {
            cabac.Engine = new CabacEngine { Value = value, Range = range, Bits = bits };
            return 0;
        }

        // Table 9-40.
        ReadOnlySpan<byte> significantOffsets = [0, 15, 29, 44, 47];
        ReadOnlySpan<byte> levelOffsets = [0, 10, 20, 30, 39];
        bool field = _field;
        int significant = is8x8 ? (field ? 436 : 402) : (field ? 277 : 105) + significantOffsets[kind];
        int last = is8x8 ? (field ? 451 : 417) : (field ? 338 : 166) + significantOffsets[kind];
        ReadOnlySpan<byte> significant8x8 = field ? Tables.FieldSignificant8x8 : Tables.Significant8x8;
        int levels = is8x8 ? 426 : 227 + levelOffsets[kind];

        Span<byte> positions = stackalloc byte[64];
        int count = 0;
        int i = 0;
        for (; i < maxCoefficients - 1; i++)
        {
            if (cabac.Decision(ref value, ref range, ref bits, significant + (is8x8 ? significant8x8[i] : i)) == 0)
            {
                continue;
            }

            positions[count++] = (byte)i;
            if (cabac.Decision(ref value, ref range, ref bits, last + (is8x8 ? Tables.Last8x8[i] : i)) != 0)
            {
                break;
            }
        }

        if (i == maxCoefficients - 1)
        {
            positions[count++] = (byte)i;
        }

        int ones = 0;
        int larger = 0;
        int cap = category == BlockCategory.ChromaDc ? 3 : 4;
        for (int k = count - 1; k >= 0; k--)
        {
            int level = 1;
            if (cabac.Decision(ref value, ref range, ref bits, levels + (larger != 0 ? 0 : Math.Min(4, 1 + ones))) != 0)
            {
                int context = levels + 5 + Math.Min(cap, larger);
                level = 2;
                while (level < 15 && cabac.Decision(ref value, ref range, ref bits, context) != 0)
                {
                    level++;
                }

                if (level == 15)
                {
                    cabac.Engine = new CabacEngine { Value = value, Range = range, Bits = bits };
                    level += cabac.ExpGolombBypass(0);
                    value = cabac.Engine.Value;
                    bits = cabac.Engine.Bits;
                }

                larger++;
            }
            else
            {
                ones++;
            }

            block[scan[positions[k]]] = cabac.Bypass(ref value, range, ref bits) != 0 ? -level : level;
        }

        cabac.Engine = new CabacEngine { Value = value, Range = range, Bits = bits };
        return count;
    }
}
