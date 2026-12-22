using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// The frame headers (VP9 specification 6.2 and 6.3). One instance lives as long as the decoder, because the loop filter
/// deltas and the segmentation parameters carry over from frame to frame.
/// </summary>
internal sealed class Vp9FrameHeader
{
    public bool ShowExistingFrame;
    public int ExistingSlot;
    public bool KeyFrame;
    public bool LastKeyFrame;
    public bool ShowFrame;
    public bool ErrorResilient;
    public bool IntraOnly;
    public bool FrameIsIntra;
    public int ResetFrameContext;
    public int ColorSpace = 1;
    public int Profile;

    /// <summary>8, 10 or 12. Intra frames set it; inter frames keep it.</summary>
    public int BitDepth = 8;
    public bool FullRange;
    public int Width;
    public int Height;
    public int RefreshFlags;
    public readonly int[] RefSlot = new int[3];
    public readonly bool[] SignBias = new bool[4];
    public bool HighPrecisionMv;
    public int InterpFilter;
    public bool RefreshFrameContext;
    public bool FrameParallel;
    public int FrameContextIndex;

    public int LoopFilterLevel;
    public int LoopFilterSharpness;
    public bool LoopFilterDeltaEnabled;
    public readonly int[] RefDeltas = new int[4];
    public readonly int[] ModeDeltas = new int[2];

    public int BaseQIndex;
    public int DeltaYDc;
    public int DeltaUvDc;
    public int DeltaUvAc;
    public bool Lossless;

    public bool SegmentationEnabled;
    public bool SegmentationUpdateMap;
    public bool SegmentationTemporalUpdate;
    public bool SegmentationAbsoluteValues;
    public readonly byte[] SegmentTreeProbs = new byte[7];
    public readonly byte[] SegmentPredictionProbs = new byte[3];
    public readonly bool[] FeatureEnabled = new bool[MaxSegments * 4];
    public readonly int[] FeatureData = new int[MaxSegments * 4];

    public int TileColumnsLog2;
    public int TileRowsLog2;
    public int CompressedSize;

    public int TxMode;
    public int ReferenceMode;
    public int CompFixedRef;
    public readonly int[] CompVarRef = new int[2];

    /// <summary>Takes a copy, for a frame that is decoded while later headers are read.</summary>
    public void CopyFrom(Vp9FrameHeader source)
    {
        ShowExistingFrame = source.ShowExistingFrame;
        ExistingSlot = source.ExistingSlot;
        KeyFrame = source.KeyFrame;
        LastKeyFrame = source.LastKeyFrame;
        ShowFrame = source.ShowFrame;
        ErrorResilient = source.ErrorResilient;
        IntraOnly = source.IntraOnly;
        FrameIsIntra = source.FrameIsIntra;
        ResetFrameContext = source.ResetFrameContext;
        ColorSpace = source.ColorSpace;
        Profile = source.Profile;
        BitDepth = source.BitDepth;
        FullRange = source.FullRange;
        Width = source.Width;
        Height = source.Height;
        RefreshFlags = source.RefreshFlags;
        HighPrecisionMv = source.HighPrecisionMv;
        InterpFilter = source.InterpFilter;
        RefreshFrameContext = source.RefreshFrameContext;
        FrameParallel = source.FrameParallel;
        FrameContextIndex = source.FrameContextIndex;
        LoopFilterLevel = source.LoopFilterLevel;
        LoopFilterSharpness = source.LoopFilterSharpness;
        LoopFilterDeltaEnabled = source.LoopFilterDeltaEnabled;
        BaseQIndex = source.BaseQIndex;
        DeltaYDc = source.DeltaYDc;
        DeltaUvDc = source.DeltaUvDc;
        DeltaUvAc = source.DeltaUvAc;
        Lossless = source.Lossless;
        SegmentationEnabled = source.SegmentationEnabled;
        SegmentationUpdateMap = source.SegmentationUpdateMap;
        SegmentationTemporalUpdate = source.SegmentationTemporalUpdate;
        SegmentationAbsoluteValues = source.SegmentationAbsoluteValues;
        TileColumnsLog2 = source.TileColumnsLog2;
        TileRowsLog2 = source.TileRowsLog2;
        CompressedSize = source.CompressedSize;
        TxMode = source.TxMode;
        ReferenceMode = source.ReferenceMode;
        CompFixedRef = source.CompFixedRef;
        source.RefSlot.CopyTo(RefSlot, 0);
        source.SignBias.CopyTo(SignBias, 0);
        source.RefDeltas.CopyTo(RefDeltas, 0);
        source.ModeDeltas.CopyTo(ModeDeltas, 0);
        source.SegmentTreeProbs.CopyTo(SegmentTreeProbs, 0);
        source.SegmentPredictionProbs.CopyTo(SegmentPredictionProbs, 0);
        source.FeatureEnabled.CopyTo(FeatureEnabled, 0);
        source.FeatureData.CopyTo(FeatureData, 0);
        source.CompVarRef.CopyTo(CompVarRef, 0);
    }

