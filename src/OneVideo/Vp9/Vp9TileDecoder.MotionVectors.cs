using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

// Inter block mode information and motion vector prediction: VP9 specification 6.4.16 to 6.5 and the contexts of 9.3.2.
internal sealed partial class Vp9TileDecoder
{
    private const int MvBorder = 128;
    private const int BestMvBorder = (160 - 4) << 3;

    private readonly Vp9Mv[] _listMvs = new Vp9Mv[2];
    private readonly Vp9Mv[] _nearestMvs = new Vp9Mv[2];
    private readonly Vp9Mv[] _nearMvs = new Vp9Mv[2];
    private readonly Vp9Mv[] _bestMvs = new Vp9Mv[2];
    private readonly Vp9Mv[] _assigned = new Vp9Mv[2];
    private readonly int[] _modeContexts = new int[4];
    private int _listCount;

    private void ReadInterBlockModeInfo()
    {
        ReadReferenceFrames();
        int lists = _block.Ref1 > IntraFrame ? 2 : 1;
        for (int list = 0; list < lists; list++)
        {
            FindMvRefs(list == 0 ? _block.Ref0 : _block.Ref1, -1);
            FindBestRefMvs(list);
        }

        bool skipSegment = _header.SegmentFeatureActive(_block.SegmentId, SegLevelSkip);
        int mode = ZeroMv;
        if (!skipSegment && _size >= Block8x8)
        {
            mode = ReadInterMode();
        }

        ReadInterpFilter();
        if (_size < Block8x8)
        {
            int wide = Vp9Tables.Num4x4Wide[_size];
            int high = Vp9Tables.Num4x4High[_size];
            for (int y = 0; y < 2; y += high)
            {
                for (int x = 0; x < 2; x += wide)
                {
                    mode = ReadInterMode();
                    int block = (y * 2) + x;
                    if (mode is NearestMv or NearMv)
                    {
                        for (int list = 0; list < lists; list++)
                        {
                            AppendSub8x8Mvs(block, list);
                        }
                    }

                    AssignMvs(mode, lists);
                    for (int j = 0; j < high; j++)
                    {
                        for (int i = 0; i < wide; i++)
                        {
                            int at = ((y + j) * 2) + x + i;
                            _block.Mvs0[at] = _assigned[0];
                            _block.Mvs1[at] = _assigned[1];
                        }
                    }
                }
            }
        }
        else
        {
            AssignMvs(mode, lists);
            ((Span<Vp9Mv>)_block.Mvs0).Fill(_assigned[0]);
            ((Span<Vp9Mv>)_block.Mvs1).Fill(_assigned[1]);
        }

        _block.YMode = (byte)mode;
    }

    private void ReadReferenceFrames()
    {
        if (_header.SegmentFeatureActive(_block.SegmentId, SegLevelReferenceFrame))
        {
            _block.Ref0 = (sbyte)_header.SegmentFeature(_block.SegmentId, SegLevelReferenceFrame);
            _block.Ref1 = NoFrame;
            return;
        }

        int mode = _header.ReferenceMode;
        if (mode == ReferenceModeSelect)
        {
            int context = CompoundModeContext();
            mode = _bools.Read(_state.Probabilities.Data[Vp9Probabilities.CompMode + context]) ? CompoundReference : SingleReference;
            Counts.Data[Vp9Counts.CompMode + (context * 2) + mode]++;
        }

        if (mode == CompoundReference)
        {
            int context = CompoundReferenceContext();
            int choice = _bools.Read(_state.Probabilities.Data[Vp9Probabilities.CompRef + context]) ? 1 : 0;
            Counts.Data[Vp9Counts.CompRef + (context * 2) + choice]++;
            sbyte variable = (sbyte)_header.CompVarRef[choice];
            sbyte fixedFrame = (sbyte)_header.CompFixedRef;
            (_block.Ref0, _block.Ref1) = _header.SignBias[_header.CompFixedRef] ? (variable, fixedFrame) : (fixedFrame, variable);
            return;
        }

        _block.Ref1 = NoFrame;
        if (!ReadSingleReferenceBit(SingleReferenceContext1(), 0))
        {
            _block.Ref0 = LastFrame;
            return;
        }

        _block.Ref0 = ReadSingleReferenceBit(SingleReferenceContext2(), 1) ? (sbyte)AltRefFrame : (sbyte)GoldenFrame;
    }

