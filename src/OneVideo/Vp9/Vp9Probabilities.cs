namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// One set of the adaptive probabilities, in one array. Each constant is the offset of a table. The tx size and skip
/// probabilities come first because load_probs2 copies them alone (VP9 specification 7.1.2).
/// </summary>
internal sealed class Vp9Probabilities
{
    public const int Tx = 0;                                // [4][2][3]
    public const int Skip = Tx + 24;                        // [3]
    public const int Coef = Skip + 3;                       // [4][2][2][6][6][3]
    public const int InterMode = Coef + 1728;               // [7][3]
    public const int InterpFilter = InterMode + 21;         // [4][2]
    public const int IsInter = InterpFilter + 8;            // [4]
    public const int CompMode = IsInter + 4;                // [5]
    public const int SingleRef = CompMode + 5;              // [5][2]
    public const int CompRef = SingleRef + 10;              // [5]
    public const int YMode = CompRef + 5;                   // [4][9]
    public const int UvMode = YMode + 36;                   // [10][9]
    public const int Partition = UvMode + 90;               // [16][3]
    public const int MvJoint = Partition + 48;              // [3]
    public const int MvSign = MvJoint + 3;                  // [2]
    public const int MvClass = MvSign + 2;                  // [2][10]
    public const int MvClass0Bit = MvClass + 20;            // [2]
    public const int MvBits = MvClass0Bit + 2;              // [2][10]
    public const int MvClass0Fraction = MvBits + 20;        // [2][2][3]
    public const int MvFraction = MvClass0Fraction + 12;    // [2][3]
    public const int MvClass0Hp = MvFraction + 6;           // [2]
    public const int MvHp = MvClass0Hp + 2;                 // [2]
    public const int Length = MvHp + 2;

    public byte[] Data { get; } = new byte[Length];

    public void Reset()
    {
        Set(Tx, Vp9Tables.DefaultTxProbs);
        Set(Skip, Vp9Tables.DefaultSkipProbs);
        Set(Coef, Vp9Tables.DefaultCoefProbs);
        Set(InterMode, Vp9Tables.DefaultInterModeProbs);
        Set(InterpFilter, Vp9Tables.DefaultInterpFilterProbs);
        Set(IsInter, Vp9Tables.DefaultIsInterProbs);
        Set(CompMode, Vp9Tables.DefaultCompModeProbs);
        Set(SingleRef, Vp9Tables.DefaultSingleRefProbs);
        Set(CompRef, Vp9Tables.DefaultCompRefProbs);
        Set(YMode, Vp9Tables.DefaultYModeProbs);
        Set(UvMode, Vp9Tables.DefaultUvModeProbs);
        Set(Partition, Vp9Tables.DefaultPartitionProbs);
        Set(MvJoint, Vp9Tables.DefaultMvJointProbs);
        Set(MvSign, Vp9Tables.DefaultMvSignProbs);
        Set(MvClass, Vp9Tables.DefaultMvClassProbs);
        Set(MvClass0Bit, Vp9Tables.DefaultMvClass0BitProbs);
        Set(MvBits, Vp9Tables.DefaultMvBitsProbs);
        Set(MvClass0Fraction, Vp9Tables.DefaultMvClass0FrProbs);
        Set(MvFraction, Vp9Tables.DefaultMvFrProbs);
        Set(MvClass0Hp, Vp9Tables.DefaultMvClass0HpProbs);
        Set(MvHp, Vp9Tables.DefaultMvHpProbs);
    }

    public void CopyFrom(Vp9Probabilities source) => source.Data.CopyTo(Data, 0);

    /// <summary>load_probs: every table but tx size and skip.</summary>
    public void Load(Vp9Probabilities source) => source.Data.AsSpan(Coef).CopyTo(Data.AsSpan(Coef));

    /// <summary>load_probs2: the tx size and skip tables.</summary>
    public void LoadTxAndSkip(Vp9Probabilities source) => source.Data.AsSpan(0, Coef).CopyTo(Data);

    private void Set(int offset, ReadOnlySpan<byte> table) => table.CopyTo(Data.AsSpan(offset));
}

