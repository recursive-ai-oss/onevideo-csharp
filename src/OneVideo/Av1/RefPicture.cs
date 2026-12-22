namespace RecursiveAI.OneVideo.Av1;

/// <summary>
/// Everything the reference frame update process (section 7.20) saves about one decoded frame. One instance is shared by the
/// slots the frame refreshed and is recycled when none holds it.
/// </summary>
internal sealed class RefPicture
{
    public int Holders;
    public VideoFrame? Frame;
    public bool IsCorrupt;
    public int FrameType;
    public bool ShowableFrame;
    public int CurrentFrameId;
    public int UpscaledWidth;
    public int FrameWidth;
    public int FrameHeight;
    public int RenderWidth;
    public int RenderHeight;
    public int MiCols;
    public int MiRows;
    public int BitDepth;
    public bool MonoChrome;
    public int OrderHint;
    public readonly int[] SavedOrderHints = new int[8];
    public readonly int[] GmParams = new int[8 * 6];
    public readonly sbyte[] LoopFilterRefDeltas = new sbyte[8];
    public readonly sbyte[] LoopFilterModeDeltas = new sbyte[2];
    public readonly bool[] FeatureEnabled = new bool[64];
    public readonly short[] FeatureData = new short[64];
    public FilmGrainParams FilmGrain;
    public readonly ushort[] Cdfs = new ushort[Av1Cdf.Length];

    // Per 4x4 block, row by row, MiCols wide.
    public sbyte[] MfRefFrames = [];
    public Mv[] MfMvs = [];
    public byte[] SegmentIds = [];

    public void Size(int miCols, int miRows)
    {
        MiCols = miCols;
        MiRows = miRows;
        int count = miCols * miRows;
        if (SegmentIds.Length < count)
        {
            MfRefFrames = new sbyte[count];
            MfMvs = new Mv[count];
            SegmentIds = new byte[count];
        }
    }
}

/// <summary>A motion vector: row and column, in eighths of a luma sample.</summary>
internal record struct Mv(short Row, short Col)
{
    public static Mv From(int row, int col) => new((short)row, (short)col);
}