    private bool ReadSingleReferenceBit(int context, int which)
    {
        bool bit = _bools.Read(_state.Probabilities.Data[Vp9Probabilities.SingleRef + (context * 2) + which]);
        Counts.Data[Vp9Counts.SingleRef + (context * 4) + (which * 2) + (bit ? 1 : 0)]++;
        return bit;
    }

    // The reference frames of a neighbour; one that is not available counts as intra.
    private (int Ref0, int Ref1) AboveReferences => _availableAbove ? (Above.Ref0, Above.Ref1) : (IntraFrame, NoFrame);

    private (int Ref0, int Ref1) LeftReferences => _availableLeft ? (Left.Ref0, Left.Ref1) : (IntraFrame, NoFrame);

    private int CompoundModeContext()
    {
        var (above0, above1) = AboveReferences;
        var (left0, left1) = LeftReferences;
        int fixedFrame = _header.CompFixedRef;
        bool aboveSingle = above1 <= NoFrame;
        bool leftSingle = left1 <= NoFrame;

        if (_availableAbove && _availableLeft)
        {
            if (aboveSingle && leftSingle)
            {
                return (above0 == fixedFrame) ^ (left0 == fixedFrame) ? 1 : 0;
            }

            if (aboveSingle)
            {
                return 2 + (above0 == fixedFrame || above0 <= IntraFrame ? 1 : 0);
            }

            return leftSingle ? 2 + (left0 == fixedFrame || left0 <= IntraFrame ? 1 : 0) : 4;
        }

        if (_availableAbove)
        {
            return aboveSingle ? (above0 == fixedFrame ? 1 : 0) : 3;
        }

        if (_availableLeft)
        {
            return leftSingle ? (left0 == fixedFrame ? 1 : 0) : 3;
        }

        return 1;
    }

    private int CompoundReferenceContext()
    {
        var (above0, above1) = AboveReferences;
        var (left0, left1) = LeftReferences;
        int fixedFrame = _header.CompFixedRef;
        int variable0 = _header.CompVarRef[0];
        int variable1 = _header.CompVarRef[1];
        bool variableSecond = !_header.SignBias[fixedFrame];
        bool aboveSingle = above1 <= NoFrame;
        bool leftSingle = left1 <= NoFrame;
        bool aboveIntra = above0 <= IntraFrame;
        bool leftIntra = left0 <= IntraFrame;
        int aboveVariable = variableSecond ? above1 : above0;
        int leftVariable = variableSecond ? left1 : left0;

        if (_availableAbove && _availableLeft)
        {
            if (aboveIntra && leftIntra)
            {
                return 2;
            }

            if (leftIntra)
            {
                return 1 + (2 * ((aboveSingle ? above0 : aboveVariable) != variable1 ? 1 : 0));
            }

            if (aboveIntra)
            {
                return 1 + (2 * ((leftSingle ? left0 : leftVariable) != variable1 ? 1 : 0));
            }

            int vrfa = aboveSingle ? above0 : aboveVariable;
            int vrfl = leftSingle ? left0 : leftVariable;
            if (vrfa == vrfl && variable1 == vrfa)
            {
                return 0;
            }

            if (leftSingle && aboveSingle)
            {
                if ((vrfa == fixedFrame && vrfl == variable0) || (vrfl == fixedFrame && vrfa == variable0))
                {
                    return 4;
                }

                return vrfa == vrfl ? 3 : 1;
            }

            if (leftSingle || aboveSingle)
            {
                int vrfc = leftSingle ? vrfa : vrfl;
                int rfs = aboveSingle ? vrfa : vrfl;
                if (vrfc == variable1 && rfs != variable1)
                {
                    return 1;
                }

                return rfs == variable1 && vrfc != variable1 ? 2 : 4;
            }

            return vrfa == vrfl ? 4 : 2;
        }

        if (_availableAbove)
        {
            return aboveIntra ? 2
                : aboveSingle ? 3 * (above0 != variable1 ? 1 : 0)
                : 4 * (aboveVariable != variable1 ? 1 : 0);
        }

        if (_availableLeft)
        {
            return leftIntra ? 2
                : leftSingle ? 3 * (left0 != variable1 ? 1 : 0)
                : 4 * (leftVariable != variable1 ? 1 : 0);
        }

        return 2;
    }

