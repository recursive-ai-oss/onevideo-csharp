using System.Numerics;
using System.Runtime.CompilerServices;
using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>Intra prediction of one transform block (VP9 specification 8.5.1), written straight into the frame.</summary>
internal static class Vp9IntraPrediction
{
    /// <param name="plane">The plane from sample (0, 0).</param>
    /// <param name="maxX">The last column of the decoded area of the plane, which may be right of the visible one.</param>
    // Each buffer is written as far as it is read, so zeroing them first would be wasted: they are large for small blocks.
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Predict<TPixel>(
        Span<TPixel> plane,
        int stride,
        int x,
        int y,
        int log2Size,
        int mode,
        bool haveLeft,
        bool haveAbove,
        bool notOnRight,
        int maxX,
        int maxY,
        int bitDepth)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int size = 1 << log2Size;
        int middle = 1 << (bitDepth - 1);

        // above[1 + i] is aboveRow[i], so that aboveRow[-1] has a place.
        Span<int> aboveBuffer = stackalloc int[65];
        Span<int> above = aboveBuffer[1..];
        Span<int> left = stackalloc int[32];

        if (haveAbove)
        {
            ReadOnlySpan<TPixel> row = plane.Slice((y - 1) * stride, maxX + 1);
            for (int i = 0; i < size; i++)
            {
                above[i] = int.CreateTruncating(row[Math.Min(maxX, x + i)]);
            }

            for (int i = size; i < 2 * size; i++)
            {
                above[i] = notOnRight && log2Size == 2 ? int.CreateTruncating(row[Math.Min(maxX, x + i)]) : above[size - 1];
            }

            aboveBuffer[0] = haveLeft ? int.CreateTruncating(row[Math.Min(maxX, x - 1)]) : middle + 1;
        }
        else
        {
            aboveBuffer[..(1 + (2 * size))].Fill(middle - 1);
        }

        if (haveLeft)
        {
            for (int i = 0; i < size; i++)
            {
                left[i] = int.CreateTruncating(plane[(Math.Min(maxY, y + i) * stride) + x - 1]);
            }
        }
        else
        {
            left[..size].Fill(middle + 1);
        }

        Span<int> pred = stackalloc int[size * size];
        switch (mode)
        {
            case VPred:
                for (int i = 0; i < size; i++)
                {
                    above[..size].CopyTo(pred[(i * size)..]);
                }

                break;

            case HPred:
                for (int i = 0; i < size; i++)
                {
                    pred.Slice(i * size, size).Fill(left[i]);
                }

                break;

            case D207Pred:
                pred.Slice((size - 1) * size, size).Fill(left[size - 1]);
                for (int i = 0; i < size - 1; i++)
                {
                    pred[i * size] = (left[i] + left[i + 1] + 1) >> 1;
                }

                for (int i = 0; i < size - 2; i++)
                {
                    pred[(i * size) + 1] = Three(left[i], left[i + 1], left[i + 2]);
                }

                pred[((size - 2) * size) + 1] = Three(left[size - 2], left[size - 1], left[size - 1]);
                for (int j = 2; j < size; j++)
                {
                    for (int i = size - 2; i >= 0; i--)
                    {
                        pred[(i * size) + j] = pred[((i + 1) * size) + j - 2];
                    }
                }

                break;

            case D45Pred:
                for (int i = 0; i < size; i++)
                {
                    for (int j = 0; j < size; j++)
                    {
                        pred[(i * size) + j] = i + j + 2 < size * 2
                            ? Three(above[i + j], above[i + j + 1], above[i + j + 2])
                            : above[(2 * size) - 1];
                    }
                }

                break;

            case D63Pred:
                for (int i = 0; i < size; i++)
                {
                    int half = i / 2;
                    for (int j = 0; j < size; j++)
                    {
                        pred[(i * size) + j] = (i & 1) != 0
                            ? Three(above[half + j], above[half + j + 1], above[half + j + 2])
                            : (above[half + j] + above[half + j + 1] + 1) >> 1;
                    }
                }

                break;

            case D117Pred:
                for (int j = 0; j < size; j++)
                {
                    pred[j] = (aboveBuffer[j] + above[j] + 1) >> 1;
                }

                pred[size] = Three(left[0], aboveBuffer[0], above[0]);
                for (int j = 1; j < size; j++)
                {
                    pred[size + j] = Three(aboveBuffer[j - 1], aboveBuffer[j], above[j]);
                }

                pred[2 * size] = Three(aboveBuffer[0], left[0], left[1]);
                for (int i = 3; i < size; i++)
                {
                    pred[i * size] = Three(left[i - 3], left[i - 2], left[i - 1]);
                }

                for (int i = 2; i < size; i++)
                {
                    for (int j = 1; j < size; j++)
                    {
                        pred[(i * size) + j] = pred[((i - 2) * size) + j - 1];
                    }
                }

                break;

            case D135Pred:
                pred[0] = Three(left[0], aboveBuffer[0], above[0]);
                for (int j = 1; j < size; j++)
                {
                    pred[j] = Three(aboveBuffer[j - 1], aboveBuffer[j], above[j]);
                }

                pred[size] = Three(aboveBuffer[0], left[0], left[1]);
                for (int i = 2; i < size; i++)
                {
                    pred[i * size] = Three(left[i - 2], left[i - 1], left[i]);
                }

                for (int i = 1; i < size; i++)
                {
                    for (int j = 1; j < size; j++)
                    {
                        pred[(i * size) + j] = pred[((i - 1) * size) + j - 1];
                    }
                }

                break;

            case D153Pred:
                pred[0] = (left[0] + aboveBuffer[0] + 1) >> 1;
                for (int i = 1; i < size; i++)
                {
                    pred[i * size] = (left[i - 1] + left[i] + 1) >> 1;
                }

                pred[1] = Three(left[0], aboveBuffer[0], above[0]);
                pred[size + 1] = Three(aboveBuffer[0], left[0], left[1]);
                for (int i = 2; i < size; i++)
                {
                    pred[(i * size) + 1] = Three(left[i - 2], left[i - 1], left[i]);
                }

                for (int j = 2; j < size; j++)
                {
                    pred[j] = Three(aboveBuffer[j - 2], aboveBuffer[j - 1], aboveBuffer[j]);
                }

                for (int i = 1; i < size; i++)
                {
                    for (int j = 2; j < size; j++)
                    {
                        pred[(i * size) + j] = pred[((i - 1) * size) + j - 2];
                    }
                }

                break;

            case TmPred:
                int max = (1 << bitDepth) - 1;
                for (int i = 0; i < size; i++)
                {
                    for (int j = 0; j < size; j++)
                    {
                        pred[(i * size) + j] = Math.Clamp(above[j] + left[i] - aboveBuffer[0], 0, max);
                    }
                }

                break;

            default:
                int sum = 0;
                for (int k = 0; k < size; k++)
                {
                    sum += (haveLeft ? left[k] : 0) + (haveAbove ? above[k] : 0);
                }

                int average = haveLeft && haveAbove ? (sum + size) >> (log2Size + 1)
                    : haveLeft || haveAbove ? (sum + (size >> 1)) >> log2Size
                    : middle;
                pred.Fill(average);
                break;
        }

        for (int i = 0; i < size; i++)
        {
            Span<TPixel> row = plane.Slice(((y + i) * stride) + x, size);
            for (int j = 0; j < size; j++)
            {
                row[j] = TPixel.CreateTruncating(pred[(i * size) + j]);
            }
        }

        static int Three(int a, int b, int c) => (a + (2 * b) + c + 2) >> 2;
    }
}
