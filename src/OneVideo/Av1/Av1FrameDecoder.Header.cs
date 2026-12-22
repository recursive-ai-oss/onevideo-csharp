using static RecursiveAI.OneVideo.Av1.Av1Constants;

namespace RecursiveAI.OneVideo.Av1;

// uncompressed_header() and the functions its syntax calls (section 5.9).
internal sealed partial class Av1FrameDecoder
{
    private static readonly byte[] SegmentationFeatureBits = [8, 6, 6, 6, 6, 3, 0, 0];
    private static readonly short[] SegmentationFeatureMax = [255, 63, 63, 63, 63, 7, 0, 0];
    private static readonly sbyte[] DefaultRefDeltas = [1, 0, 0, 0, -1, 0, -1, -1];

    private void ParseUncompressedHeader(ref BitReader r, int temporalId, int spatialId)
    {
        SequenceHeader s = Sequence;
        FrameHeader h = Header;
        int idLen = s.FrameIdNumbersPresent ? s.AdditionalFrameIdLength + s.DeltaFrameIdLength + 1 : 0;
        if (idLen > 16)
        {
            throw new VideoDataException("AV1 frame id is longer than 16 bits.");
        }

        h.FilmGrain = default;
        if (s.ReducedStillPictureHeader)
        {
            h.ShowExistingFrame = false;
            h.FrameType = KeyFrame;
            h.FrameIsIntra = true;
            h.ShowFrame = true;
            h.ShowableFrame = false;
            h.ErrorResilientMode = true;
        }
        else
        {
            h.ShowExistingFrame = r.ReadBit();
            if (h.ShowExistingFrame)
            {
                h.FrameToShowMapIdx = (int)r.ReadBits(3);
                if (s.DecoderModelInfoPresent && !s.EqualPictureInterval)
                {
                    r.SkipBits(s.FramePresentationTimeLength);
                }

                h.RefreshFrameFlags = 0;
                RefPicture shown = Slots[h.FrameToShowMapIdx] ?? throw new VideoDataException("AV1 frame shows an empty reference slot.");
                if (s.FrameIdNumbersPresent && (int)r.ReadBits(idLen) != shown.CurrentFrameId)
                {
                    throw new VideoDataException("AV1 display_frame_id does not match the reference slot.");
                }

                h.FrameType = shown.FrameType;
                if (h.FrameType == KeyFrame)
                {
                    h.RefreshFrameFlags = 0xFF;
                }

                if (s.FilmGrainParamsPresent)
                {
                    h.FilmGrain = shown.FilmGrain;
                }

                return;
            }

            h.FrameType = (int)r.ReadBits(2);
            h.FrameIsIntra = h.FrameType is IntraOnlyFrame or KeyFrame;
            h.ShowFrame = r.ReadBit();
            if (h.ShowFrame && s.DecoderModelInfoPresent && !s.EqualPictureInterval)
            {
                r.SkipBits(s.FramePresentationTimeLength);
            }

            h.ShowableFrame = h.ShowFrame ? h.FrameType != KeyFrame : r.ReadBit();
            h.ErrorResilientMode = h.FrameType == SwitchFrame || (h.FrameType == KeyFrame && h.ShowFrame) || r.ReadBit();
        }

        if (h.FrameType == KeyFrame && h.ShowFrame)
        {
            Array.Clear(RefValid);
            Array.Clear(RefOrderHint);
            Array.Clear(h.OrderHints);
        }

        h.DisableCdfUpdate = r.ReadBit();
        h.AllowScreenContentTools = s.SeqForceScreenContentTools == 2 ? r.ReadBit() : s.SeqForceScreenContentTools != 0;
        h.ForceIntegerMv = false;
        if (h.AllowScreenContentTools)
        {
            h.ForceIntegerMv = s.SeqForceIntegerMv == 2 ? r.ReadBit() : s.SeqForceIntegerMv != 0;
        }

        if (h.FrameIsIntra)
        {
            h.ForceIntegerMv = true;
        }

        h.CurrentFrameId = 0;
        if (s.FrameIdNumbersPresent)
        {
            h.CurrentFrameId = (int)r.ReadBits(idLen);
            MarkRefFrames(idLen);
        }

        bool sizeOverride = h.FrameType == SwitchFrame || (!s.ReducedStillPictureHeader && r.ReadBit());
        h.OrderHint = (int)r.ReadBits(s.OrderHintBits);
        h.PrimaryRefFrame = h.FrameIsIntra || h.ErrorResilientMode ? PrimaryRefNone : (int)r.ReadBits(3);
        if (s.DecoderModelInfoPresent && r.ReadBit())
        {
            for (int op = 0; op < s.OperatingPointsCnt; op++)
            {
                if (s.DecoderModelPresentForOp[op])
                {
                    int idc = s.OperatingPointIdc[op];
                    if (idc == 0 || (((idc >> temporalId) & 1) != 0 && ((idc >> (spatialId + 8)) & 1) != 0))
                    {
                        r.SkipBits(s.BufferRemovalTimeLength);
                    }
                }
            }
        }

        h.AllowHighPrecisionMv = false;
        h.UseRefFrameMvs = false;
        h.AllowIntrabc = false;
        h.RefreshFrameFlags = h.FrameType == SwitchFrame || (h.FrameType == KeyFrame && h.ShowFrame) ? 0xFF : (int)r.ReadBits(8);
        if (h.FrameType == IntraOnlyFrame && h.RefreshFrameFlags == 0xFF)
        {
            throw new VideoDataException("An AV1 intra-only frame cannot refresh every reference slot.");
        }

        if ((!h.FrameIsIntra || h.RefreshFrameFlags != 0xFF) && h.ErrorResilientMode && s.EnableOrderHint)
        {
            for (int i = 0; i < NumRefFrames; i++)
            {
                if ((int)r.ReadBits(s.OrderHintBits) != RefOrderHint[i])
                {
                    RefValid[i] = false;
                }
            }
        }

        if (h.FrameIsIntra)
        {
            FrameSize(ref r, sizeOverride);
            RenderSize(ref r);
            if (h.AllowScreenContentTools && h.UpscaledWidth == h.FrameWidth)
            {
                h.AllowIntrabc = r.ReadBit();
            }

            Array.Fill(h.RefFrameIdx, 0);
        }
        else
        {
            bool shortSignaling = false;
            if (s.EnableOrderHint)
            {
                shortSignaling = r.ReadBit();
                if (shortSignaling)
                {
                    int last = (int)r.ReadBits(3);
                    int gold = (int)r.ReadBits(3);
                    SetFrameRefs(last, gold);
                }
            }

            for (int i = 0; i < RefsPerFrame; i++)
            {
                if (!shortSignaling)
                {
                    h.RefFrameIdx[i] = (int)r.ReadBits(3);
                }

                int slot = h.RefFrameIdx[i];
                if (!RefValid[slot] || Slots[slot] is not { } reference)
                {
                    throw new VideoDataException("AV1 frame refers to a reference frame that was not decoded.");
                }

                if (reference.BitDepth != s.BitDepth || reference.MonoChrome != s.MonoChrome)
                {
                    throw new VideoDataException("An AV1 reference frame has a different sample format.");
                }

                if (s.FrameIdNumbersPresent)
                {
                    int delta = (int)r.ReadBits(s.DeltaFrameIdLength) + 1;
                    int expected = (h.CurrentFrameId + (1 << idLen) - delta) % (1 << idLen);
                    if (expected != reference.CurrentFrameId)
                    {
                        throw new VideoDataException("AV1 reference frame id mismatch.");
                    }
                }
            }

            if (sizeOverride && !h.ErrorResilientMode)
            {
                FrameSizeWithRefs(ref r, sizeOverride);
            }
            else
            {
                FrameSize(ref r, sizeOverride);
                RenderSize(ref r);
            }

            h.AllowHighPrecisionMv = !h.ForceIntegerMv && r.ReadBit();
            h.InterpolationFilter = r.ReadBit() ? Switchable : (int)r.ReadBits(2);
            h.IsMotionModeSwitchable = r.ReadBit();
            h.UseRefFrameMvs = !h.ErrorResilientMode && s.EnableRefFrameMvs && r.ReadBit();
            for (int i = 0; i < RefsPerFrame; i++)
            {
                RefPicture reference = Slots[h.RefFrameIdx[i]]!;
                if (2 * h.FrameWidth < reference.UpscaledWidth || 2 * h.FrameHeight < reference.FrameHeight
                    || h.FrameWidth > 16 * reference.UpscaledWidth || h.FrameHeight > 16 * reference.FrameHeight)
                {
                    throw new VideoDataException("An AV1 reference frame is too large or too small to predict from.");
                }

                int hint = RefOrderHint[h.RefFrameIdx[i]];
                h.OrderHints[LastFrame + i] = hint;
                h.RefFrameSignBias[LastFrame + i] = s.EnableOrderHint && RelativeDistance(hint, h.OrderHint) > 0;
            }
        }

        h.DisableFrameEndUpdateCdf = s.ReducedStillPictureHeader || h.DisableCdfUpdate || r.ReadBit();
        h.MiCols = 2 * ((h.FrameWidth + 7) >> 3);
        h.MiRows = 2 * ((h.FrameHeight + 7) >> 3);
        RefPicture? primary = null;
        if (h.PrimaryRefFrame == PrimaryRefNone)
        {
            Av1Cdf.DefaultNonCoefficient.CopyTo(FrameCdfs);
            SetupPastIndependence();
        }
        else
        {
            primary = Slots[h.RefFrameIdx[h.PrimaryRefFrame]]!;
            LoadCdfs(primary);
            primary.GmParams.CopyTo(h.PrevGmParams, 0);
            primary.LoopFilterRefDeltas.CopyTo(h.LoopFilterRefDeltas, 0);
            primary.LoopFilterModeDeltas.CopyTo(h.LoopFilterModeDeltas, 0);
            primary.FeatureEnabled.CopyTo(h.FeatureEnabled, 0);
            primary.FeatureData.CopyTo(h.FeatureData, 0);
        }

        TileInfo(ref r);
        QuantizationParams(ref r);
        SegmentationParams(ref r);
        h.DeltaQRes = 0;
        h.DeltaQPresent = h.BaseQIdx > 0 && r.ReadBit();
        if (h.DeltaQPresent)
        {
            h.DeltaQRes = (int)r.ReadBits(2);
        }

        h.DeltaLfPresent = false;
        h.DeltaLfRes = 0;
        h.DeltaLfMulti = false;
        if (h.DeltaQPresent)
        {
            if (!h.AllowIntrabc)
            {
                h.DeltaLfPresent = r.ReadBit();
            }

            if (h.DeltaLfPresent)
            {
                h.DeltaLfRes = (int)r.ReadBits(2);
                h.DeltaLfMulti = r.ReadBit();
            }
        }

        if (primary is null)
        {
            LoadCoefficientCdfs(h.BaseQIdx);
        }

        LoadPreviousSegmentIds(primary);
        h.CodedLossless = true;
        for (int segment = 0; segment < MaxSegments; segment++)
        {
            bool lossless = h.GetQIndex(true, segment, 0) == 0 && h.DeltaQYDc == 0 && h.DeltaQUAc == 0 && h.DeltaQUDc == 0
                && h.DeltaQVAc == 0 && h.DeltaQVDc == 0;
            h.LosslessArray[segment] = lossless;
            h.CodedLossless &= lossless;
            if (h.UsingQmatrix)
            {
                h.SegQmLevel[segment] = lossless ? 15 : h.QmY;
                h.SegQmLevel[8 + segment] = lossless ? 15 : h.QmU;
                h.SegQmLevel[16 + segment] = lossless ? 15 : h.QmV;
            }
        }

        h.AllLossless = h.CodedLossless && h.FrameWidth == h.UpscaledWidth;
        LoopFilterParams(ref r);
        CdefParams(ref r);
        LrParams(ref r);
        h.TxMode = h.CodedLossless ? OnlyTx4x4 : r.ReadBit() ? TxModeSelect : TxModeLargest;
        h.ReferenceSelect = !h.FrameIsIntra && r.ReadBit();
        SkipModeParams(ref r);
        h.AllowWarpedMotion = !h.FrameIsIntra && !h.ErrorResilientMode && s.EnableWarpedMotion && r.ReadBit();
        h.ReducedTxSet = r.ReadBit();
        GlobalMotionParams(ref r);
        FilmGrainParams(ref r);
    }

