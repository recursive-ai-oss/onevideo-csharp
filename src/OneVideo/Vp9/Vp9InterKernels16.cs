using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// <see cref="Vp9InterKernels"/> for 10 and 12 bit samples, whose filter sums need 32 bits. On x86 pairs of taps are
/// multiplied and added at once; elsewhere the samples are widened first. Callers have checked that every sample read and
/// written exists. Strides and steps are in samples.
/// </summary>
internal static class Vp9InterKernels16
{
    /// <param name="width">4, or a multiple of 8.</param>
    /// <param name="max">The largest sample value.</param>
    public static void Filter(
        ref ushort source, int sourceStride, int step, ref ushort destination, int destinationStride, int width, int height, ReadOnlySpan<short> taps, bool average, int max)
    {
        if (width >= 32 && Avx512BW.IsSupported)
        {
            Filter512(ref source, sourceStride, step, ref destination, destinationStride, width, height, taps, average, max);
        }
        else if (width >= 16 && Avx2.IsSupported)
        {
            Filter256(ref source, sourceStride, step, ref destination, destinationStride, width, height, taps, average, max);
        }
        else
        {
            Filter128(ref source, sourceStride, step, ref destination, destinationStride, width, height, taps, average, max);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Filter128(
        ref ushort source, int sourceStride, int step, ref ushort destination, int destinationStride, int width, int height, ReadOnlySpan<short> taps, bool average, int max)
    {
        Vector128<short> p0 = Pair(taps, 0), p1 = Pair(taps, 2), p2 = Pair(taps, 4), p3 = Pair(taps, 6);
        Vector128<short> highest = Vector128.Create((short)max);
        bool four = width == 4;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += 8)
            {
                ref ushort from = ref Unsafe.Add(ref source, (y * sourceStride) + x);
                Vector128<short> s0 = Load(ref from, four);
                Vector128<short> s1 = Load(ref Unsafe.Add(ref from, step), four);
                Vector128<short> s2 = Load(ref Unsafe.Add(ref from, 2 * step), four);
                Vector128<short> s3 = Load(ref Unsafe.Add(ref from, 3 * step), four);
                Vector128<short> s4 = Load(ref Unsafe.Add(ref from, 4 * step), four);
                Vector128<short> s5 = Load(ref Unsafe.Add(ref from, 5 * step), four);
                Vector128<short> s6 = Load(ref Unsafe.Add(ref from, 6 * step), four);
                Vector128<short> s7 = Load(ref Unsafe.Add(ref from, 7 * step), four);
                Vector128<int> low;
                Vector128<int> high;
                Vector128<short> value;
                if (Sse2.IsSupported)
                {
                    low = Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(s0, s1), p0) + Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(s2, s3), p1)
                        + Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(s4, s5), p2) + Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(s6, s7), p3);
                    high = Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(s0, s1), p0) + Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(s2, s3), p1)
                        + Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(s4, s5), p2) + Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(s6, s7), p3);
                    value = Sse2.PackSignedSaturate((low + Vector128.Create(64)) >> 7, (high + Vector128.Create(64)) >> 7);
                }
                else
                {
                    low = (Vector128.WidenLower(s0) * taps[0]) + (Vector128.WidenLower(s1) * taps[1])
                        + (Vector128.WidenLower(s2) * taps[2]) + (Vector128.WidenLower(s3) * taps[3])
                        + (Vector128.WidenLower(s4) * taps[4]) + (Vector128.WidenLower(s5) * taps[5])
                        + (Vector128.WidenLower(s6) * taps[6]) + (Vector128.WidenLower(s7) * taps[7]);
                    high = (Vector128.WidenUpper(s0) * taps[0]) + (Vector128.WidenUpper(s1) * taps[1])
                        + (Vector128.WidenUpper(s2) * taps[2]) + (Vector128.WidenUpper(s3) * taps[3])
                        + (Vector128.WidenUpper(s4) * taps[4]) + (Vector128.WidenUpper(s5) * taps[5])
                        + (Vector128.WidenUpper(s6) * taps[6]) + (Vector128.WidenUpper(s7) * taps[7]);
                    value = Vector128.Narrow((low + Vector128.Create(64)) >> 7, (high + Vector128.Create(64)) >> 7);
                }

                Vector128<ushort> result = Vector128.Min(Vector128.Max(value, Vector128<short>.Zero), highest).AsUInt16();
                ref byte to = ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref destination, (y * destinationStride) + x));
                if (four)
                {
                    if (average)
                    {
                        result = Average(result, Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref to)).AsUInt16());
                    }

                    Unsafe.WriteUnaligned(ref to, result.AsUInt64().ToScalar());
                }
                else
                {
                    if (average)
                    {
                        result = Average(result, Vector128.LoadUnsafe(ref to).AsUInt16());
                    }

                    result.AsByte().StoreUnsafe(ref to);
                }
            }
        }
    }

    /// <param name="width">A multiple of 16.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Filter256(
        ref ushort source, int sourceStride, int step, ref ushort destination, int destinationStride, int width, int height, ReadOnlySpan<short> taps, bool average, int max)
    {
        Vector256<short> p0 = Vector256.Create(Pair(taps, 0), Pair(taps, 0)), p1 = Vector256.Create(Pair(taps, 2), Pair(taps, 2));
        Vector256<short> p2 = Vector256.Create(Pair(taps, 4), Pair(taps, 4)), p3 = Vector256.Create(Pair(taps, 6), Pair(taps, 6));
        Vector256<short> highest = Vector256.Create((short)max);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += 16)
            {
                ref short from = ref Unsafe.As<ushort, short>(ref Unsafe.Add(ref source, (y * sourceStride) + x));
                Vector256<short> s0 = Vector256.LoadUnsafe(ref from);
                Vector256<short> s1 = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, step));
                Vector256<short> s2 = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, 2 * step));
                Vector256<short> s3 = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, 3 * step));
                Vector256<short> s4 = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, 4 * step));
                Vector256<short> s5 = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, 5 * step));
                Vector256<short> s6 = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, 6 * step));
                Vector256<short> s7 = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, 7 * step));
                Vector256<int> low = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(s0, s1), p0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(s2, s3), p1)
                    + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(s4, s5), p2) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(s6, s7), p3);
                Vector256<int> high = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(s0, s1), p0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(s2, s3), p1)
                    + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(s4, s5), p2) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(s6, s7), p3);
                Vector256<short> value = Avx2.PackSignedSaturate((low + Vector256.Create(64)) >> 7, (high + Vector256.Create(64)) >> 7);
                Vector256<ushort> result = Vector256.Min(Vector256.Max(value, Vector256<short>.Zero), highest).AsUInt16();
                ref ushort to = ref Unsafe.Add(ref destination, (y * destinationStride) + x);
                if (average)
                {
                    Vector256<ushort> held = Vector256.LoadUnsafe(ref to);
                    result = (result | held) - Vector256.ShiftRightLogical(result ^ held, 1);
                }

                result.StoreUnsafe(ref to);
            }
        }
    }

    /// <param name="width">A multiple of 32.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Filter512(
        ref ushort source, int sourceStride, int step, ref ushort destination, int destinationStride, int width, int height, ReadOnlySpan<short> taps, bool average, int max)
    {
        Vector512<short> p0 = Broadcast(taps, 0), p1 = Broadcast(taps, 2), p2 = Broadcast(taps, 4), p3 = Broadcast(taps, 6);
        Vector512<short> highest = Vector512.Create((short)max);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += 32)
            {
                ref short from = ref Unsafe.As<ushort, short>(ref Unsafe.Add(ref source, (y * sourceStride) + x));
                Vector512<short> s0 = Vector512.LoadUnsafe(ref from);
                Vector512<short> s1 = Vector512.LoadUnsafe(ref Unsafe.Add(ref from, step));
                Vector512<short> s2 = Vector512.LoadUnsafe(ref Unsafe.Add(ref from, 2 * step));
                Vector512<short> s3 = Vector512.LoadUnsafe(ref Unsafe.Add(ref from, 3 * step));
                Vector512<short> s4 = Vector512.LoadUnsafe(ref Unsafe.Add(ref from, 4 * step));
                Vector512<short> s5 = Vector512.LoadUnsafe(ref Unsafe.Add(ref from, 5 * step));
                Vector512<short> s6 = Vector512.LoadUnsafe(ref Unsafe.Add(ref from, 6 * step));
                Vector512<short> s7 = Vector512.LoadUnsafe(ref Unsafe.Add(ref from, 7 * step));
                Vector512<int> low = Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(s0, s1), p0) + Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(s2, s3), p1)
                    + Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(s4, s5), p2) + Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(s6, s7), p3);
                Vector512<int> high = Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(s0, s1), p0) + Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(s2, s3), p1)
                    + Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(s4, s5), p2) + Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(s6, s7), p3);
                Vector512<short> value = Avx512BW.PackSignedSaturate((low + Vector512.Create(64)) >> 7, (high + Vector512.Create(64)) >> 7);
                Vector512<ushort> result = Vector512.Min(Vector512.Max(value, Vector512<short>.Zero), highest).AsUInt16();
                ref ushort to = ref Unsafe.Add(ref destination, (y * destinationStride) + x);
                if (average)
                {
                    Vector512<ushort> held = Vector512.LoadUnsafe(ref to);
                    result = (result | held) - Vector512.ShiftRightLogical(result ^ held, 1);
                }

                result.StoreUnsafe(ref to);
            }
        }
    }

    /// <summary>Replaces each destination sample by the rounded average of it and the source sample.</summary>
    public static void Average(ref ushort source, int sourceStride, ref ushort destination, int destinationStride, int width, int height)
    {
        for (int y = 0; y < height; y++)
        {
            ref ushort from = ref Unsafe.Add(ref source, y * sourceStride);
            ref ushort to = ref Unsafe.Add(ref destination, y * destinationStride);
            if (width >= 8)
            {
                for (int x = 0; x < width; x += 8)
                {
                    Average(Vector128.LoadUnsafe(ref from, (nuint)x), Vector128.LoadUnsafe(ref to, (nuint)x)).StoreUnsafe(ref to, (nuint)x);
                }
            }
            else
            {
                ref byte into = ref Unsafe.As<ushort, byte>(ref to);
                Vector128<ushort> result = Average(
                    Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref from))).AsUInt16(),
                    Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref into)).AsUInt16());
                Unsafe.WriteUnaligned(ref into, result.AsUInt64().ToScalar());
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Average(Vector128<ushort> a, Vector128<ushort> b) =>
        Sse2.IsSupported ? Sse2.Average(a, b) : (a | b) - Vector128.ShiftRightLogical(a ^ b, 1);

    // Two taps side by side, as the multiply and add of adjacent values takes them.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Pair(ReadOnlySpan<short> taps, int at) =>
        Vector128.Create((taps[at + 1] << 16) | (ushort)taps[at]).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<short> Broadcast(ReadOnlySpan<short> taps, int at) =>
        Vector512.Create((taps[at + 1] << 16) | (ushort)taps[at]).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load(ref ushort source, bool four)
    {
        ref byte bytes = ref Unsafe.As<ushort, byte>(ref source);
        return four
            ? Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref bytes)).AsInt16()
            : Vector128.LoadUnsafe(ref bytes).AsInt16();
    }
}
