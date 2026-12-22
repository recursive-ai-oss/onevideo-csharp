using static RecursiveAI.OneVideo.Av1.Av1Constants;
using T = RecursiveAI.OneVideo.Av1.Av1Tables;

namespace RecursiveAI.OneVideo.Av1;

// The syntax of inter blocks and motion vectors (sections 5.11.18 to 5.11.32).
internal sealed partial class TileDecoder
{
    private bool _leftIntra;
    private bool _aboveIntra;
    private bool _leftSingle;
    private bool _aboveSingle;
    private int _leftRef0;
    private int _leftRef1;
    private int _aboveRef0;
    private int _aboveRef1;

    private void InterFrameModeInfo()
    {
        FrameHeader h = _header;
        _leftRef0 = IntraFrame;
        _leftRef1 = None;
        _aboveRef0 = IntraFrame;
        _aboveRef1 = None;
        if (_availL)
        {
            ref BlockInfo left = ref At(_miRow, _miCol - 1);
            _leftRef0 = left.Ref0;
            _leftRef1 = left.Ref1;
        }

        if (_availU)
        {
            ref BlockInfo above = ref At(_miRow - 1, _miCol);
            _aboveRef0 = above.Ref0;
            _aboveRef1 = above.Ref1;
        }

        _leftIntra = _leftRef0 <= IntraFrame;
        _aboveIntra = _aboveRef0 <= IntraFrame;
        _leftSingle = _leftRef1 <= IntraFrame;
        _aboveSingle = _aboveRef1 <= IntraFrame;
        _segmentId = 0;
        InterSegmentId(true);
        ReadSkipMode();
        if (_b.SkipMode)
        {
            _b.Skip = true;
        }
        else
        {
            ReadSkip();
        }

        if (!h.SegIdPreSkip)
        {
            InterSegmentId(false);
        }

        _lossless = h.LosslessArray[_segmentId];
        ReadCdef();
        ReadDeltaQIndex();
        ReadDeltaLf();
        _readDeltas = false;
        ReadIsInter();
        if (_b.IsInter)
        {
            InterBlockModeInfo();
        }
        else
        {
            _b.Ref0 = IntraFrame;
            _b.Ref1 = None;
            _b.YMode = (byte)Read(Av1Cdf.YMode + (T.SizeGroup[_miSize] * 14), 13);
            IntraRemainder();
        }
    }

    private void InterSegmentId(bool preSkip)
    {
        FrameHeader h = _header;
        if (!h.SegmentationEnabled)
        {
            _segmentId = 0;
            return;
        }

        int predicted = PredictedSegmentId();
        if (!h.SegmentationUpdateMap)
        {
            _segmentId = predicted;
            return;
        }

        if (preSkip && !h.SegIdPreSkip)
        {
            _segmentId = 0;
            return;
        }

        if (!preSkip && _b.Skip)
        {
            SetSegPredContext(0);
            ReadSegmentId();
            return;
        }

        if (h.SegmentationTemporalUpdate)
        {
            int ctx = _leftSegPred[_miRow] + _aboveSegPred[_miCol];
            int isPredicted = Read(Av1Cdf.SegmentIdPredicted + (ctx * 3), 2);
            if (isPredicted != 0)
            {
                _segmentId = predicted;
            }
            else
            {
                ReadSegmentId();
            }

            SetSegPredContext((byte)isPredicted);
        }
        else
        {
            ReadSegmentId();
        }
    }

    private void SetSegPredContext(byte value)
    {
        _aboveSegPred.AsSpan(_miCol, _bw4).Fill(value);
        _leftSegPred.AsSpan(_miRow, _bh4).Fill(value);
    }

    private int PredictedSegmentId()
    {
        int xMis = Math.Min(_miCols - _miCol, _bw4);
        int yMis = Math.Min(_miRows - _miRow, _bh4);
        int segment = 7;
        for (int y = 0; y < yMis; y++)
        {
            for (int x = 0; x < xMis; x++)
            {
                segment = Math.Min(segment, _frame.PrevSegmentIds[((_miRow + y) * _miCols) + _miCol + x]);
            }
        }

        return segment;
    }

