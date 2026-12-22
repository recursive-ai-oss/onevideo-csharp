using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.H264;

/// <summary>The deblocking filter of clause 8.7, applied macroblock by macroblock in decoding order.</summary>
internal static unsafe class Deblocker
{
    /// <summary>
    /// Filters the macroblock rows not yet filtered, up to but not including <paramref name="end"/>, of the frame or field. A row
    /// may only be filtered once the row below it has been predicted, which reads its unfiltered samples. MBAFF frames are
    /// filtered a row of macroblock pairs at a time.
    /// </summary>
    public static void FilterRows(PictureState state, DecodedPicture picture, int end, int chromaQpOffsetCb, int chromaQpOffsetCr)
    {
        int together = state.Mbaff ? 2 : 1;
        for (int y = state.DeblockedRows; y < end; y += together, state.DeblockedRows += together)
        {
            for (int x = 0; x < state.WidthInMbs; x++)
            {
                for (int i = 0; i < together; i++)
                {
                    FilterMacroblock(state, picture, x, y + i, chromaQpOffsetCb, chromaQpOffsetCr);
                }
            }
        }
    }

    private static void FilterMacroblock(PictureState state, DecodedPicture picture, int mbx, int mby, int offsetCb, int offsetCr)
    {
        int width = state.WidthInMbs;
        int gridY = state.Parity < 0 ? mby : (2 * mby) + state.Parity;
        int address = (gridY * width) + mbx;
        ref MacroblockInfo q = ref state.Info[address];
        SliceParameters slice = state.Slices[q.Slice];
        if (slice.DisableDeblocking == 1)
        {
            return;
        }

        // Field macroblocks cover every other line, and their vertical vectors count twice as much (clause 8.7.2.1).
        bool field = (q.Flags & MbFlags.Field) != 0;
        int parity = field ? gridY & 1 : 0;

        // Strides and offsets are in bytes; samples of more than 8 bits take two.
        int depth = picture.BitDepth;
        int range = 6 * (depth - 8);
        int wide = picture.Shift;
        int row = field ? gridY >> 1 : gridY;
        int strideY = field ? 2 * picture.StrideY : picture.StrideY;
        int strideC = field ? 2 * picture.StrideC : picture.StrideC;
        int vertical = field ? 1 : 3;
        byte* y = picture.Y + (row * 16 * strideY) + (parity * picture.StrideY) + ((mbx * 16) << wide);
        int chromaOffset = (row * 8 * strideC) + (parity * picture.StrideC) + ((mbx * 8) << wide);

        int luma = NonZeroMask(state, address);

        // With no coefficients and one motion throughout, an inter macroblock has bS 0 on every internal edge.
        bool smooth = luma == 0 && (q.Flags & MbFlags.Intra) == 0 && MovesAsOne(picture, address);
        Span<byte> strength = stackalloc byte[4];

        // direction 0 filters vertical edges, left to right; 1 horizontal edges, top to bottom.
        for (int direction = 0; direction < 2; direction++)
        {
            bool upright = direction == 0;
            int neighbor;
            bool present;

            // Set where the edge's other side is coded the other way (mixedModeEdgeFlag).
            bool mixed = false;
            if (state.Mbaff)
            {
                int pairTop = ((mby & ~1) * width) + mbx;
                int bottom = mby & 1;
                if (upright)
                {
                    present = mbx > 0;
                    neighbor = pairTop - 1 + (bottom * width);
                    mixed = present && (state.Info[pairTop - 1].Flags & MbFlags.Field) != (q.Flags & MbFlags.Field);
                }
                else if (!field && bottom == 1)
                {
                    present = true;
                    neighbor = address - width;
                }
                else
                {
                    present = mby >= 2;
                    int above = pairTop - (2 * width);
                    bool fieldAbove = present && (state.Info[above].Flags & MbFlags.Field) != 0;
                    mixed = present && fieldAbove != field;
                    neighbor = above + (field && fieldAbove ? bottom * width : width);
                }
            }
            else
            {
                present = (upright ? mbx : mby) > 0;
                neighbor = upright ? address - 1 : address - (state.Parity < 0 ? width : 2 * width);
            }

            bool filterFirst = present && !(slice.DisableDeblocking == 2 && state.Info[neighbor].Slice != q.Slice);
            for (int edge = 0; edge < 4; edge++)
            {
                if (edge == 0 ? !filterFirst : smooth || ((edge & 1) != 0 && (q.Flags & MbFlags.Transform8x8) != 0))
                {
                    continue;
                }

                if (edge == 0 && mixed)
                {
                    if (upright)
                    {
                        FilterMixedSide(state, picture, address, mby & 1, y, strideY, chromaOffset, strideC, luma, slice, offsetCb, offsetCr);
                        continue;
                    }

                    if (!field)
                    {
                        FilterFrameUnderFields(state, picture, address, neighbor - width, y, chromaOffset, luma, slice, offsetCb, offsetCr);
                        continue;
                    }
                }

                int other = edge == 0 ? neighbor : address;
                ref MacroblockInfo p = ref state.Info[other];
                if (((p.Flags | q.Flags) & MbFlags.Intra) != 0)
                {
                    // bS 4 is for upright edges and between frame macroblocks.
                    bool strongest = edge == 0 && (upright || ((p.Flags | q.Flags) & MbFlags.Field) == 0);
                    strength.Fill((byte)(strongest ? 4 : 3));
                }
                else
                {
                    int otherLuma = edge == 0 ? NonZeroMask(state, other) : luma;
                    for (int i = 0; i < 4; i++)
                    {
                        int qBlock = upright ? (i * 4) + edge : (edge * 4) + i;
                        int pBlock = edge == 0
                            ? (upright ? (i * 4) + 3 : 12 + i)
                            : qBlock - (upright ? 1 : 4);
                        strength[i] = (luma & (1 << qBlock)) != 0 || (otherLuma & (1 << pBlock)) != 0
                            ? (byte)2
                            : edge == 0 && mixed ? (byte)1
                            : MotionDiffers(picture, other, pBlock, address, qBlock, vertical) ? (byte)1 : (byte)0;
                    }
                }

                if (strength[0] == 0 && strength[1] == 0 && strength[2] == 0 && strength[3] == 0)
                {
                    continue;
                }

                int qpP = Quantiser(p, range);
                int qpQ = Quantiser(q, range);
                int across = upright ? 1 << wide : strideY;
                FilterEdge(y + (edge * 4 * across), across, strideY, strength, (qpP + qpQ + 1) >> 1, slice, chroma: false, depth);

                if ((edge & 1) == 0 && picture.U != null)
                {
                    across = upright ? 1 << wide : strideC;
                    int cb = (Tables.ChromaQp(qpP, offsetCb, range) + Tables.ChromaQp(qpQ, offsetCb, range) + 1) >> 1;
                    int cr = (Tables.ChromaQp(qpP, offsetCr, range) + Tables.ChromaQp(qpQ, offsetCr, range) + 1) >> 1;
                    FilterEdge(picture.U + chromaOffset + (edge * 2 * across), across, strideC, strength, cb, slice, chroma: true, depth);
                    FilterEdge(picture.V + chromaOffset + (edge * 2 * across), across, strideC, strength, cr, slice, chroma: true, depth);
                }
            }
        }
    }

