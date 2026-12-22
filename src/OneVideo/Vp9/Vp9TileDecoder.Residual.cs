using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

// The residual and its coefficient tokens: VP9 specification 6.4.21 to 6.4.26.
internal sealed partial class Vp9TileDecoder
{
    // Dequantized coefficients of one transform block, row by row; all zero between blocks.
    private readonly int[] _coefficients = new int[1024];
    private readonly byte[] _tokenCache = new byte[1024];
    private int _transformType;
    private int _nonzeroRows;

    private void Residual()
    {
        int size = Math.Max(_size, Block8x8);
        for (int plane = 0; plane < 3; plane++)
        {
            int shift = plane > 0 ? 1 : 0;
            int planeSize = plane > 0 ? Vp9Tables.SubsampledSize[(size * 4) + 3] : size;
            int txSize = plane > 0 ? UvTxSize(_size, _block.TxSize) : _block.TxSize;
            int step = 1 << txSize;
            int wide = Vp9Tables.Num4x4Wide[planeSize];
            int high = Vp9Tables.Num4x4High[planeSize];
            int baseX = (_miColumn * 8) >> shift;
            int baseY = (_miRow * 8) >> shift;

            if (_isInter)
            {
                if (_size < Block8x8)
                {
                    for (int y = 0; y < high; y++)
                    {
                        for (int x = 0; x < wide; x++)
                        {
                            PredictInter(plane, baseX + (4 * x), baseY + (4 * y), 4, 4, (y * wide) + x);
                        }
                    }
                }
                else
                {
                    PredictInter(plane, baseX, baseY, wide * 4, high * 4, 0);
                }
            }

            int maxX = (_frame.MiColumns * 8) >> shift;
            int maxY = (_frame.MiRows * 8) >> shift;
            byte[] above = _frame.AboveNonzero[plane];
            byte[] left = _leftNonzero[plane];
            int blockIndex = 0;
            for (int y = 0; y < high; y += step)
            {
                for (int x = 0; x < wide; x += step)
                {
                    int startX = baseX + (4 * x);
                    int startY = baseY + (4 * y);
                    bool nonzero = false;
                    if (startX < maxX && startY < maxY)
                    {
                        if (!_isInter)
                        {
                            PredictIntra(plane, startX, startY, _availableLeft || x > 0, _availableAbove || y > 0, x + step < wide, txSize, blockIndex);
                        }

                        if (!_block.Skip)
                        {
                            nonzero = ReadTokens(plane, startX, startY, txSize, blockIndex);
                            if (nonzero)
                            {
                                Reconstruct(plane, startX, startY, txSize);
                            }
                        }
                    }

                    above.AsSpan(startX >> 2, step).Fill(nonzero ? (byte)1 : (byte)0);
                    left.AsSpan(startY >> 2, step).Fill(nonzero ? (byte)1 : (byte)0);
                    blockIndex++;
                }
            }
        }
    }

    /// <summary>get_uv_tx_size for 4:2:0.</summary>
    public static int UvTxSize(int size, int txSize) =>
        size < Block8x8 ? Tx4x4 : Math.Min(txSize, Vp9Tables.MaxTxSize[Vp9Tables.SubsampledSize[(size * 4) + 3]]);

    private ReadOnlySpan<short> SelectScan(int plane, int txSize, int blockIndex)
    {
        if (plane > 0 || txSize == Tx32x32)
        {
            _transformType = DctDct;
        }
        else if (txSize == Tx4x4)
        {
            _transformType = _header.Lossless || _isInter ? DctDct
                : Vp9Tables.ModeToTxfm[_size < Block8x8 ? _block.SubModes[blockIndex] : _block.YMode];
        }
        else
        {
            _transformType = Vp9Tables.ModeToTxfm[_block.YMode];
        }

        return txSize switch
        {
            Tx4x4 => _transformType == AdstDct ? Vp9Tables.RowScan4x4 : _transformType == DctAdst ? Vp9Tables.ColScan4x4 : Vp9Tables.DefaultScan4x4,
            Tx8x8 => _transformType == AdstDct ? Vp9Tables.RowScan8x8 : _transformType == DctAdst ? Vp9Tables.ColScan8x8 : Vp9Tables.DefaultScan8x8,
            Tx16x16 => _transformType == AdstDct ? Vp9Tables.RowScan16x16 : _transformType == DctAdst ? Vp9Tables.ColScan16x16 : Vp9Tables.DefaultScan16x16,
            _ => Vp9Tables.DefaultScan32x32,
        };
    }

