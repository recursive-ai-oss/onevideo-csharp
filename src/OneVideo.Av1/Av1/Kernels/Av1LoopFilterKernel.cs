using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace RecursiveAI.OneVideo.Av1.Kernels;

/// <summary>
/// The sample filtering process of the loop filter (section 7.14.6) for one or two 4-sample pieces of an edge at once, a
/// position along the edge to each of 8 lanes. The pieces share the filter size; their limits may differ.
/// </summary>
/// <remarks>Callers have checked that every sample read and written exists.</remarks>
[SkipLocalsInit]
internal static class Av1LoopFilterKernel
{
    private const int NeedsOuter = -1;

    /// <summary>A horizontal edge: <paramref name="q0"/> is its first sample below, and the lanes are columns.</summary>
    /// <param name="units">1 or 2 adjacent pieces.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Horizontal<TPixel>(
        ref TPixel q0, int stride, int units, int plane, int filterSize, Vector128<short> limit, Vector128<short> blimit,
        Vector128<short> thresh, int bitDepth)
        where TPixel : unmanaged
    {
        // Samples each side of the edge that are read.
        int reach = filterSize == 16 ? 7 : filterSize == 4 ? 2 : plane != 0 ? 3 : 4;
        int count = units * 4;
        Unsafe.SkipInit(out Edge edge);
        Span<Vector128<short>> s = edge;
        for (int k = -reach; k < reach; k++)
        {
            s[k + 8] = Load(ref Unsafe.Add(ref q0, k * stride), count);
        }

        int changed = Filter(s, plane, filterSize, limit, blimit, thresh, bitDepth, outer: true);
        for (int k = -changed; k < changed; k++)
        {
            Store(s[k + 8], ref Unsafe.Add(ref q0, k * stride), count);
        }
    }

    /// <summary>A vertical edge: <paramref name="q0"/> is its first sample to the right, and the lanes are rows.</summary>
    /// <param name="units">1 or 2 pieces, one below the other.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Vertical<TPixel>(
        ref TPixel q0, int stride, int units, int plane, int filterSize, Vector128<short> limit, Vector128<short> blimit,
        Vector128<short> thresh, int bitDepth)
        where TPixel : unmanaged
    {
        // A lone piece fills the upper lanes with itself again, and they are not written back.
        int second = units == 2 ? 4 * stride : 0;
        Unsafe.SkipInit(out Edge edge);
        Span<Vector128<short>> s = edge;

        // The eight samples around the edge: s[4] to s[11].
        LoadTransposed(ref Unsafe.Add(ref q0, -4), stride, second, s.Slice(4, 8));
        int changed = Filter(s, plane, filterSize, limit, blimit, thresh, bitDepth, outer: false);
        if (changed == NeedsOuter)
        {
            // A wide filter applies somewhere: take sixteen samples, which the first eight are the middle of, untouched.
            LoadTransposed(ref Unsafe.Add(ref q0, -8), stride, second, s[..8]);
            LoadTransposed(ref q0, stride, second, s[8..]);
            changed = Filter(s, plane, filterSize, limit, blimit, thresh, bitDepth, outer: true);
        }

        // Only as many columns are written back as the filter used may have changed.
        if (changed == 2)
        {
            StoreFourColumns(s.Slice(6, 4), ref Unsafe.Add(ref q0, -2), stride, units);
        }
        else if (changed == 3)
        {
            StoreTransposed(s.Slice(4, 8), ref Unsafe.Add(ref q0, -4), stride, units);
        }
        else if (changed == 6)
        {
            StoreTransposed(s[..8], ref Unsafe.Add(ref q0, -8), stride, units);
            StoreTransposed(s[8..], ref q0, stride, units);
        }
    }

    // s[8 + k] holds the samples k steps from the edge. Returns how many samples on each side may have changed, or
    // NeedsOuter, with nothing done, where a filter of sixteen needs samples that s does not hold: those past s[4] to s[11].
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Filter(
        Span<Vector128<short>> s, int plane, int filterSize, Vector128<short> limit, Vector128<short> blimit,
        Vector128<short> thresh, int bitDepth, bool outer)
    {
        int scale = bitDepth - 8;
        Vector128<short> p0 = s[7], p1 = s[6], q0 = s[8], q1 = s[9];
        Vector128<short> p1p0 = Difference(p1, p0), q1q0 = Difference(q1, q0);
        Vector128<short> inner = Vector128.Max(p1p0, q1q0);
        Vector128<short> widest = inner;
        Vector128<short> p2 = default, q2 = default, p3 = default, q3 = default;
        bool six = filterSize > 4;
        bool eight = filterSize >= 8 && plane == 0;
        if (six)
        {
            p2 = s[5];
            q2 = s[10];
            widest = Vector128.Max(widest, Vector128.Max(Difference(p2, p1), Difference(q2, q1)));
        }

        if (eight)
        {
            p3 = s[4];
            q3 = s[11];
            widest = Vector128.Max(widest, Vector128.Max(Difference(p3, p2), Difference(q3, q2)));
        }

        Vector128<short> edge = (Difference(p0, q0) << 1) + Vector128.ShiftRightLogical(Difference(p1, q1), 1);
        Vector128<short> mask = Vector128.LessThanOrEqual(widest, limit << scale) & Vector128.LessThanOrEqual(edge, blimit << scale);
        if (mask == Vector128<short>.Zero)
        {
            return 0;
        }

        Vector128<short> flat = Vector128<short>.Zero;
        Vector128<short> flatter = Vector128<short>.Zero;
        Vector128<short> one = Vector128.Create((short)(1 << scale));
        if (six)
        {
            Vector128<short> spread = Vector128.Max(inner, Vector128.Max(Difference(p2, p0), Difference(q2, q0)));
            if (eight)
            {
                spread = Vector128.Max(spread, Vector128.Max(Difference(p3, p0), Difference(q3, q0)));
            }

            flat = Vector128.LessThanOrEqual(spread, one) & mask;
        }

        if (filterSize == 16 && flat != Vector128<short>.Zero)
        {
            if (!outer)
            {
                return NeedsOuter;
            }

            Vector128<short> spread = Vector128.Max(
                Vector128.Max(Difference(s[1], p0), Difference(s[14], q0)),
                Vector128.Max(
                    Vector128.Max(Difference(s[2], p0), Difference(s[13], q0)),
                    Vector128.Max(Difference(s[3], p0), Difference(s[12], q0))));
            flatter = Vector128.LessThanOrEqual(spread, one) & flat;
        }

        // The narrow filter, where neither wide one applies.
        Vector128<short> offset = Vector128.Create((short)(0x80 << scale));
        Vector128<short> low = Vector128.Create((short)-(1 << (bitDepth - 1)));
        Vector128<short> high = Vector128.Create((short)((1 << (bitDepth - 1)) - 1));
        Vector128<short> hev = Vector128.GreaterThan(inner, thresh << scale);
        Vector128<short> qs0 = q0 - offset, qs1 = q1 - offset, ps0 = p0 - offset, ps1 = p1 - offset;
        Vector128<short> filter = Clamp(ps1 - qs1, low, high) & hev;
        Vector128<short> d = qs0 - ps0;
        filter = Clamp(filter + d + d + d, low, high) & mask;
        Vector128<short> filter1 = Clamp(filter + Vector128.Create((short)4), low, high) >> 3;
        Vector128<short> filter2 = Clamp(filter + Vector128.Create((short)3), low, high) >> 3;
        Vector128<short> half = (filter1 + Vector128<short>.One) >> 1;
        half = Vector128.AndNot(half, hev);
        Vector128<short> n0 = Clamp(qs0 - filter1, low, high) + offset;
        Vector128<short> m0 = Clamp(ps0 + filter2, low, high) + offset;
        Vector128<short> n1 = Clamp(qs1 - half, low, high) + offset;
        Vector128<short> m1 = Clamp(ps1 + half, low, high) + offset;

        // Lanes the mask excludes had no filter value, so these are their own samples.
        if (flat == Vector128<short>.Zero)
        {
            s[6] = m1;
            s[7] = m0;
            s[8] = n0;
            s[9] = n1;
            return 2;
        }

        if (!eight)
        {
            // Chroma with six taps: [1, 2, 2, 2, 1].
            Vector128<short> four = Vector128.Create((short)4);
            Vector128<short> a0 = (p2 + p2 + p2 + (p1 << 1) + (p0 << 1) + q0 + four) >> 3;
            Vector128<short> a1 = (p2 + (p1 << 1) + (p0 << 1) + (q0 << 1) + q1 + four) >> 3;
            Vector128<short> a2 = (p1 + (p0 << 1) + (q0 << 1) + (q1 << 1) + q2 + four) >> 3;
            Vector128<short> a3 = (p0 + (q0 << 1) + (q1 << 1) + q2 + q2 + q2 + four) >> 3;
            s[6] = Vector128.ConditionalSelect(flat, a0, m1);
            s[7] = Vector128.ConditionalSelect(flat, a1, m0);
            s[8] = Vector128.ConditionalSelect(flat, a2, n0);
            s[9] = Vector128.ConditionalSelect(flat, a3, n1);
            return 2;
        }

        // Luma with eight taps: [1, 1, 1, 2, 1, 1, 1], the ends repeated.
        Vector128<short> round = Vector128.Create((short)4);
        Vector128<short> b0 = (p3 + p3 + p3 + (p2 << 1) + p1 + p0 + q0 + round) >> 3;
        Vector128<short> b1 = (p3 + p3 + p2 + (p1 << 1) + p0 + q0 + q1 + round) >> 3;
        Vector128<short> b2 = (p3 + p2 + p1 + (p0 << 1) + q0 + q1 + q2 + round) >> 3;
        Vector128<short> b3 = (p2 + p1 + p0 + (q0 << 1) + q1 + q2 + q3 + round) >> 3;
        Vector128<short> b4 = (p1 + p0 + q0 + (q1 << 1) + q2 + q3 + q3 + round) >> 3;
        Vector128<short> b5 = (p0 + q0 + q1 + (q2 << 1) + q3 + q3 + q3 + round) >> 3;
        Vector128<short> r2 = Vector128.ConditionalSelect(flat, b0, p2);
        Vector128<short> r1 = Vector128.ConditionalSelect(flat, b1, m1);
        Vector128<short> r0 = Vector128.ConditionalSelect(flat, b2, m0);
        Vector128<short> t0 = Vector128.ConditionalSelect(flat, b3, n0);
        Vector128<short> t1 = Vector128.ConditionalSelect(flat, b4, n1);
        Vector128<short> t2 = Vector128.ConditionalSelect(flat, b5, q2);
        if (flatter == Vector128<short>.Zero)
        {
            s[5] = r2;
            s[6] = r1;
            s[7] = r0;
            s[8] = t0;
            s[9] = t1;
            s[10] = t2;
            return 3;
        }

        // Luma with sixteen: the sum over 13 samples with the middle five twice, the ends repeated.
        Vector128<short> p6 = s[1], p5 = s[2], p4 = s[3], q4 = s[12], q5 = s[13], q6 = s[14];
        Vector128<short> eightRound = Vector128.Create((short)8);
        Vector128<short> sum = (p6 << 3) - p6 + (p5 << 1) + (p4 << 1) + p3 + p2 + p1 + p0 + q0 + eightRound;
        Store(s, 2, flatter, sum, p5);
        sum += -(p6 << 1) + p3 + q1;
        Store(s, 3, flatter, sum, p4);
        sum += -p6 - p5 + p2 + q2;
        Store(s, 4, flatter, sum, p3);
        sum += -p6 - p4 + p1 + q3;
        Store(s, 5, flatter, sum, r2);
        sum += -p6 - p3 + p0 + q4;
        Store(s, 6, flatter, sum, r1);
        sum += -p6 - p2 + q0 + q5;
        Store(s, 7, flatter, sum, r0);
        sum += -p6 - p1 + q1 + q6;
        Store(s, 8, flatter, sum, t0);
        sum += -p5 - p0 + q2 + q6;
        Store(s, 9, flatter, sum, t1);
        sum += -p4 - q0 + q3 + q6;
        Store(s, 10, flatter, sum, t2);
        sum += -p3 - q1 + q4 + q6;
        Store(s, 11, flatter, sum, q3);
        sum += -p2 - q2 + q5 + q6;
        Store(s, 12, flatter, sum, q4);
        sum += -p1 - q3 + q6 + q6;
        Store(s, 13, flatter, sum, q5);
        return 6;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Span<Vector128<short>> s, int at, Vector128<short> wide, Vector128<short> sum, Vector128<short> otherwise) =>
        s[at] = Vector128.ConditionalSelect(wide, sum >> 4, otherwise);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Difference(Vector128<short> a, Vector128<short> b) => Vector128.Max(a, b) - Vector128.Min(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Clamp(Vector128<short> value, Vector128<short> low, Vector128<short> high) =>
        Vector128.Min(Vector128.Max(value, low), high);

    // 8 samples, or 4 in the low lanes.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load<TPixel>(ref TPixel source, int count)
        where TPixel : unmanaged
    {
        ref byte at = ref Unsafe.As<TPixel, byte>(ref source);
        if (Unsafe.SizeOf<TPixel>() == 1)
        {
            ulong bytes = count == 8 ? Unsafe.ReadUnaligned<ulong>(ref at) : Unsafe.ReadUnaligned<uint>(ref at);
            return Vector128.WidenLower(Vector128.CreateScalarUnsafe(bytes).AsByte()).AsInt16();
        }

        return count == 8
            ? Vector128.LoadUnsafe(ref at).AsInt16()
            : Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref at)).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store<TPixel>(Vector128<short> value, ref TPixel destination, int count)
        where TPixel : unmanaged
    {
        ref byte at = ref Unsafe.As<TPixel, byte>(ref destination);
        if (Unsafe.SizeOf<TPixel>() == 1)
        {
            ulong bytes = Vector128.Narrow(value.AsUInt16(), value.AsUInt16()).AsUInt64().ToScalar();
            if (count == 8)
            {
                Unsafe.WriteUnaligned(ref at, bytes);
            }
            else
            {
                Unsafe.WriteUnaligned(ref at, (uint)bytes);
            }
        }
        else if (count == 8)
        {
            value.AsByte().StoreUnsafe(ref at);
        }
        else
        {
            Unsafe.WriteUnaligned(ref at, value.AsUInt64().ToScalar());
        }
    }

    // Eight rows of eight samples into eight columns. `second` is where the lower four rows start.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadTransposed<TPixel>(ref TPixel source, int stride, int second, Span<Vector128<short>> columns)
        where TPixel : unmanaged
    {
        if (Unsafe.SizeOf<TPixel>() == 1)
        {
            LoadTransposedBytes(ref Unsafe.As<TPixel, byte>(ref source), stride, second, columns);
            return;
        }

        for (int i = 0; i < 4; i++)
        {
            columns[i] = Load(ref Unsafe.Add(ref source, i * stride), 8);
            columns[i + 4] = Load(ref Unsafe.Add(ref source, second + (i * stride)), 8);
        }

        Transpose(columns);
    }

    // Bytes are turned as bytes and widened afterwards, which takes half the steps.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadTransposedBytes(ref byte source, int stride, int second, Span<Vector128<short>> columns)
    {
        static Vector128<short> Row(ref byte at) =>
            Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<long>(ref at)).AsInt16();

        static Vector128<short> Pairs(Vector128<short> a, Vector128<short> b) =>
            ZipBytes(a.AsByte(), b.AsByte()).AsInt16();

        ref byte lower = ref Unsafe.Add(ref source, second);
        Vector128<short> r01 = Pairs(Row(ref source), Row(ref Unsafe.Add(ref source, stride)));
        Vector128<short> r23 = Pairs(Row(ref Unsafe.Add(ref source, 2 * stride)), Row(ref Unsafe.Add(ref source, 3 * stride)));
        Vector128<short> r45 = Pairs(Row(ref lower), Row(ref Unsafe.Add(ref lower, stride)));
        Vector128<short> r67 = Pairs(Row(ref Unsafe.Add(ref lower, 2 * stride)), Row(ref Unsafe.Add(ref lower, 3 * stride)));
        Vector128<short> low = Zip(r01, r23, false).AsInt16(), high = Zip(r01, r23, true).AsInt16();
        Vector128<short> lowerLow = Zip(r45, r67, false).AsInt16(), lowerHigh = Zip(r45, r67, true).AsInt16();
        for (int i = 0; i < 2; i++)
        {
            Vector128<int> a = (i == 0 ? low : high).AsInt32(), b = (i == 0 ? lowerLow : lowerHigh).AsInt32();
            Vector128<byte> first = Zip(a, b, false).AsByte(), next = Zip(a, b, true).AsByte();
            columns[4 * i] = Vector128.WidenLower(first).AsInt16();
            columns[(4 * i) + 1] = Vector128.WidenUpper(first).AsInt16();
            columns[(4 * i) + 2] = Vector128.WidenLower(next).AsInt16();
            columns[(4 * i) + 3] = Vector128.WidenUpper(next).AsInt16();
        }
    }

    // Four columns of eight samples into rows of four, of which the first `units` times four are written.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreFourColumns<TPixel>(Span<Vector128<short>> columns, ref TPixel destination, int stride, int units)
        where TPixel : unmanaged
    {
        ref byte at = ref Unsafe.As<TPixel, byte>(ref destination);
        nint row = (nint)stride * Unsafe.SizeOf<TPixel>();
        if (Unsafe.SizeOf<TPixel>() == 1)
        {
            // The samples are bytes, so two columns go into each 16-bit lane.
            Vector128<short> left = columns[0] | (columns[1] << 8);
            Vector128<short> right = columns[2] | (columns[3] << 8);
            for (int half = 0; half < units; half++)
            {
                Vector128<uint> rows = Zip(left, right, half != 0).AsUInt32();
                for (int i = 0; i < 4; i++)
                {
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref at, ((half * 4) + i) * row), rows.GetElement(i));
                }
            }

            return;
        }

        for (int half = 0; half < units; half++)
        {
            Vector128<short> left = Zip(columns[0], columns[1], half != 0).AsInt16();
            Vector128<short> right = Zip(columns[2], columns[3], half != 0).AsInt16();
            for (int i = 0; i < 2; i++)
            {
                Vector128<ulong> rows = Zip(left.AsInt32(), right.AsInt32(), i != 0).AsUInt64();
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref at, ((half * 4) + (i * 2)) * row), rows.GetElement(0));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref at, ((half * 4) + (i * 2) + 1) * row), rows.GetElement(1));
            }
        }
    }

    // The bytes of the lower halves, alternating.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> ZipBytes(Vector128<byte> a, Vector128<byte> b)
    {
        if (Sse2.IsSupported)
        {
            return Sse2.UnpackLow(a, b);
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.ZipLow(a, b);
        }

        return Vector128.Create(
            a[0], b[0], a[1], b[1], a[2], b[2], a[3], b[3], a[4], b[4], a[5], b[5], a[6], b[6], a[7], b[7]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreTransposed<TPixel>(Span<Vector128<short>> columns, ref TPixel destination, int stride, int units)
        where TPixel : unmanaged
    {
        Transpose(columns);
        for (int i = 0; i < units * 4; i++)
        {
            Store(columns[i], ref Unsafe.Add(ref destination, i * stride), 8);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Transpose(Span<Vector128<short>> m)
    {
        Vector128<int> a0 = Zip(m[0], m[1], false), a1 = Zip(m[0], m[1], true);
        Vector128<int> a2 = Zip(m[2], m[3], false), a3 = Zip(m[2], m[3], true);
        Vector128<int> a4 = Zip(m[4], m[5], false), a5 = Zip(m[4], m[5], true);
        Vector128<int> a6 = Zip(m[6], m[7], false), a7 = Zip(m[6], m[7], true);
        Vector128<long> b0 = Zip(a0, a2, false), b1 = Zip(a0, a2, true);
        Vector128<long> b2 = Zip(a1, a3, false), b3 = Zip(a1, a3, true);
        Vector128<long> b4 = Zip(a4, a6, false), b5 = Zip(a4, a6, true);
        Vector128<long> b6 = Zip(a5, a7, false), b7 = Zip(a5, a7, true);
        m[0] = Zip(b0, b4, false);
        m[1] = Zip(b0, b4, true);
        m[2] = Zip(b1, b5, false);
        m[3] = Zip(b1, b5, true);
        m[4] = Zip(b2, b6, false);
        m[5] = Zip(b2, b6, true);
        m[6] = Zip(b3, b7, false);
        m[7] = Zip(b3, b7, true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Zip(Vector128<short> a, Vector128<short> b, bool high)
    {
        if (Sse2.IsSupported)
        {
            return (high ? Sse2.UnpackHigh(a, b) : Sse2.UnpackLow(a, b)).AsInt32();
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            return (high ? AdvSimd.Arm64.ZipHigh(a, b) : AdvSimd.Arm64.ZipLow(a, b)).AsInt32();
        }

        int i = high ? 4 : 0;
        return Vector128.Create(a[i], b[i], a[i + 1], b[i + 1], a[i + 2], b[i + 2], a[i + 3], b[i + 3]).AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<long> Zip(Vector128<int> a, Vector128<int> b, bool high)
    {
        if (Sse2.IsSupported)
        {
            return (high ? Sse2.UnpackHigh(a, b) : Sse2.UnpackLow(a, b)).AsInt64();
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            return (high ? AdvSimd.Arm64.ZipHigh(a, b) : AdvSimd.Arm64.ZipLow(a, b)).AsInt64();
        }

        int i = high ? 2 : 0;
        return Vector128.Create(a[i], b[i], a[i + 1], b[i + 1]).AsInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Zip(Vector128<long> a, Vector128<long> b, bool high) => high
        ? Vector128.Create(a.GetUpper(), b.GetUpper()).AsInt16()
        : Vector128.Create(a.GetLower(), b.GetLower()).AsInt16();

    [InlineArray(16)]
    private struct Edge
    {
        private Vector128<short> _first;
    }
}
