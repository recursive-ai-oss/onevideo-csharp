namespace RecursiveAI.OneVideo.H264;

/// <summary>A sequence parameter set (clause 7.3.2.1) with the parts of its VUI (annex E) the decoder uses.</summary>
internal sealed class Sps
{
    private const int MaxMbSide = 1055; // Sqrt(8 * MaxFS) at level 6.2.

    public int ProfileIdc;
    public int Constraints;
    public int LevelIdc;
    public int Id;
    public int ChromaFormatIdc = 1;
    public int BitDepthLuma = 8;
    public int BitDepthChroma = 8;
    public bool TransformBypass;

    /// <summary>The sequence-level scaling matrices, six 4x4 lists and two 8x8 lists in raster order.</summary>
    public ScalingMatrices Scaling = ScalingMatrices.Flat;

    public bool ScalingPresent;
    public int Log2MaxFrameNum;
    public int PocType;
    public int Log2MaxPocLsb;
    public bool DeltaPicOrderAlwaysZero;
    public int OffsetForNonRefPic;
    public int OffsetForTopToBottom;
    public int[] OffsetForRefFrame = [];
    public int MaxNumRefFrames;
    public bool GapsAllowed;
    public int WidthInMbs;
    public int HeightInMbs;
    public bool FrameMbsOnly;
    public bool MbAdaptiveFrameField;
    public bool Direct8x8Inference;
    public VideoRect Crop;

    public PixelAspectRatio? AspectRatio;
    public VideoColorDescription? Color;
    public ChromaLocation ChromaLocation;
    public int? MaxNumReorderFrames;
    public int? MaxDecFrameBuffering;

    public static Sps Parse(ref RbspReader r)
    {
        Sps sps = new()
        {
            ProfileIdc = (int)r.Bits(8),
            Constraints = (int)r.Bits(8),
            LevelIdc = (int)r.Bits(8),
            Id = r.Ue(31, "seq_parameter_set_id"),
        };

        if (sps.ProfileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            sps.ChromaFormatIdc = r.Ue(3, "chroma_format_idc");
            if (sps.ChromaFormatIdc == 3)
            {
                r.Bit(); // separate_colour_plane_flag
            }

            sps.BitDepthLuma = 8 + r.Ue(6, "bit_depth_luma_minus8");
            sps.BitDepthChroma = 8 + r.Ue(6, "bit_depth_chroma_minus8");
            sps.TransformBypass = r.Bit();
            sps.ScalingPresent = r.Bit();
            if (sps.ScalingPresent)
            {
                sps.Scaling = ScalingMatrices.Parse(ref r, sps.ChromaFormatIdc == 3 ? 12 : 8, ScalingMatrices.Flat, isPps: false);
            }
        }

        sps.Log2MaxFrameNum = 4 + r.Ue(12, "log2_max_frame_num_minus4");
        sps.PocType = r.Ue(2, "pic_order_cnt_type");
        if (sps.PocType == 0)
        {
            sps.Log2MaxPocLsb = 4 + r.Ue(12, "log2_max_pic_order_cnt_lsb_minus4");
        }
        else if (sps.PocType == 1)
        {
            sps.DeltaPicOrderAlwaysZero = r.Bit();
            sps.OffsetForNonRefPic = r.Se();
            sps.OffsetForTopToBottom = r.Se();
            sps.OffsetForRefFrame = new int[r.Ue(255, "num_ref_frames_in_pic_order_cnt_cycle")];
            for (int i = 0; i < sps.OffsetForRefFrame.Length; i++)
            {
                sps.OffsetForRefFrame[i] = r.Se();
            }
        }

        sps.MaxNumRefFrames = r.Ue(16, "max_num_ref_frames");
        sps.GapsAllowed = r.Bit();
        sps.WidthInMbs = 1 + r.Ue(MaxMbSide - 1, "pic_width_in_mbs_minus1");
        int mapUnits = 1 + r.Ue(MaxMbSide - 1, "pic_height_in_map_units_minus1");
        sps.FrameMbsOnly = r.Bit();
        sps.HeightInMbs = (sps.FrameMbsOnly ? 1 : 2) * mapUnits;
        if (!sps.FrameMbsOnly)
        {
            sps.MbAdaptiveFrameField = r.Bit();
        }

        sps.Direct8x8Inference = r.Bit();
        int width = sps.WidthInMbs * 16;
        int height = sps.HeightInMbs * 16;
        sps.Crop = new VideoRect(0, 0, width, height);
        if (r.Bit())
        {
            int unitX = sps.ChromaFormatIdc is 1 or 2 ? 2 : 1;
            int unitY = (sps.ChromaFormatIdc == 1 ? 2 : 1) * (sps.FrameMbsOnly ? 1 : 2);
            long left = (long)r.Ue() * unitX;
            long right = (long)r.Ue() * unitX;
            long top = (long)r.Ue() * unitY;
            long bottom = (long)r.Ue() * unitY;
            if (left + right >= width || top + bottom >= height)
            {
                throw new VideoDataException("The cropping window is empty.");
            }

            sps.Crop = new VideoRect((int)left, (int)top, (int)(width - left - right), (int)(height - top - bottom));
        }

        if (r.Bit())
        {
            try
            {
                sps.ParseVui(ref r);
            }
            catch (VideoDataException)
            {
                // Truncated or damaged VUI is not rare and nothing in it is needed to decode.
            }
        }

        return sps;
    }

