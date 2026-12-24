using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace RecursiveAI.OneVideo.Vp9;

/// <content>
/// The x86 forms. A multiply-add of bytes (PMADDUBSW) applies two taps at once; no two neighbouring taps of the
/// specification's fractional filters can saturate it, and the four results are then added with wrapping.
/// </content>
internal static partial class Vp9InterKernels
{
    // Where the byte pairs of the taps 2k and 2k + 1 lie, for 8 outputs, in the samples 0..7 followed by 7..14.
    private static Vector128<byte> Pairs8A => Vector128.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 9);

    private static Vector128<byte> Pairs8B => Vector128.Create((byte)2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 9, 9, 10, 10, 11);

    private static Vector128<byte> Pairs8C => Vector128.Create((byte)4, 5, 5, 6, 6, 7, 7, 9, 9, 10, 10, 11, 11, 12, 12, 13);

    private static Vector128<byte> Pairs8D => Vector128.Create((byte)6, 7, 7, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13, 14, 14, 15);

    // The same for 4 outputs and two pairs of taps in one vector, in the samples 0..7 followed by 3..10.
    private static Vector128<byte> Pairs4A => Vector128.Create((byte)0, 1, 1, 2, 2, 3, 3, 4, 2, 3, 3, 4, 4, 5, 5, 6);

    private static Vector128<byte> Pairs4B => Vector128.Create((byte)4, 5, 5, 6, 6, 7, 7, 13, 6, 7, 7, 13, 13, 14, 14, 15);

    // Eight even outputs followed by eight odd ones, back into their order.
    private static Vector128<byte> Interleave => Vector128.Create((byte)0, 8, 1, 9, 2, 10, 3, 11, 4, 12, 5, 13, 6, 14, 7, 15);

    private static void FilterX86(
        ref byte source, int sourceStride, int step, ref byte destination, int destinationStride, int width, int height, ReadOnlySpan<short> taps, bool average)
    {
        short k0 = Pair(taps[0], taps[1]), k1 = Pair(taps[2], taps[3]), k2 = Pair(taps[4], taps[5]), k3 = Pair(taps[6], taps[7]);
        bool horizontal = step == 1;
        if (width >= 64 && Avx512BW.IsSupported && Vector512.IsHardwareAccelerated)
        {
            if (horizontal)
            {
                Across512(ref source, sourceStride, ref destination, destinationStride, width, height, k0, k1, k2, k3, average);
            }
            else
            {
                Down512(ref source, sourceStride, step, ref destination, destinationStride, width, height, k0, k1, k2, k3, average);
            }
        }
        else if (width >= 32 && Avx2.IsSupported)
        {
            if (horizontal)
            {
                Across256(ref source, sourceStride, ref destination, destinationStride, width, height, k0, k1, k2, k3, average);
            }
            else
            {
                Down256(ref source, sourceStride, step, ref destination, destinationStride, width, height, k0, k1, k2, k3, average);
            }
        }
        else if (width >= 16)
        {
            if (horizontal)
            {
                Across128(ref source, sourceStride, ref destination, destinationStride, width, height, k0, k1, k2, k3, average);
            }
            else
            {
                Down128(ref source, sourceStride, step, ref destination, destinationStride, width, height, k0, k1, k2, k3, average);
            }
        }
        else if (!horizontal)
        {
            if (width == 8)
            {
                Down8(ref source, step, ref destination, destinationStride, height, k0, k1, k2, k3, average);
            }
            else
            {
                Down4(ref source, step, ref destination, destinationStride, height, k0, k1, k2, k3, average);
            }
        }
        else if (width == 8)
        {
            Across8(ref source, sourceStride, ref destination, destinationStride, height, k0, k1, k2, k3, average);
        }
        else
        {
            Across4(ref source, sourceStride, ref destination, destinationStride, height, k0, k1, k2, k3, average);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Across4(
        ref byte source, int sourceStride, ref byte destination, int destinationStride, int height, short k0, short k1, short k2, short k3, bool average)
    {
        // Two pairs of taps to a vector: the first four lanes hold one, the last four the other.
        Vector128<sbyte> ka = Sse2.UnpackLow(Vector128.Create(k0).AsInt64(), Vector128.Create(k1).AsInt64()).AsSByte();
        Vector128<sbyte> kb = Sse2.UnpackLow(Vector128.Create(k2).AsInt64(), Vector128.Create(k3).AsInt64()).AsSByte();
        Vector128<byte> pairsA = Pairs4A, pairsB = Pairs4B;
        int y = 0;
        if (Avx2.IsSupported)
        {
            // Two rows at a time, one in each half.
            Vector256<sbyte> wa = Vector256.Create(ka, ka), wb = Vector256.Create(kb, kb);
            Vector256<byte> a = Vector256.Create(pairsA, pairsA), b = Vector256.Create(pairsB, pairsB);
            for (; y + 1 < height; y += 2)
            {
                ref byte first = ref Unsafe.Add(ref source, y * sourceStride);
                ref byte second = ref Unsafe.Add(ref first, sourceStride);
                Vector256<byte> samples = Vector256.Create(Join(ref first, 3), Join(ref second, 3));
                Vector256<short> sum = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(samples, a), wa) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(samples, b), wb);
                sum += Avx2.Shuffle(sum.AsInt32(), 0x4E).AsInt16();
                Vector256<short> value = Round(sum);
                Vector256<byte> result = Avx2.PackUnsignedSaturate(value, value);
                ref byte to = ref Unsafe.Add(ref destination, y * destinationStride);
                Store32(result.GetLower(), ref to, average);
                Store32(result.GetUpper(), ref Unsafe.Add(ref to, destinationStride), average);
            }
        }

        for (; y < height; y++)
        {
            Vector128<byte> samples = Join(ref Unsafe.Add(ref source, y * sourceStride), 3);
            Vector128<short> sum = Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(samples, pairsA), ka) + Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(samples, pairsB), kb);
            sum += Sse2.Shuffle(sum.AsInt32(), 0x4E).AsInt16();
            Vector128<short> value = Round(sum);
            Store32(Sse2.PackUnsignedSaturate(value, value), ref Unsafe.Add(ref destination, y * destinationStride), average);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Across8(
        ref byte source, int sourceStride, ref byte destination, int destinationStride, int height, short k0, short k1, short k2, short k3, bool average)
    {
        int y = 0;
        if (Avx2.IsSupported)
        {
            // Two rows at a time, one in each half.
            Vector256<sbyte> w0 = Vector256.Create(k0).AsSByte(), w1 = Vector256.Create(k1).AsSByte();
            Vector256<sbyte> w2 = Vector256.Create(k2).AsSByte(), w3 = Vector256.Create(k3).AsSByte();
            Vector256<byte> a = Vector256.Create(Pairs8A, Pairs8A), b = Vector256.Create(Pairs8B, Pairs8B);
            Vector256<byte> c = Vector256.Create(Pairs8C, Pairs8C), d = Vector256.Create(Pairs8D, Pairs8D);
            for (; y + 1 < height; y += 2)
            {
                ref byte first = ref Unsafe.Add(ref source, y * sourceStride);
                ref byte second = ref Unsafe.Add(ref first, sourceStride);
                Vector256<byte> samples = Vector256.Create(
                    Join(ref first, 7), Join(ref second, 7));
                Vector256<short> sum = Avx2.MultiplyAddAdjacent(Avx2.Shuffle(samples, a), w0) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(samples, b), w1)
                    + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(samples, c), w2) + Avx2.MultiplyAddAdjacent(Avx2.Shuffle(samples, d), w3);
                Vector256<short> value = Round(sum);
                Vector256<byte> result = Avx2.PackUnsignedSaturate(value, value);
                ref byte to = ref Unsafe.Add(ref destination, y * destinationStride);
                Store64(result.GetLower(), ref to, average);
                Store64(result.GetUpper(), ref Unsafe.Add(ref to, destinationStride), average);
            }
        }

        for (; y < height; y++)
        {
            Vector128<byte> samples = Join(ref Unsafe.Add(ref source, y * sourceStride), 7);
            Vector128<short> sum = Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(samples, Pairs8A), Vector128.Create(k0).AsSByte())
                + Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(samples, Pairs8B), Vector128.Create(k1).AsSByte())
                + Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(samples, Pairs8C), Vector128.Create(k2).AsSByte())
                + Ssse3.MultiplyAddAdjacent(Ssse3.Shuffle(samples, Pairs8D), Vector128.Create(k3).AsSByte());
            Vector128<short> value = Round(sum);
            Store64(Sse2.PackUnsignedSaturate(value, value), ref Unsafe.Add(ref destination, y * destinationStride), average);
        }
    }

    // The wide horizontal forms make the even outputs from loads at 0, 2, 4 and 6, and the odd ones from 1, 3, 5 and 7.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Across128(
        ref byte source, int sourceStride, ref byte destination, int destinationStride, int width, int height, short k0, short k1, short k2, short k3, bool average)
    {
        Vector128<sbyte> w0 = Vector128.Create(k0).AsSByte(), w1 = Vector128.Create(k1).AsSByte();
        Vector128<sbyte> w2 = Vector128.Create(k2).AsSByte(), w3 = Vector128.Create(k3).AsSByte();
        Vector128<byte> order = Interleave;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += 16)
            {
                ref byte from = ref Unsafe.Add(ref source, (y * sourceStride) + x);
                Vector128<short> even = Ssse3.MultiplyAddAdjacent(Vector128.LoadUnsafe(ref from), w0)
                    + Ssse3.MultiplyAddAdjacent(Vector128.LoadUnsafe(ref from, 2), w1)
                    + Ssse3.MultiplyAddAdjacent(Vector128.LoadUnsafe(ref from, 4), w2)
                    + Ssse3.MultiplyAddAdjacent(Vector128.LoadUnsafe(ref from, 6), w3);
                Vector128<short> odd = Ssse3.MultiplyAddAdjacent(Vector128.LoadUnsafe(ref from, 1), w0)
                    + Ssse3.MultiplyAddAdjacent(Vector128.LoadUnsafe(ref from, 3), w1)
                    + Ssse3.MultiplyAddAdjacent(Vector128.LoadUnsafe(ref from, 5), w2)
                    + Ssse3.MultiplyAddAdjacent(Vector128.LoadUnsafe(ref from, 7), w3);
                Vector128<byte> result = Ssse3.Shuffle(Sse2.PackUnsignedSaturate(Round(even), Round(odd)), order);
                Store128(result, ref Unsafe.Add(ref destination, (y * destinationStride) + x), average);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Across256(
        ref byte source, int sourceStride, ref byte destination, int destinationStride, int width, int height, short k0, short k1, short k2, short k3, bool average)
    {
        Vector256<sbyte> w0 = Vector256.Create(k0).AsSByte(), w1 = Vector256.Create(k1).AsSByte();
        Vector256<sbyte> w2 = Vector256.Create(k2).AsSByte(), w3 = Vector256.Create(k3).AsSByte();
        Vector256<byte> order = Vector256.Create(Interleave, Interleave);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += 32)
            {
                ref byte from = ref Unsafe.Add(ref source, (y * sourceStride) + x);
                Vector256<short> even = Avx2.MultiplyAddAdjacent(Vector256.LoadUnsafe(ref from), w0)
                    + Avx2.MultiplyAddAdjacent(Vector256.LoadUnsafe(ref from, 2), w1)
                    + Avx2.MultiplyAddAdjacent(Vector256.LoadUnsafe(ref from, 4), w2)
                    + Avx2.MultiplyAddAdjacent(Vector256.LoadUnsafe(ref from, 6), w3);
                Vector256<short> odd = Avx2.MultiplyAddAdjacent(Vector256.LoadUnsafe(ref from, 1), w0)
                    + Avx2.MultiplyAddAdjacent(Vector256.LoadUnsafe(ref from, 3), w1)
                    + Avx2.MultiplyAddAdjacent(Vector256.LoadUnsafe(ref from, 5), w2)
                    + Avx2.MultiplyAddAdjacent(Vector256.LoadUnsafe(ref from, 7), w3);
                Vector256<byte> result = Avx2.Shuffle(Avx2.PackUnsignedSaturate(Round(even), Round(odd)), order);
                Store256(result, ref Unsafe.Add(ref destination, (y * destinationStride) + x), average);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Across512(
        ref byte source, int sourceStride, ref byte destination, int destinationStride, int width, int height, short k0, short k1, short k2, short k3, bool average)
    {
        Vector512<sbyte> w0 = Vector512.Create(k0).AsSByte(), w1 = Vector512.Create(k1).AsSByte();
        Vector512<sbyte> w2 = Vector512.Create(k2).AsSByte(), w3 = Vector512.Create(k3).AsSByte();
        Vector256<byte> half = Vector256.Create(Interleave, Interleave);
        Vector512<byte> order = Vector512.Create(half, half);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += 64)
            {
                ref byte from = ref Unsafe.Add(ref source, (y * sourceStride) + x);
                Vector512<short> even = Avx512BW.MultiplyAddAdjacent(Vector512.LoadUnsafe(ref from), w0)
                    + Avx512BW.MultiplyAddAdjacent(Vector512.LoadUnsafe(ref from, 2), w1)
                    + Avx512BW.MultiplyAddAdjacent(Vector512.LoadUnsafe(ref from, 4), w2)
                    + Avx512BW.MultiplyAddAdjacent(Vector512.LoadUnsafe(ref from, 6), w3);
                Vector512<short> odd = Avx512BW.MultiplyAddAdjacent(Vector512.LoadUnsafe(ref from, 1), w0)
                    + Avx512BW.MultiplyAddAdjacent(Vector512.LoadUnsafe(ref from, 3), w1)
                    + Avx512BW.MultiplyAddAdjacent(Vector512.LoadUnsafe(ref from, 5), w2)
                    + Avx512BW.MultiplyAddAdjacent(Vector512.LoadUnsafe(ref from, 7), w3);
                Vector512<byte> result = Avx512BW.Shuffle(Avx512BW.PackUnsignedSaturate(Round(even), Round(odd)), order);
                Store512(result, ref Unsafe.Add(ref destination, (y * destinationStride) + x), average);
            }
        }
    }

    // The vertical forms interleave neighbouring rows, so that each pair of bytes is what two taps apply to.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Down4(
        ref byte source, int step, ref byte destination, int destinationStride, int height, short k0, short k1, short k2, short k3, bool average)
    {
        Vector128<sbyte> w0 = Vector128.Create(k0).AsSByte(), w1 = Vector128.Create(k1).AsSByte();
        Vector128<sbyte> w2 = Vector128.Create(k2).AsSByte(), w3 = Vector128.Create(k3).AsSByte();

        // The interleaved rows the next even output (a) and odd output (b) start from: each is loaded once.
        Vector128<byte> r0 = Load32(ref source), r1 = Load32(ref Unsafe.Add(ref source, step));
        Vector128<byte> r2 = Load32(ref Unsafe.Add(ref source, 2 * step)), r3 = Load32(ref Unsafe.Add(ref source, 3 * step));
        Vector128<byte> r4 = Load32(ref Unsafe.Add(ref source, 4 * step)), r5 = Load32(ref Unsafe.Add(ref source, 5 * step));
        Vector128<byte> last = Load32(ref Unsafe.Add(ref source, 6 * step));
        Vector128<byte> a0 = Sse2.UnpackLow(r0, r1), a1 = Sse2.UnpackLow(r2, r3), a2 = Sse2.UnpackLow(r4, r5);
        Vector128<byte> b0 = Sse2.UnpackLow(r1, r2), b1 = Sse2.UnpackLow(r3, r4), b2 = Sse2.UnpackLow(r5, last);
        for (int y = 0; y < height; y += 2)
        {
            Vector128<byte> next = Load32(ref Unsafe.Add(ref source, (y + 7) * step));
            Vector128<byte> a3 = Sse2.UnpackLow(last, next);
            Vector128<short> value = Round(Ssse3.MultiplyAddAdjacent(a0, w0) + Ssse3.MultiplyAddAdjacent(a1, w1)
                + Ssse3.MultiplyAddAdjacent(a2, w2) + Ssse3.MultiplyAddAdjacent(a3, w3));
            Store32(Sse2.PackUnsignedSaturate(value, value), ref Unsafe.Add(ref destination, y * destinationStride), average);
            if (y + 1 == height)
            {
                break;
            }

            last = Load32(ref Unsafe.Add(ref source, (y + 8) * step));
            Vector128<byte> b3 = Sse2.UnpackLow(next, last);
            value = Round(Ssse3.MultiplyAddAdjacent(b0, w0) + Ssse3.MultiplyAddAdjacent(b1, w1)
                + Ssse3.MultiplyAddAdjacent(b2, w2) + Ssse3.MultiplyAddAdjacent(b3, w3));
            Store32(Sse2.PackUnsignedSaturate(value, value), ref Unsafe.Add(ref destination, (y + 1) * destinationStride), average);
            (a0, a1, a2) = (a1, a2, a3);
            (b0, b1, b2) = (b1, b2, b3);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Down8(
        ref byte source, int step, ref byte destination, int destinationStride, int height, short k0, short k1, short k2, short k3, bool average)
    {
        Vector128<sbyte> w0 = Vector128.Create(k0).AsSByte(), w1 = Vector128.Create(k1).AsSByte();
        Vector128<sbyte> w2 = Vector128.Create(k2).AsSByte(), w3 = Vector128.Create(k3).AsSByte();

        // The interleaved rows the next even output (a) and odd output (b) start from: each is loaded once.
        Vector128<byte> r0 = Row8(ref source), r1 = Row8(ref Unsafe.Add(ref source, step));
        Vector128<byte> r2 = Row8(ref Unsafe.Add(ref source, 2 * step)), r3 = Row8(ref Unsafe.Add(ref source, 3 * step));
        Vector128<byte> r4 = Row8(ref Unsafe.Add(ref source, 4 * step)), r5 = Row8(ref Unsafe.Add(ref source, 5 * step));
        Vector128<byte> last = Row8(ref Unsafe.Add(ref source, 6 * step));
        Vector128<byte> a0 = Sse2.UnpackLow(r0, r1), a1 = Sse2.UnpackLow(r2, r3), a2 = Sse2.UnpackLow(r4, r5);
        Vector128<byte> b0 = Sse2.UnpackLow(r1, r2), b1 = Sse2.UnpackLow(r3, r4), b2 = Sse2.UnpackLow(r5, last);
        for (int y = 0; y < height; y += 2)
        {
            Vector128<byte> next = Row8(ref Unsafe.Add(ref source, (y + 7) * step));
            Vector128<byte> a3 = Sse2.UnpackLow(last, next);
            Vector128<short> value = Round(Ssse3.MultiplyAddAdjacent(a0, w0) + Ssse3.MultiplyAddAdjacent(a1, w1)
                + Ssse3.MultiplyAddAdjacent(a2, w2) + Ssse3.MultiplyAddAdjacent(a3, w3));
            Store64(Sse2.PackUnsignedSaturate(value, value), ref Unsafe.Add(ref destination, y * destinationStride), average);
            if (y + 1 == height)
            {
                break;
            }

            last = Row8(ref Unsafe.Add(ref source, (y + 8) * step));
            Vector128<byte> b3 = Sse2.UnpackLow(next, last);
            value = Round(Ssse3.MultiplyAddAdjacent(b0, w0) + Ssse3.MultiplyAddAdjacent(b1, w1)
                + Ssse3.MultiplyAddAdjacent(b2, w2) + Ssse3.MultiplyAddAdjacent(b3, w3));
            Store64(Sse2.PackUnsignedSaturate(value, value), ref Unsafe.Add(ref destination, (y + 1) * destinationStride), average);
            (a0, a1, a2) = (a1, a2, a3);
            (b0, b1, b2) = (b1, b2, b3);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Down128(
        ref byte source, int sourceStride, int step, ref byte destination, int destinationStride, int width, int height, short k0, short k1, short k2, short k3, bool average)
    {
        Vector128<sbyte> w0 = Vector128.Create(k0).AsSByte(), w1 = Vector128.Create(k1).AsSByte();
        Vector128<sbyte> w2 = Vector128.Create(k2).AsSByte(), w3 = Vector128.Create(k3).AsSByte();
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += 16)
            {
                ref byte from = ref Unsafe.Add(ref source, (y * sourceStride) + x);
                Vector128<byte> r0 = Vector128.LoadUnsafe(ref from), r1 = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, step));
                Vector128<byte> r2 = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 2 * step)), r3 = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 3 * step));
                Vector128<byte> r4 = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 4 * step)), r5 = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 5 * step));
                Vector128<byte> r6 = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 6 * step)), r7 = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 7 * step));
                Vector128<short> low = Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(r0, r1), w0) + Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(r2, r3), w1)
                    + Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(r4, r5), w2) + Ssse3.MultiplyAddAdjacent(Sse2.UnpackLow(r6, r7), w3);
                Vector128<short> high = Ssse3.MultiplyAddAdjacent(Sse2.UnpackHigh(r0, r1), w0) + Ssse3.MultiplyAddAdjacent(Sse2.UnpackHigh(r2, r3), w1)
                    + Ssse3.MultiplyAddAdjacent(Sse2.UnpackHigh(r4, r5), w2) + Ssse3.MultiplyAddAdjacent(Sse2.UnpackHigh(r6, r7), w3);
                Store128(Sse2.PackUnsignedSaturate(Round(low), Round(high)), ref Unsafe.Add(ref destination, (y * destinationStride) + x), average);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Down256(
        ref byte source, int sourceStride, int step, ref byte destination, int destinationStride, int width, int height, short k0, short k1, short k2, short k3, bool average)
    {
        Vector256<sbyte> w0 = Vector256.Create(k0).AsSByte(), w1 = Vector256.Create(k1).AsSByte();
        Vector256<sbyte> w2 = Vector256.Create(k2).AsSByte(), w3 = Vector256.Create(k3).AsSByte();
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += 32)
            {
                ref byte from = ref Unsafe.Add(ref source, (y * sourceStride) + x);
                Vector256<byte> r0 = Vector256.LoadUnsafe(ref from), r1 = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, step));
                Vector256<byte> r2 = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, 2 * step)), r3 = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, 3 * step));
                Vector256<byte> r4 = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, 4 * step)), r5 = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, 5 * step));
                Vector256<byte> r6 = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, 6 * step)), r7 = Vector256.LoadUnsafe(ref Unsafe.Add(ref from, 7 * step));
                Vector256<short> low = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r0, r1), w0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r2, r3), w1)
                    + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r4, r5), w2) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(r6, r7), w3);
                Vector256<short> high = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r0, r1), w0) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r2, r3), w1)
                    + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r4, r5), w2) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(r6, r7), w3);
                Store256(Avx2.PackUnsignedSaturate(Round(low), Round(high)), ref Unsafe.Add(ref destination, (y * destinationStride) + x), average);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Down512(
        ref byte source, int sourceStride, int step, ref byte destination, int destinationStride, int width, int height, short k0, short k1, short k2, short k3, bool average)
    {
        Vector512<sbyte> w0 = Vector512.Create(k0).AsSByte(), w1 = Vector512.Create(k1).AsSByte();
        Vector512<sbyte> w2 = Vector512.Create(k2).AsSByte(), w3 = Vector512.Create(k3).AsSByte();
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += 64)
            {
                ref byte from = ref Unsafe.Add(ref source, (y * sourceStride) + x);
                Vector512<byte> r0 = Vector512.LoadUnsafe(ref from), r1 = Vector512.LoadUnsafe(ref Unsafe.Add(ref from, step));
                Vector512<byte> r2 = Vector512.LoadUnsafe(ref Unsafe.Add(ref from, 2 * step)), r3 = Vector512.LoadUnsafe(ref Unsafe.Add(ref from, 3 * step));
                Vector512<byte> r4 = Vector512.LoadUnsafe(ref Unsafe.Add(ref from, 4 * step)), r5 = Vector512.LoadUnsafe(ref Unsafe.Add(ref from, 5 * step));
                Vector512<byte> r6 = Vector512.LoadUnsafe(ref Unsafe.Add(ref from, 6 * step)), r7 = Vector512.LoadUnsafe(ref Unsafe.Add(ref from, 7 * step));
                Vector512<short> low = Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(r0, r1), w0) + Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(r2, r3), w1)
                    + Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(r4, r5), w2) + Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackLow(r6, r7), w3);
                Vector512<short> high = Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(r0, r1), w0) + Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(r2, r3), w1)
                    + Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(r4, r5), w2) + Avx512BW.MultiplyAddAdjacent(Avx512BW.UnpackHigh(r6, r7), w3);
                Store512(Avx512BW.PackUnsignedSaturate(Round(low), Round(high)), ref Unsafe.Add(ref destination, (y * destinationStride) + x), average);
            }
        }
    }

    // Two taps as the two signed bytes of a 16-bit lane.
    private static short Pair(short first, short second) => unchecked((short)((byte)first | (second << 8)));

    // Round2(sum, 7) of a wrapped sum; packing with unsigned saturation then clips it.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Round(Vector128<short> sum) =>
        Vector128.ShiftRightLogical(sum + Vector128.Create(Offset), 7) - Vector128.Create((short)Bias);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<short> Round(Vector256<short> sum) =>
        Vector256.ShiftRightLogical(sum + Vector256.Create(Offset), 7) - Vector256.Create((short)Bias);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<short> Round(Vector512<short> sum) =>
        Vector512.ShiftRightLogical(sum + Vector512.Create(Offset), 7) - Vector512.Create((short)Bias);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Load64(ref byte source) => Unsafe.ReadUnaligned<ulong>(ref source);

    // 16 samples of which the last 8 start <paramref name="offset"/> after the first 8, reading no further than them.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Join(ref byte source, int offset) => Sse2.UnpackLow(
        Vector128.CreateScalarUnsafe(Load64(ref source)), Vector128.CreateScalarUnsafe(Load64(ref Unsafe.Add(ref source, offset)))).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Row8(ref byte source) => Vector128.CreateScalarUnsafe(Load64(ref source)).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Load32(ref byte source) => Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref source)).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store32(Vector128<byte> result, ref byte destination, bool average)
    {
        if (average)
        {
            result = Sse2.Average(result, Load32(ref destination));
        }

        Unsafe.WriteUnaligned(ref destination, result.AsUInt32().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store64(Vector128<byte> result, ref byte destination, bool average)
    {
        if (average)
        {
            result = Sse2.Average(result, Row8(ref destination));
        }

        Unsafe.WriteUnaligned(ref destination, result.AsUInt64().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store128(Vector128<byte> result, ref byte destination, bool average)
    {
        if (average)
        {
            result = Sse2.Average(result, Vector128.LoadUnsafe(ref destination));
        }

        result.StoreUnsafe(ref destination);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store256(Vector256<byte> result, ref byte destination, bool average)
    {
        if (average)
        {
            result = Avx2.Average(result, Vector256.LoadUnsafe(ref destination));
        }

        result.StoreUnsafe(ref destination);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store512(Vector512<byte> result, ref byte destination, bool average)
    {
        if (average)
        {
            result = Avx512BW.Average(result, Vector512.LoadUnsafe(ref destination));
        }

        result.StoreUnsafe(ref destination);
    }
}
