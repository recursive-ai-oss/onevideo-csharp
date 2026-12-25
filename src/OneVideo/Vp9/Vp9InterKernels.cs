using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// Vector forms of one pass of the 8-bit subpel filter (VP9 specification 8.5.2.4): each output sample is
/// <c>Clip1(Round2(sum of taps[t] * source[x + t * step], 7))</c>, with a step of 1 for the horizontal pass and of the stride
/// for the vertical one, optionally averaged with what the destination holds.
/// </summary>
/// <remarks>
/// The sum of a filter of the specification lies within a range narrower than 65536, so it is computed in wrapping 16-bit
/// lanes with a bias of <see cref="Bias"/> times 128. Callers have checked that every sample read and written exists, and no
/// kernel reads more than those: eight samples, <c>step</c> apart, for each output. There are forms for x86 (byte
/// multiply-adds), for Arm (16-bit multiply-accumulates) and portable ones for everything else.
/// </remarks>
internal static partial class Vp9InterKernels
{
    private const int Bias = 108;
    private const short Offset = (Bias * 128) + 64;

    /// <summary>The widest vectors the kernels use here, in bits; 0 for the scalar code.</summary>
    public static int VectorBits => Vector512.IsHardwareAccelerated ? 512
        : Vector256.IsHardwareAccelerated ? 256
        : Vector128.IsHardwareAccelerated ? 128
        : 0;

    /// <param name="step">1, or <paramref name="sourceStride"/>.</param>
    /// <param name="width">4, or 8 times a power of two up to 64.</param>
    public static void Filter(
        ref byte source, int sourceStride, int step, ref byte destination, int destinationStride, int width, int height, ReadOnlySpan<short> taps, bool average)
    {
        // The whole-position filter has a tap of 128, which the x86 forms cannot hold in a signed byte.
        if (Ssse3.IsSupported && taps[3] < 128)
        {
            FilterX86(ref source, sourceStride, step, ref destination, destinationStride, width, height, taps, average);
        }
        else if (AdvSimd.IsSupported)
        {
            FilterArm(ref source, sourceStride, step, ref destination, destinationStride, width, height, taps, average);
        }
        else
        {
            FilterPortable(ref source, sourceStride, step, ref destination, destinationStride, width, height, taps, average);
        }
    }