    private void ParseVui(ref RbspReader r)
    {
        if (r.Bit())
        {
            int idc = (int)r.Bits(8);
            if (idc == 255)
            {
                int w = (int)r.Bits(16);
                int h = (int)r.Bits(16);
                if (w > 0 && h > 0)
                {
                    AspectRatio = new PixelAspectRatio(w, h);
                }
            }
            else if (idc is > 0 and <= 16)
            {
                AspectRatio = new PixelAspectRatio(Tables.SarWidth[idc - 1], Tables.SarHeight[idc - 1]);
            }
        }

        if (r.Bit())
        {
            r.Bit(); // overscan_appropriate_flag
        }

        if (r.Bit())
        {
            r.Bits(3); // video_format
            bool fullRange = r.Bit();
            VideoColorDescription color = VideoColorDescription.Unspecified with { FullRange = fullRange };
            if (r.Bit())
            {
                color = color with
                {
                    Primaries = (ColorPrimaries)r.Bits(8),
                    Transfer = (TransferCharacteristics)r.Bits(8),
                    Matrix = (MatrixCoefficients)r.Bits(8),
                };
            }

            Color = color;
        }

        if (r.Bit())
        {
            int top = r.Ue(5, "chroma_sample_loc_type_top_field");
            r.Ue(5, "chroma_sample_loc_type_bottom_field");
            ChromaLocation = top switch { 0 => ChromaLocation.Left, 1 => ChromaLocation.Center, 2 => ChromaLocation.TopLeft, _ => ChromaLocation.Unspecified };
        }

        if (r.Bit())
        {
            r.Bits(32); // num_units_in_tick
            r.Bits(32); // time_scale
            r.Bit(); // fixed_frame_rate_flag
        }

        bool nalHrd = r.Bit();
        if (nalHrd)
        {
            SkipHrd(ref r);
        }

        bool vclHrd = r.Bit();
        if (vclHrd)
        {
            SkipHrd(ref r);
        }

        if (nalHrd || vclHrd)
        {
            r.Bit(); // low_delay_hrd_flag
        }

        r.Bit(); // pic_struct_present_flag
        if (r.Bit())
        {
            r.Bit(); // motion_vectors_over_pic_boundaries_flag
            r.Ue(); // max_bytes_per_pic_denom
            r.Ue(); // max_bits_per_mb_denom
            r.Ue(); // log2_max_mv_length_horizontal
            r.Ue(); // log2_max_mv_length_vertical
            int reorder = r.Ue(16, "max_num_reorder_frames");
            int buffering = r.Ue(16, "max_dec_frame_buffering");
            MaxNumReorderFrames = Math.Min(reorder, buffering);
            MaxDecFrameBuffering = buffering;
        }
    }

    private static void SkipHrd(ref RbspReader r)
    {
        int count = 1 + r.Ue(31, "cpb_cnt_minus1");
        r.Bits(8); // bit_rate_scale, cpb_size_scale
        for (int i = 0; i < count; i++)
        {
            r.Ue();
            r.Ue();
            r.Bit();
        }

        r.Bits(20); // four 5-bit lengths
    }

