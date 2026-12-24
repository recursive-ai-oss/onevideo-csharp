using static RecursiveAI.OneVideo.Av1.Av1Constants;
using T = RecursiveAI.OneVideo.Av1.Av1Tables;

namespace RecursiveAI.OneVideo.Av1;

// Motion vector prediction processes (section 7.10).
internal sealed partial class TileDecoder
{
    private const int MaxStack = 8;
    private const int RefCatLevel = 640;

    // RefStackMv[idx][list] is at idx * 2 + list.
    private readonly Mv[] _refStackMv = new Mv[MaxStack * 2];
    private readonly int[] _weightStack = new int[MaxStack];
    private readonly byte[] _drlCtxStack = new byte[MaxStack];
    private readonly Mv[] _globalMvs = new Mv[2];
    private readonly Mv[] _refIdMvs = new Mv[2 * 2];
    private readonly Mv[] _refDiffMvs = new Mv[2 * 2];
    private readonly int[] _refIdCount = new int[2];
    private readonly int[] _refDiffCount = new int[2];
    private readonly int[] _candList = new int[9 * 4];
    private int _numMvFound;
    private int _newMvCount;
    private bool _foundMatch;
    private int _closeMatches;
    private int _totalMatches;
    private int _newMvContext;
    private int _refMvContext;
    private int _zeroMvContext;
    private int _refMvIdx;
    private int _numSamples;
    private int _numSamplesScanned;
    private bool _compound;

    private void FindMvStack(bool isCompound)
    {
        _compound = isCompound;
        int bw4 = _bw4;
        int bh4 = _bh4;
        _numMvFound = 0;
        _newMvCount = 0;
        _globalMvs[0] = SetupGlobalMv(_b.Ref0);
        _globalMvs[1] = isCompound ? SetupGlobalMv(_b.Ref1) : default;
        _foundMatch = false;
        ScanRow(-1);
        bool foundAbove = _foundMatch;
        _foundMatch = false;
        ScanCol(-1);
        bool foundLeft = _foundMatch;
        _foundMatch = false;
        if (Math.Max(bw4, bh4) <= 16)
        {
            ScanPoint(-1, bw4);
        }

        foundAbove |= _foundMatch;
        _closeMatches = (foundAbove ? 1 : 0) + (foundLeft ? 1 : 0);
        int numNearest = _numMvFound;
        int numNew = _newMvCount;
        for (int idx = 0; idx < numNearest; idx++)
        {
            _weightStack[idx] += RefCatLevel;
        }

        _zeroMvContext = 0;
        if (_header.UseRefFrameMvs)
        {
            TemporalScan();
        }

        _foundMatch = false;
        ScanPoint(-1, -1);
        foundAbove |= _foundMatch;
        _foundMatch = false;
        ScanRow(-3);
        foundAbove |= _foundMatch;
        _foundMatch = false;
        ScanCol(-3);
        foundLeft |= _foundMatch;
        _foundMatch = false;
        if (bh4 > 1)
        {
            ScanRow(-5);
        }

        foundAbove |= _foundMatch;
        _foundMatch = false;
        if (bw4 > 1)
        {
            ScanCol(-5);
        }

        foundLeft |= _foundMatch;
        _totalMatches = (foundAbove ? 1 : 0) + (foundLeft ? 1 : 0);
        SortStack(0, numNearest);
        SortStack(numNearest, _numMvFound);
        if (_numMvFound < 2)
        {
            ExtraSearch();
        }

        ContextAndClamp(numNew);
    }