    // QP_Y as clause 8.7 wants it: without the offset that more bits add, and 0 for PCM.
    private static int Quantiser(in MacroblockInfo info, int range) => (info.Flags & MbFlags.Pcm) != 0 ? 0 : info.Qp - range;

    // The left edge of an MBAFF macroblock beside a pair coded the other way: each line has its own neighbour.
    private static void FilterMixedSide(PictureState state, DecodedPicture picture, int address, int bottom, byte* y, int strideY, int chromaOffset, int strideC, int luma, SliceParameters slice, int offsetCb, int offsetCr)
    {
        ref MacroblockInfo q = ref state.Info[address];
        int width = state.WidthInMbs;
        int leftTop = address - (address / width % 2 * width) - 1;
        bool field = (q.Flags & MbFlags.Field) != 0;
        int depth = picture.BitDepth;
        int range = 6 * (depth - 8);

        // Luma lines, then the two chroma planes. A chroma line takes the strength of the luma line of its own field.
        for (int plane = 0; plane < (picture.U == null ? 1 : 3); plane++)
        {
            int size = plane == 0 ? 16 : 8;
            byte* samples = plane == 0 ? y : (plane == 1 ? picture.U : picture.V) + chromaOffset;
            int stride = plane == 0 ? strideY : strideC;
            for (int k = 0; k < size; k++)
            {
                // The line of the pair this one is, and so the left macroblock and its line beside it.
                int line = field ? bottom + (2 * k) : (size * bottom) + k;
                int left = field ? leftTop + (line >= size ? width : 0) : leftTop + ((line & 1) * width);
                int leftLine = field ? line % size : line >> 1;
                int lumaLine = plane == 0 ? k : field ? 2 * k : (4 * (k >> 1)) + (k & 1);
                int lumaLeftLine = plane == 0 ? leftLine
                    : field ? (bottom + (2 * lumaLine)) % 16
                    : ((16 * bottom) + lumaLine) >> 1;
                ref MacroblockInfo p = ref state.Info[left];
                byte bs = ((p.Flags | q.Flags) & MbFlags.Intra) != 0 ? (byte)4
                    : (NonZeroMask(state, left) & (1 << (((lumaLeftLine >> 2) * 4) + 3))) != 0 || (luma & (1 << ((lumaLine >> 2) * 4))) != 0 ? (byte)2
                    : (byte)1;
                int qpP = Quantiser(p, range);
                int qpQ = Quantiser(q, range);
                if (plane > 0)
                {
                    int offset = plane == 1 ? offsetCb : offsetCr;
                    qpP = Tables.ChromaQp(qpP, offset, range);
                    qpQ = Tables.ChromaQp(qpQ, offset, range);
                }

                FilterSample(samples + (k * stride), 1 << picture.Shift, bs, (qpP + qpQ + 1) >> 1, slice, plane > 0, depth);
            }
        }
    }