/// <summary>How often each value was decoded (VP9 specification 8.3), in one array.</summary>
internal sealed class Vp9Counts
{
    public const int Tx = 0;                                // [4][2][4]
    public const int Skip = Tx + 32;                        // [3][2]
    public const int Token = Skip + 6;                      // [4][2][2][6][6][3]
    public const int MoreCoefs = Token + 1728;              // [4][2][2][6][6][2]
    public const int InterMode = MoreCoefs + 1152;          // [7][4]
    public const int InterpFilter = InterMode + 28;         // [4][3]
    public const int IsInter = InterpFilter + 12;           // [4][2]
    public const int CompMode = IsInter + 8;                // [5][2]
    public const int SingleRef = CompMode + 10;             // [5][2][2]
    public const int CompRef = SingleRef + 20;              // [5][2]
    public const int YMode = CompRef + 10;                  // [4][10]
    public const int UvMode = YMode + 40;                   // [10][10]
    public const int Partition = UvMode + 100;              // [16][4]
    public const int MvJoint = Partition + 64;              // [4]
    public const int MvSign = MvJoint + 4;                  // [2][2]
    public const int MvClass = MvSign + 4;                  // [2][11]
    public const int MvClass0Bit = MvClass + 22;            // [2][2]
    public const int MvBits = MvClass0Bit + 4;              // [2][10][2]
    public const int MvClass0Fraction = MvBits + 40;        // [2][2][4]
    public const int MvFraction = MvClass0Fraction + 16;    // [2][4]
    public const int MvClass0Hp = MvFraction + 8;           // [2][2]
    public const int MvHp = MvClass0Hp + 4;                 // [2][2]
    public const int Length = MvHp + 4;

    public int[] Data { get; } = new int[Length];

    public void Clear() => Array.Clear(Data);

    public void Add(Vp9Counts other)
    {
        for (int i = 0; i < Data.Length; i++)
        {
            Data[i] += other.Data[i];
        }
    }
}

/// <summary>The backward probability updates of VP9 specification 8.4.</summary>
internal static class Vp9Adaptation
{
    private const int CountSaturation = 20;
    private const int MaxUpdateFactor = 128;
    private const int CoefCountSaturation = 24;

    public static void AdaptCoefficients(Vp9Probabilities probabilities, Vp9Counts counts, int updateFactor)
    {
        byte[] p = probabilities.Data;
        int[] c = counts.Data;

        // Every [tx][plane][inter][band][context]; the unused contexts of band 0 have no counts and are never read.
        for (int n = 0; n < 4 * 2 * 2 * 6 * 6; n++)
        {
            int at = Vp9Probabilities.Coef + (n * 3);
            int token = Vp9Counts.Token + (n * 3);
            int more = Vp9Counts.MoreCoefs + (n * 2);
            p[at] = Merge(p[at], c[more], c[more + 1], CoefCountSaturation, updateFactor);
            p[at + 1] = Merge(p[at + 1], c[token], c[token + 1] + c[token + 2], CoefCountSaturation, updateFactor);
            p[at + 2] = Merge(p[at + 2], c[token + 1], c[token + 2], CoefCountSaturation, updateFactor);
        }
    }

