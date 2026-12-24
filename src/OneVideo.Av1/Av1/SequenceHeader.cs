namespace RecursiveAI.OneVideo.Av1;

/// <summary>The fields of a sequence_header_obu() that decoding uses (section 5.5).</summary>
internal sealed class SequenceHeader
{
    public int SeqProfile;
    public bool StillPicture;
    public bool ReducedStillPictureHeader;
    public int SeqLevelIdx;
    public bool DecoderModelInfoPresent;
    public bool EqualPictureInterval;
    public int BufferRemovalTimeLength;
    public int FramePresentationTimeLength;
    public int OperatingPointsCnt;
    public readonly int[] OperatingPointIdc = new int[32];
    public readonly bool[] DecoderModelPresentForOp = new bool[32];
    public int FrameWidthBits;
    public int FrameHeightBits;
    public int MaxFrameWidth;
    public int MaxFrameHeight;
    public bool FrameIdNumbersPresent;
    public int DeltaFrameIdLength;
    public int AdditionalFrameIdLength;
    public bool Use128x128Superblock;
    public bool EnableFilterIntra;
    public bool EnableIntraEdgeFilter;
    public bool EnableInterIntraCompound;
    public bool EnableMaskedCompound;
    public bool EnableWarpedMotion;
    public bool EnableDualFilter;
    public bool EnableOrderHint;
    public bool EnableJntComp;
    public bool EnableRefFrameMvs;
    public int SeqForceScreenContentTools;
    public int SeqForceIntegerMv;
    public int OrderHintBits;
    public bool EnableSuperres;
    public bool EnableCdef;
    public bool EnableRestoration;
    public bool FilmGrainParamsPresent;

    // color_config()
    public int BitDepth;
    public bool MonoChrome;
    public int ColorPrimaries;
    public int TransferCharacteristics;
    public int MatrixCoefficients;
    public bool ColorRange;
    public int SubsamplingX;
    public int SubsamplingY;
    public int ChromaSamplePosition;
    public bool SeparateUvDeltaQ;

    public int NumPlanes => MonoChrome ? 1 : 3;

    public VideoColorDescription ColorDescription => new(
        (ColorPrimaries)ColorPrimaries,
        (TransferCharacteristics)TransferCharacteristics,
        (MatrixCoefficients)MatrixCoefficients,
        ColorRange,
        ChromaSamplePosition switch { 1 => ChromaLocation.Left, 2 => ChromaLocation.TopLeft, _ => ChromaLocation.Unspecified });