    public int MiColumns => (Width + 7) >> 3;

    public int MiRows => (Height + 7) >> 3;

    public bool SegmentFeatureActive(int segment, int feature) => SegmentationEnabled && FeatureEnabled[(segment * 4) + feature];

    public int SegmentFeature(int segment, int feature) => FeatureData[(segment * 4) + feature];

    /// <param name="reader">At the start of the frame.</param>
    /// <param name="references">The pictures in the reference slots, for frames that copy a size from one.</param>
    public void ReadUncompressed(ref BitReader reader, VideoFrame?[] references)
    {
        if (reader.ReadBits(2) != 2)
        {
            throw new VideoDataException("Invalid VP9 frame marker.");
        }

        int profile = (int)reader.ReadBits(1);
        profile |= (int)reader.ReadBits(1) << 1;
        if (profile is not (0 or 2))
        {
            throw new UnsupportedVideoException($"VP9 profile {profile}");
        }

        Profile = profile;
        ShowExistingFrame = reader.ReadBit();
        if (ShowExistingFrame)
        {
            ExistingSlot = (int)reader.ReadBits(3);
            return;
        }

        LastKeyFrame = KeyFrame;
        KeyFrame = !reader.ReadBit();
        ShowFrame = reader.ReadBit();
        ErrorResilient = reader.ReadBit();
        IntraOnly = false;
        ResetFrameContext = 0;
        if (KeyFrame)
        {
            ReadSyncCode(ref reader);

            ReadColorConfig(ref reader);
            ReadFrameSize(ref reader);
            SkipRenderSize(ref reader);
            RefreshFlags = 0xff;
            FrameIsIntra = true;
        }
        else
        {
            if (!ShowFrame)
            {
                IntraOnly = reader.ReadBit();
            }

            FrameIsIntra = IntraOnly;
            if (!ErrorResilient)
            {
                ResetFrameContext = (int)reader.ReadBits(2);
            }

            if (IntraOnly)
            {
                ReadSyncCode(ref reader);

                if (Profile == 0)
                {
                    // Profile 0 implies BT.601 8-bit 4:2:0 here.
                    ColorSpace = 1;
                    FullRange = false;
                    BitDepth = 8;
                }
                else
                {
                    ReadColorConfig(ref reader);
                }

                RefreshFlags = (int)reader.ReadBits(8);
                ReadFrameSize(ref reader);
                SkipRenderSize(ref reader);
            }
            else
            {
                RefreshFlags = (int)reader.ReadBits(8);
                for (int i = 0; i < 3; i++)
                {
                    RefSlot[i] = (int)reader.ReadBits(3);
                    SignBias[LastFrame + i] = reader.ReadBit();
                    if (references[RefSlot[i]] is null)
                    {
                        throw new VideoDataException("An inter frame refers to a picture that was never decoded.");
                    }
                }

                ReadFrameSizeWithReferences(ref reader, references);
                HighPrecisionMv = reader.ReadBit();

                // literal_to_type: smooth, regular, sharp, bilinear.
                InterpFilter = reader.ReadBit() ? SwitchableFilter : reader.ReadBits(2) switch { 0 => 1, 1 => 0, uint other => (int)other };
            }
        }

        if (!ErrorResilient)
        {
            RefreshFrameContext = reader.ReadBit();
            FrameParallel = reader.ReadBit();
        }
        else
        {
            RefreshFrameContext = false;
            FrameParallel = true;
        }

        FrameContextIndex = (int)reader.ReadBits(2);
        if (FrameIsIntra || ErrorResilient)
        {
            ResetPastDependencies();
        }

        ReadLoopFilter(ref reader);
        ReadQuantization(ref reader);
        ReadSegmentation(ref reader);
        ReadTileInfo(ref reader);
        CompressedSize = (int)reader.ReadBits(16);
        if (CompressedSize == 0)
        {
            throw new VideoDataException("A frame without a compressed header.");
        }
    }

