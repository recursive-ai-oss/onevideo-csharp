using System.Runtime.CompilerServices;
using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

// The residual and its coefficient tokens: VP9 specification 6.4.21 to 6.4.26.
internal sealed partial class Vp9TileDecoder
{
    private readonly byte[] _tokenCache = new byte[1024];

    // The nodes of the large coefficient tree, for each probability of its root (9.3.3): the Pareto distribution.
    private static readonly byte[] HighTokenProbs = BuildHighTokenProbs();

    // For each transform size and scan, the two coefficients whose energies give each later coefficient its context.
    private static readonly ushort[][] Neighbours = BuildNeighbours();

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
            int maxX = (_frame.MiColumns * 8) >> shift;
            int maxY = (_frame.MiRows * 8) >> shift;
            byte[] above = _state.AboveNonzero[plane];
            byte[] left = _leftNonzero[plane];
            int leftMask = left.Length - 1;
            int blockIndex = 0;
            for (int y = 0; y < high; y += step)
            {
                for (int x = 0; x < wide; x += step)
                {
                    int startX = baseX + (4 * x);
                    int startY = baseY + (4 * y);
                    bool nonzero = false;
                    if (_coded && startX < maxX && startY < maxY)
                    {
                        nonzero = ReadTokens(plane, startX, startY, txSize, blockIndex);
                    }

                    above.AsSpan(startX >> 2, step).Fill(nonzero ? (byte)1 : (byte)0);
                    left.AsSpan((startY >> 2) & leftMask, step).Fill(nonzero ? (byte)1 : (byte)0);
                    blockIndex++;
                }
            }
        }
    }

    /// <summary>get_uv_tx_size for 4:2:0.</summary>
    public static int UvTxSize(int size, int txSize) =>
        size < Block8x8 ? Tx4x4 : Math.Min(txSize, Vp9Tables.MaxTxSize[Vp9Tables.SubsampledSize[(size * 4) + 3]]);

    /// <summary>The type of a transform block: which one-dimensional transforms it uses (8.6.2).</summary>
    public static int TransformType(in Vp9ModeInfo block, int plane, int txSize, int blockIndex, bool lossless)
    {
        if (plane > 0 || txSize == Tx32x32)
        {
            return DctDct;
        }

        if (txSize == Tx4x4)
        {
            return lossless || block.Ref0 > IntraFrame ? DctDct
                : Vp9Tables.ModeToTxfm[block.Size < Block8x8 ? block.SubModes[blockIndex] : block.YMode];
        }

        return Vp9Tables.ModeToTxfm[block.YMode];
    }

    // Reads one transform block's coefficients into the segment. False when it has no tokens at all.
    [SkipLocalsInit]
    private bool ReadTokens(int plane, int startX, int startY, int txSize, int blockIndex)
    {
        int count = 16 << (txSize << 1);
        int transformType = TransformType(_block, plane, txSize, blockIndex, _header.Lossless);
        int kind = txSize == Tx32x32 ? 0 : transformType == AdstDct ? 1 : transformType == DctAdst ? 2 : 0;
        ReadOnlySpan<short> scan = txSize switch
        {
            Tx4x4 => kind == 1 ? Vp9Tables.RowScan4x4 : kind == 2 ? Vp9Tables.ColScan4x4 : Vp9Tables.DefaultScan4x4,
            Tx8x8 => kind == 1 ? Vp9Tables.RowScan8x8 : kind == 2 ? Vp9Tables.ColScan8x8 : Vp9Tables.DefaultScan8x8,
            Tx16x16 => kind == 1 ? Vp9Tables.RowScan16x16 : kind == 2 ? Vp9Tables.ColScan16x16 : Vp9Tables.DefaultScan16x16,
            _ => Vp9Tables.DefaultScan32x32,
        };
        ReadOnlySpan<ushort> neighbours = Neighbours[(txSize * 3) + kind];
        ReadOnlySpan<byte> bands = txSize == Tx4x4 ? Vp9Tables.CoefBand4x4 : Vp9Tables.CoefBand8x8Plus;
        int table = (((((txSize * 2) + (plane > 0 ? 1 : 0)) * 2) + (_isInter ? 1 : 0)) * 6) * 6;
        ReadOnlySpan<byte> probabilities = _state.Probabilities.Data;
        Span<int> counts = Counts.Data;
        Span<byte> cache = _tokenCache;

        // The context of the first token comes from the blocks above and to the left.
        int shift = plane > 0 ? 1 : 0;
        byte[] left = _leftNonzero[plane];
        int context = AnyNonzero(_state.AboveNonzero[plane], startX >> 2, txSize, (2 * _frame.MiColumns) >> shift)
            + AnyNonzero(left, (startY >> 2) & (left.Length - 1), txSize, ((2 * _frame.MiRows) >> shift) - ((startY >> 2) & ~(left.Length - 1)));

        Vp9Segment segment = _segment;
        int[] tokens = segment.ReserveTokens(_tokenPool);
        int header = segment.TokenCount;
        int at = header + 1;

        // A copy in a local, so that its state can live in registers.
        Vp9BoolDecoder bools = _bools;
        bool checkEndOfBlock = true;
        int c;
        for (c = 0; c < count; c++)
        {
            int position = scan[c];
            if (c > 0)
            {
                context = (1 + cache[neighbours[2 * c]] + cache[neighbours[(2 * c) + 1]]) >> 1;
            }

            int index = table + (bands[c] * 6) + context;
            int probability = Vp9Probabilities.Coef + (index * 3);
            if (checkEndOfBlock)
            {
                bool more = bools.Read(probabilities[probability]);
                counts[Vp9Counts.MoreCoefs + (index * 2) + (more ? 1 : 0)]++;
                if (!more)
                {
                    break;
                }
            }

            if (!bools.Read(probabilities[probability + 1]))
            {
                counts[Vp9Counts.Token + (index * 3)]++;
                cache[position] = 0;
                checkEndOfBlock = false;
                continue;
            }

            checkEndOfBlock = true;
            int coefficient;
            if (!bools.Read(probabilities[probability + 2]))
            {
                counts[Vp9Counts.Token + (index * 3) + 1]++;
                cache[position] = 1;
                coefficient = 1;
            }
            else
            {
                counts[Vp9Counts.Token + (index * 3) + 2]++;
                coefficient = ReadLargeCoefficient(ref bools, probabilities[probability + 2], _header.BitDepth, out byte energy);
                cache[position] = energy;
            }

            if (bools.ReadBit())
            {
                coefficient = -coefficient;
            }

            tokens[at++] = position | (coefficient << 10);
        }

        _bools = bools;
        tokens[header] = at - header - 1;
        segment.TokenCount = at;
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

    // TWO_TOKEN and above.
    private static int ReadLargeCoefficient(ref Vp9BoolDecoder bools, int probability, int bitDepth, out byte energy)
    {
        int token = bools.ReadTree(HighTokenTree, HighTokenProbs.AsSpan(probability * 8, 8));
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
            for (int e = 0; e < bitDepth - 8; e++)
            {
                int high = bools.Read(255) ? 1 : 0;
                value += high << (5 + bitDepth - e);
            }
        }

        for (int e = 0; e < bits; e++)
        {
            if (bools.Read(categoryProbabilities[e]))
            {
                value += 1 << (bits - 1 - e);
            }
        }

        return value;
    }

    private static byte[] BuildHighTokenProbs()
    {
        byte[] table = new byte[256 * 8];
        for (int probability = 1; probability < 256; probability++)
        {
            int x = (probability - 1) / 2;
            for (int i = 0; i < 8; i++)
            {
                table[(probability * 8) + i] = (probability & 1) != 0
                    ? Vp9Tables.Pareto[(x * 8) + i]
                    : (byte)((Vp9Tables.Pareto[(x * 8) + i] + Vp9Tables.Pareto[((x + 1) * 8) + i]) >> 1);
            }
        }

        return table;
    }

    private static ushort[][] BuildNeighbours()
    {
        ushort[][] tables = new ushort[12][];
        for (int txSize = Tx4x4; txSize <= Tx32x32; txSize++)
        {
            for (int kind = 0; kind < (txSize == Tx32x32 ? 1 : 3); kind++)
            {
                ReadOnlySpan<short> scan = txSize switch
                {
                    Tx4x4 => kind == 1 ? Vp9Tables.RowScan4x4 : kind == 2 ? Vp9Tables.ColScan4x4 : Vp9Tables.DefaultScan4x4,
                    Tx8x8 => kind == 1 ? Vp9Tables.RowScan8x8 : kind == 2 ? Vp9Tables.ColScan8x8 : Vp9Tables.DefaultScan8x8,
                    Tx16x16 => kind == 1 ? Vp9Tables.RowScan16x16 : kind == 2 ? Vp9Tables.ColScan16x16 : Vp9Tables.DefaultScan16x16,
                    _ => Vp9Tables.DefaultScan32x32,
                };
                int n = 4 << txSize;
                ushort[] table = new ushort[2 * n * n];
                for (int c = 1; c < n * n; c++)
                {
                    int position = scan[c];
                    int i = position / n;
                    int j = position % n;
                    int above = position - n;
                    int left = position - 1;
                    (int first, int second) = i > 0 && j > 0
                        ? (kind == 2 ? (above, above) : kind == 1 ? (left, left) : (above, left))
                        : i > 0 ? (above, above) : (left, left);
                    table[2 * c] = (ushort)first;
                    table[(2 * c) + 1] = (ushort)second;
                }

                tables[(txSize * 3) + kind] = table;
            }
        }

        return tables;
    }
}
