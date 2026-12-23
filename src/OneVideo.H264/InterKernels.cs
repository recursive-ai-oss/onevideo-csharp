using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// The vector forms of <see cref="InterPrediction"/>'s scalar kernels, with the same results. A width must be a multiple of
/// <c>V.Count</c>, and they read the same samples of the source as the scalar forms.
/// </summary>
internal static unsafe class InterKernels
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static V Tap<V>(V a, V b, V c, V d, V e, V f)
        where V : struct, IShorts<V>
    {
        V t = ((c + d) << 2) - (b + e);
        return a + f + (t << 2) + t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Clip<V>(V value)
        where V : struct, IShorts<V> => V.Min(V.Max(value, V.Create(0)), V.Create(255));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Average<V>(V a, V b)
        where V : struct, IShorts<V> => (a + b + V.Create(1)) >> 1;

    /// <summary>The clipped half sample between <c>s</c> and the sample one <paramref name="step"/> after it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Half<V>(byte* s, int step)
        where V : struct, IShorts<V>
    {
        V sum = Tap(V.Load(s - (2 * step)), V.Load(s - step), V.Load(s), V.Load(s + step), V.Load(s + (2 * step)), V.Load(s + (3 * step)));
        return Clip((sum + V.Create(16)) >> 5);
    }

    public static void Luma<V>(byte* s, int sourceStride, byte* d, int stride, int width, int height, int fx, int fy)
        where V : struct, IShorts<V>
    {
        if (fy == 0)
        {
            for (int y = 0; y < height; y++, s += sourceStride, d += stride)
            {
                for (int x = 0; x < width; x += V.Count)
                {
                    V half = Half<V>(s + x, 1);
                    V.Store(fx == 2 ? half : Average(half, V.Load(s + x + (fx >> 1))), d + x);
                }
            }
        }
        else if (fx == 0)
        {
            for (int x = 0; x < width; x += V.Count)
            {
                // The five rows above the next one carry over from row to row.
                byte* from = s + x - (2 * sourceStride);
                V a = V.Load(from), b = V.Load(from + sourceStride), c = V.Load(from + (2 * sourceStride));
                V e = V.Load(from + (3 * sourceStride)), f = V.Load(from + (4 * sourceStride));
                byte* next = from + (5 * sourceStride);
                byte* to = d + x;
                for (int y = 0; y < height; y++, next += sourceStride, to += stride)
                {
                    V g = V.Load(next);
                    V half = Clip((Tap(a, b, c, e, f, g) + V.Create(16)) >> 5);
                    if (fy != 2)
                    {
                        half = Average(half, fy == 1 ? c : e);
                    }

                    V.Store(half, to);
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
            byte* horizontal = s + ((fy >> 1) * sourceStride);
            byte* vertical = s + (fx >> 1);
            for (int y = 0; y < height; y++, horizontal += sourceStride, vertical += sourceStride, d += stride)
            {
                for (int x = 0; x < width; x += V.Count)
                {
                    V.Store(Average(Half<V>(horizontal + x, 1), Half<V>(vertical + x, sourceStride)), d + x);
                }
            }
        }
        else
        {
            Centre<V>(s, sourceStride, d, stride, width, height, fx, fy);
        }
    }

    [SkipLocalsInit]
    private static void Centre<V>(byte* s, int sourceStride, byte* d, int stride, int width, int height, int fx, int fy)
        where V : struct, IShorts<V>
    {
        short* intermediate = stackalloc short[21 * 16];
        byte* from = s - (2 * sourceStride);
        for (int y = 0; y < height + 5; y++, from += sourceStride)
        {
            for (int x = 0; x < width; x += V.Count)
            {
                byte* p = from + x;
                V.Store(Tap(V.Load(p - 2), V.Load(p - 1), V.Load(p), V.Load(p + 1), V.Load(p + 2), V.Load(p + 3)), intermediate + (y * 16) + x);
            }
        }

        for (int y = 0; y < height; y++, d += stride, s += sourceStride)
        {
            short* m = intermediate + (y * 16);
            for (int x = 0; x < width; x += V.Count)
            {
                V a = V.Load(m + x) + V.Load(m + x + 80);
                V b = V.Load(m + x + 16) + V.Load(m + x + 64);
                V c = V.Load(m + x + 32) + V.Load(m + x + 48);

                // floor((a - 5b + 20c + 512) / 1024) in 16 bits, by nesting the divisions. The one sum that can leave the
                // range only does so for results that clip to 255 either way.
                V t = V.AddSaturate((a - b) >> 2, c - b);
                V value = Clip(((t >> 2) + c + V.Create(32)) >> 6);
                if (fx != 2)
                {
                    value = Average(value, Half<V>(s + x + (fx >> 1), sourceStride));
                }
                else if (fy != 2)
                {
                    value = Average(value, Clip((V.Load(m + x + (16 * (2 + (fy >> 1)))) + V.Create(16)) >> 5));
                }

                V.Store(value, d + x);
            }
        }
    }

    public static void Chroma<V>(byte* s, int sourceStride, byte* d, int stride, int width, int height, int fx, int fy)
        where V : struct, IShorts<V>
    {
        V round = V.Create(32);
        if (fx == 0 || fy == 0)
        {
            // Two taps: the sample and its neighbour across or below.
            int step = fx != 0 ? 1 : sourceStride;
            int fraction = fx | fy;
            V near = V.Create(8 * (8 - fraction));
            V far = V.Create(8 * fraction);
            for (int y = 0; y < height; y++, s += sourceStride, d += stride)
            {
                for (int x = 0; x < width; x += V.Count)
                {
                    V.Store(((near * V.Load(s + x)) + (far * V.Load(s + x + step)) + round) >> 6, d + x);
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
            byte* below = s + sourceStride;
            for (int x = 0; x < width; x += V.Count)
            {
                V.Store(((a * V.Load(s + x)) + (b * V.Load(s + x + 1)) + (c * V.Load(below + x)) + (e * V.Load(below + x + 1)) + round) >> 6, d + x);
            }
        }
    }

    public static void Weight<V>(byte* d, int stride, int width, int height, int logDenominator, int weight, int offset)
        where V : struct, IShorts<V>
    {
        V w = V.Create(weight);
        V round = V.Create(logDenominator >= 1 ? 1 << (logDenominator - 1) : 0);
        V o = V.Create(offset);
        for (int y = 0; y < height; y++, d += stride)
        {
            for (int x = 0; x < width; x += V.Count)
            {
                V.Store(Clip((((V.Load(d + x) * w) + round) >> logDenominator) + o), d + x);
            }
        }
    }

    /// <summary>Whether every weighted sum of two samples stays within 16 bits.</summary>
    public static bool FitsShort(int logDenominator, int weight0, int weight1) =>
        (255 * (Math.Max(weight0, 0) + Math.Max(weight1, 0))) + (1 << logDenominator) <= short.MaxValue
        && 255 * (Math.Min(weight0, 0) + Math.Min(weight1, 0)) >= short.MinValue
        && Math.Abs(weight0) <= 128 && Math.Abs(weight1) <= 128;

    /// <summary>Only for weights that <see cref="FitsShort"/> accepts.</summary>
    public static void WeightBoth<V>(byte* d, int stride, byte* other, int otherStride, int width, int height, int logDenominator, int weight0, int weight1, int offset)
        where V : struct, IShorts<V>
    {
        V w0 = V.Create(weight0);
        V w1 = V.Create(weight1);
        V round = V.Create(1 << logDenominator);
        V o = V.Create(offset);
        for (int y = 0; y < height; y++, d += stride, other += otherStride)
        {
            for (int x = 0; x < width; x += V.Count)
            {
                V sum = (V.Load(d + x) * w0) + (V.Load(other + x) * w1) + round;
                V.Store(Clip((sum >> (logDenominator + 1)) + o), d + x);
            }
        }
    }

    /// <summary>A block of 2, 4, 8 or 16 bytes a row, copied.</summary>
    public static void Copy(byte* s, int sourceStride, byte* d, int stride, int width, int height)
    {
        switch (width)
        {
            case 16:
                for (int y = 0; y < height; y++, s += sourceStride, d += stride)
                {
                    Vector128.Load(s).Store(d);
                }

                break;
            case 8:
                for (int y = 0; y < height; y++, s += sourceStride, d += stride)
                {
                    Unsafe.WriteUnaligned(d, Unsafe.ReadUnaligned<ulong>(s));
                }

                break;
            case 4:
                for (int y = 0; y < height; y++, s += sourceStride, d += stride)
                {
                    Unsafe.WriteUnaligned(d, Unsafe.ReadUnaligned<uint>(s));
                }

                break;
            default:
                for (int y = 0; y < height; y++, s += sourceStride, d += stride)
                {
                    Unsafe.WriteUnaligned(d, Unsafe.ReadUnaligned<ushort>(s));
                }

                break;
        }
    }

    /// <summary>The rounded mean of <c>d</c> and <c>other</c>, for widths of 2, 4, 8 or 16.</summary>
    public static void Average(byte* d, int stride, byte* other, int otherStride, int width, int height)
    {
        // (a | b) - ((a ^ b) >> 1) is (a + b + 1) >> 1 byte by byte, without a carry between bytes.
        const ulong Low = 0x7f7f7f7f7f7f7f7f;
        for (int y = 0; y < height; y++, d += stride, other += otherStride)
        {
            if (width == 16)
            {
                Vector128<byte> a = Vector128.Load(d);
                Vector128<byte> b = Vector128.Load(other);
                ((a | b) - Vector128.ShiftRightLogical(a ^ b, 1)).Store(d);
            }
            else if (width == 8)
            {
                ulong a = Unsafe.ReadUnaligned<ulong>(d);
                ulong b = Unsafe.ReadUnaligned<ulong>(other);
                Unsafe.WriteUnaligned(d, (a | b) - (((a ^ b) >> 1) & Low));
            }
            else if (width == 4)
            {
                uint a = Unsafe.ReadUnaligned<uint>(d);
                uint b = Unsafe.ReadUnaligned<uint>(other);
                Unsafe.WriteUnaligned(d, (a | b) - (((a ^ b) >> 1) & unchecked((uint)Low)));
            }
            else
            {
                uint a = Unsafe.ReadUnaligned<ushort>(d);
                uint b = Unsafe.ReadUnaligned<ushort>(other);
                Unsafe.WriteUnaligned(d, (ushort)((a | b) - (((a ^ b) >> 1) & unchecked((uint)Low))));
            }
        }
    }
}
