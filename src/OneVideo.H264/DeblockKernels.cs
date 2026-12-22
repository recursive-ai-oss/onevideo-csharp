using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// The vector forms of <see cref="Deblocker.FilterEdgeScalar"/>. An edge between rows is filtered where it lies; an edge between
/// columns is transposed into a small buffer, filtered there and transposed back.
/// </summary>
internal static unsafe class DeblockKernels
{
    /// <summary>Filters one luma (16 sample) or chroma (8 sample) edge.</summary>
    /// <param name="q">The first sample after the edge.</param>
    /// <param name="across">The distance from a sample to the next one across the edge; 1 for an edge between columns.</param>
    /// <param name="stride">The picture's stride, used when <paramref name="across"/> is 1.</param>
    /// <param name="tc0">Per sample along the edge, t'C0, or -1 where bS is 0. Ignored for bS 4.</param>
    /// <param name="intra">True for bS 4, which then holds along the whole edge.</param>
    /// <param name="alpha">The threshold across the edge.</param>
    /// <param name="beta">The threshold on each side.</param>
    /// <param name="chroma">True for a chroma edge.</param>
    [SkipLocalsInit]
    public static void Filter(byte* q, int across, int stride, short* tc0, bool intra, int alpha, int beta, bool chroma)
    {
        if (across != 1)
        {
            Edge(q, across, tc0, intra, alpha, beta, chroma);
            return;
        }

        byte* columns = stackalloc byte[8 * 16];
        if (chroma)
        {
            Transpose8x4(q - 2, stride, columns);
            Edge(columns + 32, 16, tc0, intra, alpha, beta, chroma);
            Transpose4x8(columns, q - 2, stride);
        }
        else
        {
            Transpose16x8(q - 4, stride, columns);
            Edge(columns + 64, 16, tc0, intra, alpha, beta, chroma);
            Transpose8x16(columns, q - 4, stride);
        }
    }