    // The top edge of a frame macroblock under a field pair is filtered as field lines, once against each field.
    private static void FilterFrameUnderFields(PictureState state, DecodedPicture picture, int address, int aboveTop, byte* y, int chromaOffset, int luma, SliceParameters slice, int offsetCb, int offsetCr)
    {
        ref MacroblockInfo q = ref state.Info[address];
        Span<byte> strength = stackalloc byte[4];
        int depth = picture.BitDepth;
        int range = 6 * (depth - 8);
        for (int parity = 0; parity < 2; parity++)
        {
            int above = aboveTop + (parity * state.WidthInMbs);
            ref MacroblockInfo p = ref state.Info[above];
            int otherLuma = NonZeroMask(state, above);
            for (int i = 0; i < 4; i++)
            {
                strength[i] = ((p.Flags | q.Flags) & MbFlags.Intra) != 0 ? (byte)3
                    : (luma & (1 << i)) != 0 || (otherLuma & (1 << (12 + i))) != 0 ? (byte)2
                    : (byte)1;
            }

            int qpP = Quantiser(p, range);
            int qpQ = Quantiser(q, range);
            FilterEdge(y + (parity * picture.StrideY), 2 * picture.StrideY, 1, strength, (qpP + qpQ + 1) >> 1, slice, chroma: false, depth);
            if (picture.U == null)
            {
                continue;
            }

            int cb = (Tables.ChromaQp(qpP, offsetCb, range) + Tables.ChromaQp(qpQ, offsetCb, range) + 1) >> 1;
            int cr = (Tables.ChromaQp(qpP, offsetCr, range) + Tables.ChromaQp(qpQ, offsetCr, range) + 1) >> 1;
            int line = chromaOffset + (parity * picture.StrideC);
            FilterEdge(picture.U + line, 2 * picture.StrideC, 1, strength, cb, slice, chroma: true, depth);
            FilterEdge(picture.V + line, 2 * picture.StrideC, 1, strength, cr, slice, chroma: true, depth);
        }
    }

    /// <summary>One bit per 4x4 luma block: whether it, or the 8x8 transform block holding it, has coefficients.</summary>
    private static int NonZeroMask(PictureState state, int address)
    {
        Vector128<byte> counts = Vector128.LoadUnsafe(ref state.NonZero[address * PictureState.BlocksPerMb]);
        int mask = (int)(~Vector128.Equals(counts, Vector128<byte>.Zero).ExtractMostSignificantBits() & 0xffff);

        if ((state.Info[address].Flags & MbFlags.Transform8x8) != 0)
        {
            // Each 8x8 transform block spreads to the four 4x4 blocks it covers.
            mask |= (mask >> 1) & 0x5555;
            mask |= (mask >> 4) & 0x0f0f;
            mask &= 0x0505;
            mask |= (mask << 1) | (mask << 4) | (mask << 5);
        }

        return mask;
    }

