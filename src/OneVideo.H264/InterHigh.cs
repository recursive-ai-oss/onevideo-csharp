using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// <see cref="InterPrediction"/> for samples of 9 or 10 bits, held in 16. Strides are in samples and <c>max</c> is the largest
/// sample value, at most 1023. The <c>Scalar</c> methods follow the specification and are the reference for the vector ones.
/// </summary>
internal static unsafe class InterHigh
{
    // A six tap sum lies in -10 * 1023 to 42 * 1023: 53196 values, so wrapping 16-bit arithmetic holds it exactly once it is
    // moved up by this multiple of 32 and read as unsigned.
    private const int TapBias = 320 * 32;

    // Moves the same sum into the range of a signed 16-bit value.
    private const int StoreBias = 16384;

    private static int Tap(int a, int b, int c, int d, int e, int f) => a - (5 * b) + (20 * c) + (20 * d) - (5 * e) + f;

    private static ushort Clip(int value, int max) => (ushort)Math.Clamp(value, 0, max);

    /// <inheritdoc cref="InterPrediction.Luma"/>
    public static void Luma(ushort* s, int sourceStride, ushort* d, int stride, int width, int height, int fx, int fy, int max)
    {
        if (fx == 0 && fy == 0)
        {
            Copy(s, sourceStride, d, stride, width, height);
        }
        else if (!Vector128.IsHardwareAccelerated)
        {
            LumaScalar(s, sourceStride, d, stride, width, height, fx, fy, max);
        }
        else if (width == 16 && Vector256.IsHardwareAccelerated)
        {
            LumaVector<Shorts16>(s, sourceStride, d, stride, width, height, fx, fy, max);
        }
        else if (width >= 8)
        {
            LumaVector<Shorts128<Eight>>(s, sourceStride, d, stride, width, height, fx, fy, max);
        }
        else
        {
            LumaVector<Shorts128<Four>>(s, sourceStride, d, stride, width, height, fx, fy, max);
        }
    }

    public static void Copy(ushort* s, int sourceStride, ushort* d, int stride, int width, int height)
    {
        for (int y = 0; y < height; y++, s += sourceStride, d += stride)
        {
            Unsafe.CopyBlockUnaligned(d, s, (uint)(width * sizeof(ushort)));
        }
    }

    [SkipLocalsInit]
    public static void LumaScalar(ushort* s, int sourceStride, ushort* d, int stride, int width, int height, int fx, int fy, int max)
    {
        if (fx == 0 && fy == 0)
        {
            Copy(s, sourceStride, d, stride, width, height);
            return;
        }

        if (fy == 0 || fx == 0 || ((fx & 1) != 0 && (fy & 1) != 0))
        {
            for (int y = 0; y < height; y++, d += stride)
            {
                for (int x = 0; x < width; x++)
                {
                    ushort* p = s + (y * sourceStride) + x;
                    int value;
                    if (fy == 0)
                    {
                        value = Half(p, 1, max);
                        value = fx == 2 ? value : (value + p[fx >> 1] + 1) >> 1;
                    }
                    else if (fx == 0)
                    {
                        value = Half(p, sourceStride, max);
                        value = fy == 2 ? value : (value + p[(fy >> 1) * sourceStride] + 1) >> 1;
                    }
                    else
                    {
                        value = (Half(p + ((fy >> 1) * sourceStride), 1, max) + Half(p + (fx >> 1), sourceStride, max) + 1) >> 1;
                    }

                    d[x] = (ushort)value;
                }
            }

            return;
        }

        // The positions around the centre half sample j, from unrounded horizontal intermediates.
        int* intermediate = stackalloc int[21 * 16];
        ushort* from = s - (2 * sourceStride);
        for (int y = 0; y < height + 5; y++, from += sourceStride)
        {
            for (int x = 0; x < width; x++)
            {
                intermediate[(y * 16) + x] = Tap(from[x - 2], from[x - 1], from[x], from[x + 1], from[x + 2], from[x + 3]);
            }
        }

        for (int y = 0; y < height; y++, d += stride, s += sourceStride)
        {
            int* m = intermediate + (y * 16);
            for (int x = 0; x < width; x++)
            {
                int j = Clip((Tap(m[x], m[x + 16], m[x + 32], m[x + 48], m[x + 64], m[x + 80]) + 512) >> 10, max);
                int value = j;
                if (fx != 2)
                {
                    value = (j + Half(s + x + (fx >> 1), sourceStride, max) + 1) >> 1;
                }
                else if (fy != 2)
                {
                    value = (j + Clip((m[x + (16 * (2 + (fy >> 1)))] + 16) >> 5, max) + 1) >> 1;
                }

                d[x] = (ushort)value;
            }
        }
    }