    private Mv SetupGlobalMv(int reference)
    {
        FrameHeader h = _header;
        if (reference == IntraFrame || h.GmType[reference] == Identity)
        {
            return default;
        }

        int[] gm = h.GmParams;
        int b = reference * 6;
        long row;
        long col;
        if (h.GmType[reference] == Translation)
        {
            row = gm[b] >> (WarpedModelPrecBits - 3);
            col = gm[b + 1] >> (WarpedModelPrecBits - 3);
        }
        else
        {
            long x = (_miCol * 4) + (BlockWidth(_miSize) / 2) - 1;
            long y = (_miRow * 4) + (BlockHeight(_miSize) / 2) - 1;
            long xc = ((gm[b + 2] - (1 << WarpedModelPrecBits)) * x) + (gm[b + 3] * y) + gm[b];
            long yc = (gm[b + 4] * x) + ((gm[b + 5] - (1 << WarpedModelPrecBits)) * y) + gm[b + 1];
            if (h.AllowHighPrecisionMv)
            {
                row = Round2Signed(yc, WarpedModelPrecBits - 3);
                col = Round2Signed(xc, WarpedModelPrecBits - 3);
            }
            else
            {
                row = Round2Signed(yc, WarpedModelPrecBits - 2) * 2;
                col = Round2Signed(xc, WarpedModelPrecBits - 2) * 2;
            }
        }

        // The process does not clamp: in a very large frame a global vector can lie beyond the range of a coded one, and
        // a new vector predicted from it come back inside. The clamp is to what a vector can hold.
        return LowerPrecision(Mv.From((int)Math.Clamp(row, -short.MaxValue, short.MaxValue), (int)Math.Clamp(col, -short.MaxValue, short.MaxValue)));
    }

    private static long Round2Signed(long x, int n) => x >= 0 ? (x + (1L << (n - 1))) >> n : -((-x + (1L << (n - 1))) >> n);

    private Mv LowerPrecision(Mv mv)
    {
        if (_header.AllowHighPrecisionMv)
        {
            return mv;
        }

        return Mv.From(Lower(mv.Row), Lower(mv.Col));
    }

    private int Lower(int v)
    {
        if (_header.ForceIntegerMv)
        {
            int whole = (Math.Abs(v) + 3) >> 3;
            return v > 0 ? whole << 3 : -(whole << 3);
        }

        if ((v & 1) != 0)
        {
            v += v > 0 ? -1 : 1;
        }

        return v;
    }

    private void ScanRow(int deltaRow)
    {
        int bw4 = _bw4;
        int end4 = Math.Min(Math.Min(bw4, _miCols - _miCol), 16);
        int deltaCol = 0;
        bool useStep16 = bw4 >= 16;
        if (Math.Abs(deltaRow) > 1)
        {
            deltaRow += _miRow & 1;
            deltaCol = 1 - (_miCol & 1);
        }

        int i = 0;
        while (i < end4)
        {
            int mvRow = _miRow + deltaRow;
            int mvCol = _miCol + deltaCol + i;
            if (!IsInside(mvRow, mvCol))
            {
                break;
            }

            ref BlockInfo candidate = ref At(mvRow, mvCol);
            int len = Math.Min(bw4, T.Num4x4Wide[candidate.MiSize]);
            if (Math.Abs(deltaRow) > 1)
            {
                len = Math.Max(2, len);
            }

            if (useStep16)
            {
                len = Math.Max(4, len);
            }

            AddRefMvCandidate(ref candidate, len * 2);
            i += len;
        }
    }

    private void ScanCol(int deltaCol)
    {
        int bh4 = _bh4;
        int end4 = Math.Min(Math.Min(bh4, _miRows - _miRow), 16);
        int deltaRow = 0;
        bool useStep16 = bh4 >= 16;
        if (Math.Abs(deltaCol) > 1)
        {
            deltaRow = 1 - (_miRow & 1);
            deltaCol += _miCol & 1;
        }

        int i = 0;
        while (i < end4)
        {
            int mvRow = _miRow + deltaRow + i;
            int mvCol = _miCol + deltaCol;
            if (!IsInside(mvRow, mvCol))
            {
                break;
            }

            ref BlockInfo candidate = ref At(mvRow, mvCol);
            int len = Math.Min(bh4, T.Num4x4High[candidate.MiSize]);
            if (Math.Abs(deltaCol) > 1)
            {
                len = Math.Max(2, len);
            }

            if (useStep16)
            {
                len = Math.Max(4, len);
            }

            AddRefMvCandidate(ref candidate, len * 2);
            i += len;
        }
    }

    private bool IsDecoded(int row, int col) => _frame.Grid[(row * _frame.Stride) + col] >= 0;

    private void ScanPoint(int deltaRow, int deltaCol)
    {
        int mvRow = _miRow + deltaRow;
        int mvCol = _miCol + deltaCol;
        if (IsInside(mvRow, mvCol) && IsDecoded(mvRow, mvCol))
        {
            AddRefMvCandidate(ref At(mvRow, mvCol), 4);
        }
    }