    public static void AdaptModes(Vp9Probabilities probabilities, Vp9Counts counts, bool switchableFilter, bool selectTxMode, bool highPrecision)
    {
        byte[] p = probabilities.Data;
        int[] c = counts.Data;

        AdaptBooleans(p, c, Vp9Probabilities.IsInter, Vp9Counts.IsInter, 4);
        AdaptBooleans(p, c, Vp9Probabilities.CompMode, Vp9Counts.CompMode, 5);
        AdaptBooleans(p, c, Vp9Probabilities.CompRef, Vp9Counts.CompRef, 5);
        AdaptBooleans(p, c, Vp9Probabilities.SingleRef, Vp9Counts.SingleRef, 10);
        AdaptTrees(p, c, Vp9Constants.InterModeTree, Vp9Probabilities.InterMode, Vp9Counts.InterMode, 3, 4, 7);
        AdaptTrees(p, c, Vp9Constants.IntraModeTree, Vp9Probabilities.YMode, Vp9Counts.YMode, 9, 10, 4);
        AdaptTrees(p, c, Vp9Constants.IntraModeTree, Vp9Probabilities.UvMode, Vp9Counts.UvMode, 9, 10, 10);
        AdaptTrees(p, c, Vp9Constants.PartitionTree, Vp9Probabilities.Partition, Vp9Counts.Partition, 3, 4, 16);
        AdaptBooleans(p, c, Vp9Probabilities.Skip, Vp9Counts.Skip, 3);
        if (switchableFilter)
        {
            AdaptTrees(p, c, Vp9Constants.InterpFilterTree, Vp9Probabilities.InterpFilter, Vp9Counts.InterpFilter, 2, 3, 4);
        }

        if (selectTxMode)
        {
            for (int context = 0; context < 2; context++)
            {
                for (int size = Vp9Constants.Tx8x8; size <= Vp9Constants.Tx32x32; size++)
                {
                    ReadOnlySpan<sbyte> tree = size == Vp9Constants.Tx8x8 ? Vp9Constants.TxSize8Tree
                        : size == Vp9Constants.Tx16x16 ? Vp9Constants.TxSize16Tree : Vp9Constants.TxSize32Tree;
                    int row = (size * 2) + context;
                    AdaptTree(tree, 0, p.AsSpan(Vp9Probabilities.Tx + (row * 3), 3), c.AsSpan(Vp9Counts.Tx + (row * 4), 4));
                }
            }
        }

        AdaptTrees(p, c, Vp9Constants.MvJointTree, Vp9Probabilities.MvJoint, Vp9Counts.MvJoint, 3, 4, 1);
        AdaptBooleans(p, c, Vp9Probabilities.MvSign, Vp9Counts.MvSign, 2);
        AdaptTrees(p, c, Vp9Constants.MvClassTree, Vp9Probabilities.MvClass, Vp9Counts.MvClass, 10, 11, 2);
        AdaptBooleans(p, c, Vp9Probabilities.MvClass0Bit, Vp9Counts.MvClass0Bit, 2);
        AdaptBooleans(p, c, Vp9Probabilities.MvBits, Vp9Counts.MvBits, 20);
        AdaptTrees(p, c, Vp9Constants.MvFractionTree, Vp9Probabilities.MvClass0Fraction, Vp9Counts.MvClass0Fraction, 3, 4, 4);
        AdaptTrees(p, c, Vp9Constants.MvFractionTree, Vp9Probabilities.MvFraction, Vp9Counts.MvFraction, 3, 4, 2);
        if (highPrecision)
        {
            AdaptBooleans(p, c, Vp9Probabilities.MvClass0Hp, Vp9Counts.MvClass0Hp, 2);
            AdaptBooleans(p, c, Vp9Probabilities.MvHp, Vp9Counts.MvHp, 2);
        }
    }

    private static byte Merge(int probability, int zeros, int ones, int saturation, int maxUpdate)
    {
        long total = (long)zeros + ones;
        if (total == 0)
        {
            return (byte)probability;
        }

        int estimate = (int)Math.Clamp(((zeros * 256L) + (total >> 1)) / total, 1, 255);
        int factor = maxUpdate * (int)Math.Min(total, saturation) / saturation;
        return (byte)(((probability * (256 - factor)) + (estimate * factor) + 128) >> 8);
    }

    private static void AdaptBooleans(byte[] probabilities, int[] counts, int at, int countAt, int length)
    {
        for (int i = 0; i < length; i++)
        {
            probabilities[at + i] = Merge(probabilities[at + i], counts[countAt + (2 * i)], counts[countAt + (2 * i) + 1], CountSaturation, MaxUpdateFactor);
        }
    }

    private static void AdaptTrees(byte[] probabilities, int[] counts, ReadOnlySpan<sbyte> tree, int at, int countAt, int nodes, int values, int rows)
    {
        for (int row = 0; row < rows; row++)
        {
            AdaptTree(tree, 0, probabilities.AsSpan(at + (row * nodes), nodes), counts.AsSpan(countAt + (row * values), values));
        }
    }

    // merge_probs: returns how often the node was passed.
    private static int AdaptTree(ReadOnlySpan<sbyte> tree, int node, Span<byte> probabilities, ReadOnlySpan<int> counts)
    {
        int left = tree[node];
        int leftCount = left <= 0 ? counts[-left] : AdaptTree(tree, left, probabilities, counts);
        int right = tree[node + 1];
        int rightCount = right <= 0 ? counts[-right] : AdaptTree(tree, right, probabilities, counts);
        probabilities[node >> 1] = Merge(probabilities[node >> 1], leftCount, rightCount, CountSaturation, MaxUpdateFactor);
        return leftCount + rightCount;
    }
}