    private int RelativeDistance(int a, int b)
    {
        if (!Sequence.EnableOrderHint)
        {
            return 0;
        }

        int diff = a - b;
        int m = 1 << (Sequence.OrderHintBits - 1);
        return (diff & (m - 1)) - (diff & m);
    }

    private void MarkRefFrames(int idLen)
    {
        int diffLen = Sequence.DeltaFrameIdLength;
        int current = Header.CurrentFrameId;
        for (int i = 0; i < NumRefFrames; i++)
        {
            if (Slots[i] is not { } slot)
            {
                continue;
            }

            int id = slot.CurrentFrameId;
            if (current > (1 << diffLen))
            {
                if (id > current || id < current - (1 << diffLen))
                {
                    RefValid[i] = false;
                }
            }
            else if (id > current && id < (1 << idLen) + current - (1 << diffLen))
            {
                RefValid[i] = false;
            }
        }
    }

    private void FrameSize(ref BitReader r, bool sizeOverride)
    {
        SequenceHeader s = Sequence;
        FrameHeader h = Header;
        if (sizeOverride)
        {
            h.FrameWidth = (int)r.ReadBits(s.FrameWidthBits) + 1;
            h.FrameHeight = (int)r.ReadBits(s.FrameHeightBits) + 1;
        }
        else
        {
            h.FrameWidth = s.MaxFrameWidth;
            h.FrameHeight = s.MaxFrameHeight;
        }

        SuperresParams(ref r);
    }