    private void ReadSkipMode()
    {
        FrameHeader h = _header;
        if (h.SegFeatureActive(_segmentId, 6) || h.SegFeatureActive(_segmentId, 5) || h.SegFeatureActive(_segmentId, 7)
            || !h.SkipModePresent || BlockWidth(_miSize) < 8 || BlockHeight(_miSize) < 8)
        {
            return;
        }

        int ctx = 0;
        if (_availU && At(_miRow - 1, _miCol).SkipMode)
        {
            ctx++;
        }

        if (_availL && At(_miRow, _miCol - 1).SkipMode)
        {
            ctx++;
        }

        _b.SkipMode = Read(Av1Cdf.SkipMode + (ctx * 3), 2) != 0;
    }

    private void ReadIsInter()
    {
        FrameHeader h = _header;
        if (_b.SkipMode)
        {
            _b.IsInter = true;
        }
        else if (h.SegFeatureActive(_segmentId, 5))
        {
            _b.IsInter = h.FeatureData[(_segmentId * 8) + 5] != IntraFrame;
        }
        else if (h.SegFeatureActive(_segmentId, 7))
        {
            _b.IsInter = true;
        }
        else
        {
            int ctx = 0;
            if (_availU && _availL)
            {
                ctx = _leftIntra && _aboveIntra ? 3 : _leftIntra || _aboveIntra ? 1 : 0;
            }
            else if (_availU || _availL)
            {
                ctx = 2 * ((_availU ? _aboveIntra : _leftIntra) ? 1 : 0);
            }

            _b.IsInter = Read(Av1Cdf.IsInter + (ctx * 3), 2) != 0;
        }
    }

    private void InterBlockModeInfo()
    {
        FrameHeader h = _header;
        ReadRefFrames();
        bool isCompound = _b.Ref1 > IntraFrame;
        FindMvStack(isCompound);
        if (_b.SkipMode)
        {
            _b.YMode = NearestNearestMv;
        }
        else if (h.SegFeatureActive(_segmentId, 6) || h.SegFeatureActive(_segmentId, 7))
        {
            _b.YMode = GlobalMv;
        }
        else if (isCompound)
        {
            int ctx = CompoundModeCtxMap[((_refMvContext >> 1) * 5) + Math.Min(_newMvContext, 4)];
            _b.YMode = (byte)(NearestNearestMv + Read(Av1Cdf.CompoundMode + (ctx * 9), 8));
        }
        else if (Read(Av1Cdf.NewMv + (_newMvContext * 3), 2) == 0)
        {
            _b.YMode = NewMv;
        }
        else if (Read(Av1Cdf.ZeroMv + (_zeroMvContext * 3), 2) == 0)
        {
            _b.YMode = GlobalMv;
        }
        else
        {
            _b.YMode = (byte)(Read(Av1Cdf.RefMv + (_refMvContext * 3), 2) == 0 ? NearestMv : NearMv);
        }

        _refMvIdx = 0;
        if (_b.YMode is NewMv or NewNewMv)
        {
            for (int idx = 0; idx < 2; idx++)
            {
                if (_numMvFound > idx + 1)
                {
                    int drl = Read(Av1Cdf.DrlMode + (_drlCtxStack[idx] * 3), 2);
                    _refMvIdx = idx + drl;
                    if (drl == 0)
                    {
                        break;
                    }
                }
            }
        }
        else if (_b.YMode is NearMv or NearNearMv or NearNewMv or NewNearMv)
        {
            _refMvIdx = 1;
            for (int idx = 1; idx < 3; idx++)
            {
                if (_numMvFound > idx + 1)
                {
                    int drl = Read(Av1Cdf.DrlMode + (_drlCtxStack[idx] * 3), 2);
                    _refMvIdx = idx + drl;
                    if (drl == 0)
                    {
                        break;
                    }
                }
            }
        }

        AssignMv(isCompound);
        ReadInterIntra(isCompound);
        ReadMotionMode(isCompound);
        ReadCompoundType(isCompound);
        if (h.InterpolationFilter == Switchable)
        {
            for (int dir = 0; dir < (_seq.EnableDualFilter ? 2 : 1); dir++)
            {
                byte filter = EightTap;
                if (NeedsInterpFilter())
                {
                    filter = (byte)Read(Av1Cdf.InterpFilter + (InterpFilterContext(dir) * 4), 3);
                }

                if (dir == 0)
                {
                    _b.InterpFilter0 = filter;
                }
                else
                {
                    _b.InterpFilter1 = filter;
                }
            }

            if (!_seq.EnableDualFilter)
            {
                _b.InterpFilter1 = _b.InterpFilter0;
            }
        }
        else
        {
            _b.InterpFilter0 = (byte)h.InterpolationFilter;
            _b.InterpFilter1 = (byte)h.InterpolationFilter;
        }
    }

