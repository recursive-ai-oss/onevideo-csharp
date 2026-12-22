using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using RecursiveAI.OneVideo.Av1.Kernels;
using T = RecursiveAI.OneVideo.Av1.Av1Tables;

namespace RecursiveAI.OneVideo.Av1;

/// <summary>Warped motion: sections 7.11.3.5 to 7.11.3.8.</summary>
internal static class WarpMotion
{
    private static long Round2Signed(long x, int n) =>
        n == 0 ? x : x >= 0 ? (x + (1L << (n - 1))) >> n : -((-x + (1L << (n - 1))) >> n);

    private static void ResolveDivisor(long d, out int divShift, out long divFactor)
    {
        long abs = Math.Abs(d);
        int n = BitOperations.Log2((ulong)abs);
        long e = abs - (1L << n);
        long f = n > 8 ? (e + (1L << (n - 9))) >> (n - 8) : e << (8 - n);
        divShift = n + 14;
        divFactor = d < 0 ? -T.DivLut[(int)f] : T.DivLut[(int)f];
    }

    public static bool SetupShear(ReadOnlySpan<int> warpParams, out int alpha, out int beta, out int gamma, out int delta)
    {
        alpha = beta = gamma = delta = 0;
        if (warpParams[2] == 0)
        {
            return false;
        }

        long alpha0 = Math.Clamp(warpParams[2] - (1 << 16), -32768, 32767);
        long beta0 = Math.Clamp(warpParams[3], -32768, 32767);
        ResolveDivisor(warpParams[2], out int divShift, out long divFactor);
        long v = (long)warpParams[4] << 16;
        long gamma0 = Math.Clamp(Round2Signed(v * divFactor, divShift), -32768, 32767);
        long w = (long)warpParams[3] * warpParams[4];
        long delta0 = Math.Clamp(warpParams[5] - Round2Signed(w * divFactor, divShift) - (1 << 16), -32768, 32767);
        alpha = (int)(Round2Signed(alpha0, 6) << 6);
        beta = (int)(Round2Signed(beta0, 6) << 6);
        gamma = (int)(Round2Signed(gamma0, 6) << 6);
        delta = (int)(Round2Signed(delta0, 6) << 6);
        return (4 * Math.Abs(alpha)) + (7 * Math.Abs(beta)) < 1 << 16 && (4 * Math.Abs(gamma)) + (4 * Math.Abs(delta)) < 1 << 16;
    }

    private static long Product(long a, long b) => ((a * b) >> 2) + (a + b);

    /// <summary>The warp estimation process: a least squares fit to the samples. Returns LocalValid.</summary>
    public static bool Estimate(int[] candList, int numSamples, int miRow, int miCol, int w4, int h4, Mv mv, int[] result)
    {
        long a00 = 0;
        long a01 = 0;
        long a11 = 0;
        long bx0 = 0;
        long bx1 = 0;
        long by0 = 0;
        long by1 = 0;
        int midY = (miRow * 4) + (h4 * 2) - 1;
        int midX = (miCol * 4) + (w4 * 2) - 1;
        int suy = midY * 8;
        int sux = midX * 8;
        int duy = suy + mv.Row;
        int dux = sux + mv.Col;
        for (int i = 0; i < numSamples; i++)
        {
            long sy = candList[i * 4] - suy;
            long sx = candList[(i * 4) + 1] - sux;
            long dy = candList[(i * 4) + 2] - duy;
            long dx = candList[(i * 4) + 3] - dux;
            if (Math.Abs(sx - dx) < 256 && Math.Abs(sy - dy) < 256)
            {
                a00 += Product(sx, sx) + 8;
                a01 += Product(sx, sy) + 4;
                a11 += Product(sy, sy) + 8;
                bx0 += Product(sx, dx) + 8;
                bx1 += Product(sy, dx) + 4;
                by0 += Product(sx, dy) + 4;
                by1 += Product(sy, dy) + 8;
            }
        }

        long det = (a00 * a11) - (a01 * a01);
        if (det == 0)
        {
            return false;
        }

        ResolveDivisor(det, out int divShift, out long divFactor);
        divShift -= 16;
        if (divShift < 0)
        {
            divFactor <<= -divShift;
            divShift = 0;
        }

        // The products can pass 64 bits before the shift.
        int Divide(long v, int low, int high)
        {
            Int128 x = (Int128)v * divFactor;
            if (divShift > 0)
            {
                Int128 half = (Int128)1 << (divShift - 1);
                x = x >= 0 ? (x + half) >> divShift : -((-x + half) >> divShift);
            }

            return (int)Int128.Clamp(x, low, high);
        }

        const int Clamp = 1 << 13;
        int NonDiagonal(long v) => Divide(v, -Clamp + 1, Clamp - 1);
        int Diagonal(long v) => Divide(v, (1 << 16) - Clamp + 1, (1 << 16) + Clamp - 1);

        result[2] = Diagonal((a11 * bx0) - (a01 * bx1));
        result[3] = NonDiagonal((-a01 * bx0) + (a00 * bx1));
        result[4] = NonDiagonal((a11 * by0) - (a01 * by1));
        result[5] = Diagonal((-a01 * by0) + (a00 * by1));
        long vx = ((long)mv.Col * (1 << 13)) - (((long)midX * (result[2] - (1 << 16))) + ((long)midY * result[3]));
        long vy = ((long)mv.Row * (1 << 13)) - (((long)midX * result[4]) + ((long)midY * (result[5] - (1 << 16))));
        const int TransClamp = 1 << 23;
        result[0] = (int)Math.Clamp(vx, -TransClamp, TransClamp - 1);
        result[1] = (int)Math.Clamp(vy, -TransClamp, TransClamp - 1);
        return true;
    }