    /// <summary>The compressed header: the transform mode, the reference mode and the changes to the probabilities.</summary>
    public void ReadCompressed(Vp9BoolDecoder bools, Vp9Probabilities probabilities)
    {
        byte[] p = probabilities.Data;

        TxMode = 0;
        if (!Lossless)
        {
            TxMode = bools.ReadLiteral(2);
            if (TxMode == Tx32x32)
            {
                TxMode += bools.ReadLiteral(1);
            }
        }

        if (TxMode == TxModeSelect)
        {
            for (int size = Tx8x8; size <= Tx32x32; size++)
            {
                for (int context = 0; context < 2; context++)
                {
                    Update(ref bools, p, Vp9Probabilities.Tx + (((size * 2) + context) * 3), size);
                }
            }
        }

        int maxTxSize = Vp9Tables.TxModeToBiggestTxSize[TxMode];
        for (int size = Tx4x4; size <= maxTxSize; size++)
        {
            if (!bools.ReadBit())
            {
                continue;
            }

            // [plane type][reference type][band][context]; band 0 has three contexts.
            for (int n = 0; n < 2 * 2 * 6 * 6; n++)
            {
                if ((n / 6) % 6 == 0 && n % 6 >= 3)
                {
                    continue;
                }

                Update(ref bools, p, Vp9Probabilities.Coef + (((size * 144) + n) * 3), 3);
            }
        }

        Update(ref bools, p, Vp9Probabilities.Skip, 3);
        if (FrameIsIntra)
        {
            return;
        }

        Update(ref bools, p, Vp9Probabilities.InterMode, 21);
        if (InterpFilter == SwitchableFilter)
        {
            Update(ref bools, p, Vp9Probabilities.InterpFilter, 8);
        }

        Update(ref bools, p, Vp9Probabilities.IsInter, 4);
        ReadReferenceMode(ref bools);
        if (ReferenceMode == ReferenceModeSelect)
        {
            Update(ref bools, p, Vp9Probabilities.CompMode, 5);
        }

        if (ReferenceMode != CompoundReference)
        {
            Update(ref bools, p, Vp9Probabilities.SingleRef, 10);
        }

        if (ReferenceMode != SingleReference)
        {
            Update(ref bools, p, Vp9Probabilities.CompRef, 5);
        }

        Update(ref bools, p, Vp9Probabilities.YMode, 36);
        Update(ref bools, p, Vp9Probabilities.Partition, 48);

        UpdateMv(ref bools, p, Vp9Probabilities.MvJoint, 3);
        for (int i = 0; i < 2; i++)
        {
            UpdateMv(ref bools, p, Vp9Probabilities.MvSign + i, 1);
            UpdateMv(ref bools, p, Vp9Probabilities.MvClass + (i * 10), 10);
            UpdateMv(ref bools, p, Vp9Probabilities.MvClass0Bit + i, 1);
            UpdateMv(ref bools, p, Vp9Probabilities.MvBits + (i * 10), 10);
        }

        for (int i = 0; i < 2; i++)
        {
            UpdateMv(ref bools, p, Vp9Probabilities.MvClass0Fraction + (i * 6), 6);
            UpdateMv(ref bools, p, Vp9Probabilities.MvFraction + (i * 3), 3);
        }

        if (HighPrecisionMv)
        {
            for (int i = 0; i < 2; i++)
            {
                UpdateMv(ref bools, p, Vp9Probabilities.MvClass0Hp + i, 1);
                UpdateMv(ref bools, p, Vp9Probabilities.MvHp + i, 1);
            }
        }
    }

