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
    /// <param name="across">The bytes from a sample to the next one across the edge; one sample for an edge between columns.</param>
    /// <param name="stride">The picture's stride, used when <paramref name="across"/> is 1.</param>
    /// <param name="tc0">Per sample along the edge, t'C0, or -1 where bS is 0. Ignored for bS 4.</param>
    /// <param name="intra">True for bS 4, which then holds along the whole edge.</param>
    /// <param name="alpha">The threshold across the edge.</param>
    /// <param name="beta">The threshold on each side.</param>
    /// <param name="chroma">True for a chroma edge.</param>
    /// <param name="max">The largest sample value; above 255 the samples are 16 bits wide.</param>
    [SkipLocalsInit]
    public static void Filter(byte* q, int across, int stride, short* tc0, bool intra, int alpha, int beta, bool chroma, int max = 255)
    {
        if (max != 255)
        {
            FilterHigh((ushort*)q, across >> 1, stride >> 1, tc0, intra, alpha, beta, chroma, max);
            return;
        }

        if (across != 1)
        {
            Edge(q, across, tc0, intra, alpha, beta, chroma, max);
            return;
        }

        byte* columns = stackalloc byte[8 * 16];
        if (chroma)
        {
            Transpose8x4(q - 2, stride, columns);
            Edge(columns + 32, 16, tc0, intra, alpha, beta, chroma, max);
            Transpose4x8(columns, q - 2, stride);
        }
        else
        {
            Transpose16x8(q - 4, stride, columns);
            Edge(columns + 64, 16, tc0, intra, alpha, beta, chroma, max);
            Transpose8x16(columns, q - 4, stride);
        }
    }

    // across and stride in samples.
    [SkipLocalsInit]
    private static void FilterHigh(ushort* q, int across, int stride, short* tc0, bool intra, int alpha, int beta, bool chroma, int max)
    {
        if (across != 1)
        {
            Edge(q, across, tc0, intra, alpha, beta, chroma, max);
            return;
        }

        ushort* columns = stackalloc ushort[8 * 16];
        if (chroma)
        {
            // Eight lines of four samples become four rows of eight, and back.
            Transpose4x4(q - 2, stride, columns, 16);
            Transpose4x4(q - 2 + (4 * stride), stride, columns + 4, 16);
            Edge(columns + 32, 16, tc0, intra, alpha, beta, chroma, max);
            Transpose4x4(columns, 16, q - 2, stride);
            Transpose4x4(columns + 4, 16, q - 2 + (4 * stride), stride);
            return;
        }

        // Sixteen lines of eight samples become eight rows of sixteen, a 4x4 square at a time.
        for (int y = 0; y < 16; y += 4)
        {
            Transpose4x4(q - 4 + (y * stride), stride, columns + y, 16);
            Transpose4x4(q + (y * stride), stride, columns + 64 + y, 16);
        }

        Edge(columns + 64, 16, tc0, intra, alpha, beta, chroma, max);
        for (int y = 0; y < 16; y += 4)
        {
            Transpose4x4(columns + y, 16, q - 4 + (y * stride), stride);
            Transpose4x4(columns + 64 + y, 16, q + (y * stride), stride);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4x4(ushort* from, int fromStride, ushort* to, int toStride)
    {
        Vector128<ushort> a = Zip.Low16(Row4(from), Row4(from + fromStride));
        Vector128<ushort> b = Zip.Low16(Row4(from + (2 * fromStride)), Row4(from + (3 * fromStride)));
        Vector128<ulong> first = Zip.Low32(a.AsUInt32(), b.AsUInt32()).AsUInt64();
        Vector128<ulong> second = Zip.High32(a.AsUInt32(), b.AsUInt32()).AsUInt64();
        Unsafe.WriteUnaligned(to, first.GetElement(0));
        Unsafe.WriteUnaligned(to + toStride, first.GetElement(1));
        Unsafe.WriteUnaligned(to + (2 * toStride), second.GetElement(0));
        Unsafe.WriteUnaligned(to + (3 * toStride), second.GetElement(1));
    }

    private static Vector128<ushort> Row4(ushort* from) => Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(from)).AsUInt16();

    // across is in samples.
    private static void Edge<T>(T* q, int across, short* tc0, bool intra, int alpha, int beta, bool chroma, int max)
        where T : unmanaged
    {
        if (chroma)
        {
            Segment<Shorts128<Eight>, T>(q, across, tc0, intra, alpha, beta, chroma, max);
        }
        else if (Vector256.IsHardwareAccelerated)
        {
            Segment<Shorts16, T>(q, across, tc0, intra, alpha, beta, chroma, max);
        }
        else
        {
            Segment<Shorts128<Eight>, T>(q, across, tc0, intra, alpha, beta, chroma, max);
            Segment<Shorts128<Eight>, T>(q + 8, across, tc0 + 8, intra, alpha, beta, chroma, max);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Load<V, T>(T* from)
        where V : struct, IShorts<V>
        where T : unmanaged => sizeof(T) == 1 ? V.Load((byte*)from) : V.Load((short*)from);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store<V, T>(V value, T* to)
        where V : struct, IShorts<V>
        where T : unmanaged
    {
        if (sizeof(T) == 1)
        {
            V.Store(value, (byte*)to);
        }
        else
        {
            V.Store(value, (short*)to);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Distance<V>(V a, V b)
        where V : struct, IShorts<V> => V.Max(a - b, b - a);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Limit<V>(V value, V bound)
        where V : struct, IShorts<V> => V.Min(V.Max(value, V.Create(0) - bound), bound);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Clip<V>(V value, int max)
        where V : struct, IShorts<V> => V.Min(V.Max(value, V.Create(0)), V.Create(max));

    /// <summary>Clauses 8.7.2.3 and 8.7.2.4 on as many samples along the edge as a vector has lanes.</summary>
    public static void Segment<V, T>(T* q, int across, short* tc0, bool intra, int alpha, int beta, bool chroma, int max)
        where V : struct, IShorts<V>
        where T : unmanaged
    {
        V p0 = Load<V, T>(q - across);
        V p1 = Load<V, T>(q - (2 * across));
        V q0 = Load<V, T>(q);
        V q1 = Load<V, T>(q + across);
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
                Store(V.Select(mask, ((p1 << 1) + p0 + q1 + two) >> 2, p0), q - across);
                Store(V.Select(mask, ((q1 << 1) + q0 + p1 + two) >> 2, q0), q);
            }
            else
            {
                V delta = Limit((((q0 - p0) << 2) + (p1 - q1) + four) >> 3, clipping + V.Create(1)) & mask;
                Store(Clip(p0 + delta, max), q - across);
                Store(Clip(q0 - delta, max), q);
            }

            return;
        }

        V p2 = Load<V, T>(q - (3 * across));
        V q2 = Load<V, T>(q + (2 * across));
        V flatP = V.LessThan(Distance(p2, p0), betas) & mask;
        V flatQ = V.LessThan(Distance(q2, q0), betas) & mask;
        if (!intra)
        {
            // A mask lane is -1, so subtracting it adds one to tC.
            V delta = Limit((((q0 - p0) << 2) + (p1 - q1) + four) >> 3, clipping - flatP - flatQ) & mask;
            V average = (p0 + q0 + V.Create(1)) >> 1;
            Store(Clip(p0 + delta, max), q - across);
            Store(Clip(q0 - delta, max), q);
            Store(p1 + (Limit((p2 + average - (p1 << 1)) >> 1, clipping) & flatP), q - (2 * across));
            Store(q1 + (Limit((q2 + average - (q1 << 1)) >> 1, clipping) & flatQ), q + across);
            return;
        }

        V strong = V.LessThan(step, V.Create((alpha >> 2) + 2));
        V strongP = flatP & strong;
        V strongQ = flatQ & strong;
        V p3 = Load<V, T>(q - (4 * across));
        V q3 = Load<V, T>(q + (3 * across));
        V inner = p0 + q0;
        V sumP = p1 + inner;
        V sumQ = q1 + inner;
        V weakP = ((p1 << 1) + p0 + q1 + two) >> 2;
        V weakQ = ((q1 << 1) + q0 + p1 + two) >> 2;
        Store(V.Select(mask, V.Select(strongP, (p2 + (sumP << 1) + q1 + four) >> 3, weakP), p0), q - across);
        Store(V.Select(strongP, (p2 + sumP + two) >> 2, p1), q - (2 * across));
        Store(V.Select(strongP, ((p3 << 1) + (p2 << 1) + p2 + sumP + four) >> 3, p2), q - (3 * across));
        Store(V.Select(mask, V.Select(strongQ, (q2 + (sumQ << 1) + p1 + four) >> 3, weakQ), q0), q);
        Store(V.Select(strongQ, (q2 + sumQ + two) >> 2, q1), q + across);
        Store(V.Select(strongQ, ((q3 << 1) + (q2 << 1) + q2 + sumQ + four) >> 3, q2), q + (2 * across));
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