    private static ReadOnlySpan<byte> CompoundModeCtxMap => [0, 1, 1, 1, 1, 1, 2, 3, 4, 4, 4, 4, 5, 6, 7];

    private bool NeedsInterpFilter()
    {
        bool large = Math.Min(BlockWidth(_miSize), BlockHeight(_miSize)) >= 8;
        int[] gm = _header.GmType;
        if (_b.SkipMode || _motionMode == LocalWarp)
        {
            return false;
        }

        if (large && _b.YMode == GlobalMv)
        {
            return gm[_b.Ref0] == Translation;
        }

        if (large && _b.YMode == GlobalGlobalMv)
        {
            return gm[_b.Ref0] == Translation || gm[_b.Ref1] == Translation;
        }

        return true;
    }

    private int InterpFilterContext(int dir)
    {
        int ctx = (((dir & 1) * 2) + (_b.Ref1 > IntraFrame ? 1 : 0)) * 4;
        int leftType = 3;
        int aboveType = 3;
        if (_availL)
        {
            ref BlockInfo left = ref At(_miRow, _miCol - 1);
            if (left.Ref0 == _b.Ref0 || left.Ref1 == _b.Ref0)
            {
                leftType = dir == 0 ? left.InterpFilter0 : left.InterpFilter1;
            }
        }

        if (_availU)
        {
            ref BlockInfo above = ref At(_miRow - 1, _miCol);
            if (above.Ref0 == _b.Ref0 || above.Ref1 == _b.Ref0)
            {
                aboveType = dir == 0 ? above.InterpFilter0 : above.InterpFilter1;
            }
        }

        // Neighbours that are intra or use a filter with no context of its own count as absent.
        leftType = Math.Min(leftType, 3);
        aboveType = Math.Min(aboveType, 3);
        if (leftType == aboveType)
        {
            return ctx + leftType;
        }

        if (leftType == 3)
        {
            return ctx + aboveType;
        }

        return ctx + (aboveType == 3 ? leftType : 3);
    }

    private int CountRefs(int frameType)
    {
        int c = 0;
        if (_availU)
        {
            c += _aboveRef0 == frameType ? 1 : 0;
            c += _aboveRef1 == frameType ? 1 : 0;
        }

        if (_availL)
        {
            c += _leftRef0 == frameType ? 1 : 0;
            c += _leftRef1 == frameType ? 1 : 0;
        }

        return c;
    }

    private static int RefCountContext(int a, int b) => a < b ? 0 : a == b ? 1 : 2;

    private int CompRefCtx() => RefCountContext(CountRefs(LastFrame) + CountRefs(Last2Frame), CountRefs(Last3Frame) + CountRefs(GoldenFrame));

    private int CompRefP1Ctx() => RefCountContext(CountRefs(LastFrame), CountRefs(Last2Frame));

    private int CompRefP2Ctx() => RefCountContext(CountRefs(Last3Frame), CountRefs(GoldenFrame));

    private int CompBwdCtx() => RefCountContext(CountRefs(BwdRefFrame) + CountRefs(AltRef2Frame), CountRefs(AltRefFrame));

    private int CompBwdP1Ctx() => RefCountContext(CountRefs(BwdRefFrame), CountRefs(AltRef2Frame));

    private int SingleRefP1Ctx() => RefCountContext(
        CountRefs(LastFrame) + CountRefs(Last2Frame) + CountRefs(Last3Frame) + CountRefs(GoldenFrame),
        CountRefs(BwdRefFrame) + CountRefs(AltRef2Frame) + CountRefs(AltRefFrame));

    private bool ReadSingleRef(int ctx, int index) => Read(Av1Cdf.SingleRef + (((ctx * 6) + index) * 3), 2) != 0;

    private bool ReadCompRef(int ctx, int index) => Read(Av1Cdf.CompRef + (((ctx * 3) + index) * 3), 2) != 0;

    private bool ReadUniCompRef(int ctx, int index) => Read(Av1Cdf.UniCompRef + (((ctx * 3) + index) * 3), 2) != 0;

    private bool ReadCompBwdRef(int ctx, int index) => Read(Av1Cdf.CompBwdRef + (((ctx * 2) + index) * 3), 2) != 0;