    /// <summary>Throws if the sequence needs something this decoder lacks.</summary>
    public void CheckSupported()
    {
        if (ProfileIdc is 83 or 86)
        {
            throw new UnsupportedVideoException("H.264 scalable video coding (SVC)");
        }

        if (ProfileIdc is 118 or 128 or 134 or 135 or 138 or 139)
        {
            throw new UnsupportedVideoException("H.264 multiview video coding (MVC)");
        }

        if (ChromaFormatIdc > 1)
        {
            throw new UnsupportedVideoException(ChromaFormatIdc == 2 ? "H.264 4:2:2 chroma" : "H.264 4:4:4 chroma");
        }

        // Monochrome has no chroma samples, whatever depth it declares for them.
        int deepest = ChromaFormatIdc == 0 ? BitDepthLuma : Math.Max(BitDepthLuma, BitDepthChroma);
        if (deepest > 10)
        {
            throw new UnsupportedVideoException($"H.264 {deepest}-bit video (above High 10)");
        }

        // A decoded frame has one depth for all its planes.
        if (ChromaFormatIdc != 0 && BitDepthLuma != BitDepthChroma)
        {
            throw new UnsupportedVideoException("H.264 luma and chroma of different bit depths");
        }

        if (TransformBypass)
        {
            throw new UnsupportedVideoException("H.264 lossless transform bypass");
        }
    }

    /// <summary>MaxDpbFrames of clause A.3.1: how many frames of this size the level lets a stream hold.</summary>
    public int MaxDpbFrames()
    {
        int maxDpbMbs = LevelIdc switch
        {
            9 or 10 => 396,
            11 => (Constraints & 0x10) != 0 && ProfileIdc is 66 or 77 or 88 ? 396 : 900,
            12 or 13 or 20 => 2376,
            21 => 4752,
            22 or 30 => 8100,
            31 => 18000,
            32 => 20480,
            40 or 41 => 32768,
            42 => 34816,
            50 => 110400,
            51 or 52 => 184320,
            _ => 696320,
        };

        return Math.Min(maxDpbMbs / (WidthInMbs * HeightInMbs), 16);
    }
}

/// <summary>A picture parameter set (clause 7.3.2.2).</summary>
internal sealed class Pps
{
    public int Id;
    public int SpsId;
    public bool Cabac;
    public bool BottomFieldPicOrderPresent;
    public int SliceGroups;
    public int NumRefIdxL0;
    public int NumRefIdxL1;
    public bool WeightedPred;
    public int WeightedBipredIdc;
    public int InitQp;
    public int ChromaQpOffsetCb;
    public int ChromaQpOffsetCr;
    public bool DeblockingControlPresent;
    public bool ConstrainedIntraPred;
    public bool RedundantPicCountPresent;
    public bool Transform8x8Mode;
    private byte[] _rbsp = [];
    private int _tailPosition = -1;
    private (Sps Sps, ScalingMatrices Scaling, int ChromaQpOffsetCr)? _resolved;

    public static Pps Parse(ref RbspReader r)
    {
        Pps pps = new()
        {
            Id = r.Ue(255, "pic_parameter_set_id"),
            SpsId = r.Ue(31, "seq_parameter_set_id"),
            Cabac = r.Bit(),
            BottomFieldPicOrderPresent = r.Bit(),
            SliceGroups = 1 + r.Ue(7, "num_slice_groups_minus1"),
        };

        if (pps.SliceGroups > 1)
        {
            // The slice group map follows; nothing after it can be used.
            return pps;
        }

        pps.NumRefIdxL0 = 1 + r.Ue(31, "num_ref_idx_l0_default_active_minus1");
        pps.NumRefIdxL1 = 1 + r.Ue(31, "num_ref_idx_l1_default_active_minus1");
        pps.WeightedPred = r.Bit();
        pps.WeightedBipredIdc = (int)r.Bits(2);
        pps.InitQp = 26 + r.Se(-62, 25, "pic_init_qp_minus26");
        r.Se(); // pic_init_qs_minus26
        pps.ChromaQpOffsetCb = pps.ChromaQpOffsetCr = r.Se(-12, 12, "chroma_qp_index_offset");
        pps.DeblockingControlPresent = r.Bit();
        pps.ConstrainedIntraPred = r.Bit();
        pps.RedundantPicCountPresent = r.Bit();
        if (r.MoreRbspData)
        {
            pps.Transform8x8Mode = r.Bit();
            pps._rbsp = [.. r.Data.AsSpan(0, r.Length), .. new byte[RbspReader.Padding]];
            pps._tailPosition = r.BitPosition;
        }

        return pps;
    }