    private int SingleReferenceContext1()
    {
        var (above0, above1) = AboveReferences;
        var (left0, left1) = LeftReferences;
        bool aboveSingle = above1 <= NoFrame;
        bool leftSingle = left1 <= NoFrame;
        bool aboveIntra = above0 <= IntraFrame;
        bool leftIntra = left0 <= IntraFrame;
        static int Is(bool value) => value ? 1 : 0;

        if (_availableAbove && _availableLeft)
        {
            if (aboveIntra && leftIntra)
            {
                return 2;
            }

            if (leftIntra)
            {
                return aboveSingle ? 4 * Is(above0 == LastFrame) : 1 + Is(above0 == LastFrame || above1 == LastFrame);
            }

            if (aboveIntra)
            {
                return leftSingle ? 4 * Is(left0 == LastFrame) : 1 + Is(left0 == LastFrame || left1 == LastFrame);
            }

            if (aboveSingle && leftSingle)
            {
                return (2 * Is(above0 == LastFrame)) + (2 * Is(left0 == LastFrame));
            }

            if (!aboveSingle && !leftSingle)
            {
                return 1 + Is(above0 == LastFrame || above1 == LastFrame || left0 == LastFrame || left1 == LastFrame);
            }

            int rfs = aboveSingle ? above0 : left0;
            int crf1 = aboveSingle ? left0 : above0;
            int crf2 = aboveSingle ? left1 : above1;
            return rfs == LastFrame ? 3 + Is(crf1 == LastFrame || crf2 == LastFrame) : Is(crf1 == LastFrame || crf2 == LastFrame);
        }

        if (_availableAbove)
        {
            return aboveIntra ? 2
                : aboveSingle ? 4 * Is(above0 == LastFrame)
                : 1 + Is(above0 == LastFrame || above1 == LastFrame);
        }

        if (_availableLeft)
        {
            return leftIntra ? 2
                : leftSingle ? 4 * Is(left0 == LastFrame)
                : 1 + Is(left0 == LastFrame || left1 == LastFrame);
        }

        return 2;
    }

    private int SingleReferenceContext2()
    {
        var (above0, above1) = AboveReferences;
        var (left0, left1) = LeftReferences;
        bool aboveSingle = above1 <= NoFrame;
        bool leftSingle = left1 <= NoFrame;
        bool aboveIntra = above0 <= IntraFrame;
        bool leftIntra = left0 <= IntraFrame;
        static int Is(bool value) => value ? 1 : 0;
        static bool Golden(int ref0, int ref1) => ref0 == GoldenFrame || ref1 == GoldenFrame;

        if (_availableAbove && _availableLeft)
        {
            if (aboveIntra && leftIntra)
            {
                return 2;
            }

            if (leftIntra)
            {
                return aboveSingle ? (above0 == LastFrame ? 3 : 4 * Is(above0 == GoldenFrame)) : 1 + (2 * Is(Golden(above0, above1)));
            }

            if (aboveIntra)
            {
                return leftSingle ? (left0 == LastFrame ? 3 : 4 * Is(left0 == GoldenFrame)) : 1 + (2 * Is(Golden(left0, left1)));
            }

            if (aboveSingle && leftSingle)
            {
                if (above0 == LastFrame && left0 == LastFrame)
                {
                    return 3;
                }

                if (above0 == LastFrame)
                {
                    return 4 * Is(left0 == GoldenFrame);
                }

                if (left0 == LastFrame)
                {
                    return 4 * Is(above0 == GoldenFrame);
                }

                return (2 * Is(above0 == GoldenFrame)) + (2 * Is(left0 == GoldenFrame));
            }

            if (!aboveSingle && !leftSingle)
            {
                return above0 == left0 && above1 == left1 ? 3 * Is(Golden(above0, above1)) : 2;
            }

            int rfs = aboveSingle ? above0 : left0;
            int crf1 = aboveSingle ? left0 : above0;
            int crf2 = aboveSingle ? left1 : above1;
            return rfs == GoldenFrame ? 3 + Is(Golden(crf1, crf2))
                : rfs == AltRefFrame ? Is(Golden(crf1, crf2))
                : 1 + (2 * Is(Golden(crf1, crf2)));
        }

        if (_availableAbove)
        {
            return aboveIntra || (above0 == LastFrame && aboveSingle) ? 2
                : aboveSingle ? 4 * Is(above0 == GoldenFrame)
                : 3 * Is(Golden(above0, above1));
        }

        if (_availableLeft)
        {
            return leftIntra || (left0 == LastFrame && leftSingle) ? 2
                : leftSingle ? 4 * Is(left0 == GoldenFrame)
                : 3 * Is(Golden(left0, left1));
        }

        return 2;
    }

