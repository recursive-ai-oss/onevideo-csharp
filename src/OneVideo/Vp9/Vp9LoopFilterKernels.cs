using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// The sample filtering process (VP9 specification 8.8.5) for up to eight 8-bit lines across an edge that share a filter size
/// and strength, one line to a lane. Lines along a vertical edge are turned into lanes and back.
/// </summary>
internal static class Vp9LoopFilterKernels
{
    private static bool CanTurn => Sse2.IsSupported || AdvSimd.Arm64.IsSupported;

    /// <param name="samples">The plane from sample (0, 0).</param>
    /// <param name="position">The first line's q0.</param>
    /// <param name="vertical">The edge is vertical: lines run along rows.</param>
    /// <param name="lines">4 or 8.</param>
    public static void FilterEdge(
        Span<byte> samples, int position, int stride, bool vertical, int lines, int limit, int blimit, int thresh, int filterSize)
    {
        if (Vector128.IsHardwareAccelerated && (!vertical || CanTurn))
        {
            Filter128(samples, position, stride, vertical, lines, limit, blimit, thresh, filterSize);
        }
        else
        {
            FilterScalar(samples, position, stride, vertical, lines, limit, blimit, thresh, filterSize);
        }
    }

    public static void FilterScalar(
        Span<byte> samples, int position, int stride, bool vertical, int lines, int limit, int blimit, int thresh, int filterSize)
    {
        for (int line = 0; line < lines; line++)
        {
            Vp9LoopFilter.FilterLine(
                samples, position + (line * (vertical ? stride : 1)), vertical ? 1 : stride, limit, blimit, thresh, filterSize, BitDepth);
        }
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Filter128(
        Span<byte> samples, int position, int stride, bool vertical, int lines, int limit, int blimit, int thresh, int filterSize)
    {
        int reach = filterSize == Tx16x16 ? 8 : 4;
        Unsafe.SkipInit(out Sixteen buffer);
        Span<Vector128<short>> s = buffer;

        // s[8 + i] is q_i and s[7 - i] is p_i. The slice checks that every line read and written is inside the plane.
        int first = position - (reach * (vertical ? 1 : stride));
        int length = vertical ? ((lines - 1) * stride) + (2 * reach) : (((2 * reach) - 1) * stride) + lines;
        ref byte origin = ref MemoryMarshal.GetReference(samples.Slice(first, length));
        if (vertical)
        {
            LoadTurned(ref origin, stride, lines, s.Slice(8 - reach, reach));
            LoadTurned(ref Unsafe.Add(ref origin, reach), stride, lines, s.Slice(8, reach));
        }
        else
        {
            for (int i = 0; i < 2 * reach; i++)
            {
                s[8 - reach + i] = Widen(Load(ref Unsafe.Add(ref origin, i * stride), lines));
            }
        }

        Vector128<short> q0 = s[8], q1 = s[9], q2 = s[10], q3 = s[11];
        Vector128<short> p0 = s[7], p1 = s[6], p2 = s[5], p3 = s[4];

        Vector128<short> step1 = Vector128.Max(Difference(p1, p0), Difference(q1, q0));
        Vector128<short> largest = Vector128.Max(
            step1, Vector128.Max(Vector128.Max(Difference(p3, p2), Difference(p2, p1)), Vector128.Max(Difference(q2, q1), Difference(q3, q2))));
        Vector128<short> across = (Difference(p0, q0) << 1) + (Difference(p1, q1) >> 1);
        Vector128<short> filter = Vector128.LessThanOrEqual(largest, Vector128.Create((short)limit))
            & Vector128.LessThanOrEqual(across, Vector128.Create((short)blimit));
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
        if (filterSize >= Tx8x8)
        {
            Vector128<short> spread = Vector128.Max(
                step1,
                Vector128.Max(Vector128.Max(Difference(p2, p0), Difference(q2, q0)), Vector128.Max(Difference(p3, p0), Difference(q3, q0))));
            flat = Vector128.LessThanOrEqual(spread, one) & filter;
            if (filterSize == Tx16x16 && flat != Vector128<short>.Zero)
            {
                Vector128<short> far = Vector128<short>.Zero;
                for (int i = 4; i < 8; i++)
                {
                    far = Vector128.Max(far, Vector128.Max(Difference(s[7 - i], p0), Difference(s[8 + i], q0)));
                }

                flat2 = Vector128.LessThanOrEqual(far, one) & flat;
            }
        }

        // The narrow filter.
        Vector128<short> highVariance = Vector128.GreaterThan(step1, Vector128.Create((short)thresh));
        Vector128<short> middle = Vector128.Create((short)128);
        Vector128<short> ps1 = p1 - middle, ps0 = p0 - middle, qs0 = q0 - middle, qs1 = q1 - middle;
        Vector128<short> value = Clamp(ps1 - qs1) & highVariance;
        Vector128<short> gap = qs0 - ps0;
        value = Clamp(value + gap + gap + gap);
        Vector128<short> filter1 = Clamp(value + Vector128.Create((short)4)) >> 3;
        Vector128<short> filter2 = Clamp(value + Vector128.Create((short)3)) >> 3;
        Vector128<short> narrow = filter & ~flat;
        Vector128<short> outer = ((filter1 + one) >> 1) & ~highVariance & narrow;
        Unsafe.SkipInit(out Sixteen resultBuffer);
        Span<Vector128<short>> result = resultBuffer;
        ((ReadOnlySpan<Vector128<short>>)s).CopyTo(result);
        result[8] = Vector128.ConditionalSelect(narrow, Clamp(qs0 - filter1) + middle, q0);
        result[7] = Vector128.ConditionalSelect(narrow, Clamp(ps0 + filter2) + middle, p0);
        result[9] = Vector128.ConditionalSelect(narrow, Clamp(qs1 - outer) + middle, q1);
        result[6] = Vector128.ConditionalSelect(narrow, Clamp(ps1 + outer) + middle, p1);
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
            StoreTurned(ref origin, stride, lines, result.Slice(8 - reach, reach));
            StoreTurned(ref Unsafe.Add(ref origin, reach), stride, lines, result.Slice(8, reach));
        }
        else
        {
            for (int i = -changed; i < changed; i++)
            {
                Store(Narrow(result[8 + i]), ref Unsafe.Add(ref origin, (reach + i) * stride), lines);
            }
        }
    }

