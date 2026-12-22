using System.Runtime.CompilerServices;

namespace RecursiveAI.OneVideo.Av1;

[InlineArray(16)]
internal struct Points16
{
    private byte _element;
}

[InlineArray(25)]
internal struct Coefficients25
{
    private byte _element;
}

/// <summary>The syntax elements of film_grain_params() (section 5.9.30), in the specification's names.</summary>
internal struct FilmGrainParams
{
    public bool ApplyGrain;
    public int GrainSeed;
    public bool UpdateGrain;
    public int NumYPoints;
    public Points16 PointYValue;
    public Points16 PointYScaling;
    public bool ChromaScalingFromLuma;
    public int NumCbPoints;
    public Points16 PointCbValue;
    public Points16 PointCbScaling;
    public int NumCrPoints;
    public Points16 PointCrValue;
    public Points16 PointCrScaling;
    public int GrainScalingMinus8;
    public int ArCoeffLag;
    public Coefficients25 ArCoeffsYPlus128;
    public Coefficients25 ArCoeffsCbPlus128;
    public Coefficients25 ArCoeffsCrPlus128;
    public int ArCoeffShiftMinus6;
    public int GrainScaleShift;
    public int CbMult;
    public int CbLumaMult;
    public int CbOffset;
    public int CrMult;
    public int CrLumaMult;
    public int CrOffset;
    public bool OverlapFlag;
    public bool ClipToRestrictedRange;
}

/// <summary>What uncompressed_header() (section 5.9) yields for the current frame.</summary>
internal sealed class FrameHeader
{
    public bool ShowExistingFrame;
    public int FrameToShowMapIdx;
    public int FrameType;
    public bool FrameIsIntra;
    public bool ShowFrame;
    public bool ShowableFrame;
    public bool ErrorResilientMode;
    public bool DisableCdfUpdate;
    public bool AllowScreenContentTools;
    public bool ForceIntegerMv;
    public int CurrentFrameId;
    public int OrderHint;
    public int PrimaryRefFrame;
    public bool AllowHighPrecisionMv;
    public bool UseRefFrameMvs;
    public bool AllowIntrabc;
    public int RefreshFrameFlags;
    public readonly int[] RefFrameIdx = new int[7];
    public readonly int[] OrderHints = new int[8];
    public readonly bool[] RefFrameSignBias = new bool[8];
    public int InterpolationFilter;
    public bool IsMotionModeSwitchable;
    public bool DisableFrameEndUpdateCdf;

    public int FrameWidth;
    public int FrameHeight;
    public int UpscaledWidth;
    public int RenderWidth;
    public int RenderHeight;
    public bool UseSuperres;
    public int SuperresDenom;
    public int MiCols;
    public int MiRows;

    // loop_filter_params()
    public readonly int[] LoopFilterLevel = new int[4];
    public int LoopFilterSharpness;
    public bool LoopFilterDeltaEnabled;
    public readonly sbyte[] LoopFilterRefDeltas = new sbyte[8];
    public readonly sbyte[] LoopFilterModeDeltas = new sbyte[2];

    // tile_info()
    public int TileCols;
    public int TileRows;
    public int TileColsLog2;
    public int TileRowsLog2;
    public readonly int[] MiColStarts = new int[65];
    public readonly int[] MiRowStarts = new int[65];
    public int ContextUpdateTileId;
    public int TileSizeBytes;

    // quantization_params()
    public int BaseQIdx;
    public int DeltaQYDc;
    public int DeltaQUDc;
    public int DeltaQUAc;
    public int DeltaQVDc;
    public int DeltaQVAc;
    public bool UsingQmatrix;
    public int QmY;
    public int QmU;
    public int QmV;

    // segmentation_params(); the features are indexed by segment * 8 + feature.
    public bool SegmentationEnabled;
    public bool SegmentationUpdateMap;
    public bool SegmentationTemporalUpdate;
    public readonly bool[] FeatureEnabled = new bool[64];
    public readonly short[] FeatureData = new short[64];
    public bool SegIdPreSkip;
    public int LastActiveSegId;

    public bool DeltaQPresent;
    public int DeltaQRes;
    public bool DeltaLfPresent;
    public int DeltaLfRes;
    public bool DeltaLfMulti;

    public readonly bool[] LosslessArray = new bool[8];
    public readonly int[] SegQmLevel = new int[3 * 8];
    public bool CodedLossless;
    public bool AllLossless;

    // cdef_params()
    public int CdefDamping;
    public int CdefBits;
    public readonly int[] CdefYPriStrength = new int[8];
    public readonly int[] CdefYSecStrength = new int[8];
    public readonly int[] CdefUvPriStrength = new int[8];
    public readonly int[] CdefUvSecStrength = new int[8];

    // lr_params()
    public readonly int[] FrameRestorationType = new int[3];
    public readonly int[] LoopRestorationSize = new int[3];
    public bool UsesLr;

    public int TxMode;
    public bool ReferenceSelect;
    public bool SkipModePresent;
    public int SkipModeFrame0;
    public int SkipModeFrame1;
    public bool AllowWarpedMotion;
    public bool ReducedTxSet;

    // global_motion_params()
    public readonly int[] GmType = new int[8];
    public readonly int[] GmParams = new int[8 * 6];
    public readonly int[] PrevGmParams = new int[8 * 6];

    public FilmGrainParams FilmGrain;

