using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace RecursiveAI.OneVideo.Vp9;

/// <content>The Arm forms: multiply-accumulates in 16-bit lanes and a saturating narrow.</content>
internal static partial class Vp9InterKernels
{
    private static void FilterArm(
        ref byte source, int sourceStride, int step, ref byte destination, int destinationStride, int width, int height, ReadOnlySpan<short> taps, bool average)
    {
        if (width >= 16)
        {
            Arm16(ref source, sourceStride, step, ref destination, destinationStride, width, height, taps, average);
        }
        else if (width == 8)
        {
            Arm8(ref source, sourceStride, step, ref destination, destinationStride, height, taps, average);
        }
        else
        {
            Arm4(ref source, sourceStride, step, ref destination, destinationStride, height, taps, average);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Arm4(
        ref byte source, int sourceStride, int step, ref byte destination, int destinationStride, int height, ReadOnlySpan<short> taps, bool average)
    {
        Vector128<short> t0 = Vector128.Create(taps[0]), t1 = Vector128.Create(taps[1]), t2 = Vector128.Create(taps[2]), t3 = Vector128.Create(taps[3]);
        Vector128<short> t4 = Vector128.Create(taps[4]), t5 = Vector128.Create(taps[5]), t6 = Vector128.Create(taps[6]), t7 = Vector128.Create(taps[7]);

        // Two rows at a time, one in each half; the last row of an odd height goes alone.
        for (int y = 0; y < height; y += 2)
        {
            bool two = y + 1 < height;
            int next = two ? sourceStride : 0;
            ref byte from = ref Unsafe.Add(ref source, y * sourceStride);
            Vector128<short> sum = AdvSimd.Multiply(Two(ref from, next), t0);
            sum = AdvSimd.MultiplyAdd(sum, Two(ref Unsafe.Add(ref from, step), next), t1);
            sum = AdvSimd.MultiplyAdd(sum, Two(ref Unsafe.Add(ref from, 2 * step), next), t2);
            sum = AdvSimd.MultiplyAdd(sum, Two(ref Unsafe.Add(ref from, 3 * step), next), t3);
            
            // A second accumulator halves the chain each result waits on.
            Vector128<short> rest = AdvSimd.Multiply(Two(ref Unsafe.Add(ref from, 4 * step), next), t4);
            rest = AdvSimd.MultiplyAdd(rest, Two(ref Unsafe.Add(ref from, 5 * step), next), t5);
            rest = AdvSimd.MultiplyAdd(rest, Two(ref Unsafe.Add(ref from, 6 * step), next), t6);
            rest = AdvSimd.MultiplyAdd(rest, Two(ref Unsafe.Add(ref from, 7 * step), next), t7);
            Vector64<byte> result = Narrow(sum + rest);
            ref byte to = ref Unsafe.Add(ref destination, y * destinationStride);
            int below = two ? destinationStride : 0;
            if (average)
            {
                Vector64<uint> held = Vector64.Create(
                    Unsafe.ReadUnaligned<uint>(ref to), Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref to, below)));
                result = AdvSimd.FusedAddRoundedHalving(result, held.AsByte());
            }

            Unsafe.WriteUnaligned(ref to, result.AsUInt32().GetElement(0));
            if (two)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref to, below), result.AsUInt32().GetElement(1));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<short> Two(ref byte first, int next) => Vector128.WidenLower(
            Vector64.Create(Unsafe.ReadUnaligned<uint>(ref first), Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref first, next))).AsByte().ToVector128Unsafe()).AsInt16();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Arm8(
        ref byte source, int sourceStride, int step, ref byte destination, int destinationStride, int height, ReadOnlySpan<short> taps, bool average)
    {
        Vector128<short> t0 = Vector128.Create(taps[0]), t1 = Vector128.Create(taps[1]), t2 = Vector128.Create(taps[2]), t3 = Vector128.Create(taps[3]);
        Vector128<short> t4 = Vector128.Create(taps[4]), t5 = Vector128.Create(taps[5]), t6 = Vector128.Create(taps[6]), t7 = Vector128.Create(taps[7]);
        for (int y = 0; y < height; y++)
        {
            ref byte from = ref Unsafe.Add(ref source, y * sourceStride);
            Vector128<short> sum = AdvSimd.Multiply(Load8(ref from), t0);
            sum = AdvSimd.MultiplyAdd(sum, Load8(ref Unsafe.Add(ref from, step)), t1);
            sum = AdvSimd.MultiplyAdd(sum, Load8(ref Unsafe.Add(ref from, 2 * step)), t2);
            sum = AdvSimd.MultiplyAdd(sum, Load8(ref Unsafe.Add(ref from, 3 * step)), t3);
            
            // A second accumulator halves the chain each result waits on.
            Vector128<short> rest = AdvSimd.Multiply(Load8(ref Unsafe.Add(ref from, 4 * step)), t4);
            rest = AdvSimd.MultiplyAdd(rest, Load8(ref Unsafe.Add(ref from, 5 * step)), t5);
            rest = AdvSimd.MultiplyAdd(rest, Load8(ref Unsafe.Add(ref from, 6 * step)), t6);
            rest = AdvSimd.MultiplyAdd(rest, Load8(ref Unsafe.Add(ref from, 7 * step)), t7);
            Vector64<byte> result = Narrow(sum + rest);
            ref byte to = ref Unsafe.Add(ref destination, (y * destinationStride));
            if (average)
            {
                result = AdvSimd.FusedAddRoundedHalving(result, Vector64.LoadUnsafe(ref to));
            }

            result.StoreUnsafe(ref to);
        }
    }

    /// <param name="width">A multiple of 16.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Arm16(
        ref byte source, int sourceStride, int step, ref byte destination, int destinationStride, int width, int height, ReadOnlySpan<short> taps, bool average)
    {
        Vector128<short> t0 = Vector128.Create(taps[0]), t1 = Vector128.Create(taps[1]), t2 = Vector128.Create(taps[2]), t3 = Vector128.Create(taps[3]);
        Vector128<short> t4 = Vector128.Create(taps[4]), t5 = Vector128.Create(taps[5]), t6 = Vector128.Create(taps[6]), t7 = Vector128.Create(taps[7]);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += 16)
            {
                ref byte from = ref Unsafe.Add(ref source, (y * sourceStride) + x);
                Vector128<byte> s = Vector128.LoadUnsafe(ref from);
                Vector128<short> low = AdvSimd.Multiply(Vector128.WidenLower(s).AsInt16(), t0);
                Vector128<short> high = AdvSimd.Multiply(Vector128.WidenUpper(s).AsInt16(), t0);
                s = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, step));
                low = AdvSimd.MultiplyAdd(low, Vector128.WidenLower(s).AsInt16(), t1);
                high = AdvSimd.MultiplyAdd(high, Vector128.WidenUpper(s).AsInt16(), t1);
                s = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 2 * step));
                low = AdvSimd.MultiplyAdd(low, Vector128.WidenLower(s).AsInt16(), t2);
                high = AdvSimd.MultiplyAdd(high, Vector128.WidenUpper(s).AsInt16(), t2);
                s = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 3 * step));
                low = AdvSimd.MultiplyAdd(low, Vector128.WidenLower(s).AsInt16(), t3);
                high = AdvSimd.MultiplyAdd(high, Vector128.WidenUpper(s).AsInt16(), t3);
                s = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 4 * step));
                low = AdvSimd.MultiplyAdd(low, Vector128.WidenLower(s).AsInt16(), t4);
                high = AdvSimd.MultiplyAdd(high, Vector128.WidenUpper(s).AsInt16(), t4);
                s = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 5 * step));
                low = AdvSimd.MultiplyAdd(low, Vector128.WidenLower(s).AsInt16(), t5);
                high = AdvSimd.MultiplyAdd(high, Vector128.WidenUpper(s).AsInt16(), t5);
                s = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 6 * step));
                low = AdvSimd.MultiplyAdd(low, Vector128.WidenLower(s).AsInt16(), t6);
                high = AdvSimd.MultiplyAdd(high, Vector128.WidenUpper(s).AsInt16(), t6);
                s = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 7 * step));
                low = AdvSimd.MultiplyAdd(low, Vector128.WidenLower(s).AsInt16(), t7);
                high = AdvSimd.MultiplyAdd(high, Vector128.WidenUpper(s).AsInt16(), t7);
                Vector128<byte> result = Vector128.Create(Narrow(low), Narrow(high));
                ref byte to = ref Unsafe.Add(ref destination, (y * destinationStride) + x);
                if (average)
                {
                    result = AdvSimd.FusedAddRoundedHalving(result, Vector128.LoadUnsafe(ref to));
                }

                result.StoreUnsafe(ref to);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector64<byte> Narrow(Vector128<short> sum) => AdvSimd.ExtractNarrowingSaturateUnsignedLower(
        Vector128.ShiftRightLogical(sum + Vector128.Create(Offset), 7) - Vector128.Create((short)Bias));
}