    private static int Half(ushort* s, int step, int max) =>
        Clip((Tap(s[-2 * step], s[-step], s[0], s[step], s[2 * step], s[3 * step]) + 16) >> 5, max);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Load<V>(ushort* p)
        where V : struct, IShorts<V> => V.Load((short*)p);

    /// <summary>Rounds, scales down and clips a six tap sum.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Round<V>(V sum, int max)
        where V : struct, IShorts<V> =>
        V.Min(V.Max(V.ShiftRightLogical(sum + V.Create(16 + TapBias), 5) - V.Create(TapBias / 32), V.Create(0)), V.Create(max));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Average<V>(V a, V b)
        where V : struct, IShorts<V> => (a + b + V.Create(1)) >> 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Half<V>(ushort* s, int step, int max)
        where V : struct, IShorts<V> =>
        Round(InterKernels.Tap(Load<V>(s - (2 * step)), Load<V>(s - step), Load<V>(s), Load<V>(s + step), Load<V>(s + (2 * step)), Load<V>(s + (3 * step))), max);

    private static void LumaVector<V>(ushort* s, int sourceStride, ushort* d, int stride, int width, int height, int fx, int fy, int max)
        where V : struct, IShorts<V>
    {
        if (fy == 0)
        {
            for (int y = 0; y < height; y++, s += sourceStride, d += stride)
            {
                for (int x = 0; x < width; x += V.Count)
                {
                    V half = Half<V>(s + x, 1, max);
                    V.Store(fx == 2 ? half : Average(half, Load<V>(s + x + (fx >> 1))), (short*)(d + x));
                }
            }
        }
        else if (fx == 0)
        {
            for (int x = 0; x < width; x += V.Count)
            {
                // The five rows above the next one carry over from row to row.
                ushort* from = s + x - (2 * sourceStride);
                V a = Load<V>(from), b = Load<V>(from + sourceStride), c = Load<V>(from + (2 * sourceStride));
                V e = Load<V>(from + (3 * sourceStride)), f = Load<V>(from + (4 * sourceStride));
                ushort* next = from + (5 * sourceStride);
                ushort* to = d + x;
                for (int y = 0; y < height; y++, next += sourceStride, to += stride)
                {
                    V g = Load<V>(next);
                    V half = Round(InterKernels.Tap(a, b, c, e, f, g), max);
                    if (fy != 2)
                    {
                        half = Average(half, fy == 1 ? c : e);
                    }

                    V.Store(half, (short*)to);
                    a = b;
                    b = c;
                    c = e;
                    e = f;
                    f = g;
                }
            }
        }
        else if ((fx & 1) != 0 && (fy & 1) != 0)
        {
            ushort* horizontal = s + ((fy >> 1) * sourceStride);
            ushort* vertical = s + (fx >> 1);
            for (int y = 0; y < height; y++, horizontal += sourceStride, vertical += sourceStride, d += stride)
            {
                for (int x = 0; x < width; x += V.Count)
                {
                    V.Store(Average(Half<V>(horizontal + x, 1, max), Half<V>(vertical + x, sourceStride, max)), (short*)(d + x));
                }
            }
        }
        else
        {
            Centre<V>(s, sourceStride, d, stride, width, height, fx, fy, max);
        }
    }