    public void CopyFrom(FrameHeader source)
    {
        ShowExistingFrame = source.ShowExistingFrame;
        FrameToShowMapIdx = source.FrameToShowMapIdx;
        FrameType = source.FrameType;
        FrameIsIntra = source.FrameIsIntra;
        ShowFrame = source.ShowFrame;
        ShowableFrame = source.ShowableFrame;
        ErrorResilientMode = source.ErrorResilientMode;
        DisableCdfUpdate = source.DisableCdfUpdate;
        AllowScreenContentTools = source.AllowScreenContentTools;
        ForceIntegerMv = source.ForceIntegerMv;
        CurrentFrameId = source.CurrentFrameId;
        OrderHint = source.OrderHint;
        PrimaryRefFrame = source.PrimaryRefFrame;
        AllowHighPrecisionMv = source.AllowHighPrecisionMv;
        UseRefFrameMvs = source.UseRefFrameMvs;
        AllowIntrabc = source.AllowIntrabc;
        RefreshFrameFlags = source.RefreshFrameFlags;
        source.RefFrameIdx.CopyTo(RefFrameIdx, 0);
        source.OrderHints.CopyTo(OrderHints, 0);
        source.RefFrameSignBias.CopyTo(RefFrameSignBias, 0);
        InterpolationFilter = source.InterpolationFilter;
        IsMotionModeSwitchable = source.IsMotionModeSwitchable;
        DisableFrameEndUpdateCdf = source.DisableFrameEndUpdateCdf;
        FrameWidth = source.FrameWidth;
        FrameHeight = source.FrameHeight;
        UpscaledWidth = source.UpscaledWidth;
        RenderWidth = source.RenderWidth;
        RenderHeight = source.RenderHeight;
        UseSuperres = source.UseSuperres;
        SuperresDenom = source.SuperresDenom;
        MiCols = source.MiCols;
        MiRows = source.MiRows;
        source.LoopFilterLevel.CopyTo(LoopFilterLevel, 0);
        LoopFilterSharpness = source.LoopFilterSharpness;
        LoopFilterDeltaEnabled = source.LoopFilterDeltaEnabled;
        source.LoopFilterRefDeltas.CopyTo(LoopFilterRefDeltas, 0);
        source.LoopFilterModeDeltas.CopyTo(LoopFilterModeDeltas, 0);
        TileCols = source.TileCols;
        TileRows = source.TileRows;
        TileColsLog2 = source.TileColsLog2;
        TileRowsLog2 = source.TileRowsLog2;
        source.MiColStarts.CopyTo(MiColStarts, 0);
        source.MiRowStarts.CopyTo(MiRowStarts, 0);
        ContextUpdateTileId = source.ContextUpdateTileId;
        TileSizeBytes = source.TileSizeBytes;
        BaseQIdx = source.BaseQIdx;
        DeltaQYDc = source.DeltaQYDc;
        DeltaQUDc = source.DeltaQUDc;
        DeltaQUAc = source.DeltaQUAc;
        DeltaQVDc = source.DeltaQVDc;
        DeltaQVAc = source.DeltaQVAc;
        UsingQmatrix = source.UsingQmatrix;
        QmY = source.QmY;
        QmU = source.QmU;
        QmV = source.QmV;
        SegmentationEnabled = source.SegmentationEnabled;
        SegmentationUpdateMap = source.SegmentationUpdateMap;
        SegmentationTemporalUpdate = source.SegmentationTemporalUpdate;
        source.FeatureEnabled.CopyTo(FeatureEnabled, 0);
        source.FeatureData.CopyTo(FeatureData, 0);
        SegIdPreSkip = source.SegIdPreSkip;
        LastActiveSegId = source.LastActiveSegId;
        DeltaQPresent = source.DeltaQPresent;
        DeltaQRes = source.DeltaQRes;
        DeltaLfPresent = source.DeltaLfPresent;
        DeltaLfRes = source.DeltaLfRes;
        DeltaLfMulti = source.DeltaLfMulti;
        source.LosslessArray.CopyTo(LosslessArray, 0);
        source.SegQmLevel.CopyTo(SegQmLevel, 0);
        CodedLossless = source.CodedLossless;
        AllLossless = source.AllLossless;
        CdefDamping = source.CdefDamping;
        CdefBits = source.CdefBits;
        source.CdefYPriStrength.CopyTo(CdefYPriStrength, 0);
        source.CdefYSecStrength.CopyTo(CdefYSecStrength, 0);
        source.CdefUvPriStrength.CopyTo(CdefUvPriStrength, 0);
        source.CdefUvSecStrength.CopyTo(CdefUvSecStrength, 0);
        source.FrameRestorationType.CopyTo(FrameRestorationType, 0);
        source.LoopRestorationSize.CopyTo(LoopRestorationSize, 0);
        UsesLr = source.UsesLr;
        TxMode = source.TxMode;
        ReferenceSelect = source.ReferenceSelect;
        SkipModePresent = source.SkipModePresent;
        SkipModeFrame0 = source.SkipModeFrame0;
        SkipModeFrame1 = source.SkipModeFrame1;
        AllowWarpedMotion = source.AllowWarpedMotion;
        ReducedTxSet = source.ReducedTxSet;
        source.GmType.CopyTo(GmType, 0);
        source.GmParams.CopyTo(GmParams, 0);
        source.PrevGmParams.CopyTo(PrevGmParams, 0);
        FilmGrain = source.FilmGrain;
    }

    public bool SegFeatureActive(int segment, int feature) => SegmentationEnabled && FeatureEnabled[(segment * 8) + feature];

    public int GetQIndex(bool ignoreDeltaQ, int segment, int currentQIndex)
    {
        if (SegFeatureActive(segment, 0))
        {
            int data = FeatureData[segment * 8];
            int q = BaseQIdx + data;
            if (!ignoreDeltaQ && DeltaQPresent)
            {
                q = currentQIndex + data;
            }

            return Math.Clamp(q, 0, 255);
        }

        return !ignoreDeltaQ && DeltaQPresent ? currentQIndex : BaseQIdx;
    }
}