    private void TemporalScan()
    {
        int bw4 = _bw4;
        int bh4 = _bh4;
        int stepW4 = bw4 >= 16 ? 4 : 2;
        int stepH4 = bh4 >= 16 ? 4 : 2;
        for (int deltaRow = 0; deltaRow < Math.Min(bh4, 16); deltaRow += stepH4)
        {
            for (int deltaCol = 0; deltaCol < Math.Min(bw4, 16); deltaCol += stepW4)
            {
                AddTemporalCandidate(deltaRow, deltaCol);
            }
        }

        if (bh4 >= 2 && bh4 < 16 && bw4 >= 2 && bw4 < 16)
        {
            Span<int> positions = [bh4, -2, bh4, bw4, bh4 - 2, bw4];
            for (int i = 0; i < 3; i++)
            {
                int deltaRow = positions[i * 2];
                int deltaCol = positions[(i * 2) + 1];
                int row = (_miRow & 15) + deltaRow;
                int col = (_miCol & 15) + deltaCol;
                if (row >= 0 && row < 16 && col >= 0 && col < 16)
                {
                    AddTemporalCandidate(deltaRow, deltaCol);
                }
            }
        }
    }

    private static bool IsFar(Mv a, Mv b) => Math.Abs(a.Row - b.Row) >= 16 || Math.Abs(a.Col - b.Col) >= 16;

    private void AddTemporalCandidate(int deltaRow, int deltaCol)
    {
        int mvRow = (_miRow + deltaRow) | 1;
        int mvCol = (_miCol + deltaCol) | 1;
        if (!IsInside(mvRow, mvCol))
        {
            return;
        }

        int x8 = mvCol >> 1;
        int y8 = mvRow >> 1;
        bool origin = deltaRow == 0 && deltaCol == 0;
        if (origin)
        {
            _zeroMvContext = 1;
        }

        if (!_job.MotionField(_b.Ref0, y8, x8, out Mv mv0))
        {
            return;
        }

        Mv mv1 = default;
        if (_compound && !_job.MotionField(_b.Ref1, y8, x8, out mv1))
        {
            return;
        }

        mv0 = LowerPrecision(mv0);
        if (_compound)
        {
            mv1 = LowerPrecision(mv1);
        }

        if (origin)
        {
            _zeroMvContext = IsFar(mv0, _globalMvs[0]) || (_compound && IsFar(mv1, _globalMvs[1])) ? 1 : 0;
        }

        int idx = FindInStack(mv0, mv1);
        if (idx < _numMvFound)
        {
            _weightStack[idx] += 2;
        }
        else if (_numMvFound < MaxStack)
        {
            _refStackMv[_numMvFound * 2] = mv0;
            _refStackMv[(_numMvFound * 2) + 1] = mv1;
            _weightStack[_numMvFound++] = 2;
        }
    }

    private int FindInStack(Mv mv0, Mv mv1)
    {
        int idx = 0;
        while (idx < _numMvFound && (_refStackMv[idx * 2] != mv0 || (_compound && _refStackMv[(idx * 2) + 1] != mv1)))
        {
            idx++;
        }

        return idx;
    }

    private static bool HasNewMv(int mode) => mode is NewMv or NewNewMv or NearNewMv or NewNearMv or NearestNewMv or NewNearestMv;

    private void AddRefMvCandidate(ref BlockInfo candidate, int weight)
    {
        if (!candidate.IsInter)
        {
            return;
        }

        if (!_compound)
        {
            for (int candList = 0; candList < 2; candList++)
            {
                if ((candList == 0 ? candidate.Ref0 : candidate.Ref1) == _b.Ref0)
                {
                    SearchStack(ref candidate, candList, weight);
                }
            }
        }
        else if (candidate.Ref0 == _b.Ref0 && candidate.Ref1 == _b.Ref1)
        {
            CompoundSearchStack(ref candidate, weight);
        }
    }