    private void SuperresParams(ref BitReader r)
    {
        FrameHeader h = Header;
        h.UseSuperres = Sequence.EnableSuperres && r.ReadBit();
        h.SuperresDenom = h.UseSuperres ? (int)r.ReadBits(3) + 9 : 8;
        h.UpscaledWidth = h.FrameWidth;
        h.FrameWidth = ((h.UpscaledWidth * 8) + (h.SuperresDenom / 2)) / h.SuperresDenom;
        _options.CheckPictureSize(h.UpscaledWidth, h.FrameHeight);
    }

    private void RenderSize(ref BitReader r)
    {
        FrameHeader h = Header;
        if (r.ReadBit())
        {
            h.RenderWidth = (int)r.ReadBits(16) + 1;
            h.RenderHeight = (int)r.ReadBits(16) + 1;
        }
        else
        {
            h.RenderWidth = h.UpscaledWidth;
            h.RenderHeight = h.FrameHeight;
        }
    }

    private void FrameSizeWithRefs(ref BitReader r, bool sizeOverride)
    {
        FrameHeader h = Header;
        for (int i = 0; i < RefsPerFrame; i++)
        {
            if (r.ReadBit())
            {
                RefPicture reference = Slots[h.RefFrameIdx[i]]!;
                h.FrameWidth = reference.UpscaledWidth;
                h.FrameHeight = reference.FrameHeight;
                h.RenderWidth = reference.RenderWidth;
                h.RenderHeight = reference.RenderHeight;
                SuperresParams(ref r);
                return;
            }
        }

        FrameSize(ref r, sizeOverride);
        RenderSize(ref r);
    }