    // Returns the y_mode: NearestMv to NewMv.
    private int ReadInterMode()
    {
        int context = _modeContexts[_block.Ref0];
        int mode = _bools.ReadTree(InterModeTree, _state.Probabilities.Data.AsSpan(Vp9Probabilities.InterMode + (context * 3), 3));
        Counts.Data[Vp9Counts.InterMode + (context * 4) + mode]++;
        return NearestMv + mode;
    }

    private void ReadInterpFilter()
    {
        if (_header.InterpFilter != SwitchableFilter)
        {
            _block.InterpFilter = (byte)_header.InterpFilter;
            return;
        }

        int left = _availableLeft && Left.Ref0 > IntraFrame ? Left.InterpFilter : 3;
        int above = _availableAbove && Above.Ref0 > IntraFrame ? Above.InterpFilter : 3;
        int context = left == above ? left : left == 3 ? above : above == 3 ? left : 3;
        int filter = _bools.ReadTree(InterpFilterTree, _state.Probabilities.Data.AsSpan(Vp9Probabilities.InterpFilter + (context * 2), 2));
        Counts.Data[Vp9Counts.InterpFilter + (context * 3) + filter]++;
        _block.InterpFilter = (byte)filter;
    }

    private void AssignMvs(int mode, int lists)
    {
        _assigned[1] = default;
        for (int list = 0; list < lists; list++)
        {
            _assigned[list] = mode switch
            {
                NewMv => ReadMv(list),
                NearestMv => _nearestMvs[list],
                NearMv => _nearMvs[list],
                _ => default,
            };
        }
    }

    private static bool UseHighPrecision(Vp9Mv mv) => (Math.Abs((int)mv.Row) >> 3) < 8 && (Math.Abs((int)mv.Col) >> 3) < 8;

    private Vp9Mv ReadMv(int list)
    {
        Vp9Mv best = _bestMvs[list];
        bool highPrecision = _header.HighPrecisionMv && UseHighPrecision(best);
        int joint = _bools.ReadTree(MvJointTree, _state.Probabilities.Data.AsSpan(Vp9Probabilities.MvJoint, 3));
        Counts.Data[Vp9Counts.MvJoint + joint]++;
        int row = best.Row;
        int column = best.Col;
        if (joint >= 2)
        {
            row += ReadMvComponent(0, highPrecision);
        }

        if ((joint & 1) != 0)
        {
            column += ReadMvComponent(1, highPrecision);
        }

        if (row is < short.MinValue or > short.MaxValue || column is < short.MinValue or > short.MaxValue)
        {
            throw new VideoDataException("A motion vector out of range.");
        }

        return new Vp9Mv((short)row, (short)column);
    }