    /// <summary>Whether all sixteen blocks of a macroblock share their reference pictures and vectors.</summary>
    private static bool MovesAsOne(DecodedPicture picture, int address)
    {
        for (int list = 0; list < 2; list++)
        {
            ReadOnlySpan<int> ids = picture.RefId[list].AsSpan(address * 4, 4);
            if (ids[1] != ids[0] || ids[2] != ids[0] || ids[3] != ids[0])
            {
                return false;
            }

            ref uint vectors = ref Unsafe.As<Mv, uint>(ref MemoryMarshal.GetReference(picture.Motion[list].AsSpan(address * 16, 16)));
            Vector128<uint> first = Vector128.Create(vectors);
            Vector128<uint> differences = (Vector128.LoadUnsafe(ref vectors) ^ first) | (Vector128.LoadUnsafe(ref vectors, 4) ^ first)
                | (Vector128.LoadUnsafe(ref vectors, 8) ^ first) | (Vector128.LoadUnsafe(ref vectors, 12) ^ first);
            if (differences != Vector128<uint>.Zero)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The motion conditions for bS equal to 1.</summary>
    private static bool MotionDiffers(DecodedPicture picture, int mbP, int blockP, int mbQ, int blockQ, int vertical)
    {
        int quarterP = (mbP * 4) + ((blockP >> 3) * 2) + ((blockP & 3) >> 1);
        int quarterQ = (mbQ * 4) + ((blockQ >> 3) * 2) + ((blockQ & 3) >> 1);
        int p0 = picture.RefId[0][quarterP];
        int p1 = picture.RefId[1][quarterP];
        int q0 = picture.RefId[0][quarterQ];
        int q1 = picture.RefId[1][quarterQ];
        bool straight = p0 == q0 && p1 == q1;
        bool crossed = p0 == q1 && p1 == q0;
        if (!straight && !crossed)
        {
            return true;
        }

        // Vectors are compared with the one that predicts from the same picture; when both lists name the same picture,
        // the edge is filtered only if neither pairing matches. A list that is not used has a zero vector.
        int p = (mbP * 16) + blockP;
        int q = (mbQ * 16) + blockQ;
        Mv a0 = picture.Motion[0][p];
        Mv a1 = picture.Motion[1][p];
        Mv b0 = picture.Motion[0][q];
        Mv b1 = picture.Motion[1][q];
        return (!straight || Far(a0, b0, vertical) || Far(a1, b1, vertical)) && (!crossed || Far(a0, b1, vertical) || Far(a1, b0, vertical));
    }

    /// <summary>Whether two vectors differ by a whole sample or more across, or by more than <paramref name="vertical"/> quarters down.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Far(Mv a, Mv b, int vertical) => ((uint)(a.X - b.X + 3) > 6) | ((uint)(a.Y - b.Y + vertical) > (uint)(2 * vertical));

    /// <summary>
    /// Clause 8.7.2 along one 16 (luma) or 8 (chroma) sample edge. <c>q</c> is the first sample after the edge, and <c>across</c>
    /// and <c>stride</c> are in bytes. <c>qp</c> is the mean QP_Y or QP_C, which more than 8 bits take below zero.
    /// </summary>
    [SkipLocalsInit]
    internal static void FilterEdge(byte* q, int across, int stride, ReadOnlySpan<byte> strength, int qp, SliceParameters slice, bool chroma, int bitDepth = 8)
    {
        int up = bitDepth - 8;
        int indexA = Math.Clamp(qp + slice.AlphaOffset, 0, 51);
        int alpha = Tables.Alpha[indexA] << up;
        int beta = Tables.Beta[Math.Clamp(qp + slice.BetaOffset, 0, 51)] << up;
        if (alpha == 0 || beta == 0)
        {
            return;
        }

        if (!Vector128.IsHardwareAccelerated)
        {
            int sample = up == 0 ? 1 : 2;
            FilterEdgeScalar(q, across, across == sample ? stride : sample, strength, alpha, beta, indexA, chroma, bitDepth);
            return;
        }

        // t'C0 of every sample along the edge, -1 where it is left alone.
        short* tc0 = stackalloc short[16];
        bool intra = strength[0] == 4;
        if (!intra)
        {
            int run = chroma ? 2 : 4;
            for (int i = 0; i < 4; i++)
            {
                short value = (short)(strength[i] == 0 ? -1 : Tables.Tc0[((strength[i] - 1) * 52) + indexA] << up);
                for (int j = 0; j < run; j++)
                {
                    tc0[(i * run) + j] = value;
                }
            }
        }

        DeblockKernels.Filter(q, across, stride, tc0, intra, alpha, beta, chroma, (1 << bitDepth) - 1);
    }

    // One sample position of an edge.
    private static void FilterSample(byte* q, int across, byte bs, int qp, SliceParameters slice, bool chroma, int bitDepth)
    {
        int up = bitDepth - 8;
        int indexA = Math.Clamp(qp + slice.AlphaOffset, 0, 51);
        int alpha = Tables.Alpha[indexA] << up;
        int beta = Tables.Beta[Math.Clamp(qp + slice.BetaOffset, 0, 51)] << up;
        if (alpha != 0 && beta != 0)
        {
            Sample(q, across, bs, alpha, beta, indexA, chroma, bitDepth);
        }
    }

    // across is in bytes here and in samples below.
    private static void Sample(byte* q, int across, int bs, int alpha, int beta, int indexA, bool chroma, int bitDepth)
    {
        if (bitDepth == 8)
        {
            FilterSampleScalar(q, across, bs, alpha, beta, indexA, chroma, bitDepth);
        }
        else
        {
            FilterSampleScalar((ushort*)q, across >> 1, bs, alpha, beta, indexA, chroma, bitDepth);
        }
    }

    /// <summary>The reference for <see cref="DeblockKernels"/>: one sample along the edge at a time.</summary>
    public static void FilterEdgeScalar(byte* q, int across, int along, ReadOnlySpan<byte> strength, int alpha, int beta, int indexA, bool chroma, int bitDepth = 8)
    {
        int length = chroma ? 8 : 16;
        for (int i = 0; i < length; i++, q += along)
        {
            int bs = strength[chroma ? i >> 1 : i >> 2];
            if (bs != 0)
            {
                Sample(q, across, bs, alpha, beta, indexA, chroma, bitDepth);
            }
        }
    }

    private static void FilterSampleScalar<T>(T* q, int across, int bs, int alpha, int beta, int indexA, bool chroma, int bitDepth)
        where T : unmanaged, IBinaryInteger<T>
    {
        int max = (1 << bitDepth) - 1;
        int p0 = int.CreateTruncating(q[-across]);
        int p1 = int.CreateTruncating(q[-2 * across]);
        int q0 = int.CreateTruncating(q[0]);
        int q1 = int.CreateTruncating(q[across]);
        if (Math.Abs(p0 - q0) >= alpha || Math.Abs(p1 - p0) >= beta || Math.Abs(q1 - q0) >= beta)
        {
            return;
        }

        int p2 = chroma ? 0 : int.CreateTruncating(q[-3 * across]);
        int q2 = chroma ? 0 : int.CreateTruncating(q[2 * across]);
        bool flatP = !chroma && Math.Abs(p2 - p0) < beta;
        bool flatQ = !chroma && Math.Abs(q2 - q0) < beta;
        if (bs < 4)
        {
            int tc0 = Tables.Tc0[((bs - 1) * 52) + indexA] << (bitDepth - 8);
            int tc = chroma ? tc0 + 1 : tc0 + (flatP ? 1 : 0) + (flatQ ? 1 : 0);
            int delta = Math.Clamp((((q0 - p0) << 2) + (p1 - q1) + 4) >> 3, -tc, tc);
            q[-across] = T.CreateTruncating(Math.Clamp(p0 + delta, 0, max));
            q[0] = T.CreateTruncating(Math.Clamp(q0 - delta, 0, max));
            if (flatP)
            {
                q[-2 * across] = T.CreateTruncating(p1 + Math.Clamp((p2 + ((p0 + q0 + 1) >> 1) - (p1 << 1)) >> 1, -tc0, tc0));
            }

            if (flatQ)
            {
                q[across] = T.CreateTruncating(q1 + Math.Clamp((q2 + ((p0 + q0 + 1) >> 1) - (q1 << 1)) >> 1, -tc0, tc0));
            }

            return;
        }

        bool strong = Math.Abs(p0 - q0) < (alpha >> 2) + 2;
        if (flatP && strong)
        {
            int p3 = int.CreateTruncating(q[-4 * across]);
            q[-across] = T.CreateTruncating((p2 + (2 * p1) + (2 * p0) + (2 * q0) + q1 + 4) >> 3);
            q[-2 * across] = T.CreateTruncating((p2 + p1 + p0 + q0 + 2) >> 2);
            q[-3 * across] = T.CreateTruncating(((2 * p3) + (3 * p2) + p1 + p0 + q0 + 4) >> 3);
        }
        else
        {
            q[-across] = T.CreateTruncating(((2 * p1) + p0 + q1 + 2) >> 2);
        }

        if (flatQ && strong)
        {
            int q3 = int.CreateTruncating(q[3 * across]);
            q[0] = T.CreateTruncating((p1 + (2 * p0) + (2 * q0) + (2 * q1) + q2 + 4) >> 3);
            q[across] = T.CreateTruncating((p0 + q0 + q1 + q2 + 2) >> 2);
            q[2 * across] = T.CreateTruncating(((2 * q3) + (3 * q2) + q1 + q0 + p0 + 4) >> 3);
        }
        else
        {
            q[0] = T.CreateTruncating(((2 * q1) + q0 + p1 + 2) >> 2);
        }
    }
}