    // Section 7.8.
    private void SetFrameRefs(int lastFrameIdx, int goldFrameIdx)
    {
        FrameHeader h = Header;
        Span<int> index = h.RefFrameIdx;
        index.Fill(-1);
        index[LastFrame - LastFrame] = lastFrameIdx;
        index[GoldenFrame - LastFrame] = goldFrameIdx;
        Span<bool> used = stackalloc bool[NumRefFrames];
        used[lastFrameIdx] = true;
        used[goldFrameIdx] = true;
        int currentHint = 1 << (Sequence.OrderHintBits - 1);
        Span<int> shifted = stackalloc int[NumRefFrames];
        for (int i = 0; i < NumRefFrames; i++)
        {
            shifted[i] = currentHint + RelativeDistance(RefOrderHint[i], h.OrderHint);
        }

        // ALTREF: the latest backward reference; BWDREF and ALTREF2: the earliest ones.
        ReadOnlySpan<int> backward = [AltRefFrame, BwdRefFrame, AltRef2Frame];
        for (int n = 0; n < backward.Length; n++)
        {
            int best = -1;
            int bestHint = 0;
            for (int i = 0; i < NumRefFrames; i++)
            {
                int hint = shifted[i];
                if (!used[i] && hint >= currentHint && (best < 0 || (n == 0 ? hint >= bestHint : hint < bestHint)))
                {
                    best = i;
                    bestHint = hint;
                }
            }

            if (best >= 0)
            {
                index[backward[n] - LastFrame] = best;
                used[best] = true;
            }
        }

        ReadOnlySpan<int> forward = [Last2Frame, Last3Frame, BwdRefFrame, AltRef2Frame, AltRefFrame];
        foreach (int refFrame in forward)
        {
            if (index[refFrame - LastFrame] >= 0)
            {
                continue;
            }

            int best = -1;
            int bestHint = 0;
            for (int i = 0; i < NumRefFrames; i++)
            {
                int hint = shifted[i];
                if (!used[i] && hint < currentHint && (best < 0 || hint >= bestHint))
                {
                    best = i;
                    bestHint = hint;
                }
            }

            if (best >= 0)
            {
                index[refFrame - LastFrame] = best;
                used[best] = true;
            }
        }

        int earliest = -1;
        int earliestHint = 0;
        for (int i = 0; i < NumRefFrames; i++)
        {
            if (earliest < 0 || shifted[i] < earliestHint)
            {
                earliest = i;
                earliestHint = shifted[i];
            }
        }

        for (int i = 0; i < RefsPerFrame; i++)
        {
            if (index[i] < 0)
            {
                index[i] = earliest;
            }
        }
    }

    private void SetupPastIndependence()
    {
        FrameHeader h = Header;
        Array.Clear(h.FeatureEnabled);
        Array.Clear(h.FeatureData);
        for (int i = 0; i < h.PrevGmParams.Length; i++)
        {
            h.PrevGmParams[i] = i % 6 % 3 == 2 ? 1 << WarpedModelPrecBits : 0;
        }

        h.LoopFilterDeltaEnabled = true;
        DefaultRefDeltas.CopyTo(h.LoopFilterRefDeltas, 0);
        Array.Clear(h.LoopFilterModeDeltas);
    }

    private static int TileLog2(int blockSize, int target)
    {
        int k = 0;
        while ((blockSize << k) < target)
        {
            k++;
        }

        return k;
    }

