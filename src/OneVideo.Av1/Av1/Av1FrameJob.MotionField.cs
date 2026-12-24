namespace RecursiveAI.OneVideo.Av1;

// Motion field estimation (section 7.9) and motion field motion vector storage (section 7.19).
internal sealed partial class Av1FrameJob
{
    // Per 8x8 block: the projected motion vector and the number of frames it spans, zero where there is none.
    private Mv[] _fieldMvs = [];
    private byte[] _fieldOffsets = [];

    private static ReadOnlySpan<short> DivMult =>
    [
        0, 16384, 8192, 5461, 4096, 3276, 2730, 2340, 2048, 1820, 1638, 1489, 1365, 1260, 1170, 1092, 1024, 963, 910, 862, 819, 780,
        744, 712, 682, 655, 630, 606, 585, 564, 546, 528,
    ];

    private static Mv Project(Mv mv, int numerator, int denominator)
    {
        denominator = Math.Min(31, denominator);
        numerator = Math.Clamp(numerator, -31, 31);
        return Mv.From(Component(mv.Row), Component(mv.Col));

        int Component(int v)
        {
            long x = (long)v * numerator * DivMult[denominator];
            long scaled = x >= 0 ? (x + (1 << 13)) >> 14 : -((-x + (1 << 13)) >> 14);
            return (int)Math.Clamp(scaled, -(1 << 14) + 1, (1 << 14) - 1);
        }
    }

    public bool MotionField(int refFrame, int y8, int x8, out Mv mv)
    {
        int index = (y8 * (Header.MiCols >> 1)) + x8;
        int offset = _fieldOffsets[index];
        if (offset == 0)
        {
            mv = default;
            return false;
        }

        mv = Project(_fieldMvs[index], RelativeDistance(Header.OrderHint, Header.OrderHints[refFrame]), offset);
        return true;
    }

    // Which references the estimation below may read the saved motion vectors of, all of it known from frame headers. LAST2 is
    // counted even where three others leave no room for it.
    public void FindMotionSources()
    {
        MotionSources = 0;
        FrameHeader h = Header;
        if (!h.UseRefFrameMvs)
        {
            return;
        }

        if (References[0]!.SavedOrderHints[Av1Constants.AltRefFrame] != h.OrderHints[Av1Constants.GoldenFrame])
        {
            AddSource(Av1Constants.LastFrame);
        }

        for (int source = Av1Constants.BwdRefFrame; source <= Av1Constants.AltRefFrame; source++)
        {
            if (RelativeDistance(h.OrderHints[source], h.OrderHint) > 0)
            {
                AddSource(source);
            }
        }

        AddSource(Av1Constants.Last2Frame);
    }

    private void AddSource(int source)
    {
        if (Projects(Reference(source)))
        {
            MotionSources |= 1 << (source - Av1Constants.LastFrame);
        }
    }

    // Whether a reference's motion vectors can be projected into this frame: same size, and not an intra frame.
    private bool Projects(RefPicture picture) => picture.MiRows == Header.MiRows && picture.MiCols == Header.MiCols
        && picture.FrameType != Av1Constants.IntraOnlyFrame && picture.FrameType != Av1Constants.KeyFrame;

    private void PrepareMotionField()
    {
        FrameHeader h = Header;
        int count = (h.MiRows >> 1) * (h.MiCols >> 1);
        if (_fieldOffsets.Length < count)
        {
            _fieldMvs = new Mv[count];
            _fieldOffsets = new byte[count];
        }
    }

    // Of the rows and columns of 8x8 blocks given; the rows start a multiple of 8 down, as a projection stays within its 8.
    private void EstimateMotionField(int top, int bottom, int left, int right)
    {
        FrameHeader h = Header;
        for (int y8 = top; y8 < bottom; y8++)
        {
            _fieldOffsets.AsSpan((y8 * (h.MiCols >> 1)) + left, right - left).Clear();
        }

        RefPicture last = References[0]!;
        if (last.SavedOrderHints[Av1Constants.AltRefFrame] != h.OrderHints[Av1Constants.GoldenFrame])
        {
            ProjectField(Av1Constants.LastFrame, -1, top, bottom, left, right);
        }

        int stamp = 3 - 2;
        if (RelativeDistance(h.OrderHints[Av1Constants.BwdRefFrame], h.OrderHint) > 0 && ProjectField(Av1Constants.BwdRefFrame, 1, top, bottom, left, right))
        {
            stamp--;
        }

        if (RelativeDistance(h.OrderHints[Av1Constants.AltRef2Frame], h.OrderHint) > 0 && ProjectField(Av1Constants.AltRef2Frame, 1, top, bottom, left, right))
        {
            stamp--;
        }

        if (RelativeDistance(h.OrderHints[Av1Constants.AltRefFrame], h.OrderHint) > 0 && stamp >= 0 && ProjectField(Av1Constants.AltRefFrame, 1, top, bottom, left, right))
        {
            stamp--;
        }

        if (stamp >= 0)
        {
            ProjectField(Av1Constants.Last2Frame, -1, top, bottom, left, right);
        }
    }