    private static void Edge(byte* q, int across, short* tc0, bool intra, int alpha, int beta, bool chroma)
    {
        if (chroma)
        {
            Segment<Shorts128<Eight>>(q, across, tc0, intra, alpha, beta, chroma);
        }
        else if (Vector256.IsHardwareAccelerated)
        {
            Segment<Shorts16>(q, across, tc0, intra, alpha, beta, chroma);
        }
        else
        {
            Segment<Shorts128<Eight>>(q, across, tc0, intra, alpha, beta, chroma);
            Segment<Shorts128<Eight>>(q + 8, across, tc0 + 8, intra, alpha, beta, chroma);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Distance<V>(V a, V b)
        where V : struct, IShorts<V> => V.Max(a - b, b - a);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Limit<V>(V value, V bound)
        where V : struct, IShorts<V> => V.Min(V.Max(value, V.Create(0) - bound), bound);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Clip<V>(V value)
        where V : struct, IShorts<V> => V.Min(V.Max(value, V.Create(0)), V.Create(255));

    /// <summary>Clauses 8.7.2.3 and 8.7.2.4 on as many samples along the edge as a vector has lanes.</summary>
    public static void Segment<V>(byte* q, int across, short* tc0, bool intra, int alpha, int beta, bool chroma)
        where V : struct, IShorts<V>
    {
        V p0 = V.Load(q - across);
        V p1 = V.Load(q - (2 * across));
        V q0 = V.Load(q);
        V q1 = V.Load(q + across);
        V betas = V.Create(beta);
        V step = Distance(p0, q0);
        V mask = V.LessThan(step, V.Create(alpha)) & V.LessThan(Distance(p1, p0), betas) & V.LessThan(Distance(q1, q0), betas);
        V clipping = default;
        if (!intra)
        {
            clipping = V.Load(tc0);
            mask &= V.LessThan(V.Create(-1), clipping);
        }

        if (V.IsZero(mask))
        {
            return;
        }

        V two = V.Create(2);
        V four = V.Create(4);
        if (chroma)
        {
            if (intra)
            {
                V.Store(V.Select(mask, ((p1 << 1) + p0 + q1 + two) >> 2, p0), q - across);
                V.Store(V.Select(mask, ((q1 << 1) + q0 + p1 + two) >> 2, q0), q);
            }
            else
            {
                V delta = Limit((((q0 - p0) << 2) + (p1 - q1) + four) >> 3, clipping + V.Create(1)) & mask;
                V.Store(Clip(p0 + delta), q - across);
                V.Store(Clip(q0 - delta), q);
            }

            return;
        }

        V p2 = V.Load(q - (3 * across));
        V q2 = V.Load(q + (2 * across));
        V flatP = V.LessThan(Distance(p2, p0), betas) & mask;
        V flatQ = V.LessThan(Distance(q2, q0), betas) & mask;
        if (!intra)
        {
            // A mask lane is -1, so subtracting it adds one to tC.
            V delta = Limit((((q0 - p0) << 2) + (p1 - q1) + four) >> 3, clipping - flatP - flatQ) & mask;
            V average = (p0 + q0 + V.Create(1)) >> 1;
            V.Store(Clip(p0 + delta), q - across);
            V.Store(Clip(q0 - delta), q);
            V.Store(p1 + (Limit((p2 + average - (p1 << 1)) >> 1, clipping) & flatP), q - (2 * across));
            V.Store(q1 + (Limit((q2 + average - (q1 << 1)) >> 1, clipping) & flatQ), q + across);
            return;
        }

        V strong = V.LessThan(step, V.Create((alpha >> 2) + 2));
        V strongP = flatP & strong;
        V strongQ = flatQ & strong;
        V p3 = V.Load(q - (4 * across));
        V q3 = V.Load(q + (3 * across));
        V inner = p0 + q0;
        V sumP = p1 + inner;
        V sumQ = q1 + inner;
        V weakP = ((p1 << 1) + p0 + q1 + two) >> 2;
        V weakQ = ((q1 << 1) + q0 + p1 + two) >> 2;
        V.Store(V.Select(mask, V.Select(strongP, (p2 + (sumP << 1) + q1 + four) >> 3, weakP), p0), q - across);
        V.Store(V.Select(strongP, (p2 + sumP + two) >> 2, p1), q - (2 * across));
        V.Store(V.Select(strongP, ((p3 << 1) + (p2 << 1) + p2 + sumP + four) >> 3, p2), q - (3 * across));
        V.Store(V.Select(mask, V.Select(strongQ, (q2 + (sumQ << 1) + p1 + four) >> 3, weakQ), q0), q);
        V.Store(V.Select(strongQ, (q2 + sumQ + two) >> 2, q1), q + across);
        V.Store(V.Select(strongQ, ((q3 << 1) + (q2 << 1) + q2 + sumQ + four) >> 3, q2), q + (2 * across));
    }

    private static Vector128<byte> Row8(byte* from) => Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(from)).AsByte();

    private static Vector128<byte> Row4(byte* from) => Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(from)).AsByte();

    /// <summary>16 rows of 8 samples to 8 rows of 16.</summary>
    private static void Transpose16x8(byte* from, int stride, byte* to)
    {
        // Each step interleaves neighbours, doubling the number of source rows gathered into one column.
        Vector128<ushort> a0 = Pair(from, stride, 0), a1 = Pair(from, stride, 2), a2 = Pair(from, stride, 4), a3 = Pair(from, stride, 6);
        Vector128<ushort> a4 = Pair(from, stride, 8), a5 = Pair(from, stride, 10), a6 = Pair(from, stride, 12), a7 = Pair(from, stride, 14);
        Half(Zip.Low16(a0, a1).AsUInt32(), Zip.Low16(a2, a3).AsUInt32(), Zip.Low16(a4, a5).AsUInt32(), Zip.Low16(a6, a7).AsUInt32(), to);
        Half(Zip.High16(a0, a1).AsUInt32(), Zip.High16(a2, a3).AsUInt32(), Zip.High16(a4, a5).AsUInt32(), Zip.High16(a6, a7).AsUInt32(), to + 64);

        static Vector128<ushort> Pair(byte* from, int stride, int row) =>
            Zip.Low8(Row8(from + (row * stride)), Row8(from + ((row + 1) * stride))).AsUInt16();

        static void Half(Vector128<uint> b0, Vector128<uint> b1, Vector128<uint> b2, Vector128<uint> b3, byte* to)
        {
            Vector128<ulong> low = Zip.Low32(b0, b1).AsUInt64();
            Vector128<ulong> high = Zip.Low32(b2, b3).AsUInt64();
            Zip.Low64(low, high).AsByte().Store(to);
            Zip.High64(low, high).AsByte().Store(to + 16);
            low = Zip.High32(b0, b1).AsUInt64();
            high = Zip.High32(b2, b3).AsUInt64();
            Zip.Low64(low, high).AsByte().Store(to + 32);
            Zip.High64(low, high).AsByte().Store(to + 48);
        }
    }