    private void TileInfo(ref BitReader r)
    {
        FrameHeader h = Header;
        bool large = Sequence.Use128x128Superblock;
        int sbCols = large ? (h.MiCols + 31) >> 5 : (h.MiCols + 15) >> 4;
        int sbRows = large ? (h.MiRows + 31) >> 5 : (h.MiRows + 15) >> 4;
        int sbShift = large ? 5 : 4;
        int sbSize = sbShift + 2;
        int maxTileWidthSb = 4096 >> sbSize;
        int maxTileAreaSb = (4096 * 2304) >> (2 * sbSize);
        int minLog2TileCols = TileLog2(maxTileWidthSb, sbCols);
        int maxLog2TileCols = TileLog2(1, Math.Min(sbCols, 64));
        int maxLog2TileRows = TileLog2(1, Math.Min(sbRows, 64));
        int minLog2Tiles = Math.Max(minLog2TileCols, TileLog2(maxTileAreaSb, sbRows * sbCols));
        if (r.ReadBit())
        {
            h.TileColsLog2 = minLog2TileCols;
            while (h.TileColsLog2 < maxLog2TileCols && r.ReadBit())
            {
                h.TileColsLog2++;
            }

            int tileWidthSb = (sbCols + (1 << h.TileColsLog2) - 1) >> h.TileColsLog2;
            int i = 0;
            for (int start = 0; start < sbCols && i < 64; start += tileWidthSb)
            {
                h.MiColStarts[i++] = start << sbShift;
            }

            h.MiColStarts[i] = h.MiCols;
            h.TileCols = i;
            h.TileRowsLog2 = Math.Max(minLog2Tiles - h.TileColsLog2, 0);
            while (h.TileRowsLog2 < maxLog2TileRows && r.ReadBit())
            {
                h.TileRowsLog2++;
            }

            int tileHeightSb = (sbRows + (1 << h.TileRowsLog2) - 1) >> h.TileRowsLog2;
            i = 0;
            for (int start = 0; start < sbRows && i < 64; start += tileHeightSb)
            {
                h.MiRowStarts[i++] = start << sbShift;
            }

            h.MiRowStarts[i] = h.MiRows;
            h.TileRows = i;
        }
        else
        {
            int widest = 0;
            int start = 0;
            int i = 0;
            for (; start < sbCols; i++)
            {
                if (i == 64)
                {
                    throw new VideoDataException("Too many AV1 tile columns.");
                }

                h.MiColStarts[i] = start << sbShift;
                int size = ReadNs(ref r, Math.Min(sbCols - start, maxTileWidthSb)) + 1;
                widest = Math.Max(size, widest);
                start += size;
            }

            h.MiColStarts[i] = h.MiCols;
            h.TileCols = i;
            h.TileColsLog2 = TileLog2(1, i);
            maxTileAreaSb = minLog2Tiles > 0 ? (sbRows * sbCols) >> (minLog2Tiles + 1) : sbRows * sbCols;
            int maxTileHeightSb = Math.Max(maxTileAreaSb / widest, 1);
            start = 0;
            for (i = 0; start < sbRows; i++)
            {
                if (i == 64)
                {
                    throw new VideoDataException("Too many AV1 tile rows.");
                }

                h.MiRowStarts[i] = start << sbShift;
                start += ReadNs(ref r, Math.Min(sbRows - start, maxTileHeightSb)) + 1;
            }

            h.MiRowStarts[i] = h.MiRows;
            h.TileRows = i;
            h.TileRowsLog2 = TileLog2(1, i);
        }

        h.ContextUpdateTileId = 0;
        if (h.TileColsLog2 > 0 || h.TileRowsLog2 > 0)
        {
            h.ContextUpdateTileId = (int)r.ReadBits(h.TileRowsLog2 + h.TileColsLog2);
            h.TileSizeBytes = (int)r.ReadBits(2) + 1;
            if (h.ContextUpdateTileId >= h.TileCols * h.TileRows)
            {
                throw new VideoDataException("Invalid AV1 context_update_tile_id.");
            }
        }
    }

    private static int ReadNs(ref BitReader r, int n)
    {
        int w = 32 - int.LeadingZeroCount(n);
        int m = (1 << w) - n;
        int v = (int)r.ReadBits(w - 1);
        return v < m ? v : (v << 1) - m + (int)r.ReadBits(1);
    }

    private static int ReadSu(ref BitReader r, int bits)
    {
        int value = (int)r.ReadBits(bits);
        int sign = 1 << (bits - 1);
        return (value & sign) != 0 ? value - (2 * sign) : value;
    }

    private static int ReadDeltaQ(ref BitReader r) => r.ReadBit() ? ReadSu(ref r, 7) : 0;

    private void QuantizationParams(ref BitReader r)
    {
        FrameHeader h = Header;
        h.BaseQIdx = (int)r.ReadBits(8);
        h.DeltaQYDc = ReadDeltaQ(ref r);
        h.DeltaQUDc = h.DeltaQUAc = h.DeltaQVDc = h.DeltaQVAc = 0;
        if (Sequence.NumPlanes > 1)
        {
            bool different = Sequence.SeparateUvDeltaQ && r.ReadBit();
            h.DeltaQUDc = ReadDeltaQ(ref r);
            h.DeltaQUAc = ReadDeltaQ(ref r);
            if (different)
            {
                h.DeltaQVDc = ReadDeltaQ(ref r);
                h.DeltaQVAc = ReadDeltaQ(ref r);
            }
            else
            {
                h.DeltaQVDc = h.DeltaQUDc;
                h.DeltaQVAc = h.DeltaQUAc;
            }
        }

        h.UsingQmatrix = r.ReadBit();
        if (h.UsingQmatrix)
        {
            h.QmY = (int)r.ReadBits(4);
            h.QmU = (int)r.ReadBits(4);
            h.QmV = !Sequence.SeparateUvDeltaQ ? h.QmU : (int)r.ReadBits(4);
        }
    }

