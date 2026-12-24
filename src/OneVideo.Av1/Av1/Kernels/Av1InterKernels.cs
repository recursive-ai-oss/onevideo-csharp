using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace RecursiveAI.OneVideo.Av1.Kernels;

/// <summary>
/// The vector forms of inter prediction (section 7.11.3): the filter passes, and the writing and blending of predictions.
/// Callers have checked that every sample read and written exists.
/// </summary>
/// <remarks>
/// A prediction is 16-bit, row by row, <see cref="PredictionStride"/> to a row, and compound predictions are held less
/// <see cref="CompoundBias"/>: unbiased, a 10-bit one can pass 16 bits. A filter pass may write up to the next multiple of 8
/// past the width.
/// </remarks>
[SkipLocalsInit]
internal static partial class Av1InterKernels
{
    /// <summary>InterRound0 for 8 and 10 bits.</summary>
    public const int Round0 = 3;

    public const int CompoundRound1 = 7;
    public const int CompoundBias = 8192;

    public static int PredictionStride(int w) => (w + 7) & ~7;

    /// <summary>The widest vectors the AV1 kernels use here, in bits; 0 for the scalar code.</summary>
    public static int VectorBits => Vector512.IsHardwareAccelerated ? 512
        : Vector256.IsHardwareAccelerated ? 256
        : Vector128.IsHardwareAccelerated ? 128
        : 0;

    /// <summary>
    /// The first pass: <c>Round2( sum of taps[t] * source[x + t], InterRound0 )</c>. <paramref name="source"/> is the first
    /// sample the first output reads. Reads <see cref="PredictionStride"/> plus 7 samples of each row.
    /// </summary>
    public static void Horizontal<TPixel>(
        ref TPixel source, int sourceStride, ref short destination, int width, int height, ref short taps, int bits)
        where TPixel : unmanaged
    {
        int stride = PredictionStride(width);
        if (Unsafe.Add(ref taps, 3) == 128)
        {
            // A zero fraction: the one tap of 128.
            Scaled(ref Unsafe.Add(ref source, 3), sourceStride, ref destination, stride, width, height, 7 - Round0, 0, bits);
            return;
        }

        const int Rounding = 1 << (Round0 - 1);
        if (stride >= 32 && bits >= 512)
        {
            Filter<Av1Lanes512, TPixel>(ref source, sourceStride, 1, ref destination, stride, stride, height, ref taps, Round0, Rounding);
        }
        else if (stride >= 16 && bits >= 256)
        {
            Filter<Av1Lanes256, TPixel>(ref source, sourceStride, 1, ref destination, stride, stride, height, ref taps, Round0, Rounding);
        }
        else
        {
            Filter<Av1Lanes128, TPixel>(ref source, sourceStride, 1, ref destination, stride, stride, height, ref taps, Round0, Rounding);
        }
    }

    /// <summary>
    /// The second pass: <c>Round2( sum of taps[t] * intermediate[x + t * stride], round1 ) - bias</c>, both
    /// <see cref="PredictionStride"/> to a row.
    /// </summary>
    public static void Vertical(
        ref short intermediate, ref short prediction, int width, int height, ref short taps, int round1, int bias, int bits)
    {
        int stride = PredictionStride(width);
        if (Unsafe.Add(ref taps, 3) == 128)
        {
            ref ushort row = ref Unsafe.As<short, ushort>(ref Unsafe.Add(ref intermediate, 3 * stride));
            // round1 is 7 or more.
            Shifted(ref Unsafe.As<ushort, short>(ref row), ref prediction, stride, height, round1 - 7, bias, bits);

            return;
        }

        ref ushort source = ref Unsafe.As<short, ushort>(ref intermediate);
        int rounding = (1 << (round1 - 1)) - (bias << round1);
        if (stride >= 32 && bits >= 512)
        {
            Filter<Av1Lanes512, ushort>(ref source, stride, stride, ref prediction, stride, stride, height, ref taps, round1, rounding);
        }
        else if (stride >= 16 && bits >= 256)
        {
            Filter<Av1Lanes256, ushort>(ref source, stride, stride, ref prediction, stride, stride, height, ref taps, round1, rounding);
        }
        else
        {
            Filter<Av1Lanes128, ushort>(ref source, stride, stride, ref prediction, stride, stride, height, ref taps, round1, rounding);
        }
    }