    private int ReadMvComponent(int component, bool highPrecision)
    {
        byte[] p = _state.Probabilities.Data;
        int[] counts = Counts.Data;

        bool negative = _bools.Read(p[Vp9Probabilities.MvSign + component]);
        counts[Vp9Counts.MvSign + (component * 2) + (negative ? 1 : 0)]++;
        int mvClass = _bools.ReadTree(MvClassTree, p.AsSpan(Vp9Probabilities.MvClass + (component * 10), 10));
        counts[Vp9Counts.MvClass + (component * 11) + mvClass]++;

        int magnitude;
        int integer = 0;
        ReadOnlySpan<byte> fractionProbabilities;
        int fractionCounts;
        if (mvClass == 0)
        {
            integer = _bools.Read(p[Vp9Probabilities.MvClass0Bit + component]) ? 1 : 0;
            counts[Vp9Counts.MvClass0Bit + (component * 2) + integer]++;
            magnitude = 0;
            fractionProbabilities = p.AsSpan(Vp9Probabilities.MvClass0Fraction + (component * 6) + (integer * 3), 3);
            fractionCounts = Vp9Counts.MvClass0Fraction + (component * 8) + (integer * 4);
        }
        else
        {
            for (int i = 0; i < mvClass; i++)
            {
                int bit = _bools.Read(p[Vp9Probabilities.MvBits + (component * 10) + i]) ? 1 : 0;
                counts[Vp9Counts.MvBits + (component * 20) + (i * 2) + bit]++;
                integer |= bit << i;
            }

            magnitude = 2 << (mvClass + 2);
            fractionProbabilities = p.AsSpan(Vp9Probabilities.MvFraction + (component * 3), 3);
            fractionCounts = Vp9Counts.MvFraction + (component * 4);
        }

        int fraction = _bools.ReadTree(MvFractionTree, fractionProbabilities);
        counts[fractionCounts + fraction]++;
        int high = 1;
        if (highPrecision)
        {
            int at = mvClass == 0 ? Vp9Probabilities.MvClass0Hp : Vp9Probabilities.MvHp;
            high = _bools.Read(p[at + component]) ? 1 : 0;
        }

        counts[(mvClass == 0 ? Vp9Counts.MvClass0Hp : Vp9Counts.MvHp) + (component * 2) + high]++;
        magnitude += ((integer << 3) | (fraction << 1) | high) + 1;
        return negative ? -magnitude : magnitude;
    }

    // block is the 4x4 block of a sub8x8 block being predicted, or -1.
    private void FindMvRefs(int refFrame, int block)
    {
        int different = 0;
        int counter = 0;
        _listCount = 0;
        _listMvs[0] = default;
        _listMvs[1] = default;
        ReadOnlySpan<sbyte> search = Vp9Tables.MvRefBlocks.Slice(_size * 16, 16);
        for (int i = 0; i < 8; i++)
        {
            int row = _miRow + search[2 * i];
            int column = _miColumn + search[(2 * i) + 1];
            if (!IsInside(row, column))
            {
                continue;
            }

            different = 1;
            ref readonly Vp9ModeInfo candidate = ref _frame.Info[(row * _frame.MiColumns) + column];
            if (i >= 2)
            {
                AddIfSameReference(candidate.Ref0, candidate.Mvs0[3], candidate.Ref1, candidate.Mvs1[3], refFrame);
                continue;
            }

            counter += Vp9Tables.Mode2Counter[candidate.YMode];
            int which = candidate.Ref0 == refFrame ? 0 : candidate.Ref1 == refFrame ? 1 : -1;
            if (which >= 0)
            {
                int sub = block >= 0 ? SubBlockIndex(block, search[(2 * i) + 1] == 0) : 3;
                AddToList(which == 0 ? candidate.Mvs0[sub] : candidate.Mvs1[sub]);
            }
        }

        Vp9PreviousMv previous = default;
        if (_frame.UsePreviousMvs)
        {
            previous = _state.PreviousMvs[(_miRow * _frame.MiColumns) + _miColumn];
            AddIfSameReference(previous.Ref0, previous.Mv0, previous.Ref1, previous.Mv1, refFrame);
        }

        if (different != 0)
        {
            for (int i = 0; i < 8; i++)
            {
                int row = _miRow + search[2 * i];
                int column = _miColumn + search[(2 * i) + 1];
                if (IsInside(row, column))
                {
                    ref readonly Vp9ModeInfo candidate = ref _frame.Info[(row * _frame.MiColumns) + column];
                    AddIfDifferentReference(candidate.Ref0, candidate.Mvs0[3], candidate.Ref1, candidate.Mvs1[3], refFrame);
                }
            }
        }

        if (_frame.UsePreviousMvs)
        {
            AddIfDifferentReference(previous.Ref0, previous.Mv0, previous.Ref1, previous.Mv1, refFrame);
        }

        _modeContexts[refFrame] = Vp9Tables.CounterToContext[counter];
        _listMvs[0] = ClampMv(_listMvs[0], MvBorder);
        _listMvs[1] = ClampMv(_listMvs[1], MvBorder);
    }

    // idx_n_column_to_subblock.
    private static int SubBlockIndex(int block, bool sameColumn) => sameColumn
        ? ((block & 1) == 0 ? 2 : 3)
        : (block < 2 ? 1 : 3);

