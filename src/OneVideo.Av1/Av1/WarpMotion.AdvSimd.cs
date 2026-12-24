using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using RecursiveAI.OneVideo.Av1.Kernels;
using T = RecursiveAI.OneVideo.Av1.Av1Tables;

namespace RecursiveAI.OneVideo.Av1;

// The two passes for Arm. The filters of a row are turned so that a vector holds one tap of all eight outputs, and each tap
// is one multiply-and-accumulate: for bytes in 16 bits, exact as unsigned with an offset, else widening into 32.
internal static partial class WarpMotion
{
    // The warp filters as bytes, 8 to a filter.
    private static readonly sbyte[] NarrowFilters = NarrowedFilters();

    private static sbyte[] NarrowedFilters()
    {
        ReadOnlySpan<short> filters = T.WarpedFilters;
        sbyte[] narrow = new sbyte[filters.Length];
        for (int i = 0; i < narrow.Length; i++)
        {
            narrow[i] = (sbyte)filters[i];
        }

        return narrow;
    }

    // Tap n of the eight outputs of a row.
    private struct Turned
    {
        public Vector128<short> T0, T1, T2, T3, T4, T5, T6, T7;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Filter8(ref sbyte table, int position) =>
        Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(
            ref Unsafe.As<sbyte, byte>(ref Unsafe.Add(ref table, (nint)(position >> 10) * 8)))).AsByte();

