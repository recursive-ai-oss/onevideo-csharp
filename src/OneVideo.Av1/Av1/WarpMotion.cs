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
internal static partial class WarpMotion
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
    /// The block warp process for a <paramref name="w"/> by <paramref name="h"/> prediction, each 8 or more, at (x, y): an
    /// 8x8 piece at a time. Compound predictions are written less <see cref="Av1InterKernels.CompoundBias"/>.
    /// </summary>
    /// <param name="bits">0 for the specification's steps one sample at a time, else the widest vectors to use.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Predict<TPixel>(
        ReadOnlySpan<TPixel> source, int stride, int lastX, int lastY, ReadOnlySpan<int> warpParams, int subX, int subY,
        int x, int y, int w, int h, int round1, InterScratch scratch, short[] pred, int bits)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        // The shear is the model's, the same for every piece. It also bounds which filters the positions reach.
        SetupShear(warpParams, out int alpha, out int beta, out int gamma, out int delta);
        int bias = round1 == Av1InterKernels.CompoundRound1 ? Av1InterKernels.CompoundBias : 0;
        for (int i8 = 0; i8 <= (h - 1) >> 3; i8++)
        {
            for (int j8 = 0; j8 <= (w - 1) >> 3; j8++)
            {
                long srcX = (long)(x + (j8 * 8) + 4) << subX;
                long srcY = (long)(y + (i8 * 8) + 4) << subY;
                long x4 = ((warpParams[2] * srcX) + (warpParams[3] * srcY) + warpParams[0]) >> subX;
                long y4 = ((warpParams[4] * srcX) + (warpParams[5] * srcY) + warpParams[1]) >> subY;
                int ix4 = (int)(x4 >> 16);
                int sx4 = (int)(x4 & 0xFFFF);
                int iy4 = (int)(y4 >> 16);
                int sy4 = (int)(y4 & 0xFFFF);
                if (bits == 0)
                {
                    Scalar(
                        source, stride, lastX, lastY, ix4, iy4, sx4, sy4, alpha, beta, gamma, delta, round1, bias,
                        scratch.Intermediate, pred.AsSpan((i8 * 8 * w) + (j8 * 8)), w);
                    continue;
                }

                // Past the far edges, every column or row is that edge, so the position can be brought near the plane.
                int left = Math.Clamp(ix4, -8, lastX + 8) - 7;
                int top = Math.Clamp(iy4, -8, lastY + 8) - 7;

                // Bytes are loaded sixteen to a row, one more than the fifteen read.
                int columns = Unsafe.SizeOf<TPixel>() == 1 ? 16 : 15;
                ReadOnlySpan<TPixel> window = InterPrediction.Window(
                    source, stride, lastX, lastY, left, top, columns, 15, scratch, out int windowStride);
                ref byte samples = ref Unsafe.As<TPixel, byte>(ref MemoryMarshal.GetReference(window));
                nint rowBytes = (nint)windowStride * Unsafe.SizeOf<TPixel>();
                ref short mid = ref MemoryMarshal.GetArrayDataReference(scratch.Mid);
                ref short to = ref pred.AsSpan((i8 * 8 * w) + (j8 * 8), (7 * w) + 8)[0];

                // Where the first output of each pass stands in the filter table, in 1/1024 of a filter.
                int sx = sx4 - (4 * alpha) - (7 * beta) + 512 + (64 << 10);
                int sy = sy4 - (4 * gamma) - (4 * delta) + 512 + (64 << 10);

                // A small shear often leaves a whole pass with one filter, which is as good as no shear.
                bool oneAcross = OneFilter(sx, 7 * alpha, 14 * beta);
                bool oneDown = OneFilter(sy, 7 * gamma, 7 * delta);
                (int a, int b) = oneAcross ? (0, 0) : (alpha, beta);
                (int g, int d) = oneDown ? (0, 0) : (gamma, delta);
                if (AdvSimd.Arm64.IsSupported)
                {
                    AcrossAdvSimd<TPixel>(ref samples, rowBytes, sx, a, b, ref mid);
                    DownAdvSimd(ref mid, sy, g, d, round1, bias, ref to, w);
                }
                else if (bits >= 256 && Avx2.IsSupported)
                {
                    Across<TPixel, Av1Lanes256>(ref samples, rowBytes, sx, a, b, ref mid);
                    Down<Av1Lanes256>(ref mid, sy, g, d, round1, bias, ref to, w);
                }
                else
                {
                    Across<TPixel, Av1Lanes128>(ref samples, rowBytes, sx, a, b, ref mid);
                    Down<Av1Lanes128>(ref mid, sy, g, d, round1, bias, ref to, w);
                }
            }
        }
    }

    // Whether every position from `first`, as far as `across` and `down` from it, names the same filter.
    private static bool OneFilter(int first, int across, int down) =>
        (first + Math.Min(0, across) + Math.Min(0, down)) >> 10 == (first + Math.Max(0, across) + Math.Max(0, down)) >> 10;

    private static void Scalar<TPixel>(
        ReadOnlySpan<TPixel> source, int stride, int lastX, int lastY, int ix4, int iy4, int sx4, int sy4,
        int alpha, int beta, int gamma, int delta, int round1, int bias, int[] intermediate, Span<short> pred, int predStride)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        const int round0 = Av1InterKernels.Round0;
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

        for (int i1 = -4; i1 < 4; i1++)
        {
            for (int i2 = -4; i2 < 4; i2++)
            {
                int sy = sy4 + (gamma * i2) + (delta * i1);
                int offs = ((sy + 512) >> 10) + 64;
                int s = 0;
                for (int i3 = 0; i3 < 8; i3++)
                {
                    s += filters[(offs * 8) + i3] * intermediate[((i1 + i3 + 4) * 8) + i2 + 4];
                }

                pred[((i1 + 4) * predStride) + i2 + 4] = (short)(((s + (1 << (round1 - 1))) >> round1) - bias);
            }
        }
    }

    // The warp filters for bytes, their taps in the order 0, 3, 1, 2, 4, 7, 5, 6 and 16 bytes to a filter. No two taps of
    // such a pair add up to more than 127, so a pair's products with bytes fit 16 bits.
    private static readonly byte[] PairedFilters = PairFilters();

    // Shuffles of 16 bytes each. 0 to 3 pick the samples under each pair of PairedFilters for eight outputs. 4 to 7 repeat one
    // 16-bit pair of taps, and 8 to 11 one 32-bit pair, over the whole vector.
    private static ReadOnlySpan<byte> Shuffles =>
    [
        0, 3, 1, 4, 2, 5, 3, 6, 4, 7, 5, 8, 6, 9, 7, 10,
        1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9,
        4, 7, 5, 8, 6, 9, 7, 10, 8, 11, 9, 12, 10, 13, 11, 14,
        5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13,
        0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1,
        2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3,
        4, 5, 4, 5, 4, 5, 4, 5, 4, 5, 4, 5, 4, 5, 4, 5,
        6, 7, 6, 7, 6, 7, 6, 7, 6, 7, 6, 7, 6, 7, 6, 7,
        0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 3,
        4, 5, 6, 7, 4, 5, 6, 7, 4, 5, 6, 7, 4, 5, 6, 7,
        8, 9, 10, 11, 8, 9, 10, 11, 8, 9, 10, 11, 8, 9, 10, 11,
        12, 13, 14, 15, 12, 13, 14, 15, 12, 13, 14, 15, 12, 13, 14, 15,
    ];

    private static byte[] PairFilters()
    {
        ReadOnlySpan<short> filters = T.WarpedFilters;
        ReadOnlySpan<byte> order = [0, 3, 1, 2, 4, 7, 5, 6];
        byte[] paired = new byte[filters.Length * 2];
        for (int filter = 0; filter < filters.Length / 8; filter++)
        {
            for (int i = 0; i < 8; i++)
            {
                paired[(filter * 16) + i] = (byte)filters[(filter * 8) + order[i]];
            }
        }

        return paired;
    }

    // Four pairs of taps for eight outputs, in each 128 bits of the lanes.
    private readonly struct Taps<TLanes>(TLanes a, TLanes b, TLanes c, TLanes d)
    {
        public readonly TLanes A = a;
        public readonly TLanes B = b;
        public readonly TLanes C = c;
        public readonly TLanes D = d;
    }

    // The same two passes, eight outputs at a time in each 128 bits, each 128 bits a row. Rather than add up the products of
    // one output's filter across a vector, the eight filters of a row are turned so that each vector holds one pair of taps
    // of all eight.
    //
    // The passes are kept as two methods on purpose: inlined into one, the second ran up to ten times slower on an AVX2 Zen 4
    // processor. Measure before merging them.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Across<TPixel, TLanes>(ref byte window, nint rowBytes, int sx, int alpha, int beta, ref short mid)
        where TPixel : unmanaged
        where TLanes : struct, IAv1WarpLanes<TLanes>
    {
        const int round0 = Av1InterKernels.Round0;
        int rows = TLanes.Count / 8;
        ref byte shuffles = ref MemoryMarshal.GetReference(Shuffles);
        if (Unsafe.SizeOf<TPixel>() == 1)
        {
            ref byte pairs = ref MemoryMarshal.GetArrayDataReference(PairedFilters);
            TLanes first = TLanes.Blocks(ref shuffles, 0);
            TLanes second = TLanes.Blocks(ref Unsafe.Add(ref shuffles, 16), 0);
            TLanes third = TLanes.Blocks(ref Unsafe.Add(ref shuffles, 32), 0);
            TLanes fourth = TLanes.Blocks(ref Unsafe.Add(ref shuffles, 48), 0);

            // A sum can pass 16 bits signed but spans less than 65536, so with an offset it is exact as unsigned.
            TLanes offset = TLanes.Create((short)((1 << 14) + (1 << (round0 - 1))));
            TLanes back = TLanes.Create((short)(1 << (14 - round0)));
            Taps<TLanes> taps = beta == 0 ? ByteTaps<TLanes>(ref pairs, ref shuffles, sx, alpha, 0) : default;
            for (int done = 0; done < 15; done += rows)
            {
                // The last step goes over a row again where 15 is not a whole number of steps.
                int row = Math.Min(done, 15 - rows);
                if (beta != 0)
                {
                    taps = ByteTaps<TLanes>(ref pairs, ref shuffles, sx + (row * beta), alpha, beta);
                }

                TLanes samples = TLanes.Blocks(ref Unsafe.Add(ref window, row * rowBytes), rowBytes);
                TLanes sum = TLanes.Add(
                    TLanes.Add(
                        TLanes.MaddBytes(TLanes.ShuffleBytes(samples, first), taps.A),
                        TLanes.MaddBytes(TLanes.ShuffleBytes(samples, second), taps.B)),
                    TLanes.Add(
                        TLanes.MaddBytes(TLanes.ShuffleBytes(samples, third), taps.C),
                        TLanes.MaddBytes(TLanes.ShuffleBytes(samples, fourth), taps.D)));
                sum = TLanes.Subtract(TLanes.ShiftRightLogical(TLanes.Add(sum, offset), round0), back);
                TLanes.Store(sum, ref Unsafe.Add(ref mid, row * 8));
            }
        }
        else
        {
            TLanes add = TLanes.Create32(1 << (round0 - 1));
            ref byte words = ref Unsafe.As<short, byte>(ref MemoryMarshal.GetReference(T.WarpedFilters));
            Taps<TLanes> low = default;
            Taps<TLanes> high = default;
            if (beta == 0)
            {
                WordTaps(ref words, ref shuffles, sx, alpha, 0, out low, out high);
            }

            for (int done = 0; done < 15; done += rows)
            {
                int row = Math.Min(done, 15 - rows);
                if (beta != 0)
                {
                    WordTaps(ref words, ref shuffles, sx + (row * beta), alpha, beta, out low, out high);
                }

                TLanes result = Dot(ref Unsafe.Add(ref window, row * rowBytes), sizeof(short), rowBytes, in low, in high, add, round0);
                TLanes.Store(result, ref Unsafe.Add(ref mid, row * 8));
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Down<TLanes>(ref short mid, int sy, int gamma, int delta, int round1, int bias, ref short pred, int predStride)
        where TLanes : struct, IAv1WarpLanes<TLanes>
    {
        int rows = TLanes.Count / 8;
        ref byte shuffles = ref MemoryMarshal.GetReference(Shuffles);
        ref byte words = ref Unsafe.As<short, byte>(ref MemoryMarshal.GetReference(T.WarpedFilters));
        ref byte middle = ref Unsafe.As<short, byte>(ref mid);
        TLanes add = TLanes.Create32((1 << (round1 - 1)) - (bias << round1));
        Taps<TLanes> low = default;
        Taps<TLanes> high = default;
        if (delta == 0)
        {
            WordTaps(ref words, ref shuffles, sy, gamma, 0, out low, out high);
        }

        for (int row = 0; row < 8; row += rows)
        {
            if (delta != 0)
            {
                WordTaps(ref words, ref shuffles, sy + (row * delta), gamma, delta, out low, out high);
            }

            TLanes result = Dot(ref Unsafe.Add(ref middle, row * 16), 16, 16, in low, in high, add, round1);
            TLanes.StoreBlocks(result, ref Unsafe.As<short, byte>(ref Unsafe.Add(ref pred, row * predStride)), (nint)predStride * sizeof(short));
        }
    }

    // Eight outputs, each the sum over n of the taps of n times the sample n * tapBytes on, rounded, shifted and packed.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TLanes Dot<TLanes>(
        ref byte first, nint tapBytes, nint rowBytes, in Taps<TLanes> low, in Taps<TLanes> high, TLanes add, int shift)
        where TLanes : struct, IAv1WarpLanes<TLanes>
    {
        TLanes a = TLanes.Blocks(ref first, rowBytes);
        TLanes b = TLanes.Blocks(ref Unsafe.Add(ref first, tapBytes), rowBytes);
        TLanes c = TLanes.Blocks(ref Unsafe.Add(ref first, 2 * tapBytes), rowBytes);
        TLanes d = TLanes.Blocks(ref Unsafe.Add(ref first, 3 * tapBytes), rowBytes);
        TLanes e = TLanes.Blocks(ref Unsafe.Add(ref first, 4 * tapBytes), rowBytes);
        TLanes f = TLanes.Blocks(ref Unsafe.Add(ref first, 5 * tapBytes), rowBytes);
        TLanes g = TLanes.Blocks(ref Unsafe.Add(ref first, 6 * tapBytes), rowBytes);
        TLanes k = TLanes.Blocks(ref Unsafe.Add(ref first, 7 * tapBytes), rowBytes);
        TLanes left = TLanes.Add32(
            TLanes.Add32(TLanes.Madd(TLanes.UnpackLow(a, b), low.A), TLanes.Madd(TLanes.UnpackLow(c, d), low.B)),
            TLanes.Add32(TLanes.Madd(TLanes.UnpackLow(e, f), low.C), TLanes.Madd(TLanes.UnpackLow(g, k), low.D)));
        TLanes right = TLanes.Add32(
            TLanes.Add32(TLanes.Madd(TLanes.UnpackHigh(a, b), high.A), TLanes.Madd(TLanes.UnpackHigh(c, d), high.B)),
            TLanes.Add32(TLanes.Madd(TLanes.UnpackHigh(e, f), high.C), TLanes.Madd(TLanes.UnpackHigh(g, k), high.D)));
        return TLanes.Pack(TLanes.Shift32(TLanes.Add32(left, add), shift), TLanes.Shift32(TLanes.Add32(right, add), shift));
    }

    // The taps of PairedFilters for the eight outputs of a row, whose positions start at `position` and are `step` apart; the
    // next 128 bits are the row whose positions are `rowStep` further on.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Taps<TLanes> ByteTaps<TLanes>(ref byte filters, ref byte shuffles, int position, int step, int rowStep)
        where TLanes : struct, IAv1WarpLanes<TLanes>
    {
        TLanes f0 = TLanes.Filters(ref filters, position, rowStep);
        if (step == 0)
        {
            return new(
                TLanes.ShuffleBytes(f0, TLanes.Blocks(ref Unsafe.Add(ref shuffles, 4 * 16), 0)),
                TLanes.ShuffleBytes(f0, TLanes.Blocks(ref Unsafe.Add(ref shuffles, 5 * 16), 0)),
                TLanes.ShuffleBytes(f0, TLanes.Blocks(ref Unsafe.Add(ref shuffles, 6 * 16), 0)),
                TLanes.ShuffleBytes(f0, TLanes.Blocks(ref Unsafe.Add(ref shuffles, 7 * 16), 0)));
        }

        TLanes a = TLanes.UnpackLow(f0, TLanes.Filters(ref filters, position + step, rowStep));
        TLanes b = TLanes.UnpackLow(TLanes.Filters(ref filters, position + (2 * step), rowStep), TLanes.Filters(ref filters, position + (3 * step), rowStep));
        TLanes c = TLanes.UnpackLow(TLanes.Filters(ref filters, position + (4 * step), rowStep), TLanes.Filters(ref filters, position + (5 * step), rowStep));
        TLanes d = TLanes.UnpackLow(TLanes.Filters(ref filters, position + (6 * step), rowStep), TLanes.Filters(ref filters, position + (7 * step), rowStep));
        TLanes e = TLanes.UnpackLow32(a, b);
        TLanes f = TLanes.UnpackHigh32(a, b);
        TLanes g = TLanes.UnpackLow32(c, d);
        TLanes k = TLanes.UnpackHigh32(c, d);
        return new(TLanes.UnpackLow64(e, g), TLanes.UnpackHigh64(e, g), TLanes.UnpackLow64(f, k), TLanes.UnpackHigh64(f, k));
    }

    // The same for the 16-bit filters: the pairs of taps of the first four outputs, and of the last four.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WordTaps<TLanes>(
        ref byte filters, ref byte shuffles, int position, int step, int rowStep, out Taps<TLanes> low, out Taps<TLanes> high)
        where TLanes : struct, IAv1WarpLanes<TLanes>
    {
        if (step == 0)
        {
            TLanes f = TLanes.Filters(ref filters, position, rowStep);
            low = new(
                TLanes.ShuffleBytes(f, TLanes.Blocks(ref Unsafe.Add(ref shuffles, 8 * 16), 0)),
                TLanes.ShuffleBytes(f, TLanes.Blocks(ref Unsafe.Add(ref shuffles, 9 * 16), 0)),
                TLanes.ShuffleBytes(f, TLanes.Blocks(ref Unsafe.Add(ref shuffles, 10 * 16), 0)),
                TLanes.ShuffleBytes(f, TLanes.Blocks(ref Unsafe.Add(ref shuffles, 11 * 16), 0)));
            high = low;
            return;
        }

        low = FourFilters<TLanes>(ref filters, position, step, rowStep);
        high = FourFilters<TLanes>(ref filters, position + (4 * step), step, rowStep);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Taps<TLanes> FourFilters<TLanes>(ref byte filters, int position, int step, int rowStep)
        where TLanes : struct, IAv1WarpLanes<TLanes>
    {
        TLanes a = TLanes.Filters(ref filters, position, rowStep);
        TLanes b = TLanes.Filters(ref filters, position + step, rowStep);
        TLanes c = TLanes.Filters(ref filters, position + (2 * step), rowStep);
        TLanes d = TLanes.Filters(ref filters, position + (3 * step), rowStep);
        TLanes ab = TLanes.UnpackLow32(a, b);
        TLanes cd = TLanes.UnpackLow32(c, d);
        TLanes abHigh = TLanes.UnpackHigh32(a, b);
        TLanes cdHigh = TLanes.UnpackHigh32(c, d);
        return new(
            TLanes.UnpackLow64(ab, cd), TLanes.UnpackHigh64(ab, cd), TLanes.UnpackLow64(abHigh, cdHigh), TLanes.UnpackHigh64(abHigh, cdHigh));
    }
}