    // is_inside: rows are bounded by the frame, columns by the tile.
    private bool IsInside(int row, int column) =>
        row >= 0 && row < _frame.MiRows && column >= _columnStart && column < _columnEnd;

    private void AddToList(Vp9Mv mv)
    {
        if (_listCount >= 2 || (_listCount == 1 && mv == _listMvs[0]))
        {
            return;
        }

        _listMvs[_listCount++] = mv;
    }

    private void AddIfSameReference(int ref0, Vp9Mv mv0, int ref1, Vp9Mv mv1, int refFrame)
    {
        if (ref0 == refFrame)
        {
            AddToList(mv0);
        }
        else if (ref1 == refFrame)
        {
            AddToList(mv1);
        }
    }

    private void AddIfDifferentReference(int ref0, Vp9Mv mv0, int ref1, Vp9Mv mv1, int refFrame)
    {
        bool same = mv0 == mv1;
        if (ref0 > IntraFrame && ref0 != refFrame)
        {
            AddToList(ScaleMv(mv0, ref0, refFrame));
        }

        if (ref1 > IntraFrame && ref1 != refFrame && !same)
        {
            AddToList(ScaleMv(mv1, ref1, refFrame));
        }
    }

    private Vp9Mv ScaleMv(Vp9Mv mv, int candidateFrame, int refFrame) =>
        _header.SignBias[candidateFrame] != _header.SignBias[refFrame] ? new Vp9Mv((short)-mv.Row, (short)-mv.Col) : mv;

    private Vp9Mv ClampMv(Vp9Mv mv, int border)
    {
        int toTop = -(_miRow * 64);
        int toBottom = (_frame.MiRows - Vp9Tables.Num8x8High[_size] - _miRow) * 64;
        int toLeft = -(_miColumn * 64);
        int toRight = (_frame.MiColumns - Vp9Tables.Num8x8Wide[_size] - _miColumn) * 64;
        return new Vp9Mv(
            (short)Clip3(toTop - border, toBottom + border, mv.Row),
            (short)Clip3(toLeft - border, toRight + border, mv.Col));

        // Unlike Math.Clamp, defined when the bounds cross, as they do for a large block in a tiny frame.
        static int Clip3(int low, int high, int value) => value < low ? low : value > high ? high : value;
    }

    private void FindBestRefMvs(int list)
    {
        for (int i = 0; i < 2; i++)
        {
            Vp9Mv mv = _listMvs[i];
            int row = mv.Row;
            int column = mv.Col;
            if (!_header.HighPrecisionMv || !UseHighPrecision(mv))
            {
                // Odd values move one towards zero.
                if ((row & 1) != 0)
                {
                    row += row > 0 ? -1 : 1;
                }

                if ((column & 1) != 0)
                {
                    column += column > 0 ? -1 : 1;
                }
            }

            _listMvs[i] = ClampMv(new Vp9Mv((short)row, (short)column), BestMvBorder);
        }

        _nearestMvs[list] = _listMvs[0];
        _nearMvs[list] = _listMvs[1];
        _bestMvs[list] = _listMvs[0];
    }

    private void AppendSub8x8Mvs(int block, int list)
    {
        FindMvRefs(list == 0 ? _block.Ref0 : _block.Ref1, block);
        Span<Vp9Mv> found = stackalloc Vp9Mv[2];
        int count = 0;
        Span<Vp9Mv> own = _block.Mvs0;
        if (list == 1)
        {
            own = _block.Mvs1;
        }

        if (block == 0)
        {
            found[count++] = _listMvs[0];
            found[count++] = _listMvs[1];
        }
        else if (block <= 2)
        {
            found[count++] = own[0];
        }
        else
        {
            found[count++] = own[2];
            for (int i = 1; i >= 0 && count < 2; i--)
            {
                if (own[i] != found[0])
                {
                    found[count++] = own[i];
                }
            }
        }

        for (int n = 0; n < 2 && count < 2; n++)
        {
            if (_listMvs[n] != found[0])
            {
                found[count++] = _listMvs[n];
            }
        }

        if (count < 2)
        {
            found[count] = default;
        }

        _nearestMvs[list] = found[0];
        _nearMvs[list] = found[1];
    }
}