    // color_config (6.2.2), for profiles 0 and 2: always 4:2:0.
    private void ReadColorConfig(ref BitReader reader)
    {
        BitDepth = Profile < 2 ? 8 : reader.ReadBit() ? 12 : 10;
        ColorSpace = (int)reader.ReadBits(3);
        if (ColorSpace == 7)
        {
            throw new VideoDataException($"VP9 profile {Profile} cannot carry RGB.");
        }

        FullRange = reader.ReadBit();
    }

    private static void ReadSyncCode(ref BitReader reader)
    {
        if (reader.ReadBits(24) != 0x498342)
        {
            throw new VideoDataException("Invalid VP9 sync code.");
        }
    }

    private static void SkipRenderSize(ref BitReader reader)
    {
        if (reader.ReadBit())
        {
            reader.SkipBits(32);
        }
    }

    private static int ReadSigned(ref BitReader reader, int bits)
    {
        int value = (int)reader.ReadBits(bits);
        return reader.ReadBit() ? -value : value;
    }

    private static int ReadDeltaQ(ref BitReader reader) => reader.ReadBit() ? ReadSigned(ref reader, 4) : 0;

    private static byte ReadProbability(ref BitReader reader) => reader.ReadBit() ? (byte)reader.ReadBits(8) : (byte)255;

    private static void Update(ref Vp9BoolDecoder bools, byte[] probabilities, int at, int count)
    {
        for (int i = at; i < at + count; i++)
        {
            if (bools.Read(252))
            {
                probabilities[i] = RemapProbability(DecodeTermSubexp(ref bools), probabilities[i]);
            }
        }
    }

    private static void UpdateMv(ref Vp9BoolDecoder bools, byte[] probabilities, int at, int count)
    {
        for (int i = at; i < at + count; i++)
        {
            if (bools.Read(252))
            {
                probabilities[i] = (byte)((bools.ReadLiteral(7) << 1) | 1);
            }
        }
    }

    private static int DecodeTermSubexp(ref Vp9BoolDecoder bools)
    {
        if (!bools.ReadBit())
        {
            return bools.ReadLiteral(4);
        }

        if (!bools.ReadBit())
        {
            return bools.ReadLiteral(4) + 16;
        }

        if (!bools.ReadBit())
        {
            return bools.ReadLiteral(5) + 32;
        }

        int v = bools.ReadLiteral(7);
        return v < 65 ? v + 64 : (v << 1) - 1 + bools.ReadLiteral(1);
    }

    private static byte RemapProbability(int delta, int probability)
    {
        int v = Vp9Tables.InvMapTable[delta];
        int m = probability - 1;
        return (byte)((m << 1) <= 255 ? 1 + InverseRecenter(v, m) : 255 - InverseRecenter(v, 254 - m));

        static int InverseRecenter(int v, int m) => v > 2 * m ? v : (v & 1) != 0 ? m - ((v + 1) >> 1) : m + (v >> 1);
    }

    private void ReadFrameSize(ref BitReader reader)
    {
        Width = (int)reader.ReadBits(16) + 1;
        Height = (int)reader.ReadBits(16) + 1;
    }

    private void ReadFrameSizeWithReferences(ref BitReader reader, VideoFrame?[] references)
    {
        bool found = false;
        for (int i = 0; i < 3 && !found; i++)
        {
            if (reader.ReadBit())
            {
                VideoRect size = references[RefSlot[i]]!.Visible;
                Width = size.Width;
                Height = size.Height;
                found = true;
            }
        }

        if (!found)
        {
            ReadFrameSize(ref reader);
        }

        SkipRenderSize(ref reader);
    }

    // setup_past_independence, the part that the rest of this header depends on.
    private void ResetPastDependencies()
    {
        Array.Clear(FeatureData);
        Array.Clear(FeatureEnabled);
        SegmentationAbsoluteValues = false;
        LoopFilterDeltaEnabled = true;
        RefDeltas[IntraFrame] = 1;
        RefDeltas[LastFrame] = 0;
        RefDeltas[GoldenFrame] = -1;
        RefDeltas[AltRefFrame] = -1;
        Array.Clear(ModeDeltas);
        Array.Clear(SignBias);
    }