    private void SetRefs(int ref0, int ref1)
    {
        _b.Ref0 = (sbyte)ref0;
        _b.Ref1 = (sbyte)ref1;
    }

    private void ReadRefFrames()
    {
        FrameHeader h = _header;
        if (_b.SkipMode)
        {
            SetRefs(h.SkipModeFrame0, h.SkipModeFrame1);
        }
        else if (h.SegFeatureActive(_segmentId, 5))
        {
            int reference = h.FeatureData[(_segmentId * 8) + 5];
            SetRefs(reference, None);
        }
        else if (h.SegFeatureActive(_segmentId, 6) || h.SegFeatureActive(_segmentId, 7))
        {
            SetRefs(LastFrame, None);
        }
        else
        {
            bool compound = h.ReferenceSelect && Math.Min(_bw4, _bh4) >= 2 && Read(Av1Cdf.CompMode + (CompModeContext() * 3), 2) != 0;
            if (compound)
            {
                ReadCompoundRefs();
            }
            else if (ReadSingleRef(SingleRefP1Ctx(), 0))
            {
                if (!ReadSingleRef(CompBwdCtx(), 1))
                {
                    SetRefs(ReadSingleRef(CompBwdP1Ctx(), 5) ? AltRef2Frame : BwdRefFrame, None);
                }
                else
                {
                    SetRefs(AltRefFrame, None);
                }
            }
            else if (ReadSingleRef(CompRefCtx(), 2))
            {
                SetRefs(ReadSingleRef(CompRefP2Ctx(), 4) ? GoldenFrame : Last3Frame, None);
            }
            else
            {
                SetRefs(ReadSingleRef(CompRefP1Ctx(), 3) ? Last2Frame : LastFrame, None);
            }
        }
    }

    private void ReadCompoundRefs()
    {
        // comp_ref_type: 0 is a unidirectional pair.
        if (Read(Av1Cdf.CompRefType + (CompRefTypeContext() * 3), 2) == 0)
        {
            if (ReadUniCompRef(SingleRefP1Ctx(), 0))
            {
                SetRefs(BwdRefFrame, AltRefFrame);
            }
            else if (ReadUniCompRef(RefCountContext(CountRefs(Last2Frame), CountRefs(Last3Frame) + CountRefs(GoldenFrame)), 1))
            {
                SetRefs(LastFrame, ReadUniCompRef(CompRefP2Ctx(), 2) ? GoldenFrame : Last3Frame);
            }
            else
            {
                SetRefs(LastFrame, Last2Frame);
            }

            return;
        }

        int ref0;
        if (!ReadCompRef(CompRefCtx(), 0))
        {
            ref0 = ReadCompRef(CompRefP1Ctx(), 1) ? Last2Frame : LastFrame;
        }
        else
        {
            ref0 = ReadCompRef(CompRefP2Ctx(), 2) ? GoldenFrame : Last3Frame;
        }

        int ref1 = AltRefFrame;
        if (!ReadCompBwdRef(CompBwdCtx(), 0))
        {
            ref1 = ReadCompBwdRef(CompBwdP1Ctx(), 1) ? AltRef2Frame : BwdRefFrame;
        }

        SetRefs(ref0, ref1);
    }

    private static bool IsBackward(int refFrame) => refFrame >= BwdRefFrame;

    private int CompModeContext()
    {
        if (_availU && _availL)
        {
            if (_aboveSingle && _leftSingle)
            {
                return (IsBackward(_aboveRef0) ? 1 : 0) ^ (IsBackward(_leftRef0) ? 1 : 0);
            }

            if (_aboveSingle)
            {
                return 2 + (IsBackward(_aboveRef0) || _aboveIntra ? 1 : 0);
            }

            return _leftSingle ? 2 + (IsBackward(_leftRef0) || _leftIntra ? 1 : 0) : 4;
        }

        if (_availU)
        {
            return _aboveSingle ? (IsBackward(_aboveRef0) ? 1 : 0) : 3;
        }

        if (_availL)
        {
            return _leftSingle ? (IsBackward(_leftRef0) ? 1 : 0) : 3;
        }

        return 1;
    }

