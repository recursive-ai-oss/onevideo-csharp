using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>The strength of one edge (specification 8.8.4).</summary>
internal readonly record struct Vp9EdgeStrength(int Limit, int Blimit, int Thresh);

// Two edges of eight lines each that follow one another, in one pass of 256-bit vectors: 8-bit samples only. The edges share a
// filter size; each has its own strength, in its own half of the lanes.
internal static partial class Vp9LoopFilterKernels
{
    public static bool CanPair => Vector256.IsHardwareAccelerated && CanTurn;

    /// <param name="samples">The plane from sample (0, 0).</param>
    /// <param name="position">The first line's q0. The second edge's lines are the eight after the first's.</param>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void FilterPair(
        Span<byte> samples, int position, int stride, bool vertical, Vp9EdgeStrength first, Vp9EdgeStrength second, int filterSize)
    {
        int reach = filterSize == Tx16x16 ? 8 : 4;
        Unsafe.SkipInit(out SixteenPairs buffer);
        Span<Vector256<short>> s = buffer;

        // The slice checks that every line read and written is inside the plane.
        int start = position - (reach * (vertical ? 1 : stride));
        int length = vertical ? (15 * stride) + (2 * reach) : (((2 * reach) - 1) * stride) + 16;
        ref byte origin = ref MemoryMarshal.GetReference(samples.Slice(start, length));
        if (vertical)
        {
            Unsafe.SkipInit(out Sixteen lowBuffer);
            Unsafe.SkipInit(out Sixteen highBuffer);
            Span<Vector128<short>> low8 = lowBuffer, high8 = highBuffer;
            for (int side = 0; side < 2; side++)
            {
                int at = 8 - reach + (side * reach);
                LoadTurned(ref Unsafe.Add(ref origin, side * reach), stride, 8, low8.Slice(at, reach));
                LoadTurned(ref Unsafe.Add(ref origin, (side * reach) + (8 * stride)), stride, 8, high8.Slice(at, reach));
            }

            for (int i = 8 - reach; i < 8 + reach; i++)
            {
                s[i] = Vector256.Create(low8[i], high8[i]);
            }
        }
        else
        {
            for (int i = 0; i < 2 * reach; i++)
            {
                Vector128<byte> row = Vector128.LoadUnsafe(ref Unsafe.Add(ref origin, i * stride));
                s[8 - reach + i] = Vector256.Create(Vector128.WidenLower(row), Vector128.WidenUpper(row)).AsInt16();
            }
        }

        Vector256<short> q0 = s[8], q1 = s[9], q2 = s[10], q3 = s[11];
        Vector256<short> p0 = s[7], p1 = s[6], p2 = s[5], p3 = s[4];

        Vector256<short> step1 = Vector256.Max(Difference(p1, p0), Difference(q1, q0));
        Vector256<short> largest = Vector256.Max(
            step1, Vector256.Max(Vector256.Max(Difference(p3, p2), Difference(p2, p1)), Vector256.Max(Difference(q2, q1), Difference(q3, q2))));
        Vector256<short> across = (Difference(p0, q0) << 1) + (Difference(p1, q1) >> 1);
        Vector256<short> filter = Vector256.LessThanOrEqual(largest, Halves(first.Limit, second.Limit))
            & Vector256.LessThanOrEqual(across, Halves(first.Blimit, second.Blimit));
        if (filter == Vector256<short>.Zero)
        {
            return;
        }

        Vector256<short> flat = Vector256<short>.Zero;
        Vector256<short> flat2 = Vector256<short>.Zero;
        Vector256<short> one = Vector256<short>.One;
        Vector256<short> flatness = Vector256.Create((short)1);
        if (filterSize >= Tx8x8)
        {
            Vector256<short> spread = Vector256.Max(
                step1,
                Vector256.Max(Vector256.Max(Difference(p2, p0), Difference(q2, q0)), Vector256.Max(Difference(p3, p0), Difference(q3, q0))));
            flat = Vector256.LessThanOrEqual(spread, flatness) & filter;
            if (filterSize == Tx16x16 && flat != Vector256<short>.Zero)
            {
                Vector256<short> far = Vector256<short>.Zero;
                for (int i = 4; i < 8; i++)
                {
                    far = Vector256.Max(far, Vector256.Max(Difference(s[7 - i], p0), Difference(s[8 + i], q0)));
                }

                flat2 = Vector256.LessThanOrEqual(far, flatness) & flat;
            }
        }

        // The narrow filter.
        Vector256<short> highVariance = Vector256.GreaterThan(step1, Halves(first.Thresh, second.Thresh));
        Vector256<short> middle = Vector256.Create((short)128);
        Vector256<short> low = -middle;
        Vector256<short> high = middle - one;
        Vector256<short> ps1 = p1 - middle, ps0 = p0 - middle, qs0 = q0 - middle, qs1 = q1 - middle;
        Vector256<short> value = Clamp(ps1 - qs1, low, high) & highVariance;
        Vector256<short> gap = qs0 - ps0;
        value = Clamp(value + gap + gap + gap, low, high);
        Vector256<short> filter1 = Clamp(value + Vector256.Create((short)4), low, high) >> 3;
        Vector256<short> filter2 = Clamp(value + Vector256.Create((short)3), low, high) >> 3;
        Vector256<short> narrow = filter & ~flat;
        Vector256<short> outer = ((filter1 + one) >> 1) & ~highVariance & narrow;
        Unsafe.SkipInit(out SixteenPairs resultBuffer);
        Span<Vector256<short>> result = resultBuffer;
        // Only the lines the filter reaches, one at a time: a copy of the whole buffer is a call to the runtime.
        for (int i = 8 - reach; i < 8 + reach; i++)
        {
            result[i] = s[i];
        }

        result[8] = Vector256.ConditionalSelect(narrow, Clamp(qs0 - filter1, low, high) + middle, q0);
        result[7] = Vector256.ConditionalSelect(narrow, Clamp(ps0 + filter2, low, high) + middle, p0);
        result[9] = Vector256.ConditionalSelect(narrow, Clamp(qs1 - outer, low, high) + middle, q1);
        result[6] = Vector256.ConditionalSelect(narrow, Clamp(ps1 + outer, low, high) + middle, p1);
        int changed = 2;

        // The wide filters.
        Vector256<short> middleFlat = flat & ~flat2;
        if (middleFlat != Vector256<short>.Zero)
        {
            Wide(s, result, middleFlat, 3);
            changed = 3;
        }

        if (flat2 != Vector256<short>.Zero)
        {
            Wide(s, result, flat2, 4);
            changed = 7;
        }

        if (vertical)
        {
            Unsafe.SkipInit(out Sixteen lowBuffer);
            Unsafe.SkipInit(out Sixteen highBuffer);
            Span<Vector128<short>> low8 = lowBuffer, high8 = highBuffer;
            for (int i = 8 - reach; i < 8 + reach; i++)
            {
                low8[i] = result[i].GetLower();
                high8[i] = result[i].GetUpper();
            }

            for (int side = 0; side < 2; side++)
            {
                int at = 8 - reach + (side * reach);
                StoreTurned(ref Unsafe.Add(ref origin, side * reach), stride, 8, low8.Slice(at, reach));
                StoreTurned(ref Unsafe.Add(ref origin, (side * reach) + (8 * stride)), stride, 8, high8.Slice(at, reach));
            }
        }
        else
        {
            for (int i = -changed; i < changed; i++)
            {
                Vector256<ushort> changedRow = result[8 + i].AsUInt16();
                Vector128.Narrow(changedRow.GetLower(), changedRow.GetUpper()).StoreUnsafe(ref Unsafe.Add(ref origin, (reach + i) * stride));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Halves(int low, int high) => Vector256.Create(Vector128.Create((short)low), Vector128.Create((short)high));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Difference(Vector256<short> a, Vector256<short> b) => Vector256.Abs(a - b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Clamp(Vector256<short> value, Vector256<short> low, Vector256<short> high) =>
        Vector256.Min(Vector256.Max(value, low), high);

    // A low pass over n + 1 samples on each side, as a running sum.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Wide(ReadOnlySpan<Vector256<short>> s, Span<Vector256<short>> result, Vector256<short> lanes, int log2)
    {
        int n = (1 << (log2 - 1)) - 1;
        Vector256<short> sum = Vector256.Create((short)(1 << (log2 - 1)));
        for (int j = -n; j <= n; j++)
        {
            sum += s[8 + Math.Clamp(-n + j, -(n + 1), n)];
        }

        for (int i = -n; i < n; i++)
        {
            result[8 + i] = Vector256.ConditionalSelect(lanes, Vector256.ShiftRightLogical((sum + s[8 + i]).AsUInt16(), log2).AsInt16(), result[8 + i]);
            sum += s[8 + Math.Clamp(i + n + 1, -(n + 1), n)] - s[8 + Math.Clamp(i - n, -(n + 1), n)];
        }
    }

    [InlineArray(16)]
    private struct SixteenPairs
    {
        private Vector256<short> _first;
    }
}
