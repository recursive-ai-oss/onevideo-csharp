using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// Fractional sample interpolation (clause 8.4.2.2) and weighted sample prediction (clause 8.4.2.3). The <c>Scalar</c> methods
/// follow the specification and are the reference for the vector kernels in <see cref="InterKernels"/>, which the others
/// choose by block width. Widths are 2 (chroma only), 4, 8 or 16.
/// </summary>
internal static unsafe class InterPrediction
{
    private static int Tap(int a, int b, int c, int d, int e, int f) => a - (5 * b) + (20 * c) + (20 * d) - (5 * e) + f;

    private static byte Clip(int value) => (byte)Math.Clamp(value, 0, 255);

    /// <summary>
    /// A block of at most 16x16 luma samples. <c>s</c> is the full sample at the block's position; two samples before and three
    /// after it in each direction must be readable.
    /// </summary>
    public static void Luma(byte* s, int sourceStride, byte* d, int stride, int width, int height, int fx, int fy)
    {
        if (fx == 0 && fy == 0)
        {
            InterKernels.Copy(s, sourceStride, d, stride, width, height);
        }
        else if (!Vector128.IsHardwareAccelerated)
        {
            LumaScalar(s, sourceStride, d, stride, width, height, fx, fy);
        }
        else if (width == 16 && Vector256.IsHardwareAccelerated)
        {
            InterKernels.Luma<Shorts16>(s, sourceStride, d, stride, width, height, fx, fy);
        }
        else if (width >= 8)
        {
            InterKernels.Luma<Shorts128<Eight>>(s, sourceStride, d, stride, width, height, fx, fy);
        }
        else
        {
            InterKernels.Luma<Shorts128<Four>>(s, sourceStride, d, stride, width, height, fx, fy);
        }
    }

