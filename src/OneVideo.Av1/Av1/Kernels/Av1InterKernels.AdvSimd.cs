using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace RecursiveAI.OneVideo.Av1.Kernels;

// The eight-tap filter with AdvSimd's multiply-and-accumulate, a tap at a time. The interleaved pairs that suit x86's
// multiply-add take more than twice the instructions here.
internal static partial class Av1InterKernels
{
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void FilterAdvSimd<TPixel>(
        ref TPixel source, int sourceStride, int step, ref short destination, int destinationStride, int width, int height,
        ref short taps, int shift, int rounding)
        where TPixel : unmanaged
    {
        Vector128<short> t0 = Vector128.Create(Unsafe.Add(ref taps, 0));
        Vector128<short> t1 = Vector128.Create(Unsafe.Add(ref taps, 1));
        Vector128<short> t2 = Vector128.Create(Unsafe.Add(ref taps, 2));
        Vector128<short> t3 = Vector128.Create(Unsafe.Add(ref taps, 3));
        Vector128<short> t4 = Vector128.Create(Unsafe.Add(ref taps, 4));
        Vector128<short> t5 = Vector128.Create(Unsafe.Add(ref taps, 5));
        Vector128<short> t6 = Vector128.Create(Unsafe.Add(ref taps, 6));
        Vector128<short> t7 = Vector128.Create(Unsafe.Add(ref taps, 7));
        bool outer = (taps | Unsafe.Add(ref taps, 7)) != 0;
        bool six = outer || (Unsafe.Add(ref taps, 1) | Unsafe.Add(ref taps, 6)) != 0;
        nint bytes = Unsafe.SizeOf<TPixel>();
        ref byte first = ref Unsafe.As<TPixel, byte>(ref source);
        nint apart = step * bytes;

        // A filter of bytes can pass 16 bits signed but spans less than 65536, for any of the filters here, so with an offset
        // that the shift divides it is exact in unsigned 16 bit lanes. Only the first pass reads bytes: its shift is Round0.
        Vector128<short> offset = Vector128.Create(unchecked((short)((1 << 14) + rounding)));
        Vector128<ushort> back = Vector128.Create((ushort)((1 << 14) >> shift));
        Vector128<int> add = Vector128.Create(rounding);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += 8)
            {
                ref byte from = ref Unsafe.Add(ref first, ((nint)(y * sourceStride) + x) * bytes);
                ref short to = ref Unsafe.Add(ref destination, (y * destinationStride) + x);
                if (Unsafe.SizeOf<TPixel>() == 1)
                {
                    Vector128<short> sum = offset;
                    sum = AdvSimd.MultiplyAdd(sum, Bytes(ref Unsafe.Add(ref from, 2 * apart)), t2);
                    sum = AdvSimd.MultiplyAdd(sum, Bytes(ref Unsafe.Add(ref from, 3 * apart)), t3);
                    sum = AdvSimd.MultiplyAdd(sum, Bytes(ref Unsafe.Add(ref from, 4 * apart)), t4);
                    sum = AdvSimd.MultiplyAdd(sum, Bytes(ref Unsafe.Add(ref from, 5 * apart)), t5);
                    if (six)
                    {
                        sum = AdvSimd.MultiplyAdd(sum, Bytes(ref Unsafe.Add(ref from, 1 * apart)), t1);
                        sum = AdvSimd.MultiplyAdd(sum, Bytes(ref Unsafe.Add(ref from, 6 * apart)), t6);
                    }

                    if (outer)
                    {
                        sum = AdvSimd.MultiplyAdd(sum, Bytes(ref from), t0);
                        sum = AdvSimd.MultiplyAdd(sum, Bytes(ref Unsafe.Add(ref from, 7 * apart)), t7);
                    }

                    (Vector128.ShiftRightLogical(sum.AsUInt16(), shift) - back).AsInt16().StoreUnsafe(ref to);
                }
                else
                {
                    Vector128<int> low = add, high = add;
                    Accumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 2 * apart)).AsInt16(), t2);
                    Accumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 3 * apart)).AsInt16(), t3);
                    Accumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 4 * apart)).AsInt16(), t4);
                    Accumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 5 * apart)).AsInt16(), t5);
                    if (six)
                    {
                        Accumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 1 * apart)).AsInt16(), t1);
                        Accumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 6 * apart)).AsInt16(), t6);
                    }

                    if (outer)
                    {
                        Accumulate(ref low, ref high, Vector128.LoadUnsafe(ref from).AsInt16(), t0);
                        Accumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 7 * apart)).AsInt16(), t7);
                    }

                    AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(low >> shift), high >> shift)
                        .StoreUnsafe(ref to);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Bytes(ref byte at) =>
        AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref at)).AsInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Accumulate(ref Vector128<int> low, ref Vector128<int> high, Vector128<short> samples, Vector128<short> tap)
    {
        low = AdvSimd.MultiplyWideningLowerAndAdd(low, samples.GetLower(), tap.GetLower());
        high = AdvSimd.MultiplyWideningUpperAndAdd(high, samples, tap);
    }
}