    // The taps for outputs at `position` and each `step` further on.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Turn(ref sbyte table, int position, int step, out Turned taps)
    {
        if (step == 0)
        {
            Vector128<short> f = AdvSimd.SignExtendWideningLower(Filter8(ref table, position).AsSByte().GetLower());
            taps.T0 = AdvSimd.DuplicateSelectedScalarToVector128(f, 0);
            taps.T1 = AdvSimd.DuplicateSelectedScalarToVector128(f, 1);
            taps.T2 = AdvSimd.DuplicateSelectedScalarToVector128(f, 2);
            taps.T3 = AdvSimd.DuplicateSelectedScalarToVector128(f, 3);
            taps.T4 = AdvSimd.DuplicateSelectedScalarToVector128(f, 4);
            taps.T5 = AdvSimd.DuplicateSelectedScalarToVector128(f, 5);
            taps.T6 = AdvSimd.DuplicateSelectedScalarToVector128(f, 6);
            taps.T7 = AdvSimd.DuplicateSelectedScalarToVector128(f, 7);
            return;
        }

        Vector128<short> a = AdvSimd.Arm64.ZipLow(Filter8(ref table, position), Filter8(ref table, position + (1 * step))).AsInt16();
        Vector128<short> b = AdvSimd.Arm64.ZipLow(Filter8(ref table, position + (2 * step)), Filter8(ref table, position + (3 * step))).AsInt16();
        Vector128<short> c = AdvSimd.Arm64.ZipLow(Filter8(ref table, position + (4 * step)), Filter8(ref table, position + (5 * step))).AsInt16();
        Vector128<short> d = AdvSimd.Arm64.ZipLow(Filter8(ref table, position + (6 * step)), Filter8(ref table, position + (7 * step))).AsInt16();
        Vector128<int> e = AdvSimd.Arm64.ZipLow(a, b).AsInt32(), f4 = AdvSimd.Arm64.ZipHigh(a, b).AsInt32();
        Vector128<int> g = AdvSimd.Arm64.ZipLow(c, d).AsInt32(), h = AdvSimd.Arm64.ZipHigh(c, d).AsInt32();
        Vector128<sbyte> p0 = AdvSimd.Arm64.ZipLow(e, g).AsSByte();
        Vector128<sbyte> p1 = AdvSimd.Arm64.ZipHigh(e, g).AsSByte();
        Vector128<sbyte> p2 = AdvSimd.Arm64.ZipLow(f4, h).AsSByte();
        Vector128<sbyte> p3 = AdvSimd.Arm64.ZipHigh(f4, h).AsSByte();
        taps.T0 = AdvSimd.SignExtendWideningLower(p0.GetLower());
        taps.T1 = AdvSimd.SignExtendWideningUpper(p0);
        taps.T2 = AdvSimd.SignExtendWideningLower(p1.GetLower());
        taps.T3 = AdvSimd.SignExtendWideningUpper(p1);
        taps.T4 = AdvSimd.SignExtendWideningLower(p2.GetLower());
        taps.T5 = AdvSimd.SignExtendWideningUpper(p2);
        taps.T6 = AdvSimd.SignExtendWideningLower(p3.GetLower());
        taps.T7 = AdvSimd.SignExtendWideningUpper(p3);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void AcrossAdvSimd<TPixel>(ref byte window, nint rowBytes, int sx, int alpha, int beta, ref short mid)
        where TPixel : unmanaged
    {
        const int round0 = Av1InterKernels.Round0;
        ref sbyte table = ref MemoryMarshal.GetArrayDataReference(NarrowFilters);
        Vector128<short> offset = Vector128.Create((short)((1 << 14) + (1 << (round0 - 1))));
        Vector128<ushort> back = Vector128.Create((ushort)(1 << (14 - round0)));
        Turned t = default;
        if (beta == 0)
        {
            Turn(ref table, sx, alpha, out t);
        }

        for (int row = 0; row < 15; row++)
        {
            if (beta != 0)
            {
                Turn(ref table, sx + (row * beta), alpha, out t);
            }

            ref byte from = ref Unsafe.Add(ref window, row * rowBytes);
            Vector128<short> result;
            if (Unsafe.SizeOf<TPixel>() == 1)
            {
                Vector128<short> sum = offset;
                sum = AdvSimd.MultiplyAdd(sum, AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref from)).AsInt16(), t.T0);
                sum = AdvSimd.MultiplyAdd(sum, AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref Unsafe.Add(ref from, 1))).AsInt16(), t.T1);
                sum = AdvSimd.MultiplyAdd(sum, AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref Unsafe.Add(ref from, 2))).AsInt16(), t.T2);
                sum = AdvSimd.MultiplyAdd(sum, AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref Unsafe.Add(ref from, 3))).AsInt16(), t.T3);
                sum = AdvSimd.MultiplyAdd(sum, AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref Unsafe.Add(ref from, 4))).AsInt16(), t.T4);
                sum = AdvSimd.MultiplyAdd(sum, AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref Unsafe.Add(ref from, 5))).AsInt16(), t.T5);
                sum = AdvSimd.MultiplyAdd(sum, AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref Unsafe.Add(ref from, 6))).AsInt16(), t.T6);
                sum = AdvSimd.MultiplyAdd(sum, AdvSimd.ZeroExtendWideningLower(Vector64.LoadUnsafe(ref Unsafe.Add(ref from, 7))).AsInt16(), t.T7);
                result = (Vector128.ShiftRightLogical(sum.AsUInt16(), round0) - back).AsInt16();
            }
            else
            {
                Vector128<int> low = Vector128.Create(1 << (round0 - 1)), high = low;
                MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref from).AsInt16(), t.T0);
                MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 2)).AsInt16(), t.T1);
                MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 4)).AsInt16(), t.T2);
                MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 6)).AsInt16(), t.T3);
                MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 8)).AsInt16(), t.T4);
                MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 10)).AsInt16(), t.T5);
                MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 12)).AsInt16(), t.T6);
                MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 14)).AsInt16(), t.T7);
                result = AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(low >> round0), high >> round0);
            }

            result.StoreUnsafe(ref Unsafe.Add(ref mid, row * 8));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void DownAdvSimd(ref short mid, int sy, int gamma, int delta, int round1, int bias, ref short pred, int predStride)
    {
        ref sbyte table = ref MemoryMarshal.GetArrayDataReference(NarrowFilters);
        Vector128<int> add = Vector128.Create((1 << (round1 - 1)) - (bias << round1));
        Turned t = default;
        if (delta == 0)
        {
            Turn(ref table, sy, gamma, out t);
        }

        for (int row = 0; row < 8; row++)
        {
            if (delta != 0)
            {
                Turn(ref table, sy + (row * delta), gamma, out t);
            }

            ref short from = ref Unsafe.Add(ref mid, row * 8);
            Vector128<int> low = add, high = add;
            MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref from), t.T0);
            MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 8)), t.T1);
            MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 16)), t.T2);
            MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 24)), t.T3);
            MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 32)), t.T4);
            MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 40)), t.T5);
            MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 48)), t.T6);
            MultiplyAccumulate(ref low, ref high, Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 56)), t.T7);
            AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(low >> round1), high >> round1)
                .StoreUnsafe(ref Unsafe.Add(ref pred, row * predStride));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MultiplyAccumulate(ref Vector128<int> low, ref Vector128<int> high, Vector128<short> samples, Vector128<short> tap)
    {
        low = AdvSimd.MultiplyWideningLowerAndAdd(low, samples.GetLower(), tap.GetLower());
        high = AdvSimd.MultiplyWideningUpperAndAdd(high, samples, tap);
    }
}
