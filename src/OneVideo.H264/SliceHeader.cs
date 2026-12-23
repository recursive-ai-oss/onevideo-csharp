namespace RecursiveAI.OneVideo.H264;

internal enum SliceType
{
    P = 0,
    B = 1,
    I = 2,
}

internal struct RefModification
{
    public int Idc;
    public uint Value;
}

internal struct MarkingOperation
{
    public int Op;
    public int DifferenceOfPicNumsMinus1;
    public int LongTermPicNum;
    public int LongTermFrameIdx;
    public int MaxLongTermFrameIdxPlus1;
}

/// <summary>slice_header() (clause 7.3.3). One instance is reused for every slice.</summary>
internal sealed class SliceHeader
{
    public const int MaxOperations = 67;

    public int NalType;
    public int NalRefIdc;
    public int FirstMb;
    public SliceType Type;
    public int PpsId;
    public int FrameNum;
    public int IdrPicId;
    public bool FieldPic;
    public bool BottomField;
    public int PocLsb;
    public int DeltaPocBottom;
    public int DeltaPoc0;
    public int DeltaPoc1;
    public int RedundantPicCount;
    public bool DirectSpatial;
    public int NumRefIdxL0;
    public int NumRefIdxL1;
    public readonly RefModification[][] Modifications = [new RefModification[MaxOperations], new RefModification[MaxOperations]];
    public readonly int[] ModificationCount = new int[2];

    // pred_weight_table(): [list][refIdx][component], and whether any explicit weights apply.
    public int LumaLog2Denom;
    public int ChromaLog2Denom;
    public readonly short[] Weights = new short[2 * 32 * 3];
    public readonly short[] Offsets = new short[2 * 32 * 3];

    public bool NoOutputOfPriorPics;
    public bool LongTermReference;
    public bool AdaptiveMarking;
    public readonly MarkingOperation[] Markings = new MarkingOperation[MaxOperations];
    public int MarkingCount;

    public int CabacInitIdc;
    public int Qp;
    public int DisableDeblocking;
    public int AlphaOffset;
    public int BetaOffset;

    /// <summary>Makes this a copy of <paramref name="other"/> in everything a later slice or the marking compares or reads.</summary>
    public void CopyFrom(SliceHeader other)
    {
        NalType = other.NalType;
        NalRefIdc = other.NalRefIdc;
        Type = other.Type;
        PpsId = other.PpsId;
        FrameNum = other.FrameNum;
        IdrPicId = other.IdrPicId;
        FieldPic = other.FieldPic;
        BottomField = other.BottomField;
        PocLsb = other.PocLsb;
        DeltaPocBottom = other.DeltaPocBottom;
        DeltaPoc0 = other.DeltaPoc0;
        DeltaPoc1 = other.DeltaPoc1;
        NoOutputOfPriorPics = other.NoOutputOfPriorPics;
        LongTermReference = other.LongTermReference;
        AdaptiveMarking = other.AdaptiveMarking;
        MarkingCount = other.MarkingCount;
        other.Markings.AsSpan(0, other.MarkingCount).CopyTo(Markings);
    }

    public bool IsIdr => NalType == 5;

