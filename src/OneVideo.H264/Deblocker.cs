using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.H264;

/// <summary>The deblocking filter of clause 8.7, applied macroblock by macroblock in decoding order.</summary>
internal static unsafe class Deblocker
{
    /// <summary>
    /// Filters the macroblock rows not yet filtered, up to but not including <paramref name="end"/>. A row may only be filtered
    /// once the row below it has been predicted, which reads its unfiltered samples.
    /// </summary>
    public static void FilterRows(PictureState state, DecodedPicture picture, int end, int chromaQpOffsetCb, int chromaQpOffsetCr)
    {
        for (int y = state.DeblockedRows; y < end; y++, state.DeblockedRows++)
        {
            for (int x = 0; x < state.WidthInMbs; x++)
            {
                FilterMacroblock(state, picture, x, y, chromaQpOffsetCb, chromaQpOffsetCr);
            }
        }
    }

    private static void FilterMacroblock(PictureState state, DecodedPicture picture, int mbx, int mby, int offsetCb, int offsetCr)
    {
        int address = (mby * state.WidthInMbs) + mbx;
        ref MacroblockInfo q = ref state.Info[address];
        SliceParameters slice = state.Slices[q.Slice];
        if (slice.DisableDeblocking == 1)
        {
            return;
        }

        int luma = NonZeroMask(state, address);

        // With no coefficients and one motion throughout, an inter macroblock has bS 0 on every internal edge.
        bool smooth = luma == 0 && (q.Flags & MbFlags.Intra) == 0 && MovesAsOne(picture, address);
        Span<byte> strength = stackalloc byte[4];
        byte* y = picture.Y + (mby * 16 * picture.StrideY) + (mbx * 16);
        int chromaOffset = (mby * 8 * picture.StrideC) + (mbx * 8);

        // direction 0 filters vertical edges, left to right; 1 horizontal edges, top to bottom.
        for (int direction = 0; direction < 2; direction++)
        {
            bool vertical = direction == 0;
            int neighbor = vertical ? address - 1 : address - state.WidthInMbs;
            bool filterFirst = (vertical ? mbx : mby) > 0
                && !(slice.DisableDeblocking == 2 && state.Info[neighbor].Slice != q.Slice);
            for (int edge = 0; edge < 4; edge++)
            {
                if (edge == 0 ? !filterFirst : smooth || ((edge & 1) != 0 && (q.Flags & MbFlags.Transform8x8) != 0))
                {
                    continue;
                }

                int other = edge == 0 ? neighbor : address;
                ref MacroblockInfo p = ref state.Info[other];
                if (((p.Flags | q.Flags) & MbFlags.Intra) != 0)
                {
                    strength.Fill((byte)(edge == 0 ? 4 : 3));
                }
                else
                {
                    int otherLuma = edge == 0 ? NonZeroMask(state, other) : luma;
                    for (int i = 0; i < 4; i++)
                    {
                        int qBlock = vertical ? (i * 4) + edge : (edge * 4) + i;
                        int pBlock = edge == 0
                            ? (vertical ? (i * 4) + 3 : 12 + i)
                            : qBlock - (vertical ? 1 : 4);
                        strength[i] = (luma & (1 << qBlock)) != 0 || (otherLuma & (1 << pBlock)) != 0
                            ? (byte)2
                            : MotionDiffers(picture, other, pBlock, address, qBlock) ? (byte)1 : (byte)0;
                    }
                }

                if (strength[0] == 0 && strength[1] == 0 && strength[2] == 0 && strength[3] == 0)
                {
                    continue;
                }

                int qpP = (p.Flags & MbFlags.Pcm) != 0 ? 0 : p.Qp;
                int qpQ = (q.Flags & MbFlags.Pcm) != 0 ? 0 : q.Qp;
                int across = vertical ? 1 : picture.StrideY;
                FilterEdge(y + (edge * 4 * across), across, picture.StrideY, strength, (qpP + qpQ + 1) >> 1, slice, chroma: false);

                if ((edge & 1) == 0)
                {
                    across = vertical ? 1 : picture.StrideC;
                    int cb = (Tables.ChromaQp(qpP, offsetCb) + Tables.ChromaQp(qpQ, offsetCb) + 1) >> 1;
                    int cr = (Tables.ChromaQp(qpP, offsetCr) + Tables.ChromaQp(qpQ, offsetCr) + 1) >> 1;
                    FilterEdge(picture.U + chromaOffset + (edge * 2 * across), across, picture.StrideC, strength, cb, slice, chroma: true);
                    FilterEdge(picture.V + chromaOffset + (edge * 2 * across), across, picture.StrideC, strength, cr, slice, chroma: true);
                }
            }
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
    private static bool MotionDiffers(DecodedPicture picture, int mbP, int blockP, int mbQ, int blockQ)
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
        return (!straight || Far(a0, b0) || Far(a1, b1)) && (!crossed || Far(a0, b1) || Far(a1, b0));
    }

    /// <summary>Whether two vectors differ by a whole sample or more in either component.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Far(Mv a, Mv b) => ((uint)(a.X - b.X + 3) > 6) | ((uint)(a.Y - b.Y + 3) > 6);

    /// <summary>Clause 8.7.2 along one 16 (luma) or 8 (chroma) sample edge. <c>q</c> is the first sample after the edge.</summary>
    [SkipLocalsInit]
    internal static void FilterEdge(byte* q, int across, int stride, ReadOnlySpan<byte> strength, int qp, SliceParameters slice, bool chroma)
    {
        int indexA = Math.Clamp(qp + slice.AlphaOffset, 0, 51);
        int alpha = Tables.Alpha[indexA];
        int beta = Tables.Beta[Math.Clamp(qp + slice.BetaOffset, 0, 51)];
        if (alpha == 0 || beta == 0)
        {
            return;
        }

        if (!Vector128.IsHardwareAccelerated)
        {
            FilterEdgeScalar(q, across, across == 1 ? stride : 1, strength, alpha, beta, indexA, chroma);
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
                short value = (short)(strength[i] == 0 ? -1 : Tables.Tc0[((strength[i] - 1) * 52) + indexA]);
                for (int j = 0; j < run; j++)
                {
                    tc0[(i * run) + j] = value;
                }
            }
        }

        DeblockKernels.Filter(q, across, stride, tc0, intra, alpha, beta, chroma);
    }