    /// <summary>
    /// The block warp process for the 8x8 piece at (i8, j8) of a <paramref name="w"/> wide prediction; w and h are 8 or more.
    /// Compound predictions are written less <see cref="Av1InterKernels.CompoundBias"/>.
    /// </summary>
    /// <param name="bits">0 for the specification's steps one sample at a time.</param>
    public static void Predict<TPixel>(
        ReadOnlySpan<TPixel> source, int stride, int lastX, int lastY, ReadOnlySpan<int> warpParams, int subX, int subY,
        int x, int y, int i8, int j8, int w, int h, int round1, InterScratch scratch, short[] pred, int bits)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        const int round0 = Av1InterKernels.Round0;
        int bias = round1 == Av1InterKernels.CompoundRound1 ? Av1InterKernels.CompoundBias : 0;
        long srcX = (long)(x + (j8 * 8) + 4) << subX;
        long srcY = (long)(y + (i8 * 8) + 4) << subY;
        long dstX = (warpParams[2] * srcX) + (warpParams[3] * srcY) + warpParams[0];
        long dstY = (warpParams[4] * srcX) + (warpParams[5] * srcY) + warpParams[1];
        SetupShear(warpParams, out int alpha, out int beta, out int gamma, out int delta);
        long x4 = dstX >> subX;
        long y4 = dstY >> subY;
        int ix4 = (int)(x4 >> 16);
        int sx4 = (int)(x4 & 0xFFFF);
        int iy4 = (int)(y4 >> 16);
        int sy4 = (int)(y4 & 0xFFFF);
        if (bits != 0)
        {
            // Past the far edges, every column or row is that edge, so the position can be brought near the plane.
            int left = Math.Clamp(ix4, -8, lastX + 8) - 7;
            int top = Math.Clamp(iy4, -8, lastY + 8) - 7;
            ReadOnlySpan<TPixel> window = InterPrediction.Window(source, stride, lastX, lastY, left, top, 15, 15, scratch, out int windowStride);
            Vectors(
                ref MemoryMarshal.GetReference(window), windowStride, sx4, sy4, alpha, beta, gamma, delta, round1, bias,
                ref MemoryMarshal.GetArrayDataReference(scratch.Mid),
                ref pred.AsSpan((i8 * 8 * w) + (j8 * 8), (7 * w) + 8)[0], w);
            return;
        }

        int[] intermediate = scratch.Intermediate;
        ReadOnlySpan<short> filters = T.WarpedFilters;
        for (int i1 = -7; i1 < 8; i1++)
        {
            ReadOnlySpan<TPixel> line = source.Slice(Math.Clamp(iy4 + i1, 0, lastY) * stride, lastX + 1);
            for (int i2 = -4; i2 < 4; i2++)
            {
                int sx = sx4 + (alpha * i2) + (beta * i1);
                int offs = ((sx + 512) >> 10) + 64;
                int s = 0;
                for (int i3 = 0; i3 < 8; i3++)
                {
                    s += filters[(offs * 8) + i3] * int.CreateTruncating(line[Math.Clamp(ix4 + i2 - 3 + i3, 0, lastX)]);
                }

                intermediate[((i1 + 7) * 8) + i2 + 4] = (s + (1 << (round0 - 1))) >> round0;
            }
        }