    private void SegmentationParams(ref BitReader r)
    {
        FrameHeader h = Header;
        h.SegmentationEnabled = r.ReadBit();
        h.SegmentationUpdateMap = false;
        h.SegmentationTemporalUpdate = false;
        if (h.SegmentationEnabled)
        {
            bool updateData = true;
            if (h.PrimaryRefFrame == PrimaryRefNone)
            {
                h.SegmentationUpdateMap = true;
            }
            else
            {
                h.SegmentationUpdateMap = r.ReadBit();
                if (h.SegmentationUpdateMap)
                {
                    h.SegmentationTemporalUpdate = r.ReadBit();
                }

                updateData = r.ReadBit();
            }

            if (updateData)
            {
                for (int i = 0; i < MaxSegments; i++)
                {
                    for (int j = 0; j < SegLvlMax; j++)
                    {
                        bool enabled = r.ReadBit();
                        h.FeatureEnabled[(i * 8) + j] = enabled;
                        int value = 0;
                        if (enabled)
                        {
                            int bits = SegmentationFeatureBits[j];
                            int limit = SegmentationFeatureMax[j];
                            value = j < 5
                                ? Math.Clamp(ReadSu(ref r, 1 + bits), -limit, limit)
                                : Math.Clamp((int)r.ReadBits(bits), 0, limit);
                        }

                        h.FeatureData[(i * 8) + j] = (short)value;
                    }
                }
            }
        }
        else
        {
            Array.Clear(h.FeatureEnabled);
            Array.Clear(h.FeatureData);
        }

        h.SegIdPreSkip = false;
        h.LastActiveSegId = 0;
        for (int i = 0; i < 64; i++)
        {
            if (h.FeatureEnabled[i])
            {
                h.LastActiveSegId = i >> 3;
                h.SegIdPreSkip |= (i & 7) >= 5;
            }
        }
    }

    private void LoopFilterParams(ref BitReader r)
    {
        FrameHeader h = Header;
        Array.Clear(h.LoopFilterLevel);
        h.LoopFilterSharpness = 0;
        if (h.CodedLossless || h.AllowIntrabc)
        {
            DefaultRefDeltas.CopyTo(h.LoopFilterRefDeltas, 0);
            Array.Clear(h.LoopFilterModeDeltas);
            h.LoopFilterDeltaEnabled = false;
            return;
        }

        h.LoopFilterLevel[0] = (int)r.ReadBits(6);
        h.LoopFilterLevel[1] = (int)r.ReadBits(6);
        if (Sequence.NumPlanes > 1 && (h.LoopFilterLevel[0] != 0 || h.LoopFilterLevel[1] != 0))
        {
            h.LoopFilterLevel[2] = (int)r.ReadBits(6);
            h.LoopFilterLevel[3] = (int)r.ReadBits(6);
        }

        h.LoopFilterSharpness = (int)r.ReadBits(3);
        h.LoopFilterDeltaEnabled = r.ReadBit();
        if (h.LoopFilterDeltaEnabled && r.ReadBit())
        {
            for (int i = 0; i < TotalRefsPerFrame; i++)
            {
                if (r.ReadBit())
                {
                    h.LoopFilterRefDeltas[i] = (sbyte)ReadSu(ref r, 7);
                }
            }

            for (int i = 0; i < 2; i++)
            {
                if (r.ReadBit())
                {
                    h.LoopFilterModeDeltas[i] = (sbyte)ReadSu(ref r, 7);
                }
            }
        }
    }

    private void CdefParams(ref BitReader r)
    {
        FrameHeader h = Header;
        if (h.CodedLossless || h.AllowIntrabc || !Sequence.EnableCdef)
        {
            h.CdefBits = 0;
            h.CdefYPriStrength[0] = h.CdefYSecStrength[0] = h.CdefUvPriStrength[0] = h.CdefUvSecStrength[0] = 0;
            h.CdefDamping = 3;
            return;
        }

        h.CdefDamping = (int)r.ReadBits(2) + 3;
        h.CdefBits = (int)r.ReadBits(2);
        for (int i = 0; i < (1 << h.CdefBits); i++)
        {
            h.CdefYPriStrength[i] = (int)r.ReadBits(4);
            h.CdefYSecStrength[i] = (int)r.ReadBits(2);
            if (h.CdefYSecStrength[i] == 3)
            {
                h.CdefYSecStrength[i]++;
            }

            h.CdefUvPriStrength[i] = h.CdefUvSecStrength[i] = 0;
            if (Sequence.NumPlanes > 1)
            {
                h.CdefUvPriStrength[i] = (int)r.ReadBits(4);
                h.CdefUvSecStrength[i] = (int)r.ReadBits(2);
                if (h.CdefUvSecStrength[i] == 3)
                {
                    h.CdefUvSecStrength[i]++;
                }
            }
        }
    }

    private void LrParams(ref BitReader r)
    {
        FrameHeader h = Header;
        Array.Clear(h.FrameRestorationType);
        h.UsesLr = false;
        if (h.AllLossless || h.AllowIntrabc || !Sequence.EnableRestoration)
        {
            return;
        }

        ReadOnlySpan<byte> remap = [RestoreNone, RestoreSwitchable, RestoreWiener, RestoreSgrproj];
        bool usesChroma = false;
        for (int i = 0; i < Sequence.NumPlanes; i++)
        {
            h.FrameRestorationType[i] = remap[(int)r.ReadBits(2)];
            if (h.FrameRestorationType[i] != RestoreNone)
            {
                h.UsesLr = true;
                usesChroma |= i > 0;
            }
        }

        if (h.UsesLr)
        {
            int shift = (int)r.ReadBits(1);
            if (Sequence.Use128x128Superblock)
            {
                shift++;
            }
            else if (shift != 0)
            {
                shift += (int)r.ReadBits(1);
            }

            h.LoopRestorationSize[0] = 256 >> (2 - shift);
            int uvShift = usesChroma ? (int)r.ReadBits(1) : 0;
            h.LoopRestorationSize[1] = h.LoopRestorationSize[2] = h.LoopRestorationSize[0] >> uvShift;
        }
    }