    private void SearchStack(ref BlockInfo candidate, int candList, int weight)
    {
        int candMode = candidate.YMode;
        bool large = Math.Min(BlockWidth(candidate.MiSize), BlockHeight(candidate.MiSize)) >= 8;
        Mv mv = candMode is GlobalMv or GlobalGlobalMv && _header.GmType[_b.Ref0] > Translation && large
            ? _globalMvs[0]
            : candList == 0 ? candidate.Mv0 : candidate.Mv1;
        mv = LowerPrecision(mv);
        if (HasNewMv(candMode))
        {
            _newMvCount++;
        }

        _foundMatch = true;
        int idx = FindInStack(mv, default);
        if (idx < _numMvFound)
        {
            _weightStack[idx] += weight;
        }
        else if (_numMvFound < MaxStack)
        {
            _refStackMv[_numMvFound * 2] = mv;
            _weightStack[_numMvFound++] = weight;
        }
    }

    private void CompoundSearchStack(ref BlockInfo candidate, int weight)
    {
        Mv mv0 = candidate.Mv0;
        Mv mv1 = candidate.Mv1;
        int candMode = candidate.YMode;
        if (candMode == GlobalGlobalMv)
        {
            if (_header.GmType[_b.Ref0] > Translation)
            {
                mv0 = _globalMvs[0];
            }

            if (_header.GmType[_b.Ref1] > Translation)
            {
                mv1 = _globalMvs[1];
            }
        }

        mv0 = LowerPrecision(mv0);
        mv1 = LowerPrecision(mv1);
        _foundMatch = true;
        int idx = FindInStack(mv0, mv1);
        if (idx < _numMvFound)
        {
            _weightStack[idx] += weight;
        }
        else if (_numMvFound < MaxStack)
        {
            _refStackMv[_numMvFound * 2] = mv0;
            _refStackMv[(_numMvFound * 2) + 1] = mv1;
            _weightStack[_numMvFound++] = weight;
        }

        if (HasNewMv(candMode))
        {
            _newMvCount++;
        }
    }

    // A stable sort by descending weight.
    private void SortStack(int start, int end)
    {
        while (end > start)
        {
            int newEnd = start;
            for (int idx = start + 1; idx < end; idx++)
            {
                if (_weightStack[idx - 1] < _weightStack[idx])
                {
                    (_weightStack[idx - 1], _weightStack[idx]) = (_weightStack[idx], _weightStack[idx - 1]);
                    (_refStackMv[(idx - 1) * 2], _refStackMv[idx * 2]) = (_refStackMv[idx * 2], _refStackMv[(idx - 1) * 2]);
                    if (_compound)
                    {
                        (_refStackMv[(idx * 2) - 1], _refStackMv[(idx * 2) + 1]) = (_refStackMv[(idx * 2) + 1], _refStackMv[(idx * 2) - 1]);
                    }

                    newEnd = idx;
                }
            }

            end = newEnd;
        }
    }

    private void ExtraSearch()
    {
        Array.Clear(_refIdCount);
        Array.Clear(_refDiffCount);
        int w4 = Math.Min(Math.Min(16, _bw4), _miCols - _miCol);
        int h4 = Math.Min(Math.Min(16, _bh4), _miRows - _miRow);
        int num4x4 = Math.Min(w4, h4);
        for (int pass = 0; pass < 2; pass++)
        {
            int idx = 0;
            while (idx < num4x4 && _numMvFound < 2)
            {
                int mvRow = pass == 0 ? _miRow - 1 : _miRow + idx;
                int mvCol = pass == 0 ? _miCol + idx : _miCol - 1;
                if (!IsInside(mvRow, mvCol))
                {
                    break;
                }

                ref BlockInfo candidate = ref At(mvRow, mvCol);
                AddExtraMvCandidate(ref candidate);
                idx += pass == 0 ? T.Num4x4Wide[candidate.MiSize] : T.Num4x4High[candidate.MiSize];
            }
        }

        if (_compound)
        {
            Span<Mv> combined = stackalloc Mv[4];
            for (int list = 0; list < 2; list++)
            {
                int count = 0;
                for (int idx = 0; idx < _refIdCount[list]; idx++)
                {
                    combined[(count++ * 2) + list] = _refIdMvs[(list * 2) + idx];
                }

                for (int idx = 0; idx < _refDiffCount[list] && count < 2; idx++)
                {
                    combined[(count++ * 2) + list] = _refDiffMvs[(list * 2) + idx];
                }

                while (count < 2)
                {
                    combined[(count++ * 2) + list] = _globalMvs[list];
                }
            }

            if (_numMvFound == 1)
            {
                int pick = combined[0] == _refStackMv[0] && combined[1] == _refStackMv[1] ? 1 : 0;
                _refStackMv[2] = combined[pick * 2];
                _refStackMv[3] = combined[(pick * 2) + 1];
                _weightStack[_numMvFound++] = 2;
            }
            else
            {
                for (int idx = 0; idx < 2; idx++)
                {
                    _refStackMv[_numMvFound * 2] = combined[idx * 2];
                    _refStackMv[(_numMvFound * 2) + 1] = combined[(idx * 2) + 1];
                    _weightStack[_numMvFound++] = 2;
                }
            }
        }
        else
        {
            for (int idx = _numMvFound; idx < 2; idx++)
            {
                _refStackMv[idx * 2] = _globalMvs[0];
            }
        }
    }