    // A low pass over n + 1 samples on each side, as a running sum.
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
            result[8 + i] = Vector128.ConditionalSelect(lanes, (sum + s[8 + i]) >> log2, result[8 + i]);
            sum += s[8 + Math.Clamp(i + n + 1, -(n + 1), n)] - s[8 + Math.Clamp(i - n, -(n + 1), n)];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Difference(Vector128<short> a, Vector128<short> b) => Vector128.Abs(a - b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Clamp(Vector128<short> value) =>
        Vector128.Min(Vector128.Max(value, Vector128.Create((short)-128)), Vector128.Create((short)127));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load(ref byte source, int count) => count == 8
        ? Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref source)).AsByte()
        : Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref source)).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(Vector128<byte> value, ref byte destination, int count)
    {
        if (count == 8)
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
    private static void LoadTurned(ref byte source, int stride, int lines, Span<Vector128<short>> columns)
    {
        Unsafe.SkipInit(out Eight buffer);
        Span<Vector128<byte>> rows = buffer;
        for (int i = 0; i < 8; i++)
        {
            rows[i] = i < lines ? Load(ref Unsafe.Add(ref source, i * stride), columns.Length) : Vector128<byte>.Zero;
        }

        Turn(rows);
        for (int i = 0; i < columns.Length; i++)
        {
            Vector128<byte> pair = rows[i >> 1];
            columns[i] = ((i & 1) == 0 ? Vector128.WidenLower(pair) : Vector128.WidenUpper(pair)).AsInt16();
        }
    }

    private static void StoreTurned(ref byte destination, int stride, int lines, ReadOnlySpan<Vector128<short>> columns)
    {
        Unsafe.SkipInit(out Eight buffer);
        Span<Vector128<byte>> rows = buffer;
        for (int i = 0; i < 8; i++)
        {
            rows[i] = i < columns.Length ? Narrow(columns[i]) : Vector128<byte>.Zero;
        }

        Turn(rows);
        for (int i = 0; i < lines; i++)
        {
            Vector128<byte> pair = rows[i >> 1];
            Store((i & 1) == 0 ? pair : Vector128.Shuffle(pair.AsUInt64(), Vector128.Create(1UL, 1UL)).AsByte(),
                ref Unsafe.Add(ref destination, i * stride), columns.Length);
        }
    }

    // Transposes an 8x8 block of bytes given in the low halves of eight vectors, into two columns to a vector.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Turn(Span<Vector128<byte>> v)
    {
        if (Sse2.IsSupported)
        {
            Vector128<ushort> a = Sse2.UnpackLow(v[0], v[1]).AsUInt16();
            Vector128<ushort> b = Sse2.UnpackLow(v[2], v[3]).AsUInt16();
            Vector128<ushort> c = Sse2.UnpackLow(v[4], v[5]).AsUInt16();
            Vector128<ushort> d = Sse2.UnpackLow(v[6], v[7]).AsUInt16();
            Vector128<uint> e = Sse2.UnpackLow(a, b).AsUInt32();
            Vector128<uint> f = Sse2.UnpackHigh(a, b).AsUInt32();
            Vector128<uint> g = Sse2.UnpackLow(c, d).AsUInt32();
            Vector128<uint> h = Sse2.UnpackHigh(c, d).AsUInt32();
            v[0] = Sse2.UnpackLow(e, g).AsByte();
            v[1] = Sse2.UnpackHigh(e, g).AsByte();
            v[2] = Sse2.UnpackLow(f, h).AsByte();
            v[3] = Sse2.UnpackHigh(f, h).AsByte();
        }
        else
        {
            Vector128<ushort> a = AdvSimd.Arm64.ZipLow(v[0], v[1]).AsUInt16();
            Vector128<ushort> b = AdvSimd.Arm64.ZipLow(v[2], v[3]).AsUInt16();
            Vector128<ushort> c = AdvSimd.Arm64.ZipLow(v[4], v[5]).AsUInt16();
            Vector128<ushort> d = AdvSimd.Arm64.ZipLow(v[6], v[7]).AsUInt16();
            Vector128<uint> e = AdvSimd.Arm64.ZipLow(a, b).AsUInt32();
            Vector128<uint> f = AdvSimd.Arm64.ZipHigh(a, b).AsUInt32();
            Vector128<uint> g = AdvSimd.Arm64.ZipLow(c, d).AsUInt32();
            Vector128<uint> h = AdvSimd.Arm64.ZipHigh(c, d).AsUInt32();
            v[0] = AdvSimd.Arm64.ZipLow(e, g).AsByte();
            v[1] = AdvSimd.Arm64.ZipHigh(e, g).AsByte();
            v[2] = AdvSimd.Arm64.ZipLow(f, h).AsByte();
            v[3] = AdvSimd.Arm64.ZipHigh(f, h).AsByte();
        }
    }

    [InlineArray(16)]
    private struct Sixteen
    {
        private Vector128<short> _first;
    }

    [InlineArray(8)]
    private struct Eight
    {
        private Vector128<byte> _first;
    }
}