    /// <summary>The reference for <see cref="DeblockKernels"/>: one sample along the edge at a time.</summary>
    public static void FilterEdgeScalar(byte* q, int across, int along, ReadOnlySpan<byte> strength, int alpha, int beta, int indexA, bool chroma)
    {
        int length = chroma ? 8 : 16;
        for (int i = 0; i < length; i++, q += along)
        {
            int bs = strength[chroma ? i >> 1 : i >> 2];
            if (bs == 0)
            {
                continue;
            }

            int p0 = q[-across];
            int p1 = q[-2 * across];
            int q0 = q[0];
            int q1 = q[across];
            if (Math.Abs(p0 - q0) >= alpha || Math.Abs(p1 - p0) >= beta || Math.Abs(q1 - q0) >= beta)
            {
                continue;
            }

            int p2 = chroma ? 0 : q[-3 * across];
            int q2 = chroma ? 0 : q[2 * across];
            bool flatP = !chroma && Math.Abs(p2 - p0) < beta;
            bool flatQ = !chroma && Math.Abs(q2 - q0) < beta;
            if (bs < 4)
            {
                int tc0 = Tables.Tc0[((bs - 1) * 52) + indexA];
                int tc = chroma ? tc0 + 1 : tc0 + (flatP ? 1 : 0) + (flatQ ? 1 : 0);
                int delta = Math.Clamp((((q0 - p0) << 2) + (p1 - q1) + 4) >> 3, -tc, tc);
                q[-across] = (byte)Math.Clamp(p0 + delta, 0, 255);
                q[0] = (byte)Math.Clamp(q0 - delta, 0, 255);
                if (flatP)
                {
                    q[-2 * across] = (byte)(p1 + Math.Clamp((p2 + ((p0 + q0 + 1) >> 1) - (p1 << 1)) >> 1, -tc0, tc0));
                }

                if (flatQ)
                {
                    q[across] = (byte)(q1 + Math.Clamp((q2 + ((p0 + q0 + 1) >> 1) - (q1 << 1)) >> 1, -tc0, tc0));
                }

                continue;
            }

            bool strong = Math.Abs(p0 - q0) < (alpha >> 2) + 2;
            if (flatP && strong)
            {
                int p3 = q[-4 * across];
                q[-across] = (byte)((p2 + (2 * p1) + (2 * p0) + (2 * q0) + q1 + 4) >> 3);
                q[-2 * across] = (byte)((p2 + p1 + p0 + q0 + 2) >> 2);
                q[-3 * across] = (byte)(((2 * p3) + (3 * p2) + p1 + p0 + q0 + 4) >> 3);
            }
            else
            {
                q[-across] = (byte)(((2 * p1) + p0 + q1 + 2) >> 2);
            }

            if (flatQ && strong)
            {
                int q3 = q[3 * across];
                q[0] = (byte)((p1 + (2 * p0) + (2 * q0) + (2 * q1) + q2 + 4) >> 3);
                q[across] = (byte)((p0 + q0 + q1 + q2 + 2) >> 2);
                q[2 * across] = (byte)(((2 * q3) + (3 * q2) + q1 + q0 + p0 + 4) >> 3);
            }
            else
            {
                q[0] = (byte)(((2 * q1) + q0 + p1 + 2) >> 2);
            }
        }
    }
}