    private void AddExtraMvCandidate(ref BlockInfo candidate)
    {
        bool[] signBias = _header.RefFrameSignBias;
        for (int candList = 0; candList < 2; candList++)
        {
            int candRef = candList == 0 ? candidate.Ref0 : candidate.Ref1;
            if (candRef <= IntraFrame)
            {
                continue;
            }

            Mv candMv = candList == 0 ? candidate.Mv0 : candidate.Mv1;
            if (_compound)
            {
                for (int list = 0; list < 2; list++)
                {
                    int reference = list == 0 ? _b.Ref0 : _b.Ref1;
                    if (candRef == reference && _refIdCount[list] < 2)
                    {
                        _refIdMvs[(list * 2) + _refIdCount[list]++] = candMv;
                    }
                    else if (_refDiffCount[list] < 2)
                    {
                        Mv mv = signBias[candRef] != signBias[reference] ? Mv.From(-candMv.Row, -candMv.Col) : candMv;
                        _refDiffMvs[(list * 2) + _refDiffCount[list]++] = mv;
                    }
                }
            }
            else
            {
                if (signBias[candRef] != signBias[_b.Ref0])
                {
                    candMv = Mv.From(-candMv.Row, -candMv.Col);
                }

                int idx = 0;
                while (idx < _numMvFound && candMv != _refStackMv[idx * 2])
                {
                    idx++;
                }

                if (idx == _numMvFound)
                {
                    _refStackMv[idx * 2] = candMv;
                    _weightStack[idx] = 2;
                    _numMvFound++;
                }
            }
        }
    }

    private void ContextAndClamp(int numNew)
    {
        for (int idx = 0; idx < _numMvFound; idx++)
        {
            int z = 0;
            if (idx + 1 < _numMvFound)
            {
                int w0 = _weightStack[idx];
                int w1 = _weightStack[idx + 1];
                if (w0 >= RefCatLevel)
                {
                    z = w1 < RefCatLevel ? 1 : 0;
                }
                else
                {
                    z = 2;
                }
            }

            _drlCtxStack[idx] = (byte)z;
        }

        int bw = BlockWidth(_miSize);
        int bh = BlockHeight(_miSize);
        for (int list = 0; list < (_compound ? 2 : 1); list++)
        {
            for (int idx = 0; idx < _numMvFound; idx++)
            {
                Mv mv = _refStackMv[(idx * 2) + list];
                _refStackMv[(idx * 2) + list] = Mv.From(ClampMvRow(mv.Row, 128 + (bh * 8)), ClampMvCol(mv.Col, 128 + (bw * 8)));
            }
        }

        if (_closeMatches == 0)
        {
            _newMvContext = Math.Min(_totalMatches, 1);
            _refMvContext = _totalMatches;
        }
        else if (_closeMatches == 1)
        {
            _newMvContext = 3 - Math.Min(numNew, 1);
            _refMvContext = 2 + _totalMatches;
        }
        else
        {
            _newMvContext = 5 - Math.Min(numNew, 1);
            _refMvContext = 5;
        }
    }

    private int ClampMvRow(int mvec, int border)
    {
        int toTop = -(_miRow * 4 * 8);
        int toBottom = (_miRows - _bh4 - _miRow) * 4 * 8;
        return Math.Clamp(mvec, toTop - border, toBottom + border);
    }