    public static SequenceHeader Parse(ReadOnlySpan<byte> data)
    {
        SequenceHeader s = new();
        BitReader r = new(data);
        s.SeqProfile = (int)r.ReadBits(3);
        if (s.SeqProfile > 2)
        {
            throw new UnsupportedVideoException("AV1 reserved profile");
        }

        s.StillPicture = r.ReadBit();
        s.ReducedStillPictureHeader = r.ReadBit();
        if (s.ReducedStillPictureHeader)
        {
            s.OperatingPointsCnt = 1;
            s.SeqLevelIdx = (int)r.ReadBits(5);
        }
        else
        {
            int bufferDelayLength = 0;
            if (r.ReadBit())
            {
                // timing_info()
                r.SkipBits(64);
                s.EqualPictureInterval = r.ReadBit();
                if (s.EqualPictureInterval)
                {
                    SkipUvlc(ref r);
                }

                s.DecoderModelInfoPresent = r.ReadBit();
                if (s.DecoderModelInfoPresent)
                {
                    bufferDelayLength = (int)r.ReadBits(5) + 1;
                    r.SkipBits(32);
                    s.BufferRemovalTimeLength = (int)r.ReadBits(5) + 1;
                    s.FramePresentationTimeLength = (int)r.ReadBits(5) + 1;
                }
            }

            bool initialDisplayDelayPresent = r.ReadBit();
            s.OperatingPointsCnt = (int)r.ReadBits(5) + 1;
            for (int i = 0; i < s.OperatingPointsCnt; i++)
            {
                s.OperatingPointIdc[i] = (int)r.ReadBits(12);
                int level = (int)r.ReadBits(5);
                if (i == 0)
                {
                    s.SeqLevelIdx = level;
                }

                if (level > 7)
                {
                    r.SkipBits(1);
                }

                if (s.DecoderModelInfoPresent)
                {
                    s.DecoderModelPresentForOp[i] = r.ReadBit();
                    if (s.DecoderModelPresentForOp[i])
                    {
                        r.SkipBits((2 * bufferDelayLength) + 1);
                    }
                }

                if (initialDisplayDelayPresent && r.ReadBit())
                {
                    r.SkipBits(4);
                }
            }
        }

        s.FrameWidthBits = (int)r.ReadBits(4) + 1;
        s.FrameHeightBits = (int)r.ReadBits(4) + 1;
        s.MaxFrameWidth = (int)r.ReadBits(s.FrameWidthBits) + 1;
        s.MaxFrameHeight = (int)r.ReadBits(s.FrameHeightBits) + 1;
        s.FrameIdNumbersPresent = !s.ReducedStillPictureHeader && r.ReadBit();
        if (s.FrameIdNumbersPresent)
        {
            s.DeltaFrameIdLength = (int)r.ReadBits(4) + 2;
            s.AdditionalFrameIdLength = (int)r.ReadBits(3) + 1;
        }

        s.Use128x128Superblock = r.ReadBit();
        s.EnableFilterIntra = r.ReadBit();
        s.EnableIntraEdgeFilter = r.ReadBit();
        s.SeqForceScreenContentTools = 2;
        s.SeqForceIntegerMv = 2;
        if (!s.ReducedStillPictureHeader)
        {
            s.EnableInterIntraCompound = r.ReadBit();
            s.EnableMaskedCompound = r.ReadBit();
            s.EnableWarpedMotion = r.ReadBit();
            s.EnableDualFilter = r.ReadBit();
            s.EnableOrderHint = r.ReadBit();
            if (s.EnableOrderHint)
            {
                s.EnableJntComp = r.ReadBit();
                s.EnableRefFrameMvs = r.ReadBit();
            }

            if (!r.ReadBit())
            {
                s.SeqForceScreenContentTools = (int)r.ReadBits(1);
            }

            if (s.SeqForceScreenContentTools > 0 && !r.ReadBit())
            {
                s.SeqForceIntegerMv = (int)r.ReadBits(1);
            }

            if (s.EnableOrderHint)
            {
                s.OrderHintBits = (int)r.ReadBits(3) + 1;
            }
        }

        s.EnableSuperres = r.ReadBit();
        s.EnableCdef = r.ReadBit();
        s.EnableRestoration = r.ReadBit();

        // color_config()
        bool highBitDepth = r.ReadBit();
        if (s.SeqProfile == 2 && highBitDepth && r.ReadBit())
        {
            throw new UnsupportedVideoException("AV1 12-bit");
        }

        s.BitDepth = highBitDepth ? 10 : 8;
        s.MonoChrome = s.SeqProfile != 1 && r.ReadBit();
        s.ColorPrimaries = s.TransferCharacteristics = s.MatrixCoefficients = 2;
        if (r.ReadBit())
        {
            s.ColorPrimaries = (int)r.ReadBits(8);
            s.TransferCharacteristics = (int)r.ReadBits(8);
            s.MatrixCoefficients = (int)r.ReadBits(8);
        }

        // Main profile is 4:2:0 or monochrome, High profile 4:4:4, and Professional profile at 8 and 10 bits 4:2:2 or
        // monochrome. Monochrome counts as subsampled both ways.
        s.SubsamplingX = s.SeqProfile == 1 ? 0 : 1;
        s.SubsamplingY = s.SeqProfile == 0 || s.MonoChrome ? 1 : 0;
        if (s.MonoChrome)
        {
            s.ColorRange = r.ReadBit();
        }
        else
        {
            // sRGB stored as G, B and R planes: full range, and nothing about it is coded.
            if (s.ColorPrimaries == 1 && s.TransferCharacteristics == 13 && s.MatrixCoefficients == 0)
            {
                if (s.SeqProfile != 1)
                {
                    throw new VideoDataException("Only AV1 High profile can carry 4:4:4 RGB at 8 or 10 bits.");
                }

                s.ColorRange = true;
            }
            else
            {
                s.ColorRange = r.ReadBit();
                if (s.SeqProfile == 0)
                {
                    s.ChromaSamplePosition = (int)r.ReadBits(2);
                }
            }

            s.SeparateUvDeltaQ = r.ReadBit();
        }

        s.FilmGrainParamsPresent = r.ReadBit();
        return s;
    }

    private static void SkipUvlc(ref BitReader r)
    {
        int zeros = 0;
        while (!r.ReadBit())
        {
            zeros++;
            if (zeros >= 32)
            {
                return;
            }
        }

        r.SkipBits(zeros);
    }
}
