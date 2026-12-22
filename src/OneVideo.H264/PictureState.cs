namespace RecursiveAI.OneVideo.H264;

/// <summary>What a macroblock is (mb_type and the flags that go with it).</summary>
[Flags]
internal enum MbFlags : ushort
{
    None = 0,
    Intra4x4 = 1,
    Intra8x8 = 2,
    Intra16x16 = 4,
    Pcm = 8,
    Inter = 16,
    Skip = 32,

    /// <summary>B_Skip or B_Direct_16x16.</summary>
    Direct = 64,
    Transform8x8 = 128,

    /// <summary>A field macroblock of an MBAFF frame or of a field picture.</summary>
    Field = 256,

    IntraNxN = Intra4x4 | Intra8x8,
    Intra = IntraNxN | Intra16x16 | Pcm,
}

/// <summary>What later macroblocks and the deblocking filter need to know about one macroblock.</summary>
internal struct MacroblockInfo
{
    /// <summary>Index of the slice that decoded it, -1 before it is decoded.</summary>
    public int Slice;

    public MbFlags Flags;

    /// <summary>coded_block_pattern: luma in bits 0 to 3, chroma (0, 1, 2) in bits 4 and 5.</summary>
    public byte Cbp;

    public byte Qp;

    /// <summary>One bit per 8x8 block predicted in direct mode.</summary>
    public byte Direct8x8;

    public byte ChromaMode;

    /// <summary>coded_block_flag of the luma (1), Cb (2) and Cr (4) DC blocks.</summary>
    public byte DcCoded;
}

internal readonly record struct SliceParameters(int DisableDeblocking, int AlphaOffset, int BetaOffset);

/// <summary>Per-macroblock state of the picture being decoded.</summary>
internal sealed class PictureState
{
    /// <summary>Non-zero coefficient counts per macroblock: 16 luma blocks in raster order, then 4 Cb and 4 Cr.</summary>
    public const int BlocksPerMb = 24;

    public int WidthInMbs;
    public int HeightInMbs;

    /// <summary>-1 for a frame, 0 or 1 for the top or bottom field of one.</summary>
    public int Parity;

    public bool Mbaff;

    /// <summary>
    /// The macroblock rows of the frame or field being decoded. <see cref="HeightInMbs"/> is that of the frame, and every
    /// array is indexed by a macroblock's place in the frame's grid, where a field takes every other row.
    /// </summary>
    public int Rows => Parity < 0 ? HeightInMbs : HeightInMbs / 2;

    public bool Holds(int address) => Parity < 0 || address / WidthInMbs % 2 == Parity;

    /// <summary>How many macroblocks, counted from the first without a gap, have been decoded.</summary>
    public int Decoded;

    /// <summary>How many macroblock rows, counted from the top, have been deblocked.</summary>
    public int DeblockedRows;
    public MacroblockInfo[] Info = [];
    public byte[] NonZero = [];

    /// <summary>Intra4x4PredMode (or Intra8x8PredMode) of each 4x4 block, raster order.</summary>
    public sbyte[] IntraModes = [];

    /// <summary>Per list, the two absolute motion vector differences of each 4x4 block, clipped; CABAC contexts use them.</summary>
    public readonly byte[][] Mvd = [[], []];

    public readonly List<SliceParameters> Slices = new(64);

    public void Reset(int widthInMbs, int heightInMbs, int parity, bool mbaff)
    {
        Parity = parity;
        Mbaff = mbaff;
        WidthInMbs = widthInMbs;
        HeightInMbs = heightInMbs;
        int count = widthInMbs * heightInMbs;
        if (Info.Length != count)
        {
            Info = new MacroblockInfo[count];
            NonZero = new byte[count * BlocksPerMb];
            IntraModes = new sbyte[count * 16];
            Mvd[0] = new byte[count * 32];
            Mvd[1] = new byte[count * 32];
        }

        for (int i = 0; i < count; i++)
        {
            Info[i].Slice = -1;
        }

        Slices.Clear();
        Decoded = 0;
        DeblockedRows = 0;
    }
}