    [SkipLocalsInit]
    public static void LumaScalar(byte* s, int sourceStride, byte* d, int stride, int width, int height, int fx, int fy)
    {
        if (fx == 0 && fy == 0)
        {
            for (int y = 0; y < height; y++, s += sourceStride, d += stride)
            {
                new ReadOnlySpan<byte>(s, width).CopyTo(new Span<byte>(d, width));
            }

            return;
        }

        if (fy == 0)
        {
            for (int y = 0; y < height; y++, s += sourceStride, d += stride)
            {
                for (int x = 0; x < width; x++)
                {
                    int half = Clip((Tap(s[x - 2], s[x - 1], s[x], s[x + 1], s[x + 2], s[x + 3]) + 16) >> 5);
                    d[x] = (byte)(fx == 2 ? half : (half + s[x + (fx >> 1)] + 1) >> 1);
                }
            }

            return;
        }

        if (fx == 0)
        {
            for (int y = 0; y < height; y++, s += sourceStride, d += stride)
            {
                for (int x = 0; x < width; x++)
                {
                    int half = Vertical(s + x, sourceStride);
                    d[x] = (byte)(fy == 2 ? half : (half + s[x + ((fy >> 1) * sourceStride)] + 1) >> 1);
                }
            }

            return;
        }

        if ((fx & 1) != 0 && (fy & 1) != 0)
        {
            // The diagonal quarter positions average the nearest horizontal and vertical half samples.
            byte* horizontal = s + ((fy >> 1) * sourceStride);
            byte* vertical = s + (fx >> 1);
            for (int y = 0; y < height; y++, horizontal += sourceStride, vertical += sourceStride, d += stride)
            {
                for (int x = 0; x < width; x++)
                {
                    byte* h = horizontal + x;
                    int b = Clip((Tap(h[-2], h[-1], h[0], h[1], h[2], h[3]) + 16) >> 5);
                    d[x] = (byte)((b + Vertical(vertical + x, sourceStride) + 1) >> 1);
                }
            }

            return;
        }

        // The positions around the centre half sample j, from unrounded horizontal intermediates.
        int* intermediate = stackalloc int[21 * 16];
        byte* from = s - (2 * sourceStride);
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
                int j = Clip((Tap(m[x], m[x + 16], m[x + 32], m[x + 48], m[x + 64], m[x + 80]) + 512) >> 10);
                int value = j;
                if (fx != 2)
                {
                    value = (j + Vertical(s + x + (fx >> 1), sourceStride) + 1) >> 1;
                }
                else if (fy != 2)
                {
                    value = (j + Clip((m[x + (16 * (2 + (fy >> 1)))] + 16) >> 5) + 1) >> 1;
                }

                d[x] = (byte)value;
            }
        }
    }

    private static int Vertical(byte* s, int stride) =>
        Clip((Tap(s[-2 * stride], s[-stride], s[0], s[stride], s[2 * stride], s[3 * stride]) + 16) >> 5);

    /// <summary>A chroma block in eighth sample units; one sample after it in each direction must be readable.</summary>
    public static void Chroma(byte* s, int sourceStride, byte* d, int stride, int width, int height, int fx, int fy)
    {
        if (fx == 0 && fy == 0)
        {
            InterKernels.Copy(s, sourceStride, d, stride, width, height);
        }
        else if (!Vector128.IsHardwareAccelerated)
        {
            ChromaScalar(s, sourceStride, d, stride, width, height, fx, fy);
        }
        else if (width == 8)
        {
            InterKernels.Chroma<Shorts128<Eight>>(s, sourceStride, d, stride, width, height, fx, fy);
        }
        else if (width == 4)
        {
            InterKernels.Chroma<Shorts128<Four>>(s, sourceStride, d, stride, width, height, fx, fy);
        }
        else
        {
            InterKernels.Chroma<Shorts128<Two>>(s, sourceStride, d, stride, width, height, fx, fy);
        }
    }

    public static void ChromaScalar(byte* s, int sourceStride, byte* d, int stride, int width, int height, int fx, int fy)
    {
        int a = (8 - fx) * (8 - fy);
        int b = fx * (8 - fy);
        int c = (8 - fx) * fy;
        int e = fx * fy;
        for (int y = 0; y < height; y++, s += sourceStride, d += stride)
        {
            byte* below = s + sourceStride;
            for (int x = 0; x < width; x++)
            {
                d[x] = (byte)(((a * s[x]) + (b * s[x + 1]) + (c * below[x]) + (e * below[x + 1]) + 32) >> 6);
            }
        }
    }

    /// <summary>The default bi-prediction: the rounded mean of <c>d</c> and <c>other</c>.</summary>
    public static void Average(byte* d, int stride, byte* other, int otherStride, int width, int height)
    {
        if (Vector128.IsHardwareAccelerated)
        {
            InterKernels.Average(d, stride, other, otherStride, width, height);
        }
        else
        {
            AverageScalar(d, stride, other, otherStride, width, height);
        }
    }

    public static void AverageScalar(byte* d, int stride, byte* other, int otherStride, int width, int height)
    {
        for (int y = 0; y < height; y++, d += stride, other += otherStride)
        {
            for (int x = 0; x < width; x++)
            {
                d[x] = (byte)((d[x] + other[x] + 1) >> 1);
            }
        }
    }

    /// <summary>Explicit weighting of a single prediction.</summary>
    public static void Weight(byte* d, int stride, int width, int height, int logDenominator, int weight, int offset)
    {
        // A weight and a sample fit 16 bits together with the rounding, whatever the stream declares.
        if (!Vector128.IsHardwareAccelerated || !InterKernels.FitsShort(logDenominator, weight, 0))
        {
            WeightScalar(d, stride, width, height, logDenominator, weight, offset);
        }
        else if (width == 16 && Vector256.IsHardwareAccelerated)
        {
            InterKernels.Weight<Shorts16>(d, stride, width, height, logDenominator, weight, offset);
        }
        else if (width >= 8)
        {
            InterKernels.Weight<Shorts128<Eight>>(d, stride, width, height, logDenominator, weight, offset);
        }
        else if (width == 4)
        {
            InterKernels.Weight<Shorts128<Four>>(d, stride, width, height, logDenominator, weight, offset);
        }
        else
        {
            InterKernels.Weight<Shorts128<Two>>(d, stride, width, height, logDenominator, weight, offset);
        }
    }

    public static void WeightScalar(byte* d, int stride, int width, int height, int logDenominator, int weight, int offset)
    {
        int round = logDenominator >= 1 ? 1 << (logDenominator - 1) : 0;
        for (int y = 0; y < height; y++, d += stride)
        {
            for (int x = 0; x < width; x++)
            {
                d[x] = Clip((((d[x] * weight) + round) >> logDenominator) + offset);
            }
        }
    }

    /// <summary>Weighted bi-prediction into <c>d</c>; <c>offset</c> is already (o0 + o1 + 1) &gt;&gt; 1.</summary>
    public static void WeightBoth(byte* d, int stride, byte* other, int otherStride, int width, int height, int logDenominator, int weight0, int weight1, int offset)
    {
        if (!Vector128.IsHardwareAccelerated || !InterKernels.FitsShort(logDenominator, weight0, weight1))
        {
            WeightBothScalar(d, stride, other, otherStride, width, height, logDenominator, weight0, weight1, offset);
        }
        else if (width == 16 && Vector256.IsHardwareAccelerated)
        {
            InterKernels.WeightBoth<Shorts16>(d, stride, other, otherStride, width, height, logDenominator, weight0, weight1, offset);
        }
        else if (width >= 8)
        {
            InterKernels.WeightBoth<Shorts128<Eight>>(d, stride, other, otherStride, width, height, logDenominator, weight0, weight1, offset);
        }
        else if (width == 4)
        {
            InterKernels.WeightBoth<Shorts128<Four>>(d, stride, other, otherStride, width, height, logDenominator, weight0, weight1, offset);
        }
        else
        {
            InterKernels.WeightBoth<Shorts128<Two>>(d, stride, other, otherStride, width, height, logDenominator, weight0, weight1, offset);
        }
    }

    public static void WeightBothScalar(byte* d, int stride, byte* other, int otherStride, int width, int height, int logDenominator, int weight0, int weight1, int offset)
    {
        for (int y = 0; y < height; y++, d += stride, other += otherStride)
        {
            for (int x = 0; x < width; x++)
            {
                d[x] = Clip((((d[x] * weight0) + (other[x] * weight1) + (1 << logDenominator)) >> (logDenominator + 1)) + offset);
            }
        }
    }
}
