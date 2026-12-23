using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using RecursiveAI.OneVideo.Av1.Kernels;

namespace RecursiveAI.OneVideo.Av1.PostFilter;

// The vector forms of the two filters. They read the same widened block as the scalar ones and write whole vectors to
// scratch memory, from which the block's own width is stored.
internal static partial class LoopRestoration
{
    // Rows of the Wiener filter's intermediate and output, and of the self guided filter's arrays of sums.
    private const int Wide = 80;

    /// <summary>The Wiener filter (sections 7.17.4 and 7.17.5) of a block of up to 64 by 64.</summary>
    [SkipLocalsInit, MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void WienerVector<T>(
        in LoopRestorationUnit unit, ReadOnlySpan<ushort> source, PlaneView<T> output, int x0, int y0, int w, int h, int bitDepth,
        int bits)
        where T : unmanaged
    {
        // Seven taps and a zero.
        Span<short> taps = stackalloc short[16];
        Taps(unit.Horizontal, taps[..8]);
        Taps(unit.Vertical, taps[8..]);

        int offset = 1 << (bitDepth + FilterBits - InterRound0 - 1);
        int limit = (1 << (bitDepth + 1 + FilterBits - InterRound0)) - 1;
        int stride = Av1InterKernels.PredictionStride(w);

        // One row more than is used: the eighth, zero, tap reads it.
        Span<short> intermediate = stackalloc short[Wide * (BlockSize + 8)];
        Span<short> filtered = stackalloc short[Wide * BlockSize];
        ref ushort from = ref MemoryMarshal.GetReference(source[..(((h + 5) * SourceStride) + stride + 7)]);
        Av1InterKernels.Convolve(
            ref from, SourceStride, 1, ref intermediate[0], stride, stride, h + 6, ref taps[0], InterRound0, 1 << (InterRound0 - 1), bits);

        Vector128<short> low = Vector128.Create((short)-offset);
        Vector128<short> high = Vector128.Create((short)(limit - offset));
        for (int i = 0; i < (h + 6) * stride; i += 8)
        {
            Vector128<short> value = Vector128.LoadUnsafe(ref intermediate[0], (nuint)i);
            Vector128.Min(Vector128.Max(value, low), high).StoreUnsafe(ref intermediate[0], (nuint)i);
        }

        // The row the eighth tap reads holds anything; it is multiplied by zero.
        intermediate.Slice((h + 6) * stride, stride).Clear();
        Av1InterKernels.Convolve(
            ref Unsafe.As<short, ushort>(ref intermediate[0]), stride, stride, ref filtered[0], stride, stride, h, ref taps[8],
            InterRound1, 1 << (InterRound1 - 1), bits);
        Store(filtered, stride, output, x0, y0, w, h, (1 << bitDepth) - 1);
    }

    private static void Taps((sbyte C0, sbyte C1, sbyte C2) coefficients, Span<short> taps)
    {
        taps[0] = taps[6] = coefficients.C0;
        taps[1] = taps[5] = coefficients.C1;
        taps[2] = taps[4] = coefficients.C2;
        taps[3] = (short)(128 - (2 * (coefficients.C0 + coefficients.C1 + coefficients.C2)));
        taps[7] = 0;
    }

    // Clips rows of 16 bit results and writes the first w of each.
    private static void Store<T>(Span<short> rows, int stride, PlaneView<T> output, int x0, int y0, int w, int h, int max)
        where T : unmanaged
    {
        Vector128<short> high = Vector128.Create((short)max);
        Span<byte> bytes = stackalloc byte[Wide];
        for (int r = 0; r < h; r++)
        {
            Span<short> row = rows.Slice(r * stride, stride);
            for (int i = 0; i < stride; i += 8)
            {
                Vector128<short> value = Vector128.LoadUnsafe(ref row[0], (nuint)i);
                value = Vector128.Min(Vector128.Max(value, Vector128<short>.Zero), high);
                value.StoreUnsafe(ref row[0], (nuint)i);
                if (Unsafe.SizeOf<T>() == 1)
                {
                    ulong narrow = Vector128.Narrow(value.AsUInt16(), value.AsUInt16()).AsUInt64().ToScalar();
                    Unsafe.WriteUnaligned(ref bytes[i], narrow);
                }
            }

            Span<byte> to = MemoryMarshal.AsBytes(output.Row(y0 + r).Slice(x0, w));
            (Unsafe.SizeOf<T>() == 1 ? bytes[..w] : MemoryMarshal.AsBytes(row[..w])).CopyTo(to);
        }
    }

    /// <summary>The self guided filter (sections 7.17.2 and 7.17.3) of a block of up to 64 by 64.</summary>
    [SkipLocalsInit, MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void SelfGuidedVector<T>(
        in LoopRestorationUnit unit, ReadOnlySpan<ushort> source, PlaneView<T> output, int x0, int y0, int w, int h, int bitDepth)
        where T : unmanaged
    {
        int set = unit.SgrSet;
        if (set >= 16)
        {
            throw new ArgumentException("LrSgrSet is out of range.", nameof(unit));
        }

        // The block with its three samples around, as ints. Columns past those are never used in a result.
        Span<int> samples = stackalloc int[Wide * (BlockSize + 6)];
        for (int i = 0; i < h + 6; i++)
        {
            ReadOnlySpan<ushort> line = source.Slice(i * SourceStride, w + 6);
            Span<int> to = samples.Slice(i * Wide, Wide);
            to.Clear();
            int j = 0;
            for (; j <= line.Length - 8; j += 8)
            {
                Vector128<ushort> value = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(line), (nuint)j);
                Vector128.WidenLower(value).AsInt32().StoreUnsafe(ref to[0], (nuint)j);
                Vector128.WidenUpper(value).AsInt32().StoreUnsafe(ref to[0], (nuint)(j + 4));
            }

            for (; j < line.Length; j++)
            {
                to[j] = line[j];
            }
        }

        Span<int> flt0 = stackalloc int[BlockSize * BlockSize];
        Span<int> flt1 = stackalloc int[BlockSize * BlockSize];
        Span<int> a = stackalloc int[Wide * (BlockSize + 2)];
        Span<int> b = stackalloc int[Wide * (BlockSize + 2)];
        BoxFilterVector(samples, a, b, flt0, w, h, set, 0, bitDepth);
        BoxFilterVector(samples, a, b, flt1, w, h, set, 1, bitDepth);

        int w0 = unit.SgrXqd0;
        int w1 = unit.SgrXqd1;
        int w2 = (1 << SgrProjPrjBits) - w0 - w1;
        int r0 = SgrParams[(set * 4) + 0];
        int r1 = SgrParams[(set * 4) + 2];
        Span<short> results = stackalloc short[Wide * BlockSize];
        int stride = Av1InterKernels.PredictionStride(w);
        Vector128<int> weight0 = Vector128.Create(w0), weight1 = Vector128.Create(w1), weight2 = Vector128.Create(w2);
        Vector128<int> round = Vector128.Create(1 << (SgrProjRstBits + SgrProjPrjBits - 1));
        Vector128<int> least = Vector128.Create((int)short.MinValue), most = Vector128.Create((int)short.MaxValue);
        for (int i = 0; i < h; i++)
        {
            for (int j = 0; j < stride; j += 4)
            {
                // The block's own samples are UpscaledCdefFrame: they are inside the stripe.
                Vector128<int> u = Vector128.LoadUnsafe(ref samples[((i + Pad) * Wide) + j + Pad]) << SgrProjRstBits;
                Vector128<int> v = weight1 * u;
                v += weight0 * (r0 != 0 ? Vector128.LoadUnsafe(ref flt0[(i * BlockSize) + j]) : u);
                v += weight2 * (r1 != 0 ? Vector128.LoadUnsafe(ref flt1[(i * BlockSize) + j]) : u);
                v = (v + round) >> (SgrProjRstBits + SgrProjPrjBits);
                v = Vector128.Min(Vector128.Max(v, least), most);
                Vector128.Narrow(v, v).GetLower().StoreUnsafe(ref results[(i * stride) + j]);
            }
        }

        Store(results, stride, output, x0, y0, w, h, (1 << bitDepth) - 1);
    }

    // The box filter process, with the sums over a window kept by column as the window moves down.
    [SkipLocalsInit, MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BoxFilterVector(
        Span<int> samples, Span<int> arrayA, Span<int> arrayB, Span<int> filtered, int w, int h, int set, int pass, int bitDepth)
    {
        int r = SgrParams[(set * 4) + (pass * 2)];
        if (r == 0)
        {
            return;
        }

        int eps = SgrParams[(set * 4) + (pass * 2) + 1];
        int n = ((2 * r) + 1) * ((2 * r) + 1);
        int n2e = n * n * eps;
        int s = ((1 << SgrProjMtableBits) + (n2e / 2)) / n2e;
        int oneOverN = ((1 << SgrProjRecipBits) + (n / 2)) / n;
        int lanes = Vector<int>.Count;
        Span<int> sums = stackalloc int[2 * (Wide + 16)];
        Span<int> columnSum = sums[..(Wide + 16)];
        Span<int> columnSquares = sums[(Wide + 16)..];
        sums.Clear();
        ref int first = ref MemoryMarshal.GetReference(samples);
        ref int sum = ref MemoryMarshal.GetReference(columnSum);
        ref int squares = ref MemoryMarshal.GetReference(columnSquares);
        for (int dy = -r; dy <= r; dy++)
        {
            for (int j = 0; j < Wide; j += lanes)
            {
                Vector<int> c = Vector.LoadUnsafe(ref first, (nuint)(((dy - 1 + Pad) * Wide) + j));
                (Vector.LoadUnsafe(ref sum, (nuint)j) + c).StoreUnsafe(ref sum, (nuint)j);
                (Vector.LoadUnsafe(ref squares, (nuint)j) + (c * c)).StoreUnsafe(ref squares, (nuint)j);
            }
        }

        Vector<int> countN = new(n), strength = new(s), reciprocal = new(oneOverN);
        Vector<int> one = Vector<int>.One, limit = new(255), whole = new(1 << SgrProjSgrBits);
        int squareShift = 2 * (bitDepth - 8), sumShift = bitDepth - 8;
        Vector<int> squareRound = new(squareShift == 0 ? 0 : 1 << (squareShift - 1));
        Vector<int> sumRound = new(sumShift == 0 ? 0 : 1 << (sumShift - 1));
        for (int i = -1; i < h + 1; i++)
        {
            int row = (i + 1) * Wide;
            for (int j = 0; j < w + 2; j += lanes)
            {
                // The window of column j - 1 starts at the block's column j - 1 - r, which is sample column j + 2 - r.
                nuint at = (nuint)(j - 1 + Pad - r);
                Vector<int> b = Vector.LoadUnsafe(ref sum, at), a = Vector.LoadUnsafe(ref squares, at);
                for (int dx = 1; dx <= 2 * r; dx++)
                {
                    b += Vector.LoadUnsafe(ref sum, at + (nuint)dx);
                    a += Vector.LoadUnsafe(ref squares, at + (nuint)dx);
                }

                Vector<int> scaled = Vector.ShiftRightArithmetic(a + squareRound, squareShift);
                Vector<int> d = Vector.ShiftRightArithmetic(b + sumRound, sumShift);
                Vector<int> p = Vector.Max(Vector<int>.Zero, (scaled * countN) - (d * d));

                // p * s can pass 31 bits, not 32.
                Vector<int> z = Vector.AsVectorInt32(Vector.ShiftRightLogical(
                    Vector.AsVectorUInt32((p * strength) + new Vector<int>(1 << (SgrProjMtableBits - 1))), SgrProjMtableBits));
                z = Vector.Min(z, limit);

                // ((z << 8) + z / 2) / (z + 1): both are exact as floats, and so is the whole part of their quotient.
                Vector<int> quotient = Vector.ConvertToInt32(
                    Vector.ConvertToSingle((z << SgrProjSgrBits) + Vector.ShiftRightArithmetic(z, 1)) / Vector.ConvertToSingle(z + one));
                Vector<int> a2 = Vector.ConditionalSelect(Vector.Equals(z, limit), whole, quotient);
                a2 = Vector.ConditionalSelect(Vector.Equals(z, Vector<int>.Zero), one, a2);
                Vector<int> b2 = ((whole - a2) * b * reciprocal) + new Vector<int>(1 << (SgrProjRecipBits - 1));
                a2.StoreUnsafe(ref arrayA[row + j]);
                Vector.ShiftRightArithmetic(b2, SgrProjRecipBits).StoreUnsafe(ref arrayB[row + j]);
            }

            if (i < h)
            {
                int enter = (i + r + 1 + Pad) * Wide;
                int leave = (i - r + Pad) * Wide;
                for (int j = 0; j < Wide; j += lanes)
                {
                    Vector<int> add = Vector.LoadUnsafe(ref first, (nuint)(enter + j));
                    Vector<int> drop = Vector.LoadUnsafe(ref first, (nuint)(leave + j));
                    (Vector.LoadUnsafe(ref sum, (nuint)j) + add - drop).StoreUnsafe(ref sum, (nuint)j);
                    (Vector.LoadUnsafe(ref squares, (nuint)j) + (add * add) - (drop * drop)).StoreUnsafe(ref squares, (nuint)j);
                }
            }
        }

        // The weighted 3x3 sums: the first pass has weights only in the rows above and below an even row, and only in the row
        // itself for an odd one.
        ref int fa = ref MemoryMarshal.GetReference(arrayA);
        ref int fb = ref MemoryMarshal.GetReference(arrayB);
        for (int i = 0; i < h; i++)
        {
            bool odd = (i & 1) != 0;
            int shift = SgrProjSgrBits + (pass == 0 && odd ? 4 : 5) - SgrProjRstBits;
            Vector<int> round = new(1 << (shift - 1));
            for (int j = 0; j < w; j += lanes)
            {
                nuint at = (nuint)(((i + 1) * Wide) + j + 1);
                Vector<int> a, b;
                if (pass != 0)
                {
                    a = (Cross(ref fa, at) * new Vector<int>(4)) + (Corners(ref fa, at) * new Vector<int>(3));
                    b = (Cross(ref fb, at) * new Vector<int>(4)) + (Corners(ref fb, at) * new Vector<int>(3));
                }
                else if (!odd)
                {
                    a = Three(ref fa, at - Wide) + Three(ref fa, at + Wide);
                    b = Three(ref fb, at - Wide) + Three(ref fb, at + Wide);
                }
                else
                {
                    a = Three(ref fa, at);
                    b = Three(ref fb, at);
                }

                Vector<int> u = Vector.LoadUnsafe(ref first, (nuint)(((i + Pad) * Wide) + j + Pad));
                Vector.ShiftRightArithmetic((a * u) + b + round, shift).StoreUnsafe(ref filtered[(i * BlockSize) + j]);
            }
        }
    }

    // 5, 6, 5 along a row.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<int> Three(ref int array, nuint at) =>
        ((Vector.LoadUnsafe(ref array, at - 1) + Vector.LoadUnsafe(ref array, at + 1)) * new Vector<int>(5))
        + (Vector.LoadUnsafe(ref array, at) * new Vector<int>(6));

    // The middle and its four neighbours, and the four diagonal ones.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<int> Cross(ref int array, nuint at) =>
        Vector.LoadUnsafe(ref array, at) + Vector.LoadUnsafe(ref array, at - 1) + Vector.LoadUnsafe(ref array, at + 1)
        + Vector.LoadUnsafe(ref array, at - Wide) + Vector.LoadUnsafe(ref array, at + Wide);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<int> Corners(ref int array, nuint at) =>
        Vector.LoadUnsafe(ref array, at - Wide - 1) + Vector.LoadUnsafe(ref array, at - Wide + 1)
        + Vector.LoadUnsafe(ref array, at + Wide - 1) + Vector.LoadUnsafe(ref array, at + Wide + 1);
}