    /// <summary>
    /// <c>( sum of taps[t] * source[x + t * step] + rounding ) >> shift</c>, saturated to 16 bits, for a width that is a
    /// multiple of 8.
    /// </summary>
    public static void Convolve(
        ref ushort source, int sourceStride, int step, ref short destination, int destinationStride, int width, int height,
        ref short taps, int shift, int rounding, int bits)
    {
        if (width >= 32 && bits >= 512 && width % 32 == 0)
        {
            Filter<Av1Lanes512, ushort>(ref source, sourceStride, step, ref destination, destinationStride, width, height, ref taps, shift, rounding);
        }
        else if (width >= 16 && bits >= 256 && width % 16 == 0)
        {
            Filter<Av1Lanes256, ushort>(ref source, sourceStride, step, ref destination, destinationStride, width, height, ref taps, shift, rounding);
        }
        else
        {
            Filter<Av1Lanes128, ushort>(ref source, sourceStride, step, ref destination, destinationStride, width, height, ref taps, shift, rounding);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Get<TPixel>(ref TPixel sample)
        where TPixel : unmanaged =>
        Unsafe.SizeOf<TPixel>() == 1 ? Unsafe.As<TPixel, byte>(ref sample) : Unsafe.As<TPixel, ushort>(ref sample);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put<TPixel>(ref TPixel sample, int value)
        where TPixel : unmanaged
    {
        if (Unsafe.SizeOf<TPixel>() == 1)
        {
            Unsafe.As<TPixel, byte>(ref sample) = (byte)value;
        }
        else
        {
            Unsafe.As<TPixel, ushort>(ref sample) = (ushort)value;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TLanes Load<TLanes, TPixel>(ref TPixel source)
        where TLanes : struct, IAv1Lanes<TLanes>
        where TPixel : unmanaged =>
        Unsafe.SizeOf<TPixel>() == 1
            ? TLanes.Widen(ref Unsafe.As<TPixel, byte>(ref source))
            : TLanes.Load(ref Unsafe.As<TPixel, short>(ref source));

    // Eight vectors, `step` samples apart, under eight taps. Unpacking a sample's vector with its neighbour's puts each pair
    // that one multiply-add takes side by side.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Filter<TLanes, TPixel>(
        ref TPixel source, int sourceStride, int step, ref short destination, int destinationStride, int width, int height,
        ref short taps, int shift, int rounding)
        where TLanes : struct, IAv1Lanes<TLanes>
        where TPixel : unmanaged
    {
        if (AdvSimd.IsSupported && TLanes.Count == 8)
        {
            FilterAdvSimd(ref source, sourceStride, step, ref destination, destinationStride, width, height, ref taps, shift, rounding);
            return;
        }

        TLanes add = TLanes.Create32(rounding);
        TLanes t01 = TLanes.Pair(taps, Unsafe.Add(ref taps, 1));
        TLanes t23 = TLanes.Pair(Unsafe.Add(ref taps, 2), Unsafe.Add(ref taps, 3));
        TLanes t45 = TLanes.Pair(Unsafe.Add(ref taps, 4), Unsafe.Add(ref taps, 5));
        TLanes t67 = TLanes.Pair(Unsafe.Add(ref taps, 6), Unsafe.Add(ref taps, 7));

        // The regular and smooth filters use the middle six or four taps.
        bool outer = (taps | Unsafe.Add(ref taps, 7)) != 0;
        bool six = outer || (Unsafe.Add(ref taps, 1) | Unsafe.Add(ref taps, 6)) != 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += TLanes.Count)
            {
                ref TPixel from = ref Unsafe.Add(ref source, (y * sourceStride) + x);
                TLanes a2 = Load<TLanes, TPixel>(ref Unsafe.Add(ref from, 2 * step));
                TLanes a3 = Load<TLanes, TPixel>(ref Unsafe.Add(ref from, 3 * step));
                TLanes a4 = Load<TLanes, TPixel>(ref Unsafe.Add(ref from, 4 * step));
                TLanes a5 = Load<TLanes, TPixel>(ref Unsafe.Add(ref from, 5 * step));
                TLanes low = TLanes.Add32(add, TLanes.Add32(TLanes.Madd(TLanes.UnpackLow(a2, a3), t23), TLanes.Madd(TLanes.UnpackLow(a4, a5), t45)));
                TLanes high = TLanes.Add32(add, TLanes.Add32(TLanes.Madd(TLanes.UnpackHigh(a2, a3), t23), TLanes.Madd(TLanes.UnpackHigh(a4, a5), t45)));
                if (six)
                {
                    TLanes a0 = outer ? Load<TLanes, TPixel>(ref from) : default;
                    TLanes a1 = Load<TLanes, TPixel>(ref Unsafe.Add(ref from, step));
                    TLanes a6 = Load<TLanes, TPixel>(ref Unsafe.Add(ref from, 6 * step));
                    TLanes a7 = outer ? Load<TLanes, TPixel>(ref Unsafe.Add(ref from, 7 * step)) : default;
                    low = TLanes.Add32(low, TLanes.Add32(TLanes.Madd(TLanes.UnpackLow(a0, a1), t01), TLanes.Madd(TLanes.UnpackLow(a6, a7), t67)));
                    high = TLanes.Add32(high, TLanes.Add32(TLanes.Madd(TLanes.UnpackHigh(a0, a1), t01), TLanes.Madd(TLanes.UnpackHigh(a6, a7), t67)));
                }

                TLanes result = TLanes.Pack(TLanes.Shift32(low, shift), TLanes.Shift32(high, shift));
                TLanes.Store(result, ref Unsafe.Add(ref destination, (y * destinationStride) + x));
            }
        }
    }

    // (source << left) - bias, for a zero fraction in the first pass.
    private static void Scaled<TPixel>(
        ref TPixel source, int sourceStride, ref short destination, int destinationStride, int width, int height, int left, int bias, int bits)
        where TPixel : unmanaged
    {
        if (destinationStride >= 32 && bits >= 512)
        {
            Scaled<Av1Lanes512, TPixel>(ref source, sourceStride, ref destination, destinationStride, height, left, bias);
        }
        else if (destinationStride >= 16 && bits >= 256)
        {
            Scaled<Av1Lanes256, TPixel>(ref source, sourceStride, ref destination, destinationStride, height, left, bias);
        }
        else
        {
            Scaled<Av1Lanes128, TPixel>(ref source, sourceStride, ref destination, destinationStride, height, left, bias);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Scaled<TLanes, TPixel>(
        ref TPixel source, int sourceStride, ref short destination, int stride, int height, int left, int bias)
        where TLanes : struct, IAv1Lanes<TLanes>
        where TPixel : unmanaged
    {
        TLanes subtract = TLanes.Create((short)bias);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < stride; x += TLanes.Count)
            {
                TLanes value = TLanes.ShiftLeft(Load<TLanes, TPixel>(ref Unsafe.Add(ref source, (y * sourceStride) + x)), left);
                TLanes.Store(TLanes.Subtract(value, subtract), ref Unsafe.Add(ref destination, (y * stride) + x));
            }
        }
    }

    // Round2( intermediate, shift ) - bias, for a zero fraction in the second pass.
    private static void Shifted(ref short source, ref short destination, int stride, int height, int shift, int bias, int bits)
    {
        if (stride >= 32 && bits >= 512)
        {
            Shifted<Av1Lanes512>(ref source, ref destination, stride, height, shift, bias);
        }
        else if (stride >= 16 && bits >= 256)
        {
            Shifted<Av1Lanes256>(ref source, ref destination, stride, height, shift, bias);
        }
        else
        {
            Shifted<Av1Lanes128>(ref source, ref destination, stride, height, shift, bias);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Shifted<TLanes>(ref short source, ref short destination, int stride, int height, int shift, int bias)
        where TLanes : struct, IAv1Lanes<TLanes>
    {
        // The intermediate values are far from the ends of 16 bits, so the rounding cannot overflow.
        TLanes add = TLanes.Create((short)((shift == 0 ? 0 : 1 << (shift - 1)) - (bias << shift)));
        for (int i = 0; i < height * stride; i += TLanes.Count)
        {
            TLanes value = TLanes.Load(ref Unsafe.Add(ref source, i));
            TLanes.Store(TLanes.ShiftRight(TLanes.Add(value, add), shift), ref Unsafe.Add(ref destination, i));
        }
    }

    // Writes the first `count` lanes as samples: count is 2, 4 or TLanes.Count.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreSamples<TLanes, TPixel>(TLanes value, ref TPixel destination, int count)
        where TLanes : struct, IAv1Lanes<TLanes>
        where TPixel : unmanaged
    {
        if (count >= TLanes.Count)
        {
            if (Unsafe.SizeOf<TPixel>() == 1)
            {
                TLanes.Narrow(value, ref Unsafe.As<TPixel, byte>(ref destination));
            }
            else
            {
                TLanes.Store(value, ref Unsafe.As<TPixel, short>(ref destination));
            }

            return;
        }

        Unsafe.SkipInit(out Vector128<short> held);
        ref short lanes = ref Unsafe.As<Vector128<short>, short>(ref held);
        TLanes.Store(value, ref lanes);
        for (int i = 0; i < count; i++)
        {
            if (Unsafe.SizeOf<TPixel>() == 1)
            {
                Unsafe.As<TPixel, byte>(ref Unsafe.Add(ref destination, i)) = (byte)Math.Clamp((int)Unsafe.Add(ref lanes, i), 0, 255);
            }
            else
            {
                Unsafe.As<TPixel, ushort>(ref Unsafe.Add(ref destination, i)) = (ushort)Unsafe.Add(ref lanes, i);
            }
        }
    }

    /// <summary>Writes a prediction that is neither compound nor blended: its samples, clipped.</summary>
    public static void Store<TPixel>(ref short prediction, ref TPixel destination, int stride, int width, int height, int max, int bits)
        where TPixel : unmanaged
    {
        if (bits == 0)
        {
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int value = Math.Clamp((int)Unsafe.Add(ref prediction, (y * PredictionStride(width)) + x), 0, max);
                    Put(ref Unsafe.Add(ref destination, (y * stride) + x), value);
                }
            }
        }
        else if (width >= 32 && bits >= 512)
        {
            Store<Av1Lanes512, TPixel>(ref prediction, ref destination, stride, width, height, max);
        }
        else if (width >= 16 && bits >= 256)
        {
            Store<Av1Lanes256, TPixel>(ref prediction, ref destination, stride, width, height, max);
        }
        else
        {
            Store<Av1Lanes128, TPixel>(ref prediction, ref destination, stride, width, height, max);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Store<TLanes, TPixel>(ref short prediction, ref TPixel destination, int stride, int width, int height, int max)
        where TLanes : struct, IAv1Lanes<TLanes>
        where TPixel : unmanaged
    {
        int predictionStride = PredictionStride(width);
        TLanes zero = TLanes.Create(0);
        TLanes high = TLanes.Create((short)max);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += TLanes.Count)
            {
                TLanes value = TLanes.Load(ref Unsafe.Add(ref prediction, (y * predictionStride) + x));
                value = TLanes.Min(TLanes.Max(value, zero), high);
                StoreSamples(value, ref Unsafe.Add(ref destination, (y * stride) + x), width);
            }
        }
    }

    /// <summary>
    /// Writes <c>Clip( Round2( w0 * p0 + w1 * p1, shift ) )</c> of two compound predictions, where the weights are either the
    /// two given or, with a mask, its value and 64 less its value.
    /// </summary>
    /// <param name="mask">A mask of <paramref name="maskStride"/> to a row, or a null reference.</param>
    public static void Compound<TPixel>(
        ref short p0, ref short p1, ref byte mask, int maskStride, int weight0, int weight1, int shift,
        ref TPixel destination, int stride, int width, int height, int max, int bits)
        where TPixel : unmanaged
    {
        if (bits == 0)
        {
            bool masked = !Unsafe.IsNullRef(ref mask);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int at = (y * PredictionStride(width)) + x;
                    int m = masked ? Unsafe.Add(ref mask, (y * maskStride) + x) : weight0;
                    int n = masked ? 64 - m : weight1;
                    int sum = (m * (Unsafe.Add(ref p0, at) + CompoundBias)) + (n * (Unsafe.Add(ref p1, at) + CompoundBias));
                    Put(ref Unsafe.Add(ref destination, (y * stride) + x), Math.Clamp((sum + (1 << (shift - 1))) >> shift, 0, max));
                }
            }
        }
        else if (width >= 32 && bits >= 512)
        {
            Compound<Av1Lanes512, TPixel>(ref p0, ref p1, ref mask, maskStride, weight0, weight1, shift, ref destination, stride, width, height, max);
        }
        else if (width >= 16 && bits >= 256)
        {
            Compound<Av1Lanes256, TPixel>(ref p0, ref p1, ref mask, maskStride, weight0, weight1, shift, ref destination, stride, width, height, max);
        }
        else
        {
            Compound<Av1Lanes128, TPixel>(ref p0, ref p1, ref mask, maskStride, weight0, weight1, shift, ref destination, stride, width, height, max);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Compound<TLanes, TPixel>(
        ref short p0, ref short p1, ref byte mask, int maskStride, int weight0, int weight1, int shift,
        ref TPixel destination, int stride, int width, int height, int max)
        where TLanes : struct, IAv1Lanes<TLanes>
        where TPixel : unmanaged
    {
        bool masked = !Unsafe.IsNullRef(ref mask);
        int predictionStride = PredictionStride(width);
        TLanes zero = TLanes.Create(0);
        TLanes high = TLanes.Create((short)max);
        TLanes sixtyFour = TLanes.Create(64);

        // Puts back the bias of both, weighted.
        TLanes add = TLanes.Create32((1 << (shift - 1)) + (CompoundBias * (masked ? 64 : weight0 + weight1)));
        TLanes m = TLanes.Create((short)weight0);
        TLanes n = TLanes.Create((short)weight1);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += TLanes.Count)
            {
                int at = (y * predictionStride) + x;
                TLanes a = TLanes.Load(ref Unsafe.Add(ref p0, at));
                TLanes b = TLanes.Load(ref Unsafe.Add(ref p1, at));
                if (masked)
                {
                    m = TLanes.Widen(ref Unsafe.Add(ref mask, (y * maskStride) + x));
                    n = TLanes.Subtract(sixtyFour, m);
                }

                TLanes low = TLanes.Add32(TLanes.Madd(TLanes.UnpackLow(a, b), TLanes.UnpackLow(m, n)), add);
                TLanes upper = TLanes.Add32(TLanes.Madd(TLanes.UnpackHigh(a, b), TLanes.UnpackHigh(m, n)), add);
                TLanes value = TLanes.Pack(TLanes.Shift32(low, shift), TLanes.Shift32(upper, shift));
                value = TLanes.Min(TLanes.Max(value, zero), high);
                StoreSamples(value, ref Unsafe.Add(ref destination, (y * stride) + x), width);
            }
        }
    }

    /// <summary>
    /// Blends a prediction over the samples at the destination:
    /// <c>Round2( m * sample + (64 - m) * Clip( Round2( p, post ) ), 6 )</c>. The inter-intra and overlapped motion blends.
    /// </summary>
    public static void BlendOver<TPixel>(
        ref short prediction, int predictionStride, int post, ref byte mask, int maskStride,
        ref TPixel destination, int stride, int width, int height, int max, int bits)
        where TPixel : unmanaged
    {
        if (bits == 0)
        {
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int other = Unsafe.Add(ref prediction, (y * predictionStride) + x);
                    other = Math.Clamp(post == 0 ? other : (other + (1 << (post - 1))) >> post, 0, max);
                    int m = Unsafe.Add(ref mask, (y * maskStride) + x);
                    ref TPixel to = ref Unsafe.Add(ref destination, (y * stride) + x);
                    Put(ref to, ((m * Get(ref to)) + ((64 - m) * other) + 32) >> 6);
                }
            }
        }
        else if (width >= 32 && bits >= 512)
        {
            BlendOver<Av1Lanes512, TPixel>(ref prediction, predictionStride, post, ref mask, maskStride, ref destination, stride, width, height, max);
        }
        else if (width >= 16 && bits >= 256)
        {
            BlendOver<Av1Lanes256, TPixel>(ref prediction, predictionStride, post, ref mask, maskStride, ref destination, stride, width, height, max);
        }
        else
        {
            BlendOver<Av1Lanes128, TPixel>(ref prediction, predictionStride, post, ref mask, maskStride, ref destination, stride, width, height, max);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BlendOver<TLanes, TPixel>(
        ref short prediction, int predictionStride, int post, ref byte mask, int maskStride,
        ref TPixel destination, int stride, int width, int height, int max)
        where TLanes : struct, IAv1Lanes<TLanes>
        where TPixel : unmanaged
    {
        TLanes zero = TLanes.Create(0);
        TLanes high = TLanes.Create((short)max);
        TLanes sixtyFour = TLanes.Create(64);
        TLanes rounding = TLanes.Create((short)(post == 0 ? 0 : 1 << (post - 1)));
        TLanes add = TLanes.Create32(32);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x += TLanes.Count)
            {
                ref TPixel to = ref Unsafe.Add(ref destination, (y * stride) + x);
                TLanes held;
                if (width >= TLanes.Count)
                {
                    held = Load<TLanes, TPixel>(ref to);
                }
                else
                {
                    held = LoadFew<TLanes, TPixel>(ref to, width);
                }

                TLanes other = TLanes.Load(ref Unsafe.Add(ref prediction, (y * predictionStride) + x));
                other = TLanes.ShiftRight(TLanes.Add(other, rounding), post);
                other = TLanes.Min(TLanes.Max(other, zero), high);
                TLanes m = TLanes.Widen(ref Unsafe.Add(ref mask, (y * maskStride) + x));
                TLanes n = TLanes.Subtract(sixtyFour, m);
                TLanes low = TLanes.Add32(TLanes.Madd(TLanes.UnpackLow(held, other), TLanes.UnpackLow(m, n)), add);
                TLanes upper = TLanes.Add32(TLanes.Madd(TLanes.UnpackHigh(held, other), TLanes.UnpackHigh(m, n)), add);
                StoreSamples(TLanes.Pack(TLanes.Shift32(low, 6), TLanes.Shift32(upper, 6)), ref to, width);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static TLanes LoadFew<TLanes, TPixel>(ref TPixel source, int count)
        where TLanes : struct, IAv1Lanes<TLanes>
        where TPixel : unmanaged
    {
        Vector128<short> held = default;
        ref short lanes = ref Unsafe.As<Vector128<short>, short>(ref held);
        for (int i = 0; i < count; i++)
        {
            Unsafe.Add(ref lanes, i) = Unsafe.SizeOf<TPixel>() == 1
                ? Unsafe.As<TPixel, byte>(ref Unsafe.Add(ref source, i))
                : Unsafe.As<TPixel, short>(ref Unsafe.Add(ref source, i));
        }

        return TLanes.Load(ref lanes);
    }

    /// <summary>The difference weighted mask (section 7.11.3.12), <paramref name="width"/> to a row. The width is 8 or more.</summary>
    public static void DifferenceMask(
        ref short p0, ref short p1, ref byte mask, int width, int height, bool inverse, int shift, int bits)
    {
        if (bits == 0)
        {
            for (int i = 0; i < width * height; i++)
            {
                int difference = Math.Abs(Unsafe.Add(ref p0, i) - Unsafe.Add(ref p1, i));
                difference = (difference + (1 << (shift - 1))) >> shift;
                int m = Math.Clamp(38 + (difference / 16), 0, 64);
                Unsafe.Add(ref mask, i) = (byte)(inverse ? 64 - m : m);
            }
        }
        else if (width >= 32 && bits >= 512)
        {
            DifferenceMask<Av1Lanes512>(ref p0, ref p1, ref mask, width, height, inverse, shift);
        }
        else if (width >= 16 && bits >= 256)
        {
            DifferenceMask<Av1Lanes256>(ref p0, ref p1, ref mask, width, height, inverse, shift);
        }
        else
        {
            DifferenceMask<Av1Lanes128>(ref p0, ref p1, ref mask, width, height, inverse, shift);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DifferenceMask<TLanes>(ref short p0, ref short p1, ref byte mask, int width, int height, bool inverse, int shift)
        where TLanes : struct, IAv1Lanes<TLanes>
    {
        TLanes rounding = TLanes.Create((short)(1 << (shift - 1)));
        TLanes floor = TLanes.Create(38);
        TLanes sixtyFour = TLanes.Create(64);
        for (int i = 0; i < width * height; i += TLanes.Count)
        {
            TLanes a = TLanes.Load(ref Unsafe.Add(ref p0, i));
            TLanes b = TLanes.Load(ref Unsafe.Add(ref p1, i));

            // The difference of two predictions fits 16 unsigned bits.
            TLanes difference = TLanes.Subtract(TLanes.Max(a, b), TLanes.Min(a, b));
            difference = TLanes.ShiftRightLogical(TLanes.Add(difference, rounding), shift);
            TLanes m = TLanes.Min(TLanes.Add(floor, TLanes.ShiftRightLogical(difference, 4)), sixtyFour);
            if (inverse)
            {
                m = TLanes.Subtract(sixtyFour, m);
            }

            TLanes.Narrow(m, ref Unsafe.Add(ref mask, i));
        }
    }
}