    // Reads one transform block into _coefficients, dequantized. False when it has no tokens at all.
    private bool ReadTokens(int plane, int startX, int startY, int txSize, int blockIndex)
    {
        int count = 16 << (txSize << 1);
        ReadOnlySpan<short> scan = SelectScan(plane, txSize, blockIndex);
        ReadOnlySpan<byte> bands = txSize == Tx4x4 ? Vp9Tables.CoefBand4x4 : Vp9Tables.CoefBand8x8Plus;
        int log2 = txSize + 2;
        int reference = _isInter ? 1 : 0;
        int table = (((((txSize * 2) + (plane > 0 ? 1 : 0)) * 2) + reference) * 6) * 6;
        byte[] probabilities = _frame.Probabilities.Data;
        int[] counts = Counts.Data;
        byte[] cache = _tokenCache;

        int qIndex = QIndex();
        int dcQ = DcQ(qIndex + (plane == 0 ? _header.DeltaYDc : _header.DeltaUvDc));
        int acQ = AcQ(qIndex + (plane == 0 ? 0 : _header.DeltaUvAc));
        int denominator = txSize == Tx32x32 ? 2 : 1;

        // The context of the first token comes from the blocks above and to the left.
        int shift = plane > 0 ? 1 : 0;
        int context = AnyNonzero(_frame.AboveNonzero[plane], startX >> 2, txSize, (2 * _frame.MiColumns) >> shift)
            + AnyNonzero(_leftNonzero[plane], startY >> 2, txSize, (2 * _frame.MiRows) >> shift);

        bool checkEndOfBlock = true;
        int maxRow = -1;
        int c;
        for (c = 0; c < count; c++)
        {
            int position = scan[c];
            if (c > 0)
            {
                context = NeighbourContext(cache, position, log2);
            }

            int index = table + (bands[c] * 6) + context;
            int at = Vp9Probabilities.Coef + (index * 3);
            if (checkEndOfBlock)
            {
                bool more = _bools.Read(probabilities[at]);
                counts[Vp9Counts.MoreCoefs + (index * 2) + (more ? 1 : 0)]++;
                if (!more)
                {
                    break;
                }
            }

            if (!_bools.Read(probabilities[at + 1]))
            {
                counts[Vp9Counts.Token + (index * 3)]++;
                cache[position] = 0;
                checkEndOfBlock = false;
                continue;
            }

            checkEndOfBlock = true;
            int coefficient;
            if (!_bools.Read(probabilities[at + 2]))
            {
                counts[Vp9Counts.Token + (index * 3) + 1]++;
                cache[position] = 1;
                coefficient = 1;
            }
            else
            {
                counts[Vp9Counts.Token + (index * 3) + 2]++;
                coefficient = ReadLargeCoefficient(probabilities[at + 2], out byte energy);
                cache[position] = energy;
            }

            if (_bools.ReadBit())
            {
                coefficient = -coefficient;
            }

            _coefficients[position] = (int)((long)coefficient * (c == 0 ? dcQ : acQ) / denominator);
            maxRow = Math.Max(maxRow, position >> log2);
        }

        _nonzeroRows = maxRow + 1;
        bool nonzero = c > 0;
        _hasCoefficients |= nonzero;
        return nonzero;
    }

    private static int AnyNonzero(byte[] contexts, int start, int txSize, int limit)
    {
        int end = Math.Min(start + (1 << txSize), limit);
        for (int i = start; i < end; i++)
        {
            if (contexts[i] != 0)
            {
                return 1;
            }
        }

        return 0;
    }

    // The mean of the energy of the two already decoded neighbours of a coefficient.
    private int NeighbourContext(byte[] cache, int position, int log2)
    {
        int n = 1 << log2;
        int i = position >> log2;
        int j = position & (n - 1);
        int first;
        int second;
        if (i > 0 && j > 0)
        {
            int above = position - n;
            int left = position - 1;
            (first, second) = _transformType == DctAdst ? (above, above) : _transformType == AdstDct ? (left, left) : (above, left);
        }
        else if (i > 0)
        {
            first = second = position - n;
        }
        else
        {
            first = second = position - 1;
        }

        return (1 + cache[first] + cache[second]) >> 1;
    }

    // TWO_TOKEN and above; the probabilities of the deeper nodes follow the Pareto distribution.
    private int ReadLargeCoefficient(int probability, out byte energy)
    {
        Span<byte> nodes = stackalloc byte[8];
        int x = (probability - 1) / 2;
        for (int i = 0; i < 8; i++)
        {
            nodes[i] = (probability & 1) != 0
                ? Vp9Tables.Pareto[(x * 8) + i]
                : (byte)((Vp9Tables.Pareto[(x * 8) + i] + Vp9Tables.Pareto[((x + 1) * 8) + i]) >> 1);
        }

        int token = _bools.ReadTree(HighTokenTree, nodes);
        energy = Vp9Tables.EnergyClass[token];
        if (token <= 4)
        {
            return token;
        }

        // extra_bits for DCT_VAL_CAT1 to CAT6: the category, the number of bits and the smallest value.
        int category = token - 4;
        int bits = category == 6 ? 14 : category;
        int value = category switch { 1 => 5, 2 => 7, 3 => 11, 4 => 19, 5 => 35, _ => 67 };
        ReadOnlySpan<byte> categoryProbabilities = Vp9Tables.CatProbs.Slice(category * 14, 14);
        if (category == 6)
        {
            for (int e = 0; e < Vp9FrameState.BitDepth - 8; e++)
            {
                int high = _bools.Read(255) ? 1 : 0;
                value += high << (5 + Vp9FrameState.BitDepth - e);
            }
        }

        for (int e = 0; e < bits; e++)
        {
            if (_bools.Read(categoryProbabilities[e]))
            {
                value += 1 << (bits - 1 - e);
            }
        }

        return value;
    }

    private int QIndex()
    {
        if (!_header.SegmentFeatureActive(_block.SegmentId, SegLevelAltQ))
        {
            return _header.BaseQIndex;
        }

        int data = _header.SegmentFeature(_block.SegmentId, SegLevelAltQ);
        return Math.Clamp(_header.SegmentationAbsoluteValues ? data : _header.BaseQIndex + data, 0, 255);
    }

    private static int DcQ(int index) => Vp9Tables.DcQLookup[(((Vp9FrameState.BitDepth - 8) >> 1) * 256) + Math.Clamp(index, 0, 255)];

    private static int AcQ(int index) => Vp9Tables.AcQLookup[(((Vp9FrameState.BitDepth - 8) >> 1) * 256) + Math.Clamp(index, 0, 255)];
}