    private int CompRefTypeContext()
    {
        bool aboveCompInter = _availU && !_aboveIntra && !_aboveSingle;
        bool leftCompInter = _availL && !_leftIntra && !_leftSingle;
        bool aboveUniComp = aboveCompInter && IsBackward(_aboveRef0) == IsBackward(_aboveRef1);
        bool leftUniComp = leftCompInter && IsBackward(_leftRef0) == IsBackward(_leftRef1);
        if (_availU && !_aboveIntra && _availL && !_leftIntra)
        {
            int sameDir = IsBackward(_aboveRef0) == IsBackward(_leftRef0) ? 1 : 0;
            if (!aboveCompInter && !leftCompInter)
            {
                return 1 + (2 * sameDir);
            }

            if (!aboveCompInter)
            {
                return !leftUniComp ? 1 : 3 + sameDir;
            }

            if (!leftCompInter)
            {
                return !aboveUniComp ? 1 : 3 + sameDir;
            }

            if (!aboveUniComp && !leftUniComp)
            {
                return 0;
            }

            if (!aboveUniComp || !leftUniComp)
            {
                return 2;
            }

            return 3 + ((_aboveRef0 == BwdRefFrame) == (_leftRef0 == BwdRefFrame) ? 1 : 0);
        }

        if (_availU && _availL)
        {
            if (aboveCompInter)
            {
                return 1 + (2 * (aboveUniComp ? 1 : 0));
            }

            return leftCompInter ? 1 + (2 * (leftUniComp ? 1 : 0)) : 2;
        }

        if (aboveCompInter)
        {
            return 4 * (aboveUniComp ? 1 : 0);
        }

        return leftCompInter ? 4 * (leftUniComp ? 1 : 0) : 2;
    }

    private int GetMode(int refList)
    {
        int mode = _b.YMode;
        if (refList == 0)
        {
            return mode switch
            {
                < NearestNearestMv => mode,
                NewNewMv or NewNearestMv or NewNearMv => NewMv,
                NearestNearestMv or NearestNewMv => NearestMv,
                NearNearMv or NearNewMv => NearMv,
                _ => GlobalMv,
            };
        }

        return mode switch
        {
            NewNewMv or NearestNewMv or NearNewMv => NewMv,
            NearestNearestMv or NewNearestMv => NearestMv,
            NearNearMv or NewNearMv => NearMv,
            _ => GlobalMv,
        };
    }

    private void AssignMv(bool isCompound)
    {
        for (int i = 0; i < (isCompound ? 2 : 1); i++)
        {
            int compMode = _b.UseIntrabc ? NewMv : GetMode(i);
            Mv predicted;
            if (_b.UseIntrabc)
            {
                predicted = _refStackMv[0];
                if (predicted == default)
                {
                    predicted = _refStackMv[2];
                }

                if (predicted == default)
                {
                    int sbSize4 = _seq.Use128x128Superblock ? 32 : 16;
                    predicted = _miRow - sbSize4 < _miRowStart
                        ? Mv.From(0, -((sbSize4 * 4) + 256) * 8)
                        : Mv.From(-(sbSize4 * 4 * 8), 0);
                }
            }
            else if (compMode == GlobalMv)
            {
                predicted = _globalMvs[i];
            }
            else
            {
                int pos = compMode == NearestMv ? 0 : _refMvIdx;
                if (compMode == NewMv && _numMvFound <= 1)
                {
                    pos = 0;
                }

                predicted = _refStackMv[(pos * 2) + i];
            }

            Mv mv = predicted;
            if (compMode == NewMv)
            {
                mv = ReadMv(predicted);
            }

            if (i == 0)
            {
                _b.Mv0 = mv;
            }
            else
            {
                _b.Mv1 = mv;
            }
        }

        if (_b.UseIntrabc && !IsIntrabcVectorValid())
        {
            throw new VideoDataException("AV1 intra block copy vector points outside the decoded area.");
        }
    }

