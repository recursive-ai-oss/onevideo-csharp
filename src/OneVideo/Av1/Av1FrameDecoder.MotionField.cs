namespace RecursiveAI.OneVideo.Av1;

// Motion field estimation (section 7.9) and motion field motion vector storage (section 7.19).
internal sealed partial class Av1FrameDecoder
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

    private void EstimateMotionField()
    {
        FrameHeader h = Header;
        int count = (h.MiRows >> 1) * (h.MiCols >> 1);
        if (_fieldOffsets.Length < count)
        {
            _fieldMvs = new Mv[count];
            _fieldOffsets = new byte[count];
        }

        Array.Clear(_fieldOffsets, 0, count);
        RefPicture last = Slots[h.RefFrameIdx[0]]!;
        if (last.SavedOrderHints[Av1Constants.AltRefFrame] != h.OrderHints[Av1Constants.GoldenFrame])
        {
            ProjectField(Av1Constants.LastFrame, -1);
        }

        int stamp = 3 - 2;
        if (RelativeDistance(h.OrderHints[Av1Constants.BwdRefFrame], h.OrderHint) > 0 && ProjectField(Av1Constants.BwdRefFrame, 1))
        {
            stamp--;
        }

        if (RelativeDistance(h.OrderHints[Av1Constants.AltRef2Frame], h.OrderHint) > 0 && ProjectField(Av1Constants.AltRef2Frame, 1))
        {
            stamp--;
        }

        if (RelativeDistance(h.OrderHints[Av1Constants.AltRefFrame], h.OrderHint) > 0 && stamp >= 0 && ProjectField(Av1Constants.AltRefFrame, 1))
        {
            stamp--;
        }

        if (stamp >= 0)
        {
            ProjectField(Av1Constants.Last2Frame, -1);
        }
    }

    private bool ProjectField(int source, int dstSign)
    {
        FrameHeader h = Header;
        RefPicture picture = Slots[h.RefFrameIdx[source - Av1Constants.LastFrame]]!;
        if (picture.MiRows != h.MiRows || picture.MiCols != h.MiCols
            || picture.FrameType == Av1Constants.IntraOnlyFrame || picture.FrameType == Av1Constants.KeyFrame)
        {
            return false;
        }

        int w8 = h.MiCols >> 1;
        int h8 = h.MiRows >> 1;
        int refToCur = RelativeDistance(h.OrderHints[source], h.OrderHint);
        for (int y8 = 0; y8 < h8; y8++)
        {
            for (int x8 = 0; x8 < w8; x8++)
            {
                int at = (((2 * y8) + 1) * h.MiCols) + (2 * x8) + 1;
                int srcRef = picture.MfRefFrames[at];
                if (srcRef <= Av1Constants.IntraFrame)
                {
                    continue;
                }

                int refOffset = RelativeDistance(h.OrderHints[source], picture.SavedOrderHints[srcRef]);
                if (Math.Abs(refToCur) > 31 || Math.Abs(refOffset) > 31 || refOffset <= 0)
                {
                    continue;
                }

                Mv mv = picture.MfMvs[at];
                Mv projected = Project(mv, refToCur * dstSign, refOffset);
                int posY8 = y8;
                int posX8 = x8;
                if (ProjectPosition(ref posY8, projected.Row, dstSign, h8, 0) && ProjectPosition(ref posX8, projected.Col, dstSign, w8, 8))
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

    private void StoreMotionField(RefPicture picture)
    {
        FrameHeader h = Header;
        const int Limit = (1 << 12) - 1;
        for (int row = 0; row < h.MiRows; row++)
        {
            for (int col = 0; col < h.MiCols; col++)
            {
                int at = (row * h.MiCols) + col;
                picture.MfRefFrames[at] = Av1Constants.None;
                picture.MfMvs[at] = default;
                ref BlockInfo block = ref Blocks.At(row, col);
                for (int list = 0; list < 2; list++)
                {
                    int r = list == 0 ? block.Ref0 : block.Ref1;
                    if (r <= Av1Constants.IntraFrame)
                    {
                        continue;
                    }

                    int refIdx = h.RefFrameIdx[r - Av1Constants.LastFrame];
                    if (RelativeDistance(RefOrderHint[refIdx], h.OrderHint) < 0)
                    {
                        Mv mv = list == 0 ? block.Mv0 : block.Mv1;
                        if (Math.Abs((int)mv.Row) <= Limit && Math.Abs((int)mv.Col) <= Limit)
                        {
                            picture.MfRefFrames[at] = (sbyte)r;
                            picture.MfMvs[at] = mv;
                        }
                    }
                }
            }
        }
    }
}