    /// <summary>
    /// The picture's scaling matrices. The lists a picture parameter set omits depend on its sequence parameter set (Table 7-2),
    /// so they are resolved when the pair is activated.
    /// </summary>
    public ScalingMatrices ResolveScaling(Sps sps, out int chromaQpOffsetCr)
    {
        chromaQpOffsetCr = ChromaQpOffsetCr;
        if (_tailPosition < 0)
        {
            return sps.Scaling;
        }

        if (_resolved is { } known && known.Sps == sps)
        {
            chromaQpOffsetCr = known.ChromaQpOffsetCr;
            return known.Scaling;
        }

        RbspReader r = new(_rbsp, _rbsp.Length - RbspReader.Padding);
        r.Skip(_tailPosition);
        ScalingMatrices scaling = sps.Scaling;
        if (r.Bit())
        {
            int lists = 6 + ((sps.ChromaFormatIdc == 3 ? 6 : 2) * (Transform8x8Mode ? 1 : 0));
            scaling = ScalingMatrices.Parse(ref r, lists, sps.ScalingPresent ? sps.Scaling : null, isPps: true);
        }

        chromaQpOffsetCr = r.Se(-12, 12, "second_chroma_qp_index_offset");
        _resolved = (sps, scaling, chromaQpOffsetCr);
        return scaling;
    }
}

/// <summary>Six 4x4 and two (luma) 8x8 weighting matrices in raster order: intra Y, Cb, Cr then inter Y, Cb, Cr.</summary>
internal sealed class ScalingMatrices
{
    public readonly byte[] M4x4 = new byte[6 * 16];
    public readonly byte[] M8x8 = new byte[2 * 64];

    public static ScalingMatrices Flat { get; } = CreateFlat();

    private static ScalingMatrices CreateFlat()
    {
        ScalingMatrices flat = new();
        flat.M4x4.AsSpan().Fill(16);
        flat.M8x8.AsSpan().Fill(16);
        return flat;
    }

    /// <summary>scaling_list() and the fall-back rules of Table 7-2.</summary>
    /// <param name="r">Positioned at the first present flag.</param>
    /// <param name="lists">How many lists are coded.</param>
    /// <param name="sequence">The sequence-level lists fall-back rule B refers to; null selects rule A, the default lists.</param>
    /// <param name="isPps">Whether lists beyond those coded take the sequence or flat lists.</param>
    public static ScalingMatrices Parse(ref RbspReader r, int lists, ScalingMatrices? sequence, bool isPps)
    {
        // Rule A in a sequence parameter set is selected by passing the flat matrices, which stand for "none yet".
        bool ruleB = isPps && sequence is not null;
        ScalingMatrices result = new();
        Span<byte> list = stackalloc byte[64];
        for (int i = 0; i < 12; i++)
        {
            bool is8x8 = i >= 6;
            int size = is8x8 ? 64 : 16;
            bool intra = is8x8 ? (i & 1) == 0 : i < 3;
            bool present = i < lists && r.Bit();
            bool useDefault = false;
            if (present)
            {
                int last = 8;
                int next = 8;
                for (int j = 0; j < size; j++)
                {
                    if (next != 0)
                    {
                        next = (last + r.Se(-128, 127, "delta_scale") + 256) % 256;
                        useDefault = j == 0 && next == 0;
                    }

                    last = next == 0 ? last : next;
                    list[j] = (byte)last;
                }
            }

            if (i >= 8)
            {
                // Chroma 8x8 lists exist only for 4:4:4, which is not decoded.
                continue;
            }

            Span<byte> target = is8x8 ? result.M8x8.AsSpan((i - 6) * 64, 64) : result.M4x4.AsSpan(i * 16, 16);
            ReadOnlySpan<byte> scan = is8x8 ? Tables.ZigZag8x8 : Tables.ZigZag4x4;
            if (present && !useDefault)
            {
                for (int j = 0; j < size; j++)
                {
                    target[scan[j]] = list[j];
                }

                continue;
            }

            if (!present && i is not (0 or 3 or 6 or 7))
            {
                // Fall back to the previous list of the same kind.
                result.M4x4.AsSpan((i - 1) * 16, 16).CopyTo(target);
                continue;
            }

            if (!present && ruleB)
            {
                ReadOnlySpan<byte> from = is8x8 ? sequence!.M8x8.AsSpan((i - 6) * 64, 64) : sequence!.M4x4.AsSpan(i * 16, 16);
                from.CopyTo(target);
                continue;
            }

            ReadOnlySpan<byte> defaults = (is8x8, intra) switch
            {
                (false, true) => Tables.Default4x4Intra,
                (false, false) => Tables.Default4x4Inter,
                (true, true) => Tables.Default8x8Intra,
                _ => Tables.Default8x8Inter,
            };

            for (int j = 0; j < size; j++)
            {
                target[scan[j]] = defaults[j];
            }
        }

        return result;
    }
}