    // The intra block copy part of is_mv_valid (section 6.10.25): the source must already be decoded.
    private bool IsIntrabcVectorValid()
    {
        int bw = BlockWidth(_miSize);
        int bh = BlockHeight(_miSize);
        if ((_b.Mv0.Row & 7) != 0 || (_b.Mv0.Col & 7) != 0)
        {
            return false;
        }

        int top = (_miRow * 4) + (_b.Mv0.Row >> 3);
        int left = (_miCol * 4) + (_b.Mv0.Col >> 3);
        int bottom = top + bh;
        int right = left + bw;
        if (_hasChroma)
        {
            if (bw < 8 && _ssx != 0)
            {
                left -= 4;
            }

            if (bh < 8 && _ssy != 0)
            {
                top -= 4;
            }
        }

        if (top < _miRowStart * 4 || left < _miColStart * 4 || bottom > _miRowEnd * 4 || right > _miColEnd * 4)
        {
            return false;
        }

        bool large = _seq.Use128x128Superblock;
        int sbH = large ? 128 : 64;
        int activeSbRow = _miRow * 4 / sbH;
        int activeSb64Col = (_miCol * 4) >> 6;
        int srcSbRow = (bottom - 1) / sbH;
        int srcSb64Col = (right - 1) >> 6;
        int totalSb64PerRow = ((_miColEnd - _miColStart - 1) >> 4) + 1;
        if ((srcSbRow * totalSb64PerRow) + srcSb64Col >= (activeSbRow * totalSb64PerRow) + activeSb64Col - 4)
        {
            return false;
        }

        int gradient = 1 + 4 + (large ? 1 : 0);
        int wfOffset = gradient * (activeSbRow - srcSbRow);
        return srcSbRow <= activeSbRow && srcSb64Col < activeSb64Col - 4 + wfOffset;
    }

    private Mv ReadMv(Mv predicted)
    {
        int ctx = _b.UseIntrabc ? 1 : 0;
        int joint = Read(Av1Cdf.MvJoint + (ctx * 5), 4);
        int row = predicted.Row;
        int col = predicted.Col;
        if (joint is 2 or 3)
        {
            row += ReadMvComponent(ctx, 0);
        }

        if (joint is 1 or 3)
        {
            col += ReadMvComponent(ctx, 1);
        }

        if (Math.Abs(row) >= 1 << 14 || Math.Abs(col) >= 1 << 14)
        {
            throw new VideoDataException("AV1 motion vector out of range.");
        }

        return Mv.From(row, col);
    }

    private int ReadMvComponent(int ctx, int comp)
    {
        FrameHeader h = _header;
        int set = (ctx * 2) + comp;
        int sign = Read(Av1Cdf.MvSign + (set * 3), 2);
        int mvClass = Read(Av1Cdf.MvClass + (set * 12), 11);
        int mag;
        if (mvClass == 0)
        {
            int class0Bit = Read(Av1Cdf.MvClass0Bit + (set * 3), 2);
            int fr = h.ForceIntegerMv ? 3 : Read(Av1Cdf.MvClass0Fr + (((set * 2) + class0Bit) * 5), 4);
            int hp = h.AllowHighPrecisionMv ? Read(Av1Cdf.MvClass0Hp + (set * 3), 2) : 1;
            mag = ((class0Bit << 3) | (fr << 1) | hp) + 1;
        }
        else
        {
            int d = 0;
            for (int i = 0; i < mvClass; i++)
            {
                d |= Read(Av1Cdf.MvBit + (((set * 10) + i) * 3), 2) << i;
            }

            mag = 2 << (mvClass + 2);
            int fr = h.ForceIntegerMv ? 3 : Read(Av1Cdf.MvFr + (set * 5), 4);
            int hp = h.AllowHighPrecisionMv ? Read(Av1Cdf.MvHp + (set * 3), 2) : 1;
            mag += ((d << 3) | (fr << 1) | hp) + 1;
        }

        return sign != 0 ? -mag : mag;
    }

    private void ReadInterIntra(bool isCompound)
    {
        if (_b.SkipMode || !_seq.EnableInterIntraCompound || isCompound || _miSize < Block8x8 || _miSize > Block32x32)
        {
            return;
        }

        int ctx = T.SizeGroup[_miSize] - 1;
        _interIntra = Read(Av1Cdf.InterIntra + (ctx * 3), 2) != 0;
        if (_interIntra)
        {
            _interIntraMode = Read(Av1Cdf.InterIntraMode + (ctx * 5), 4);
            _b.Ref1 = IntraFrame;
            _angleDeltaY = 0;
            _angleDeltaUv = 0;
            _useFilterIntra = false;
            _wedgeInterIntra = Read(Av1Cdf.WedgeInterIntra + (_miSize * 3), 2) != 0;
            if (_wedgeInterIntra)
            {
                _wedgeIndex = Read(Av1Cdf.WedgeIndex + (_miSize * 17), 16);
                _wedgeSign = 0;
            }
        }
    }