    private void SkipModeParams(ref BitReader r)
    {
        FrameHeader h = Header;
        h.SkipModePresent = false;
        if (h.FrameIsIntra || !h.ReferenceSelect || !Sequence.EnableOrderHint)
        {
            return;
        }

        int forwardIdx = -1;
        int backwardIdx = -1;
        int forwardHint = 0;
        int backwardHint = 0;
        for (int i = 0; i < RefsPerFrame; i++)
        {
            int hint = RefOrderHint[h.RefFrameIdx[i]];
            if (RelativeDistance(hint, h.OrderHint) < 0)
            {
                if (forwardIdx < 0 || RelativeDistance(hint, forwardHint) > 0)
                {
                    forwardIdx = i;
                    forwardHint = hint;
                }
            }
            else if (RelativeDistance(hint, h.OrderHint) > 0 && (backwardIdx < 0 || RelativeDistance(hint, backwardHint) < 0))
            {
                backwardIdx = i;
                backwardHint = hint;
            }
        }

        if (forwardIdx < 0)
        {
            return;
        }

        int other = backwardIdx;
        if (other < 0)
        {
            int secondHint = 0;
            for (int i = 0; i < RefsPerFrame; i++)
            {
                int hint = RefOrderHint[h.RefFrameIdx[i]];
                if (RelativeDistance(hint, forwardHint) < 0 && (other < 0 || RelativeDistance(hint, secondHint) > 0))
                {
                    other = i;
                    secondHint = hint;
                }
            }

            if (other < 0)
            {
                return;
            }
        }

        h.SkipModeFrame0 = LastFrame + Math.Min(forwardIdx, other);
        h.SkipModeFrame1 = LastFrame + Math.Max(forwardIdx, other);
        h.SkipModePresent = r.ReadBit();
    }

    private void GlobalMotionParams(ref BitReader r)
    {
        FrameHeader h = Header;
        for (int reference = 0; reference < 8; reference++)
        {
            h.GmType[reference] = Identity;
            for (int i = 0; i < 6; i++)
            {
                h.GmParams[(reference * 6) + i] = i % 3 == 2 ? 1 << WarpedModelPrecBits : 0;
            }
        }

        if (h.FrameIsIntra)
        {
            return;
        }

        for (int reference = LastFrame; reference <= AltRefFrame; reference++)
        {
            int type = Identity;
            if (r.ReadBit())
            {
                type = r.ReadBit() ? RotZoom : r.ReadBit() ? Translation : Affine;
            }

            h.GmType[reference] = type;
            int b = reference * 6;
            if (type >= RotZoom)
            {
                GlobalParam(ref r, type, reference, 2);
                GlobalParam(ref r, type, reference, 3);
                if (type == Affine)
                {
                    GlobalParam(ref r, type, reference, 4);
                    GlobalParam(ref r, type, reference, 5);
                }
                else
                {
                    h.GmParams[b + 4] = -h.GmParams[b + 3];
                    h.GmParams[b + 5] = h.GmParams[b + 2];
                }
            }

            if (type >= Translation)
            {
                GlobalParam(ref r, type, reference, 0);
                GlobalParam(ref r, type, reference, 1);
            }
        }
    }

    private void GlobalParam(ref BitReader r, int type, int reference, int idx)
    {
        FrameHeader h = Header;
        int absBits = 12;
        int precBits = 15;
        if (idx < 2)
        {
            if (type == Translation)
            {
                int coarse = h.AllowHighPrecisionMv ? 0 : 1;
                absBits = 9 - coarse;
                precBits = 3 - coarse;
            }
            else
            {
                precBits = 6;
            }
        }

        int precDiff = WarpedModelPrecBits - precBits;
        int round = idx % 3 == 2 ? 1 << WarpedModelPrecBits : 0;
        int sub = idx % 3 == 2 ? 1 << precBits : 0;
        int mx = 1 << absBits;
        int n = (reference * 6) + idx;
        int previous = (h.PrevGmParams[n] >> precDiff) - sub;

        // decode_signed_subexp_with_ref( -mx, mx + 1, previous )
        int low = -mx;
        int count = mx + 1 - low;
        int centre = previous - low;
        int v = DecodeSubexp(ref r, count);
        int x = (centre << 1) <= count ? InverseRecenter(centre, v) : count - 1 - InverseRecenter(count - 1 - centre, v);
        h.GmParams[n] = ((x + low) << precDiff) + round;
    }

    private static int DecodeSubexp(ref BitReader r, int count)
    {
        int i = 0;
        int mk = 0;
        const int K = 3;
        while (true)
        {
            int b2 = i != 0 ? K + i - 1 : K;
            int a = 1 << b2;
            if (count <= mk + (3 * a))
            {
                return ReadNs(ref r, count - mk) + mk;
            }

            if (!r.ReadBit())
            {
                return (int)r.ReadBits(b2) + mk;
            }

            i++;
            mk += a;
        }
    }

