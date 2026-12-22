namespace RecursiveAI.OneVideo.Vp9;

/// <summary>Constants of the VP9 specification, section 3, and the decode trees of section 9.3.</summary>
internal static class Vp9Constants
{
    public const int BitDepth = 8;
    public const int Block8x8 = 3;
    public const int Block16x16 = 6;
    public const int Block64x64 = 12;

    public const int Tx4x4 = 0;
    public const int Tx8x8 = 1;
    public const int Tx16x16 = 2;
    public const int Tx32x32 = 3;
    public const int TxModeSelect = 4;

    public const int DctDct = 0;
    public const int AdstDct = 1;
    public const int DctAdst = 2;

    public const int PartitionNone = 0;
    public const int PartitionHorizontal = 1;
    public const int PartitionVertical = 2;
    public const int PartitionSplit = 3;

    public const int DcPred = 0;
    public const int VPred = 1;
    public const int HPred = 2;
    public const int D45Pred = 3;
    public const int D135Pred = 4;
    public const int D117Pred = 5;
    public const int D153Pred = 6;
    public const int D207Pred = 7;
    public const int D63Pred = 8;
    public const int TmPred = 9;
    public const int NearestMv = 10;
    public const int NearMv = 11;
    public const int ZeroMv = 12;
    public const int NewMv = 13;

    public const int NoFrame = -1;
    public const int IntraFrame = 0;
    public const int LastFrame = 1;
    public const int GoldenFrame = 2;
    public const int AltRefFrame = 3;

    public const int SingleReference = 0;
    public const int CompoundReference = 1;
    public const int ReferenceModeSelect = 2;

    public const int SwitchableFilter = 4;

    public const int SegLevelAltQ = 0;
    public const int SegLevelAltLoopFilter = 1;
    public const int SegLevelReferenceFrame = 2;
    public const int SegLevelSkip = 3;

    public const int MaxSegments = 8;
    public const int ReferenceSlots = 8;
    public const int MaxLoopFilter = 63;

    public static ReadOnlySpan<sbyte> PartitionTree => [0, 2, -1, 4, -2, -3];

    public static ReadOnlySpan<sbyte> IntraModeTree =>
    [
        -DcPred, 2, -TmPred, 4, -VPred, 6, 8, 12, -HPred, 10, -D135Pred, -D117Pred, -D45Pred, 14, -D63Pred, 16, -D153Pred, -D207Pred,
    ];

    public static ReadOnlySpan<sbyte> SegmentTree => [2, 4, 6, 8, 10, 12, 0, -1, -2, -3, -4, -5, -6, -7];

    public static ReadOnlySpan<sbyte> BinaryTree => [0, -1];

    public static ReadOnlySpan<sbyte> TxSize8Tree => [0, -1];

    public static ReadOnlySpan<sbyte> TxSize16Tree => [0, 2, -1, -2];

    public static ReadOnlySpan<sbyte> TxSize32Tree => [0, 2, -1, 4, -2, -3];

    // Values are inter_mode: the mode less NearestMv.
    public static ReadOnlySpan<sbyte> InterModeTree => [-2, 2, 0, 4, -1, -3];

    public static ReadOnlySpan<sbyte> InterpFilterTree => [0, 2, -1, -2];

    public static ReadOnlySpan<sbyte> MvJointTree => [0, 2, -1, 4, -2, -3];

    public static ReadOnlySpan<sbyte> MvClassTree => [0, 2, -1, 4, 6, 8, -2, -3, 10, 12, -4, -5, -6, 14, 16, 18, -7, -8, -9, -10];

    public static ReadOnlySpan<sbyte> MvFractionTree => [0, 2, -1, 4, -2, -3];

    /// <summary>The part of the token tree below the two directly coded probabilities (9.3.1), with TWO_TOKEN at the root.</summary>
    public static ReadOnlySpan<sbyte> HighTokenTree => [2, 6, -2, 4, -3, -4, 8, 10, -5, -6, 12, 14, -7, -8, -9, -10];
}
