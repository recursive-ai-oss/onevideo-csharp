using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using RecursiveAI.OneVideo.Av1.Kernels;

namespace RecursiveAI.OneVideo.Av1.PostFilter;

// Vector forms of the upscaling filter. Each output has its own position and phase, so the vectors run along the taps: a
// multiply and add of 8 samples by 8 taps for each output, then sums across to one 32-bit lane each.
internal static partial class SuperresUpscaler
{
    // Outputs from x up to end, four at a time; returns where it stopped. start is the position of output 0.
    private static int Upscale128<T>(ReadOnlySpan<T> source, Span<T> destination, int x, int end, int start, int step, int max)
        where T : unmanaged
    {
        ref T s = ref MemoryMarshal.GetReference(source);
        ref T d = ref MemoryMarshal.GetReference(destination[..end]);
        ref short filters = ref MemoryMarshal.GetArrayDataReference(UpscaleFilter);
        Vector128<int> round = Vector128.Create(1 << (FilterBits - 1)), high = Vector128.Create(max);
        for (; x + 4 <= end; x += 4)
        {
            int at = start + (x * step);
            Vector128<int> a = Taps(ref s, ref filters, at, source.Length);
            Vector128<int> b = Taps(ref s, ref filters, at + step, source.Length);
            Vector128<int> c = Taps(ref s, ref filters, at + (2 * step), source.Length);
            Vector128<int> e = Taps(ref s, ref filters, at + (3 * step), source.Length);
            Vector128<int> sum;
            if (Ssse3.IsSupported)
            {
                sum = Ssse3.HorizontalAdd(Ssse3.HorizontalAdd(a, b), Ssse3.HorizontalAdd(c, e));
            }
            else if (AdvSimd.Arm64.IsSupported)
            {
                sum = AdvSimd.Arm64.AddPairwise(AdvSimd.Arm64.AddPairwise(a, b), AdvSimd.Arm64.AddPairwise(c, e));
            }
            else
            {
                sum = Vector128.Create(Vector128.Sum(a), Vector128.Sum(b), Vector128.Sum(c), Vector128.Sum(e));
            }

            sum = Vector128.Min(Vector128.Max((sum + round) >> FilterBits, Vector128<int>.Zero), high);
            Av1IntLanes128.Store(new Av1IntLanes128(sum), ref Unsafe.Add(ref d, x));
        }

        return x;
    }

    // Eight at a time, outputs n and n + 4 sharing a register so that the sums across come out in order.
    private static int Upscale256<T>(ReadOnlySpan<T> source, Span<T> destination, int x, int end, int start, int step, int max)
        where T : unmanaged
    {
        if (!Avx2.IsSupported)
        {
            return Upscale128(source, destination, x, end, start, step, max);
        }

        ref T s = ref MemoryMarshal.GetReference(source);
        ref T d = ref MemoryMarshal.GetReference(destination[..end]);
        ref short filters = ref MemoryMarshal.GetArrayDataReference(UpscaleFilter);
        Vector256<int> round = Vector256.Create(1 << (FilterBits - 1)), high = Vector256.Create(max);
        int length = source.Length;
        for (; x + 8 <= end; x += 8)
        {
            int at = start + (x * step);
            Vector256<int> a = TapsPair(ref s, ref filters, at, at + (4 * step), length);
            Vector256<int> b = TapsPair(ref s, ref filters, at + step, at + (5 * step), length);
            Vector256<int> c = TapsPair(ref s, ref filters, at + (2 * step), at + (6 * step), length);
            Vector256<int> e = TapsPair(ref s, ref filters, at + (3 * step), at + (7 * step), length);
            Vector256<int> sum = Avx2.HorizontalAdd(Avx2.HorizontalAdd(a, b), Avx2.HorizontalAdd(c, e));
            sum = Vector256.Min(Vector256.Max((sum + round) >> FilterBits, Vector256<int>.Zero), high);
            Av1IntLanes256.Store(new Av1IntLanes256(sum), ref Unsafe.Add(ref d, x));
        }

        return Upscale128(source, destination, x, end, start, step, max);
    }

    /// <summary>The 8 samples from column, widened to 16 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Samples<T>(ref T source, int column, int length)
        where T : unmanaged
    {
        // The caller's range of outputs keeps every tap inside the row.
        System.Diagnostics.Debug.Assert(column >= 0 && column + FilterTaps <= length, "a tap outside the row");
        ref byte first = ref Unsafe.As<T, byte>(ref Unsafe.Add(ref source, column));
        return Unsafe.SizeOf<T>() == 1
            ? Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref first)).AsByte()).AsInt16()
            : Vector128.LoadUnsafe(ref first).AsInt16();
    }

    // The products of one output's taps, added in pairs. position is as in the specification, before the taps' offset.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Taps<T>(ref T source, ref short filters, int position, int length)
        where T : unmanaged
    {
        Vector128<short> samples = Samples(ref source, (position >> ScaleBits) - FilterOffset, length);
        Vector128<short> taps = Vector128.LoadUnsafe(ref filters, (nuint)(((position & ScaleMask) >> ExtraBits) * FilterTaps));
        return Av1Lanes128.Madd(new Av1Lanes128(samples), new Av1Lanes128(taps)).Value.AsInt32();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> TapsPair<T>(ref T source, ref short filters, int low, int high, int length)
        where T : unmanaged
    {
        Vector256<short> samples = Vector256.Create(
            Samples(ref source, (low >> ScaleBits) - FilterOffset, length), Samples(ref source, (high >> ScaleBits) - FilterOffset, length));
        Vector256<short> taps = Vector256.Create(
            Vector128.LoadUnsafe(ref filters, (nuint)(((low & ScaleMask) >> ExtraBits) * FilterTaps)),
            Vector128.LoadUnsafe(ref filters, (nuint)(((high & ScaleMask) >> ExtraBits) * FilterTaps)));
        return Avx2.MultiplyAddAdjacent(samples, taps);
    }
}