        for (int i1 = -4; i1 < Math.Min(4, h - (i8 * 8) - 4); i1++)
        {
            for (int i2 = -4; i2 < Math.Min(4, w - (j8 * 8) - 4); i2++)
            {
                int sy = sy4 + (gamma * i2) + (delta * i1);
                int offs = ((sy + 512) >> 10) + 64;
                int s = 0;
                for (int i3 = 0; i3 < 8; i3++)
                {
                    s += filters[(offs * 8) + i3] * intermediate[((i1 + i3 + 4) * 8) + i2 + 4];
                }

                pred[(((i8 * 8) + i1 + 4) * w) + (j8 * 8) + i2 + 4] = (short)(((s + (1 << (round1 - 1))) >> round1) - bias);
            }
        }
    }

    // The same two passes, eight outputs at a time. The first pass's results are laid out by column, so that the second reads
    // eight in a row too. The warp filters' numbers span the WarpedFilters table for every position a valid model reaches.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Vectors<TPixel>(
        ref TPixel window, int windowStride, int sx4, int sy4, int alpha, int beta, int gamma, int delta, int round1, int bias,
        ref short mid, ref short pred, int predStride)
        where TPixel : unmanaged
    {
        const int round0 = Av1InterKernels.Round0;
        ReadOnlySpan<short> filters = T.WarpedFilters;
        for (int row = 0; row < 15; row++)
        {
            ref TPixel line = ref Unsafe.Add(ref window, row * windowStride);
            int sx = sx4 + (beta * (row - 7)) - (4 * alpha) + 512 + (64 << 10);
            Vector128<int> low = Sum4(ref line, 1, 0, sx, alpha, filters);
            Vector128<int> high = Sum4(ref line, 1, 4, sx + (4 * alpha), alpha, filters);
            Vector128<int> add = Vector128.Create(1 << (round0 - 1));
            low = (low + add) >> round0;
            high = (high + add) >> round0;
            for (int i = 0; i < 4; i++)
            {
                Unsafe.Add(ref mid, (i * 16) + row) = (short)low.GetElement(i);
                Unsafe.Add(ref mid, ((i + 4) * 16) + row) = (short)high.GetElement(i);
            }
        }

        for (int row = 0; row < 8; row++)
        {
            ref short line = ref Unsafe.Add(ref mid, row);
            int sy = sy4 + (delta * (row - 4)) - (4 * gamma) + 512 + (64 << 10);
            Vector128<int> low = Sum4(ref line, 16, 0, sy, gamma, filters);
            Vector128<int> high = Sum4(ref line, 16, 4, sy + (4 * gamma), gamma, filters);
            Vector128<int> add = Vector128.Create((1 << (round1 - 1)) - (bias << round1));
            low = (low + add) >> round1;
            high = (high + add) >> round1;
            Vector128<short> result = Av1Lanes128.Pack(new(low.AsInt16()), new(high.AsInt16())).Value;
            result.StoreUnsafe(ref Unsafe.Add(ref pred, row * predStride));
        }
    }

    // Outputs first to first + 3: each the eight samples from `advance` times its number on, under the filter of its position.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Sum4<TPixel>(ref TPixel samples, int advance, int first, int position, int step, ReadOnlySpan<short> filters)
        where TPixel : unmanaged
    {
        Vector128<int> a = Products(ref Unsafe.Add(ref samples, first * advance), position >> 10, filters);
        Vector128<int> b = Products(ref Unsafe.Add(ref samples, (first + 1) * advance), (position + step) >> 10, filters);
        Vector128<int> c = Products(ref Unsafe.Add(ref samples, (first + 2) * advance), (position + (2 * step)) >> 10, filters);
        Vector128<int> d = Products(ref Unsafe.Add(ref samples, (first + 3) * advance), (position + (3 * step)) >> 10, filters);
        if (Ssse3.IsSupported)
        {
            return Ssse3.HorizontalAdd(Ssse3.HorizontalAdd(a, b), Ssse3.HorizontalAdd(c, d));
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            return AdvSimd.Arm64.AddPairwise(AdvSimd.Arm64.AddPairwise(a, b), AdvSimd.Arm64.AddPairwise(c, d));
        }

        return Vector128.Create(Vector128.Sum(a), Vector128.Sum(b), Vector128.Sum(c), Vector128.Sum(d));
    }

    // The products of eight samples and the filter's taps, added in pairs.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Products<TPixel>(ref TPixel samples, int filter, ReadOnlySpan<short> filters)
        where TPixel : unmanaged
    {
        Av1Lanes128 values = Unsafe.SizeOf<TPixel>() == 1
            ? Av1Lanes128.Widen(ref Unsafe.As<TPixel, byte>(ref samples))
            : Av1Lanes128.Load(ref Unsafe.As<TPixel, short>(ref samples));
        Vector128<short> taps = Vector128.Create(filters.Slice(filter * 8, 8));
        return Av1Lanes128.Madd(values, new(taps)).Value.AsInt32();
    }
}