    private bool ProjectField(int source, int dstSign, int top, int bottom, int left, int right)
    {
        FrameHeader h = Header;
        RefPicture picture = Reference(source);
        if (!Projects(picture))
        {
            return false;
        }

        int w8 = h.MiCols >> 1;
        int h8 = h.MiRows >> 1;
        int refToCur = RelativeDistance(h.OrderHints[source], h.OrderHint);
        if (Math.Abs(refToCur) > 31)
        {
            return true;
        }

        // By the reference the block used: the distance it spans, or 0 where it projects nothing.
        Span<int> offsets = stackalloc int[8];
        for (int srcRef = Av1Constants.LastFrame; srcRef < 8; srcRef++)
        {
            int distance = RelativeDistance(h.OrderHints[source], picture.SavedOrderHints[srcRef]);
            offsets[srcRef] = distance is > 0 and <= 31 ? distance : 0;
        }

        // Neighbouring blocks mostly move alike: the last vector projected and where it went.
        Mv held = default;
        int heldOffset = 0;
        Mv projected = default;

        // A projection moves a block at most into the 8 columns beside its own 8.
        int from = Math.Max(0, (left & ~7) - 8);
        int to8 = Math.Min(w8, ((right + 7) & ~7) + 8);
        for (int y8 = top; y8 < bottom; y8++)
        {
            int row = (((2 * y8) + 1) * h.MiCols) + 1;
            for (int x8 = from; x8 < to8; x8++)
            {
                int at = row + (2 * x8);
                int srcRef = picture.MfRefFrames[at];
                if (srcRef <= Av1Constants.IntraFrame)
                {
                    continue;
                }

                int refOffset = offsets[srcRef];
                if (refOffset == 0)
                {
                    continue;
                }

                Mv mv = picture.MfMvs[at];
                if (refOffset != heldOffset || mv.Row != held.Row || mv.Col != held.Col)
                {
                    held = mv;
                    heldOffset = refOffset;
                    projected = Project(mv, refToCur * dstSign, refOffset);
                }

                int posY8 = y8;
                int posX8 = x8;
                if (ProjectPosition(ref posY8, projected.Row, dstSign, h8, 0) && ProjectPosition(ref posX8, projected.Col, dstSign, w8, 8) && posX8 >= left && posX8 < right)
                {
                    int to = (posY8 * w8) + posX8;
                    _fieldMvs[to] = mv;
                    _fieldOffsets[to] = (byte)refOffset;
                }
            }
        }

        return true;
    }

    private static bool ProjectPosition(ref int v8, int delta, int dstSign, int max8, int maxOff8)
    {
        int base8 = (v8 >> 3) << 3;
        int offset8 = delta >= 0 ? delta >> 6 : -((-delta) >> 6);
        v8 += dstSign * offset8;
        return v8 >= 0 && v8 < max8 && v8 >= base8 - maxOff8 && v8 < base8 + 8 + maxOff8;
    }

    // Of the motion field, ProjectField reads the blocks at odd rows and columns, so only those are stored.
    private void StoreMotionField(RefPicture picture, int top, int bottom, int left, int right)
    {
        FrameHeader h = Header;
        const int Limit = (1 << 12) - 1;

        for (int row = top | 1; row < bottom; row += 2)
        {
            for (int col = left | 1; col < right; col += 2)
            {
                int at = (row * h.MiCols) + col;
                sbyte reference = Av1Constants.None;
                Mv motion = default;
                ref BlockInfo block = ref Blocks.At(row, col);
                if (block.Ref1 > Av1Constants.IntraFrame && ((KeptReferences >> block.Ref1) & 1) != 0
                    && Math.Abs((int)block.Mv1.Row) <= Limit && Math.Abs((int)block.Mv1.Col) <= Limit)
                {
                    reference = block.Ref1;
                    motion = block.Mv1;
                }
                else if (block.Ref0 > Av1Constants.IntraFrame && ((KeptReferences >> block.Ref0) & 1) != 0
                    && Math.Abs((int)block.Mv0.Row) <= Limit && Math.Abs((int)block.Mv0.Col) <= Limit)
                {
                    reference = block.Ref0;
                    motion = block.Mv0;
                }

                picture.MfRefFrames[at] = reference;
                picture.MfMvs[at] = motion;
            }
        }
    }
}