    [SkipLocalsInit]
    private static void Centre<V>(ushort* s, int sourceStride, ushort* d, int stride, int width, int height, int fx, int fy, int max)
        where V : struct, IShorts<V>
    {
        // The horizontal sums, less StoreBias.
        short* intermediate = stackalloc short[21 * 16];
        short* centre = stackalloc short[16];
        ushort* from = s - (2 * sourceStride);
        for (int y = 0; y < height + 5; y++, from += sourceStride)
        {
            for (int x = 0; x < width; x += V.Count)
            {
                ushort* p = from + x;
                V sum = InterKernels.Tap(Load<V>(p - 2), Load<V>(p - 1), Load<V>(p), Load<V>(p + 1), Load<V>(p + 2), Load<V>(p + 3));
                V.Store(sum - V.Create(StoreBias), intermediate + (y * 16) + x);
            }
        }

        // The six taps add up to 32.
        Vector128<int> round = Vector128.Create(512 + (32 * StoreBias));
        Vector128<int> most = Vector128.Create(max);
        for (int y = 0; y < height; y++, d += stride, s += sourceStride)
        {
            short* m = intermediate + (y * 16);

            // The second pass needs 32 bits.
            for (int x = 0; x < width; x += 4)
            {
                Vector128<int> a = Widen(m + x) + Widen(m + x + 80);
                Vector128<int> b = Widen(m + x + 16) + Widen(m + x + 64);
                Vector128<int> c = Widen(m + x + 32) + Widen(m + x + 48);
                Vector128<int> t = (c << 2) - b;
                Vector128<int> j = Vector128.Min(Vector128.Max((a + (t << 2) + t + round) >> 10, Vector128<int>.Zero), most);
                Vector128<short> narrow = Vector128.Narrow(j, j);
                Unsafe.WriteUnaligned(centre + x, narrow.AsUInt64().ToScalar());
            }

            for (int x = 0; x < width; x += V.Count)
            {
                V value = V.Load(centre + x);
                if (fx != 2)
                {
                    value = Average(value, Half<V>(s + x + (fx >> 1), sourceStride, max));
                }
                else if (fy != 2)
                {
                    value = Average(value, Round(V.Load(m + x + (16 * (2 + (fy >> 1)))) + V.Create(StoreBias), max));
                }

                V.Store(value, (short*)(d + x));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Widen(short* p) =>
        Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(p)).AsInt16());

    /// <inheritdoc cref="InterPrediction.Chroma"/>
    public static void Chroma(ushort* s, int sourceStride, ushort* d, int stride, int width, int height, int fx, int fy)
    {
        if (fx == 0 && fy == 0)
        {
            Copy(s, sourceStride, d, stride, width, height);
        }
        else if (!Vector128.IsHardwareAccelerated)
        {
            ChromaScalar(s, sourceStride, d, stride, width, height, fx, fy);
        }
        else if (width == 8)
        {
            ChromaVector<Shorts128<Eight>>(s, sourceStride, d, stride, width, height, fx, fy);
        }
        else if (width == 4)
        {
            ChromaVector<Shorts128<Four>>(s, sourceStride, d, stride, width, height, fx, fy);
        }
        else
        {
            ChromaVector<Shorts128<Two>>(s, sourceStride, d, stride, width, height, fx, fy);
        }
    }

    public static void ChromaScalar(ushort* s, int sourceStride, ushort* d, int stride, int width, int height, int fx, int fy)
    {
        int a = (8 - fx) * (8 - fy);
        int b = fx * (8 - fy);
        int c = (8 - fx) * fy;
        int e = fx * fy;
        for (int y = 0; y < height; y++, s += sourceStride, d += stride)
        {
            ushort* below = s + sourceStride;
            for (int x = 0; x < width; x++)
            {
                d[x] = (ushort)(((a * s[x]) + (b * s[x + 1]) + (c * below[x]) + (e * below[x + 1]) + 32) >> 6);
            }
        }
    }

    // 64 times the largest sample, and the rounding, still fit 16 bits unsigned. A weight of zero leaves its sample unread,
    // as the two tap positions need.
    private static void ChromaVector<V>(ushort* s, int sourceStride, ushort* d, int stride, int width, int height, int fx, int fy)
        where V : struct, IShorts<V>
    {
        V round = V.Create(32);
        if (fx == 0 || fy == 0)
        {
            int step = fx != 0 ? 1 : sourceStride;
            int fraction = fx | fy;
            V near = V.Create(8 * (8 - fraction));
            V far = V.Create(8 * fraction);
            for (int y = 0; y < height; y++, s += sourceStride, d += stride)
            {
                for (int x = 0; x < width; x += V.Count)
                {
                    V.Store(V.ShiftRightLogical((near * Load<V>(s + x)) + (far * Load<V>(s + x + step)) + round, 6), (short*)(d + x));
                }
            }

            return;
        }

        V a = V.Create((8 - fx) * (8 - fy));
        V b = V.Create(fx * (8 - fy));
        V c = V.Create((8 - fx) * fy);
        V e = V.Create(fx * fy);
        for (int y = 0; y < height; y++, s += sourceStride, d += stride)
        {
            ushort* below = s + sourceStride;
            for (int x = 0; x < width; x += V.Count)
            {
                V sum = (a * Load<V>(s + x)) + (b * Load<V>(s + x + 1)) + (c * Load<V>(below + x)) + (e * Load<V>(below + x + 1)) + round;
                V.Store(V.ShiftRightLogical(sum, 6), (short*)(d + x));
            }
        }
    }

    /// <inheritdoc cref="InterPrediction.Average"/>
    public static void Average(ushort* d, int stride, ushort* other, int otherStride, int width, int height)
    {
        if (!Vector128.IsHardwareAccelerated)
        {
            AverageScalar(d, stride, other, otherStride, width, height);
        }
        else if (width >= 8)
        {
            AverageVector<Shorts128<Eight>>(d, stride, other, otherStride, width, height);
        }
        else if (width == 4)
        {
            AverageVector<Shorts128<Four>>(d, stride, other, otherStride, width, height);
        }
        else
        {
            AverageVector<Shorts128<Two>>(d, stride, other, otherStride, width, height);
        }
    }

    public static void AverageScalar(ushort* d, int stride, ushort* other, int otherStride, int width, int height)
    {
        for (int y = 0; y < height; y++, d += stride, other += otherStride)
        {
            for (int x = 0; x < width; x++)
            {
                d[x] = (ushort)((d[x] + other[x] + 1) >> 1);
            }
        }
    }

    private static void AverageVector<V>(ushort* d, int stride, ushort* other, int otherStride, int width, int height)
        where V : struct, IShorts<V>
    {
        for (int y = 0; y < height; y++, d += stride, other += otherStride)
        {
            for (int x = 0; x < width; x += V.Count)
            {
                V.Store(Average(Load<V>(d + x), Load<V>(other + x)), (short*)(d + x));
            }
        }
    }

    /// <inheritdoc cref="InterPrediction.Weight"/>
    public static void Weight(ushort* d, int stride, int width, int height, int logDenominator, int weight, int offset, int max)
    {
        if (!Vector128.IsHardwareAccelerated || width < 4)
        {
            WeightScalar(d, stride, width, height, logDenominator, weight, offset, max);
            return;
        }

        Vector128<int> w = Vector128.Create(weight);
        Vector128<int> round = Vector128.Create(logDenominator >= 1 ? 1 << (logDenominator - 1) : 0);
        Vector128<int> o = Vector128.Create(offset);
        Vector128<int> most = Vector128.Create(max);
        for (int y = 0; y < height; y++, d += stride)
        {
            for (int x = 0; x < width; x += 4)
            {
                Vector128<int> value = (((Widen((short*)(d + x)) * w) + round) >> logDenominator) + o;
                Store(d + x, Vector128.Min(Vector128.Max(value, Vector128<int>.Zero), most));
            }
        }
    }

    public static void WeightScalar(ushort* d, int stride, int width, int height, int logDenominator, int weight, int offset, int max)
    {
        int round = logDenominator >= 1 ? 1 << (logDenominator - 1) : 0;
        for (int y = 0; y < height; y++, d += stride)
        {
            for (int x = 0; x < width; x++)
            {
                d[x] = Clip((((d[x] * weight) + round) >> logDenominator) + offset, max);
            }
        }
    }

    /// <inheritdoc cref="InterPrediction.WeightBoth"/>
    public static void WeightBoth(ushort* d, int stride, ushort* other, int otherStride, int width, int height, int logDenominator, int weight0, int weight1, int offset, int max)
    {
        if (!Vector128.IsHardwareAccelerated || width < 4)
        {
            WeightBothScalar(d, stride, other, otherStride, width, height, logDenominator, weight0, weight1, offset, max);
            return;
        }

        Vector128<int> w0 = Vector128.Create(weight0);
        Vector128<int> w1 = Vector128.Create(weight1);
        Vector128<int> round = Vector128.Create(1 << logDenominator);
        Vector128<int> o = Vector128.Create(offset);
        Vector128<int> most = Vector128.Create(max);
        for (int y = 0; y < height; y++, d += stride, other += otherStride)
        {
            for (int x = 0; x < width; x += 4)
            {
                Vector128<int> sum = (Widen((short*)(d + x)) * w0) + (Widen((short*)(other + x)) * w1) + round;
                Store(d + x, Vector128.Min(Vector128.Max((sum >> (logDenominator + 1)) + o, Vector128<int>.Zero), most));
            }
        }
    }

    public static void WeightBothScalar(ushort* d, int stride, ushort* other, int otherStride, int width, int height, int logDenominator, int weight0, int weight1, int offset, int max)
    {
        for (int y = 0; y < height; y++, d += stride, other += otherStride)
        {
            for (int x = 0; x < width; x++)
            {
                d[x] = Clip((((d[x] * weight0) + (other[x] * weight1) + (1 << logDenominator)) >> (logDenominator + 1)) + offset, max);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store(ushort* d, Vector128<int> value) =>
        Unsafe.WriteUnaligned(d, Vector128.Narrow(value.AsUInt32(), value.AsUInt32()).AsUInt64().ToScalar());
}