    private int ClampMvCol(int mvec, int border)
    {
        int toLeft = -(_miCol * 4 * 8);
        int toRight = (_miCols - _bw4 - _miCol) * 4 * 8;
        return Math.Clamp(mvec, toLeft - border, toRight + border);
    }

    private bool HasOverlappableCandidates()
    {
        if (_availU)
        {
            for (int x4 = _miCol; x4 < Math.Min(_miCols, _miCol + _bw4); x4 += 2)
            {
                if (At(_miRow - 1, x4 | 1).Ref0 > IntraFrame)
                {
                    return true;
                }
            }
        }

        if (_availL)
        {
            for (int y4 = _miRow; y4 < Math.Min(_miRows, _miRow + _bh4); y4 += 2)
            {
                if (At(y4 | 1, _miCol - 1).Ref0 > IntraFrame)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void FindWarpSamples()
    {
        _numSamples = 0;
        _numSamplesScanned = 0;
        int w4 = _bw4;
        int h4 = _bh4;
        bool doTopLeft = true;
        bool doTopRight = true;
        if (_availU)
        {
            int srcW = T.Num4x4Wide[At(_miRow - 1, _miCol).MiSize];
            if (w4 <= srcW)
            {
                int colOffset = -(_miCol & (srcW - 1));
                if (colOffset < 0)
                {
                    doTopLeft = false;
                }

                if (colOffset + srcW > w4)
                {
                    doTopRight = false;
                }

                AddSample(-1, 0);
            }
            else
            {
                int step;
                for (int i = 0; i < Math.Min(w4, _miCols - _miCol); i += step)
                {
                    step = Math.Min(w4, T.Num4x4Wide[At(_miRow - 1, _miCol + i).MiSize]);
                    AddSample(-1, i);
                }
            }
        }

        if (_availL)
        {
            int srcH = T.Num4x4High[At(_miRow, _miCol - 1).MiSize];
            if (h4 <= srcH)
            {
                if ((_miRow & (srcH - 1)) != 0)
                {
                    doTopLeft = false;
                }

                AddSample(0, -1);
            }
            else
            {
                int step;
                for (int i = 0; i < Math.Min(h4, _miRows - _miRow); i += step)
                {
                    step = Math.Min(h4, T.Num4x4High[At(_miRow + i, _miCol - 1).MiSize]);
                    AddSample(i, -1);
                }
            }
        }

        if (doTopLeft)
        {
            AddSample(-1, -1);
        }

        if (doTopRight && Math.Max(w4, h4) <= 16)
        {
            AddSample(-1, w4);
        }

        if (_numSamples == 0 && _numSamplesScanned > 0)
        {
            _numSamples = 1;
        }
    }

    private void AddSample(int deltaRow, int deltaCol)
    {
        if (_numSamplesScanned >= 8)
        {
            return;
        }

        int mvRow = _miRow + deltaRow;
        int mvCol = _miCol + deltaCol;
        if (!IsInside(mvRow, mvCol) || !IsDecoded(mvRow, mvCol))
        {
            return;
        }

        ref BlockInfo candidate = ref At(mvRow, mvCol);
        if (candidate.Ref0 != _b.Ref0 || candidate.Ref1 != None)
        {
            return;
        }

        int candW4 = T.Num4x4Wide[candidate.MiSize];
        int candH4 = T.Num4x4High[candidate.MiSize];
        int candRow = mvRow & ~(candH4 - 1);
        int candCol = mvCol & ~(candW4 - 1);
        int midY = (candRow * 4) + (candH4 * 2) - 1;
        int midX = (candCol * 4) + (candW4 * 2) - 1;
        int threshold = Math.Clamp(Math.Max(BlockWidth(_miSize), BlockHeight(_miSize)), 16, 112);
        Mv mv = candidate.Mv0;
        bool valid = Math.Abs(mv.Row - _b.Mv0.Row) + Math.Abs(mv.Col - _b.Mv0.Col) <= threshold;
        _numSamplesScanned++;
        if (!valid && _numSamplesScanned > 1)
        {
            return;
        }

        int at = _numSamples * 4;
        _candList[at] = midY * 8;
        _candList[at + 1] = midX * 8;
        _candList[at + 2] = (midY * 8) + mv.Row;
        _candList[at + 3] = (midX * 8) + mv.Col;
        if (valid)
        {
            _numSamples++;
        }
    }
}