    private void ReadLoopFilter(ref BitReader reader)
    {
        LoopFilterLevel = (int)reader.ReadBits(6);
        LoopFilterSharpness = (int)reader.ReadBits(3);
        LoopFilterDeltaEnabled = reader.ReadBit();
        if (LoopFilterDeltaEnabled && reader.ReadBit())
        {
            for (int i = 0; i < 4; i++)
            {
                if (reader.ReadBit())
                {
                    RefDeltas[i] = ReadSigned(ref reader, 6);
                }
            }

            for (int i = 0; i < 2; i++)
            {
                if (reader.ReadBit())
                {
                    ModeDeltas[i] = ReadSigned(ref reader, 6);
                }
            }
        }
    }

    private void ReadQuantization(ref BitReader reader)
    {
        BaseQIndex = (int)reader.ReadBits(8);
        DeltaYDc = ReadDeltaQ(ref reader);
        DeltaUvDc = ReadDeltaQ(ref reader);
        DeltaUvAc = ReadDeltaQ(ref reader);
        Lossless = BaseQIndex == 0 && DeltaYDc == 0 && DeltaUvDc == 0 && DeltaUvAc == 0;
    }

    private void ReadSegmentation(ref BitReader reader)
    {
        SegmentationUpdateMap = false;
        SegmentationTemporalUpdate = false;
        SegmentationEnabled = reader.ReadBit();
        if (!SegmentationEnabled)
        {
            return;
        }

        SegmentationUpdateMap = reader.ReadBit();
        if (SegmentationUpdateMap)
        {
            for (int i = 0; i < 7; i++)
            {
                SegmentTreeProbs[i] = ReadProbability(ref reader);
            }

            SegmentationTemporalUpdate = reader.ReadBit();
            for (int i = 0; i < 3; i++)
            {
                SegmentPredictionProbs[i] = SegmentationTemporalUpdate ? ReadProbability(ref reader) : (byte)255;
            }
        }

        if (!reader.ReadBit())
        {
            return;
        }

        SegmentationAbsoluteValues = reader.ReadBit();
        ReadOnlySpan<byte> bits = [8, 6, 2, 0];
        for (int i = 0; i < MaxSegments; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                int value = 0;
                bool enabled = reader.ReadBit();
                FeatureEnabled[(i * 4) + j] = enabled;
                if (enabled)
                {
                    value = (int)reader.ReadBits(bits[j]);
                    if (j <= SegLevelAltLoopFilter && reader.ReadBit())
                    {
                        value = -value;
                    }
                }

                FeatureData[(i * 4) + j] = value;
            }
        }
    }

    private void ReadTileInfo(ref BitReader reader)
    {
        int superblocks = (MiColumns + 7) >> 3;
        int min = 0;
        while ((64 << min) < superblocks)
        {
            min++;
        }

        int max = 1;
        while ((superblocks >> max) >= 4)
        {
            max++;
        }

        max--;
        TileColumnsLog2 = min;
        while (TileColumnsLog2 < max && reader.ReadBit())
        {
            TileColumnsLog2++;
        }

        TileRowsLog2 = (int)reader.ReadBits(1);
        if (TileRowsLog2 == 1)
        {
            TileRowsLog2 += (int)reader.ReadBits(1);
        }
    }

    private void ReadReferenceMode(ref Vp9BoolDecoder bools)
    {
        ReferenceMode = SingleReference;
        bool compoundAllowed = SignBias[GoldenFrame] != SignBias[LastFrame] || SignBias[AltRefFrame] != SignBias[LastFrame];
        if (!compoundAllowed || !bools.ReadBit())
        {
            return;
        }

        ReferenceMode = bools.ReadBit() ? ReferenceModeSelect : CompoundReference;
        if (SignBias[LastFrame] == SignBias[GoldenFrame])
        {
            (CompFixedRef, CompVarRef[0], CompVarRef[1]) = (AltRefFrame, LastFrame, GoldenFrame);
        }
        else if (SignBias[LastFrame] == SignBias[AltRefFrame])
        {
            (CompFixedRef, CompVarRef[0], CompVarRef[1]) = (GoldenFrame, LastFrame, AltRefFrame);
        }
        else
        {
            (CompFixedRef, CompVarRef[0], CompVarRef[1]) = (LastFrame, GoldenFrame, AltRefFrame);
        }
    }
}