    /// <summary>8 rows of 16 samples back to 16 rows of 8.</summary>
    private static void Transpose8x16(byte* from, byte* to, int stride)
    {
        Vector128<byte> c0 = Vector128.Load(from), c1 = Vector128.Load(from + 16), c2 = Vector128.Load(from + 32), c3 = Vector128.Load(from + 48);
        Vector128<byte> c4 = Vector128.Load(from + 64), c5 = Vector128.Load(from + 80), c6 = Vector128.Load(from + 96), c7 = Vector128.Load(from + 112);
        Half(Zip.Low8(c0, c1).AsUInt16(), Zip.Low8(c2, c3).AsUInt16(), Zip.Low8(c4, c5).AsUInt16(), Zip.Low8(c6, c7).AsUInt16(), to, stride);
        Half(Zip.High8(c0, c1).AsUInt16(), Zip.High8(c2, c3).AsUInt16(), Zip.High8(c4, c5).AsUInt16(), Zip.High8(c6, c7).AsUInt16(), to + (8 * stride), stride);

        static void Half(Vector128<ushort> a0, Vector128<ushort> a1, Vector128<ushort> a2, Vector128<ushort> a3, byte* to, int stride)
        {
            Rows(Zip.Low16(a0, a1).AsUInt32(), Zip.Low16(a2, a3).AsUInt32(), to, stride);
            Rows(Zip.High16(a0, a1).AsUInt32(), Zip.High16(a2, a3).AsUInt32(), to + (4 * stride), stride);
        }

        static void Rows(Vector128<uint> left, Vector128<uint> right, byte* to, int stride)
        {
            Vector128<ulong> first = Zip.Low32(left, right).AsUInt64();
            Vector128<ulong> second = Zip.High32(left, right).AsUInt64();
            Unsafe.WriteUnaligned(to, first.GetElement(0));
            Unsafe.WriteUnaligned(to + stride, first.GetElement(1));
            Unsafe.WriteUnaligned(to + (2 * stride), second.GetElement(0));
            Unsafe.WriteUnaligned(to + (3 * stride), second.GetElement(1));
        }
    }

    /// <summary>8 rows of 4 samples to 4 rows of 8, each in the first half of a 16 byte row.</summary>
    private static void Transpose8x4(byte* from, int stride, byte* to)
    {
        Vector128<ushort> a0 = Zip.Low8(Row4(from), Row4(from + stride)).AsUInt16();
        Vector128<ushort> a1 = Zip.Low8(Row4(from + (2 * stride)), Row4(from + (3 * stride))).AsUInt16();
        Vector128<ushort> a2 = Zip.Low8(Row4(from + (4 * stride)), Row4(from + (5 * stride))).AsUInt16();
        Vector128<ushort> a3 = Zip.Low8(Row4(from + (6 * stride)), Row4(from + (7 * stride))).AsUInt16();
        Vector128<uint> top = Zip.Low16(a0, a1).AsUInt32();
        Vector128<uint> bottom = Zip.Low16(a2, a3).AsUInt32();
        Vector128<ulong> first = Zip.Low32(top, bottom).AsUInt64();
        Vector128<ulong> second = Zip.High32(top, bottom).AsUInt64();
        Unsafe.WriteUnaligned(to, first.GetElement(0));
        Unsafe.WriteUnaligned(to + 16, first.GetElement(1));
        Unsafe.WriteUnaligned(to + 32, second.GetElement(0));
        Unsafe.WriteUnaligned(to + 48, second.GetElement(1));
    }

    private static void Transpose4x8(byte* from, byte* to, int stride)
    {
        Vector128<ushort> left = Zip.Low8(Row8(from), Row8(from + 16)).AsUInt16();
        Vector128<ushort> right = Zip.Low8(Row8(from + 32), Row8(from + 48)).AsUInt16();
        Vector128<uint> top = Zip.Low16(left, right).AsUInt32();
        Vector128<uint> bottom = Zip.High16(left, right).AsUInt32();
        for (int y = 0; y < 4; y++)
        {
            Unsafe.WriteUnaligned(to + (y * stride), top.GetElement(y));
            Unsafe.WriteUnaligned(to + ((y + 4) * stride), bottom.GetElement(y));
        }
    }
}