    private static int InverseRecenter(int reference, int v)
    {
        if (v > 2 * reference)
        {
            return v;
        }

        return (v & 1) != 0 ? reference - ((v + 1) >> 1) : reference + (v >> 1);
    }

    private void FilmGrainParams(ref BitReader r)
    {
        SequenceHeader s = Sequence;
        FrameHeader h = Header;
        h.FilmGrain = default;
        if (!s.FilmGrainParamsPresent || (!h.ShowFrame && !h.ShowableFrame) || !r.ReadBit())
        {
            return;
        }

        ref FilmGrainParams g = ref h.FilmGrain;
        g.ApplyGrain = true;
        g.GrainSeed = (int)r.ReadBits(16);
        g.UpdateGrain = h.FrameType != InterFrame || r.ReadBit();
        if (!g.UpdateGrain)
        {
            int index = (int)r.ReadBits(3);
            if (Array.IndexOf(h.RefFrameIdx, index) < 0)
            {
                throw new VideoDataException("AV1 film grain refers to a frame that is not a reference.");
            }

            int seed = g.GrainSeed;
            g = Slots[index]!.FilmGrain;
            g.GrainSeed = seed;
            return;
        }

        g.NumYPoints = ReadPoints(ref r, 14, g.PointYValue, g.PointYScaling);
        g.ChromaScalingFromLuma = !s.MonoChrome && r.ReadBit();
        if (!s.MonoChrome && !g.ChromaScalingFromLuma && g.NumYPoints != 0)
        {
            g.NumCbPoints = ReadPoints(ref r, 10, g.PointCbValue, g.PointCbScaling);
            g.NumCrPoints = ReadPoints(ref r, 10, g.PointCrValue, g.PointCrScaling);
        }

        if (g.NumCbPoints == 0 != (g.NumCrPoints == 0))
        {
            throw new VideoDataException("AV1 film grain must cover both chroma planes or neither.");
        }

        g.GrainScalingMinus8 = (int)r.ReadBits(2);
        g.ArCoeffLag = (int)r.ReadBits(2);
        int lumaPositions = 2 * g.ArCoeffLag * (g.ArCoeffLag + 1);
        int chromaPositions = lumaPositions;
        if (g.NumYPoints != 0)
        {
            chromaPositions++;
            for (int i = 0; i < lumaPositions; i++)
            {
                g.ArCoeffsYPlus128[i] = (byte)r.ReadBits(8);
            }
        }

        if (g.ChromaScalingFromLuma || g.NumCbPoints != 0)
        {
            for (int i = 0; i < chromaPositions; i++)
            {
                g.ArCoeffsCbPlus128[i] = (byte)r.ReadBits(8);
            }
        }

        if (g.ChromaScalingFromLuma || g.NumCrPoints != 0)
        {
            for (int i = 0; i < chromaPositions; i++)
            {
                g.ArCoeffsCrPlus128[i] = (byte)r.ReadBits(8);
            }
        }

        g.ArCoeffShiftMinus6 = (int)r.ReadBits(2);
        g.GrainScaleShift = (int)r.ReadBits(2);
        if (g.NumCbPoints != 0)
        {
            g.CbMult = (int)r.ReadBits(8);
            g.CbLumaMult = (int)r.ReadBits(8);
            g.CbOffset = (int)r.ReadBits(9);
        }

        if (g.NumCrPoints != 0)
        {
            g.CrMult = (int)r.ReadBits(8);
            g.CrLumaMult = (int)r.ReadBits(8);
            g.CrOffset = (int)r.ReadBits(9);
        }

        g.OverlapFlag = r.ReadBit();
        g.ClipToRestrictedRange = r.ReadBit();
    }

    private static int ReadPoints(ref BitReader r, int maximum, Span<byte> values, Span<byte> scaling)
    {
        int count = (int)r.ReadBits(4);
        if (count > maximum)
        {
            throw new VideoDataException("Too many AV1 film grain points.");
        }

        for (int i = 0; i < count; i++)
        {
            values[i] = (byte)r.ReadBits(8);
            scaling[i] = (byte)r.ReadBits(8);
            if (i > 0 && values[i] <= values[i - 1])
            {
                throw new VideoDataException("AV1 film grain points are out of order.");
            }
        }

        return count;
    }

    private void LoadCdfs(RefPicture source)
    {
        source.Cdfs.CopyTo(FrameCdfs, 0);
        foreach (ushort position in Av1Cdf.CounterPositions)
        {
            FrameCdfs[position] = 0;
        }
    }

    private void LoadCoefficientCdfs(int baseQIdx)
    {
        ReadOnlySpan<ushort> source = baseQIdx <= 20 ? Av1Cdf.DefaultCoefficient0
            : baseQIdx <= 60 ? Av1Cdf.DefaultCoefficient1
            : baseQIdx <= 120 ? Av1Cdf.DefaultCoefficient2
            : Av1Cdf.DefaultCoefficient3;
        source.CopyTo(FrameCdfs.AsSpan(Av1Cdf.NonCoefficientLength));
    }
}