    private bool IsScaled(int refFrame)
    {
        RefPicture reference = _decoder.Reference(refFrame);
        int xScale = ((reference.UpscaledWidth << 14) + (_header.FrameWidth / 2)) / _header.FrameWidth;
        int yScale = ((reference.FrameHeight << 14) + (_header.FrameHeight / 2)) / _header.FrameHeight;
        return xScale != 1 << 14 || yScale != 1 << 14;
    }

    private void ReadMotionMode(bool isCompound)
    {
        FrameHeader h = _header;
        _motionMode = Simple;
        if (_b.SkipMode || !h.IsMotionModeSwitchable || Math.Min(BlockWidth(_miSize), BlockHeight(_miSize)) < 8)
        {
            return;
        }

        if (!h.ForceIntegerMv && _b.YMode is GlobalMv or GlobalGlobalMv && h.GmType[_b.Ref0] > Translation)
        {
            return;
        }

        if (isCompound || _b.Ref1 == IntraFrame || !HasOverlappableCandidates())
        {
            return;
        }

        FindWarpSamples();
        if (h.ForceIntegerMv || _numSamples == 0 || !h.AllowWarpedMotion || IsScaled(_b.Ref0))
        {
            _motionMode = Read(Av1Cdf.UseObmc + (_miSize * 3), 2) != 0 ? Obmc : Simple;
        }
        else
        {
            _motionMode = Read(Av1Cdf.MotionMode + (_miSize * 4), 3);
        }
    }

    private void ReadCompoundType(bool isCompound)
    {
        _b.CompGroupIdx = 0;
        _b.CompoundIdx = 1;
        if (_b.SkipMode)
        {
            _compoundType = CompoundAverage;
            return;
        }

        if (!isCompound)
        {
            _compoundType = !_interIntra ? CompoundAverage : _wedgeInterIntra ? CompoundWedge : CompoundIntra;
            return;
        }

        if (_seq.EnableMaskedCompound)
        {
            int ctx = 0;
            if (_availU)
            {
                if (!_aboveSingle)
                {
                    ctx += At(_miRow - 1, _miCol).CompGroupIdx;
                }
                else if (_aboveRef0 == AltRefFrame)
                {
                    ctx += 3;
                }
            }

            if (_availL)
            {
                if (!_leftSingle)
                {
                    ctx += At(_miRow, _miCol - 1).CompGroupIdx;
                }
                else if (_leftRef0 == AltRefFrame)
                {
                    ctx += 3;
                }
            }

            ctx = Math.Min(5, ctx);
            _b.CompGroupIdx = (byte)Read(Av1Cdf.CompGroupIdx + (ctx * 3), 2);
        }

        if (_b.CompGroupIdx == 0)
        {
            _compoundType = CompoundAverage;
            if (_seq.EnableJntComp)
            {
                int fwd = Math.Abs(_decoder.RelativeDistanceTo(_b.Ref0));
                int bck = Math.Abs(_decoder.RelativeDistanceTo(_b.Ref1));
                int ctx = fwd == bck ? 3 : 0;
                if (_availU)
                {
                    if (!_aboveSingle)
                    {
                        ctx += At(_miRow - 1, _miCol).CompoundIdx;
                    }
                    else if (_aboveRef0 == AltRefFrame)
                    {
                        ctx++;
                    }
                }

                if (_availL)
                {
                    if (!_leftSingle)
                    {
                        ctx += At(_miRow, _miCol - 1).CompoundIdx;
                    }
                    else if (_leftRef0 == AltRefFrame)
                    {
                        ctx++;
                    }
                }

                _b.CompoundIdx = (byte)Read(Av1Cdf.CompoundIdx + (ctx * 3), 2);
                _compoundType = _b.CompoundIdx != 0 ? CompoundAverage : CompoundDistance;
            }
        }
        else
        {
            _compoundType = T.WedgeBits[_miSize] == 0 ? CompoundDiffWtd : Read(Av1Cdf.CompoundType + (_miSize * 3), 2);
        }

        if (_compoundType == CompoundWedge)
        {
            _wedgeIndex = Read(Av1Cdf.WedgeIndex + (_miSize * 17), 16);
            _wedgeSign = _symbols.ReadLiteral(1);
        }
        else if (_compoundType == CompoundDiffWtd)
        {
            _maskType = _symbols.ReadLiteral(1);
        }
    }
}
