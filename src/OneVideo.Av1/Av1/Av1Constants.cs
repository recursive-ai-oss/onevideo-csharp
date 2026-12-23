namespace RecursiveAI.OneVideo.Av1;

// Names and values from the AV1 Bitstream and Decoding Process Specification.
internal static class Av1Constants
{
    public const int RefsPerFrame = 7;
    public const int TotalRefsPerFrame = 8;
    public const int NumRefFrames = 8;
    public const int PrimaryRefNone = 7;
    public const int MaxSegments = 8;
    public const int SegLvlMax = 8;
    public const int FrameLfCount = 4;
    public const int MaxLoopFilter = 63;

    // Reference frame types.
    public const int None = -1;
    public const int IntraFrame = 0;
    public const int LastFrame = 1;
    public const int Last2Frame = 2;
    public const int Last3Frame = 3;
    public const int GoldenFrame = 4;
    public const int BwdRefFrame = 5;
    public const int AltRef2Frame = 6;
    public const int AltRefFrame = 7;

    // Frame types.
    public const int KeyFrame = 0;
    public const int InterFrame = 1;
    public const int IntraOnlyFrame = 2;
    public const int SwitchFrame = 3;

    // Block sizes used by name.
    public const int Block4x4 = 0;
    public const int Block8x8 = 3;
    public const int Block32x32 = 9;
    public const int Block64x64 = 12;
    public const int Block128x128 = 15;

    // Transform sizes used by name.
    public const int Tx4x4 = 0;
    public const int Tx8x8 = 1;
    public const int Tx16x16 = 2;
    public const int Tx32x32 = 3;
    public const int Tx64x64 = 4;
    public const int Tx16x32 = 9;
    public const int Tx32x16 = 10;
    public const int Tx32x64 = 11;
    public const int Tx64x32 = 12;
    public const int Tx16x64 = 17;
    public const int Tx64x16 = 18;

    public const int OnlyTx4x4 = 0;
    public const int TxModeLargest = 1;
    public const int TxModeSelect = 2;

    // Intra modes.
    public const int DcPred = 0;
    public const int VPred = 1;
    public const int HPred = 2;
    public const int D67Pred = 8;
    public const int SmoothPred = 9;
    public const int SmoothVPred = 10;
    public const int SmoothHPred = 11;
    public const int PaethPred = 12;
    public const int UvCflPred = 13;

    // Inter modes.
    public const int NearestMv = 13;
    public const int NearMv = 14;
    public const int GlobalMv = 15;
    public const int NewMv = 16;
    public const int NearestNearestMv = 17;
    public const int NearNearMv = 18;
    public const int NearestNewMv = 19;
    public const int NewNearestMv = 20;
    public const int NearNewMv = 21;
    public const int NewNearMv = 22;
    public const int GlobalGlobalMv = 23;
    public const int NewNewMv = 24;

    // Transform types.
    public const int DctDct = 0;
    public const int AdstDct = 1;
    public const int DctAdst = 2;
    public const int AdstAdst = 3;
    public const int FlipAdstDct = 4;
    public const int DctFlipAdst = 5;
    public const int FlipAdstFlipAdst = 6;
    public const int AdstFlipAdst = 7;
    public const int FlipAdstAdst = 8;
    public const int IdTx = 9;
    public const int VDct = 10;
    public const int HDct = 11;
    public const int VAdst = 12;
    public const int HAdst = 13;
    public const int VFlipAdst = 14;
    public const int HFlipAdst = 15;

    public const int RestoreNone = 0;
    public const int RestoreWiener = 1;
    public const int RestoreSgrproj = 2;
    public const int RestoreSwitchable = 3;

    // Interpolation filters.
    public const int EightTap = 0;
    public const int EightTapSmooth = 1;
    public const int EightTapSharp = 2;
    public const int Bilinear = 3;
    public const int Switchable = 4;

    // Motion modes, global motion types, compound types.
    public const int Simple = 0;
    public const int Obmc = 1;
    public const int LocalWarp = 2;
    public const int Identity = 0;
    public const int Translation = 1;
    public const int RotZoom = 2;
    public const int Affine = 3;
    public const int CompoundWedge = 0;
    public const int CompoundDiffWtd = 1;
    public const int CompoundAverage = 2;
    public const int CompoundIntra = 3;
    public const int CompoundDistance = 4;

    public const int WarpedModelPrecBits = 16;
}
