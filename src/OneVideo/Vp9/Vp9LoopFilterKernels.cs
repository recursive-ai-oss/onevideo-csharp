using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// The sample filtering process (VP9 specification 8.8.5) for up to eight lines across an edge that share a filter size and
/// strength, one line to a 16-bit lane, which holds every value the filters form at 8 to 12 bits. Lines along a vertical edge
/// are turned into lanes and back.
/// </summary>
internal static partial class Vp9LoopFilterKernels
{
    private static bool CanTurn => Sse2.IsSupported || AdvSimd.Arm64.IsSupported;

    /// <param name="samples">The plane from sample (0, 0).</param>
    /// <param name="position">The first line's q0.</param>
    /// <param name="vertical">The edge is vertical: lines run along rows.</param>
    /// <param name="lines">4 or 8.</param>
    public static void FilterEdge<TPixel>(
        Span<TPixel> samples, int position, int stride, bool vertical, int lines, int limit, int blimit, int thresh, int filterSize, int bitDepth)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        if (Vector128.IsHardwareAccelerated && (!vertical || CanTurn))
        {
            Filter128(samples, position, stride, vertical, lines, limit, blimit, thresh, filterSize, bitDepth);
        }
        else
        {
            FilterScalar(samples, position, stride, vertical, lines, limit, blimit, thresh, filterSize, bitDepth);
        }
    }

    public static void FilterScalar<TPixel>(
        Span<TPixel> samples, int position, int stride, bool vertical, int lines, int limit, int blimit, int thresh, int filterSize, int bitDepth)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        for (int line = 0; line < lines; line++)
        {
            Vp9LoopFilter.FilterLine(
                samples, position + (line * (vertical ? stride : 1)), vertical ? 1 : stride, limit, blimit, thresh, filterSize, bitDepth);
        }
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Filter128<TPixel>(
        Span<TPixel> samples, int position, int stride, bool vertical, int lines, int limit, int blimit, int thresh, int filterSize, int bitDepth)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int reach = filterSize == Tx16x16 ? 8 : 4;
        int shift = bitDepth - 8;
        int size = Unsafe.SizeOf<TPixel>();
        Unsafe.SkipInit(out Sixteen buffer);
        Span<Vector128<short>> s = buffer;

        // s[8 + i] is q_i and s[7 - i] is p_i. The slice checks that every line read and written is inside the plane.
        int first = position - (reach * (vertical ? 1 : stride));
        int length = vertical ? ((lines - 1) * stride) + (2 * reach) : (((2 * reach) - 1) * stride) + lines;
        ref byte origin = ref Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(samples.Slice(first, length)));
        if (vertical)
        {
            if (size == 1)
            {
                LoadTurned(ref origin, stride, lines, s.Slice(8 - reach, reach));
                LoadTurned(ref Unsafe.Add(ref origin, reach), stride, lines, s.Slice(8, reach));
            }
            else
            {
                for (int at = 0; at < 2 * reach; at += reach == 8 ? 8 : 4)
                {
                    LoadTurned16(ref Unsafe.Add(ref origin, at * 2), stride * 2, lines, s.Slice(8 - reach + at, reach == 8 ? 8 : 4));
                }
            }
        }
        else
        {
            for (int i = 0; i < 2 * reach; i++)
            {
                s[8 - reach + i] = size == 1
                    ? Widen(Load(ref Unsafe.Add(ref origin, i * stride), lines))
                    : Load(ref Unsafe.Add(ref origin, i * stride * 2), lines * 2).AsInt16();
            }
        }

        Vector128<short> q0 = s[8], q1 = s[9], q2 = s[10], q3 = s[11];
        Vector128<short> p0 = s[7], p1 = s[6], p2 = s[5], p3 = s[4];

        Vector128<short> step1 = Vector128.Max(Difference(p1, p0), Difference(q1, q0));
        Vector128<short> largest = Vector128.Max(
            step1, Vector128.Max(Vector128.Max(Difference(p3, p2), Difference(p2, p1)), Vector128.Max(Difference(q2, q1), Difference(q3, q2))));
        Vector128<short> across = (Difference(p0, q0) << 1) + (Difference(p1, q1) >> 1);
        Vector128<short> filter = Vector128.LessThanOrEqual(largest, Vector128.Create((short)(limit << shift)))
            & Vector128.LessThanOrEqual(across, Vector128.Create((short)(blimit << shift)));
        if (lines < 8)
        {
            filter &= Vector128.Create(-1, -1, -1, -1, 0, 0, 0, 0);
        }

        if (filter == Vector128<short>.Zero)
        {
            return;
        }

        Vector128<short> flat = Vector128<short>.Zero;
        Vector128<short> flat2 = Vector128<short>.Zero;
        Vector128<short> one = Vector128<short>.One;
        Vector128<short> flatness = Vector128.Create((short)(1 << shift));
        if (filterSize >= Tx8x8)
        {
            Vector128<short> spread = Vector128.Max(
                step1,
                Vector128.Max(Vector128.Max(Difference(p2, p0), Difference(q2, q0)), Vector128.Max(Difference(p3, p0), Difference(q3, q0))));
            flat = Vector128.LessThanOrEqual(spread, flatness) & filter;
            if (filterSize == Tx16x16 && flat != Vector128<short>.Zero)
            {
                Vector128<short> far = Vector128<short>.Zero;
                for (int i = 4; i < 8; i++)
                {
                    far = Vector128.Max(far, Vector128.Max(Difference(s[7 - i], p0), Difference(s[8 + i], q0)));
                }

                flat2 = Vector128.LessThanOrEqual(far, flatness) & flat;
            }
        }

        // The narrow filter.
        Vector128<short> highVariance = Vector128.GreaterThan(step1, Vector128.Create((short)(thresh << shift)));
        Vector128<short> middle = Vector128.Create((short)(128 << shift));
        Vector128<short> low = -middle;
        Vector128<short> high = middle - one;
        Vector128<short> ps1 = p1 - middle, ps0 = p0 - middle, qs0 = q0 - middle, qs1 = q1 - middle;
        Vector128<short> value = Clamp(ps1 - qs1, low, high) & highVariance;
        Vector128<short> gap = qs0 - ps0;
        value = Clamp(value + gap + gap + gap, low, high);
        Vector128<short> filter1 = Clamp(value + Vector128.Create((short)4), low, high) >> 3;
        Vector128<short> filter2 = Clamp(value + Vector128.Create((short)3), low, high) >> 3;
        Vector128<short> narrow = filter & ~flat;
        Vector128<short> outer = ((filter1 + one) >> 1) & ~highVariance & narrow;
        Unsafe.SkipInit(out Sixteen resultBuffer);
        Span<Vector128<short>> result = resultBuffer;
        ((ReadOnlySpan<Vector128<short>>)s).CopyTo(result);
        result[8] = Vector128.ConditionalSelect(narrow, Clamp(qs0 - filter1, low, high) + middle, q0);
        result[7] = Vector128.ConditionalSelect(narrow, Clamp(ps0 + filter2, low, high) + middle, p0);
        result[9] = Vector128.ConditionalSelect(narrow, Clamp(qs1 - outer, low, high) + middle, q1);
        result[6] = Vector128.ConditionalSelect(narrow, Clamp(ps1 + outer, low, high) + middle, p1);
        int changed = 2;

        // The wide filters.
        Vector128<short> middleFlat = flat & ~flat2;
        if (middleFlat != Vector128<short>.Zero)
        {
            Wide(s, result, middleFlat, 3);
            changed = 3;
        }

        if (flat2 != Vector128<short>.Zero)
        {
            Wide(s, result, flat2, 4);
            changed = 7;
        }

        if (vertical)
        {
            if (size == 1)
            {
                StoreTurned(ref origin, stride, lines, result.Slice(8 - reach, reach));
                StoreTurned(ref Unsafe.Add(ref origin, reach), stride, lines, result.Slice(8, reach));
            }
            else
            {
                for (int at = 0; at < 2 * reach; at += reach == 8 ? 8 : 4)
                {
                    StoreTurned16(ref Unsafe.Add(ref origin, at * 2), stride * 2, lines, result.Slice(8 - reach + at, reach == 8 ? 8 : 4));
                }
            }
        }
        else
        {
            for (int i = -changed; i < changed; i++)
            {
                if (size == 1)
                {
                    Store(Narrow(result[8 + i]), ref Unsafe.Add(ref origin, (reach + i) * stride), lines);
                }
                else
                {
                    Store(result[8 + i].AsByte(), ref Unsafe.Add(ref origin, (reach + i) * stride * 2), lines * 2);
                }
            }
        }
    }

    // A low pass over n + 1 samples on each side, as a running sum.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Wide(ReadOnlySpan<Vector128<short>> s, Span<Vector128<short>> result, Vector128<short> lanes, int log2)
    {
        int n = (1 << (log2 - 1)) - 1;
        Vector128<short> sum = Vector128.Create((short)(1 << (log2 - 1)));
        for (int j = -n; j <= n; j++)
        {
            sum += s[8 + Math.Clamp(-n + j, -(n + 1), n)];
        }

        for (int i = -n; i < n; i++)
        {
            result[8 + i] = Vector128.ConditionalSelect(lanes, Vector128.ShiftRightLogical((sum + s[8 + i]).AsUInt16(), log2).AsInt16(), result[8 + i]);
            sum += s[8 + Math.Clamp(i + n + 1, -(n + 1), n)] - s[8 + Math.Clamp(i - n, -(n + 1), n)];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Difference(Vector128<short> a, Vector128<short> b) => Vector128.Abs(a - b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Clamp(Vector128<short> value, Vector128<short> low, Vector128<short> high) =>
        Vector128.Min(Vector128.Max(value, low), high);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load(ref byte source, int count) => count == 16
        ? Vector128.LoadUnsafe(ref source)
        : count == 8
        ? Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref source)).AsByte()
        : Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref source)).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector128<byte> value, ref byte destination, int count)
    {
        if (count == 16)
        {
            value.StoreUnsafe(ref destination);
        }
        else if (count == 8)
        {
            Unsafe.WriteUnaligned(ref destination, value.AsUInt64().ToScalar());
        }
        else
        {
            Unsafe.WriteUnaligned(ref destination, value.AsUInt32().ToScalar());
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Widen(Vector128<byte> value) => Vector128.WidenLower(value).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Narrow(Vector128<short> value) => Vector128.Narrow(value.AsUInt16(), value.AsUInt16());

    // Reads lines of columns.Length samples (4 or 8) and gives the columns, one lane to a line.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadTurned(ref byte source, int stride, int lines, Span<Vector128<short>> columns)
    {
        int count = columns.Length;
        Vector128<byte> r0 = Load(ref source, count);
        Vector128<byte> r1 = Load(ref Unsafe.Add(ref source, stride), count);
        Vector128<byte> r2 = Load(ref Unsafe.Add(ref source, 2 * stride), count);
        Vector128<byte> r3 = Load(ref Unsafe.Add(ref source, 3 * stride), count);
        Vector128<byte> r4 = default, r5 = default, r6 = default, r7 = default;
        if (lines == 8)
        {
            r4 = Load(ref Unsafe.Add(ref source, 4 * stride), count);
            r5 = Load(ref Unsafe.Add(ref source, 5 * stride), count);
            r6 = Load(ref Unsafe.Add(ref source, 6 * stride), count);
            r7 = Load(ref Unsafe.Add(ref source, 7 * stride), count);
        }

        Turn(ref r0, ref r1, ref r2, ref r3, r4, r5, r6, r7);
        columns[0] = Vector128.WidenLower(r0).AsInt16();
        columns[1] = Vector128.WidenUpper(r0).AsInt16();
        columns[2] = Vector128.WidenLower(r1).AsInt16();
        columns[3] = Vector128.WidenUpper(r1).AsInt16();
        if (count == 8)
        {
            columns[4] = Vector128.WidenLower(r2).AsInt16();
            columns[5] = Vector128.WidenUpper(r2).AsInt16();
            columns[6] = Vector128.WidenLower(r3).AsInt16();
            columns[7] = Vector128.WidenUpper(r3).AsInt16();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreTurned(ref byte destination, int stride, int lines, ReadOnlySpan<Vector128<short>> columns)
    {
        int count = columns.Length;
        Vector128<byte> c0 = Narrow(columns[0]), c1 = Narrow(columns[1]), c2 = Narrow(columns[2]), c3 = Narrow(columns[3]);
        Vector128<byte> c4 = default, c5 = default, c6 = default, c7 = default;
        if (count == 8)
        {
            c4 = Narrow(columns[4]);
            c5 = Narrow(columns[5]);
            c6 = Narrow(columns[6]);
            c7 = Narrow(columns[7]);
        }

        Turn(ref c0, ref c1, ref c2, ref c3, c4, c5, c6, c7);
        StorePair(c0, ref destination, stride, 0, count);
        StorePair(c1, ref destination, stride, 2, count);
        if (lines == 8)
        {
            StorePair(c2, ref destination, stride, 4, count);
            StorePair(c3, ref destination, stride, 6, count);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StorePair(Vector128<byte> pair, ref byte destination, int stride, int line, int count)
    {
        Store(pair, ref Unsafe.Add(ref destination, line * stride), count);
        Store(Vector128.Shuffle(pair.AsUInt64(), Vector128.Create(1UL, 1UL)).AsByte(), ref Unsafe.Add(ref destination, (line + 1) * stride), count);
    }

    // Transposes an 8x8 block of bytes given in the low halves of eight vectors, into two columns to a vector.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Turn(
        ref Vector128<byte> r0,
        ref Vector128<byte> r1,
        ref Vector128<byte> r2,
        ref Vector128<byte> r3,
        Vector128<byte> r4,
        Vector128<byte> r5,
        Vector128<byte> r6,
        Vector128<byte> r7)
    {
        if (Sse2.IsSupported)
        {
            Vector128<ushort> a = Sse2.UnpackLow(r0, r1).AsUInt16();
            Vector128<ushort> b = Sse2.UnpackLow(r2, r3).AsUInt16();
            Vector128<ushort> c = Sse2.UnpackLow(r4, r5).AsUInt16();
            Vector128<ushort> d = Sse2.UnpackLow(r6, r7).AsUInt16();
            Vector128<uint> e = Sse2.UnpackLow(a, b).AsUInt32();
            Vector128<uint> f = Sse2.UnpackHigh(a, b).AsUInt32();
            Vector128<uint> g = Sse2.UnpackLow(c, d).AsUInt32();
            Vector128<uint> h = Sse2.UnpackHigh(c, d).AsUInt32();
            r0 = Sse2.UnpackLow(e, g).AsByte();
            r1 = Sse2.UnpackHigh(e, g).AsByte();
            r2 = Sse2.UnpackLow(f, h).AsByte();
            r3 = Sse2.UnpackHigh(f, h).AsByte();
        }
        else
        {
            Vector128<ushort> a = AdvSimd.Arm64.ZipLow(r0, r1).AsUInt16();
            Vector128<ushort> b = AdvSimd.Arm64.ZipLow(r2, r3).AsUInt16();
            Vector128<ushort> c = AdvSimd.Arm64.ZipLow(r4, r5).AsUInt16();
            Vector128<ushort> d = AdvSimd.Arm64.ZipLow(r6, r7).AsUInt16();
            Vector128<uint> e = AdvSimd.Arm64.ZipLow(a, b).AsUInt32();
            Vector128<uint> f = AdvSimd.Arm64.ZipHigh(a, b).AsUInt32();
            Vector128<uint> g = AdvSimd.Arm64.ZipLow(c, d).AsUInt32();
            Vector128<uint> h = AdvSimd.Arm64.ZipHigh(c, d).AsUInt32();
            r0 = AdvSimd.Arm64.ZipLow(e, g).AsByte();
            r1 = AdvSimd.Arm64.ZipHigh(e, g).AsByte();
            r2 = AdvSimd.Arm64.ZipLow(f, h).AsByte();
            r3 = AdvSimd.Arm64.ZipHigh(f, h).AsByte();
        }
    }

    // As LoadTurned for 16-bit samples: eight lines of columns.Length of them (4 or 8). The stride is in bytes.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadTurned16(ref byte source, int stride, int lines, Span<Vector128<short>> columns)
    {
        int count = columns.Length * 2;
        Vector128<short> r0 = Load(ref source, count).AsInt16();
        Vector128<short> r1 = Load(ref Unsafe.Add(ref source, stride), count).AsInt16();
        Vector128<short> r2 = Load(ref Unsafe.Add(ref source, 2 * stride), count).AsInt16();
        Vector128<short> r3 = Load(ref Unsafe.Add(ref source, 3 * stride), count).AsInt16();
        Vector128<short> r4 = default, r5 = default, r6 = default, r7 = default;
        if (lines == 8)
        {
            r4 = Load(ref Unsafe.Add(ref source, 4 * stride), count).AsInt16();
            r5 = Load(ref Unsafe.Add(ref source, 5 * stride), count).AsInt16();
            r6 = Load(ref Unsafe.Add(ref source, 6 * stride), count).AsInt16();
            r7 = Load(ref Unsafe.Add(ref source, 7 * stride), count).AsInt16();
        }

        Turn16(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        columns[0] = r0;
        columns[1] = r1;
        columns[2] = r2;
        columns[3] = r3;
        if (columns.Length == 8)
        {
            columns[4] = r4;
            columns[5] = r5;
            columns[6] = r6;
            columns[7] = r7;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreTurned16(ref byte destination, int stride, int lines, ReadOnlySpan<Vector128<short>> columns)
    {
        int count = columns.Length * 2;
        Vector128<short> r0 = columns[0], r1 = columns[1], r2 = columns[2], r3 = columns[3];
        Vector128<short> r4 = default, r5 = default, r6 = default, r7 = default;
        if (columns.Length == 8)
        {
            r4 = columns[4];
            r5 = columns[5];
            r6 = columns[6];
            r7 = columns[7];
        }

        Turn16(ref r0, ref r1, ref r2, ref r3, ref r4, ref r5, ref r6, ref r7);
        Store(r0.AsByte(), ref destination, count);
        Store(r1.AsByte(), ref Unsafe.Add(ref destination, stride), count);
        Store(r2.AsByte(), ref Unsafe.Add(ref destination, 2 * stride), count);
        Store(r3.AsByte(), ref Unsafe.Add(ref destination, 3 * stride), count);
        if (lines == 8)
        {
            Store(r4.AsByte(), ref Unsafe.Add(ref destination, 4 * stride), count);
            Store(r5.AsByte(), ref Unsafe.Add(ref destination, 5 * stride), count);
            Store(r6.AsByte(), ref Unsafe.Add(ref destination, 6 * stride), count);
            Store(r7.AsByte(), ref Unsafe.Add(ref destination, 7 * stride), count);
        }
    }

    // Transposes an 8x8 block of 16-bit values.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Turn16(
        ref Vector128<short> r0,
        ref Vector128<short> r1,
        ref Vector128<short> r2,
        ref Vector128<short> r3,
        ref Vector128<short> r4,
        ref Vector128<short> r5,
        ref Vector128<short> r6,
        ref Vector128<short> r7)
    {
        Vector128<int> a0 = Low(r0, r1), a1 = High(r0, r1), a2 = Low(r2, r3), a3 = High(r2, r3);
        Vector128<int> a4 = Low(r4, r5), a5 = High(r4, r5), a6 = Low(r6, r7), a7 = High(r6, r7);
        Vector128<long> b0 = Low(a0, a2), b1 = High(a0, a2), b2 = Low(a1, a3), b3 = High(a1, a3);
        Vector128<long> b4 = Low(a4, a6), b5 = High(a4, a6), b6 = Low(a5, a7), b7 = High(a5, a7);
        r0 = Low(b0, b4);
        r1 = High(b0, b4);
        r2 = Low(b1, b5);
        r3 = High(b1, b5);
        r4 = Low(b2, b6);
        r5 = High(b2, b6);
        r6 = Low(b3, b7);
        r7 = High(b3, b7);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Low(Vector128<short> a, Vector128<short> b) =>
        (Sse2.IsSupported ? Sse2.UnpackLow(a, b) : AdvSimd.Arm64.ZipLow(a, b)).As<short, int>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> High(Vector128<short> a, Vector128<short> b) =>
        (Sse2.IsSupported ? Sse2.UnpackHigh(a, b) : AdvSimd.Arm64.ZipHigh(a, b)).As<short, int>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<long> Low(Vector128<int> a, Vector128<int> b) =>
        (Sse2.IsSupported ? Sse2.UnpackLow(a, b) : AdvSimd.Arm64.ZipLow(a, b)).As<int, long>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<long> High(Vector128<int> a, Vector128<int> b) =>
        (Sse2.IsSupported ? Sse2.UnpackHigh(a, b) : AdvSimd.Arm64.ZipHigh(a, b)).As<int, long>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Low(Vector128<long> a, Vector128<long> b) =>
        (Sse2.IsSupported ? Sse2.UnpackLow(a, b) : AdvSimd.Arm64.ZipLow(a, b)).As<long, short>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> High(Vector128<long> a, Vector128<long> b) =>
        (Sse2.IsSupported ? Sse2.UnpackHigh(a, b) : AdvSimd.Arm64.ZipHigh(a, b)).As<long, short>();

    [InlineArray(16)]
    private struct Sixteen
    {
        private Vector128<short> _first;
    }
}