    public static void FilterPortable(
        ref byte source, int sourceStride, int step, ref byte destination, int destinationStride, int width, int height, ReadOnlySpan<short> taps, bool average)
    {
        if (width >= 8)
        {
            Filter128(ref source, sourceStride, step, ref destination, destinationStride, width, height, taps, average);
        }
        else
        {
            Filter4(ref source, sourceStride, step, ref destination, destinationStride, height, taps, average);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Filter4(
        ref byte source, int sourceStride, int step, ref byte destination, int destinationStride, int height, ReadOnlySpan<short> taps, bool average)
    {
        Vector128<short> t0 = Vector128.Create(taps[0]), t1 = Vector128.Create(taps[1]), t2 = Vector128.Create(taps[2]), t3 = Vector128.Create(taps[3]);
        Vector128<short> t4 = Vector128.Create(taps[4]), t5 = Vector128.Create(taps[5]), t6 = Vector128.Create(taps[6]), t7 = Vector128.Create(taps[7]);
        for (int y = 0; y < height; y++)
        {
            ref byte from = ref Unsafe.Add(ref source, y * sourceStride);
            Vector128<short> sum = (Load4(ref from) * t0) + (Load4(ref Unsafe.Add(ref from, step)) * t1)
                + (Load4(ref Unsafe.Add(ref from, 2 * step)) * t2) + (Load4(ref Unsafe.Add(ref from, 3 * step)) * t3)
                + (Load4(ref Unsafe.Add(ref from, 4 * step)) * t4) + (Load4(ref Unsafe.Add(ref from, 5 * step)) * t5)
                + (Load4(ref Unsafe.Add(ref from, 6 * step)) * t6) + (Load4(ref Unsafe.Add(ref from, 7 * step)) * t7);
            Vector128<byte> result = Finish(sum);
            ref byte to = ref Unsafe.Add(ref destination, y * destinationStride);
            if (average)
            {
                result = Average(result, Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref to)).AsByte());
            }

            Unsafe.WriteUnaligned(ref to, result.AsUInt32().ToScalar());
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Filter128(
        ref byte source, int sourceStride, int step, ref byte destination, int destinationStride, int width, int height, ReadOnlySpan<short> taps, bool average)
    {
        Vector128<short> t0 = Vector128.Create(taps[0]), t1 = Vector128.Create(taps[1]), t2 = Vector128.Create(taps[2]), t3 = Vector128.Create(taps[3]);
        Vector128<short> t4 = Vector128.Create(taps[4]), t5 = Vector128.Create(taps[5]), t6 = Vector128.Create(taps[6]), t7 = Vector128.Create(taps[7]);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += 8)
            {
                ref byte from = ref Unsafe.Add(ref source, (y * sourceStride) + x);
                Vector128<short> sum = (Load8(ref from) * t0) + (Load8(ref Unsafe.Add(ref from, step)) * t1)
                    + (Load8(ref Unsafe.Add(ref from, 2 * step)) * t2) + (Load8(ref Unsafe.Add(ref from, 3 * step)) * t3)
                    + (Load8(ref Unsafe.Add(ref from, 4 * step)) * t4) + (Load8(ref Unsafe.Add(ref from, 5 * step)) * t5)
                    + (Load8(ref Unsafe.Add(ref from, 6 * step)) * t6) + (Load8(ref Unsafe.Add(ref from, 7 * step)) * t7);
                Vector128<byte> result = Finish(sum);
                ref byte to = ref Unsafe.Add(ref destination, (y * destinationStride) + x);
                if (average)
                {
                    result = Average(result, Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref to)).AsByte());
                }

                Unsafe.WriteUnaligned(ref to, result.AsUInt64().ToScalar());
            }
        }
    }

    /// <summary>Copies a block of 4, 8, or a multiple of 16 samples wide, without a call for each row.</summary>
    public static void Copy(ref byte source, int sourceStride, ref byte destination, int destinationStride, int width, int height)
    {
        for (int y = 0; y < height; y++)
        {
            ref byte from = ref Unsafe.Add(ref source, y * sourceStride);
            ref byte to = ref Unsafe.Add(ref destination, y * destinationStride);
            if (width >= 16)
            {
                for (int x = 0; x < width; x += 16)
                {
                    Vector128.LoadUnsafe(ref from, (nuint)x).StoreUnsafe(ref to, (nuint)x);
                }
            }
            else if (width == 8)
            {
                Unsafe.WriteUnaligned(ref to, Unsafe.ReadUnaligned<ulong>(ref from));
            }
            else
            {
                Unsafe.WriteUnaligned(ref to, Unsafe.ReadUnaligned<uint>(ref from));
            }
        }
    }

    /// <summary>Replaces each destination sample by the rounded average of it and the source sample.</summary>
    public static void Average(ref byte source, int sourceStride, ref byte destination, int destinationStride, int width, int height)
    {
        for (int y = 0; y < height; y++)
        {
            ref byte from = ref Unsafe.Add(ref source, y * sourceStride);
            ref byte to = ref Unsafe.Add(ref destination, y * destinationStride);
            if (width >= 16)
            {
                for (int x = 0; x < width; x += 16)
                {
                    Average(Vector128.LoadUnsafe(ref from, (nuint)x), Vector128.LoadUnsafe(ref to, (nuint)x)).StoreUnsafe(ref to, (nuint)x);
                }
            }
            else if (width == 8)
            {
                Vector128<byte> result = Average(
                    Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref from)).AsByte(),
                    Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref to)).AsByte());
                Unsafe.WriteUnaligned(ref to, result.AsUInt64().ToScalar());
            }
            else
            {
                Vector128<byte> result = Average(
                    Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref from)).AsByte(),
                    Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref to)).AsByte());
                Unsafe.WriteUnaligned(ref to, result.AsUInt32().ToScalar());
            }
        }
    }

    // (a + b + 1) >> 1 without widening.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Average(Vector128<byte> a, Vector128<byte> b) =>
        Sse2.IsSupported ? Sse2.Average(a, b) : (a | b) - Vector128.ShiftRightLogical(a ^ b, 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Finish(Vector128<short> sum)
    {
        Vector128<short> value = Vector128.ShiftRightLogical(sum + Vector128.Create(Offset), 7) - Vector128.Create((short)Bias);
        value = Vector128.Min(Vector128.Max(value, Vector128<short>.Zero), Vector128.Create((short)255));
        return Vector128.Narrow(value.AsUInt16(), value.AsUInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load4(ref byte source) =>
        Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref source)).AsByte()).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Load8(ref byte source) =>
        Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref source)).AsByte()).AsInt16();
}