    public bool HasMmco5
    {
        get
        {
            for (int i = 0; i < MarkingCount; i++)
            {
                if (Markings[i].Op == 5)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>The part of the header up to the picture parameter set id.</summary>
    public void ParseStart(ref RbspReader r, int nalType, int nalRefIdc)
    {
        NalType = nalType;
        NalRefIdc = nalRefIdc;
        FirstMb = r.Ue(int.MaxValue, "first_mb_in_slice");
        int type = r.Ue(9, "slice_type") % 5;
        if (type > 2)
        {
            throw new UnsupportedVideoException("H.264 SP and SI slices");
        }

        Type = (SliceType)type;
        PpsId = r.Ue(255, "pic_parameter_set_id");
    }

    public void ParseRest(ref RbspReader r, Sps sps, Pps pps)
    {
        FrameNum = (int)r.Bits(sps.Log2MaxFrameNum);
        FieldPic = !sps.FrameMbsOnly && r.Bit();
        BottomField = FieldPic && r.Bit();

        IdrPicId = IsIdr ? r.Ue(65535, "idr_pic_id") : 0;
        PocLsb = 0;
        DeltaPocBottom = 0;
        DeltaPoc0 = 0;
        DeltaPoc1 = 0;
        if (sps.PocType == 0)
        {
            PocLsb = (int)r.Bits(sps.Log2MaxPocLsb);
            if (pps.BottomFieldPicOrderPresent && !FieldPic)
            {
                DeltaPocBottom = r.Se();
            }
        }
        else if (sps.PocType == 1 && !sps.DeltaPicOrderAlwaysZero)
        {
            DeltaPoc0 = r.Se();
            if (pps.BottomFieldPicOrderPresent && !FieldPic)
            {
                DeltaPoc1 = r.Se();
            }
        }

        RedundantPicCount = pps.RedundantPicCountPresent ? r.Ue(127, "redundant_pic_cnt") : 0;
        DirectSpatial = Type == SliceType.B && r.Bit();
        NumRefIdxL0 = 0;
        NumRefIdxL1 = 0;
        if (Type != SliceType.I)
        {
            NumRefIdxL0 = pps.NumRefIdxL0;
            NumRefIdxL1 = Type == SliceType.B ? pps.NumRefIdxL1 : 0;
            if (r.Bit())
            {
                NumRefIdxL0 = 1 + r.Ue(31, "num_ref_idx_l0_active_minus1");
                if (Type == SliceType.B)
                {
                    NumRefIdxL1 = 1 + r.Ue(31, "num_ref_idx_l1_active_minus1");
                }
            }

            // Frames have at most 16 entries in a list, fields 32.
            int most = FieldPic ? 32 : 16;
            if (NumRefIdxL0 > most || NumRefIdxL1 > most)
            {
                throw new VideoDataException("Too many active reference indices.");
            }
        }

        ModificationCount[0] = 0;
        ModificationCount[1] = 0;
        for (int list = 0; list < (Type == SliceType.B ? 2 : Type == SliceType.P ? 1 : 0); list++)
        {
            if (!r.Bit())
            {
                continue;
            }

            while (true)
            {
                int idc = r.Ue(3, "modification_of_pic_nums_idc");
                if (idc == 3)
                {
                    break;
                }

                if (ModificationCount[list] >= (list == 0 ? NumRefIdxL0 : NumRefIdxL1))
                {
                    throw new VideoDataException("Too many reference list modifications.");
                }

                Modifications[list][ModificationCount[list]++] = new RefModification { Idc = idc, Value = r.Ue() };
            }
        }

        if ((pps.WeightedPred && Type == SliceType.P) || (pps.WeightedBipredIdc == 1 && Type == SliceType.B))
        {
            ParseWeights(ref r, sps.ChromaFormatIdc != 0);
        }

        NoOutputOfPriorPics = false;
        LongTermReference = false;
        AdaptiveMarking = false;
        MarkingCount = 0;
        if (NalRefIdc != 0)
        {
            ParseMarking(ref r);
        }

        CabacInitIdc = pps.Cabac && Type != SliceType.I ? r.Ue(2, "cabac_init_idc") : 0;
        Qp = pps.InitQp + r.Se(-87, 87, "slice_qp_delta");
        if (Qp < -6 * (sps.BitDepthLuma - 8) || Qp > 51)
        {
            throw new VideoDataException("The slice quantiser is out of range.");
        }

        DisableDeblocking = 0;
        AlphaOffset = 0;
        BetaOffset = 0;
        if (pps.DeblockingControlPresent)
        {
            DisableDeblocking = r.Ue(2, "disable_deblocking_filter_idc");
            if (DisableDeblocking != 1)
            {
                AlphaOffset = 2 * r.Se(-6, 6, "slice_alpha_c0_offset_div2");
                BetaOffset = 2 * r.Se(-6, 6, "slice_beta_offset_div2");
            }
        }
    }

    private void ParseWeights(ref RbspReader r, bool chroma)
    {
        LumaLog2Denom = r.Ue(7, "luma_log2_weight_denom");
        ChromaLog2Denom = chroma ? r.Ue(7, "chroma_log2_weight_denom") : 0;
        for (int list = 0; list < (Type == SliceType.B ? 2 : 1); list++)
        {
            int count = list == 0 ? NumRefIdxL0 : NumRefIdxL1;
            for (int i = 0; i < count; i++)
            {
                int at = ((list * 32) + i) * 3;
                Weights[at] = (short)(1 << LumaLog2Denom);
                Weights[at + 1] = Weights[at + 2] = (short)(1 << ChromaLog2Denom);
                Offsets[at] = Offsets[at + 1] = Offsets[at + 2] = 0;
                if (r.Bit())
                {
                    Weights[at] = (short)r.Se(-128, 127, "luma_weight");
                    Offsets[at] = (short)r.Se(-128, 127, "luma_offset");
                }

                if (chroma && r.Bit())
                {
                    for (int c = 1; c <= 2; c++)
                    {
                        Weights[at + c] = (short)r.Se(-128, 127, "chroma_weight");
                        Offsets[at + c] = (short)r.Se(-128, 127, "chroma_offset");
                    }
                }
            }
        }
    }

    private void ParseMarking(ref RbspReader r)
    {
        if (IsIdr)
        {
            NoOutputOfPriorPics = r.Bit();
            LongTermReference = r.Bit();
            return;
        }

        AdaptiveMarking = r.Bit();
        if (!AdaptiveMarking)
        {
            return;
        }

        while (true)
        {
            int op = r.Ue(6, "memory_management_control_operation");
            if (op == 0)
            {
                break;
            }

            if (MarkingCount >= MaxOperations)
            {
                throw new VideoDataException("Too many memory management operations.");
            }

            MarkingOperation operation = new() { Op = op };
            if (op is 1 or 3)
            {
                operation.DifferenceOfPicNumsMinus1 = r.Ue(1 << 17, "difference_of_pic_nums_minus1");
            }

            if (op == 2)
            {
                operation.LongTermPicNum = r.Ue(33, "long_term_pic_num");
            }

            if (op is 3 or 6)
            {
                operation.LongTermFrameIdx = r.Ue(16, "long_term_frame_idx");
            }

            if (op == 4)
            {
                operation.MaxLongTermFrameIdxPlus1 = r.Ue(16, "max_long_term_frame_idx_plus1");
            }

            Markings[MarkingCount++] = operation;
        }
    }
}
