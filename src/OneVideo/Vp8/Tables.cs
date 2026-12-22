namespace RecursiveAI.OneVideo.Vp8;

/// <summary>Constant tables of RFC 6386.</summary>
internal static partial class Tables
{
    // Section 14.1
    public static ReadOnlySpan<short> DcQuantizer =>
    [
        4, 5, 6, 7, 8, 9, 10, 10, 11, 12, 13, 14, 15, 16, 17, 17, 18, 19, 20, 20, 21, 21, 22, 22, 23, 23, 24, 25, 25, 26, 27, 28,
        29, 30, 31, 32, 33, 34, 35, 36, 37, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58,
        59, 60, 61, 62, 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 76, 77, 78, 79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89,
        91, 93, 95, 96, 98, 100, 101, 102, 104, 106, 108, 110, 112, 114, 116, 118, 122, 124, 126, 128, 130, 132, 134, 136, 138, 140, 143, 145, 148, 151, 154, 157,
    ];

    public static ReadOnlySpan<short> AcQuantizer =>
    [
        4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35,
        36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 60, 62, 64, 66, 68, 70, 72, 74, 76,
        78, 80, 82, 84, 86, 88, 90, 92, 94, 96, 98, 100, 102, 104, 106, 108, 110, 112, 114, 116, 119, 122, 125, 128, 131, 134, 137, 140, 143, 146, 149, 152,
        155, 158, 161, 164, 167, 170, 173, 177, 181, 185, 189, 193, 197, 201, 205, 209, 213, 217, 221, 225, 229, 234, 239, 245, 249, 254, 259, 264, 269, 274, 279, 284,
    ];

    // Section 13
    public static ReadOnlySpan<byte> ZigZag => [0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15];

    public static ReadOnlySpan<byte> CoefficientBands => [0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7];

    public static ReadOnlySpan<byte> Category3 => [173, 148, 140];

    public static ReadOnlySpan<byte> Category4 => [176, 155, 140, 135];

    public static ReadOnlySpan<byte> Category5 => [180, 157, 141, 134, 130];

    public static ReadOnlySpan<byte> Category6 => [254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129];

    // Sections 11 and 16.1
    public static ReadOnlySpan<byte> InterBModeProbabilities => [120, 90, 79, 133, 87, 85, 80, 111, 151];

    public static ReadOnlySpan<byte> DefaultYModeProbabilities => [112, 86, 140, 37];

    public static ReadOnlySpan<byte> KeyFrameUvModeProbabilities => [142, 114, 183];

    public static ReadOnlySpan<byte> DefaultUvModeProbabilities => [162, 101, 204];

    // Section 16.3: [count][node]
    public static ReadOnlySpan<byte> ModeContexts =>
    [
        7, 1, 1, 143,
        14, 18, 14, 107,
        135, 64, 57, 68,
        60, 56, 128, 65,
        159, 134, 128, 34,
        234, 188, 128, 28,
    ];

    // Section 16.4: [context][node]
    public static ReadOnlySpan<byte> SubMotionVectorProbabilities =>
    [
        147, 136, 18,
        106, 145, 1,
        179, 121, 1,
        223, 1, 34,
        208, 1, 1,
    ];

    /// <summary>The partition of each subblock, for top-bottom, left-right and quarters (section 16.4).</summary>
    public static ReadOnlySpan<byte> SplitPartitions =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1,
        0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1, 0, 0, 1, 1,
        0, 0, 1, 1, 0, 0, 1, 1, 2, 2, 3, 3, 2, 2, 3, 3,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
    ];

    // Section 17.2: [component][position]
    public static ReadOnlySpan<byte> MotionVectorUpdateProbabilities =>
    [
        237, 246, 253, 253, 254, 254, 254, 254, 254, 254, 254, 254, 254, 254, 250, 250, 252, 254, 254,
        231, 243, 245, 253, 254, 254, 254, 254, 254, 254, 254, 254, 254, 254, 251, 251, 254, 254, 254,
    ];

    public static ReadOnlySpan<byte> DefaultMotionVectorProbabilities =>
    [
        162, 128, 225, 146, 172, 147, 214, 39, 156, 128, 129, 132, 75, 145, 178, 206, 239, 254, 254,
        164, 128, 204, 170, 119, 235, 140, 230, 228, 128, 130, 130, 74, 148, 180, 203, 236, 254, 254,
    ];

    // Section 18.3: [eighths][tap]
    public static ReadOnlySpan<short> SixTapFilters =>
    [
        0, 0, 128, 0, 0, 0,
        0, -6, 123, 12, -1, 0,
        2, -11, 108, 36, -8, 1,
        0, -9, 93, 50, -6, 0,
        3, -16, 77, 77, -16, 3,
        0, -6, 50, 93, -9, 0,
        1, -8, 36, 108, -11, 2,
        0, -1, 12, 123, -6, 0,
    ];
}
