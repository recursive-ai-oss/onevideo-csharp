using System.Numerics;
using T = RecursiveAI.OneVideo.Av1.Av1Tables;

namespace RecursiveAI.OneVideo.Av1;

/// <summary>Motion vector scaling and block inter prediction (sections 7.11.3.3 and 7.11.3.4).</summary>
internal static class InterPrediction
{
    private static long Round2Signed(long x, int n) => x >= 0 ? (x + (1L << (n - 1))) >> n : -((-x + (1L << (n - 1))) >> n);

    public static void Scale(
        int x, int y, Mv mv, int subX, int subY, int refWidth, int refHeight, int frameWidth, int frameHeight,
        out int startX, out int startY, out int stepX, out int stepY)
    {
        long xScale = (((long)refWidth << 14) + (frameWidth / 2)) / frameWidth;
        long yScale = (((long)refHeight << 14) + (frameHeight / 2)) / frameHeight;
        const int HalfSample = 1 << 3;
        long origX = (x << 4) + ((2 * mv.Col) >> subX) + HalfSample;
        long origY = (y << 4) + ((2 * mv.Row) >> subY) + HalfSample;
        long baseX = (origX * xScale) - (HalfSample << 14);
        long baseY = (origY * yScale) - (HalfSample << 14);
        const int Offset = (1 << 6) / 2;
        startX = (int)Round2Signed(baseX, 14 + 4 - 10) + Offset;
        startY = (int)Round2Signed(baseY, 14 + 4 - 10) + Offset;
        stepX = (int)Round2Signed(xScale, 4);
        stepY = (int)Round2Signed(yScale, 4);
    }

    // The set of Subpel_Filters for a block that is `size` samples across.
    private static int FilterSet(int filter, int size)
    {
        if (size <= 4)
        {
            if (filter == Av1Constants.EightTap || filter == Av1Constants.EightTapSharp)
            {
                return 4;
            }

            if (filter == Av1Constants.EightTapSmooth)
            {
                return 5;
            }
        }

        return filter;
    }

    /// <summary>
    /// Fills <paramref name="pred"/>, <paramref name="w"/> wide. The reference plane is read only inside
    /// 0..<paramref name="lastX"/> and 0..<paramref name="lastY"/>.
    /// </summary>
    public static void Block<TPixel>(
        ReadOnlySpan<TPixel> source, int stride, int lastX, int lastY, int x, int y, int stepX, int stepY, int w, int h,
        int filterX, int filterY, int round0, int round1, int[] intermediate, int[] pred)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int rows = ((((h - 1) * stepY) + (1 << 10) - 1) >> 10) + 8;
        ReadOnlySpan<short> horizontal = T.SubpelFilters.Slice(FilterSet(filterX, w) * 16 * 8, 16 * 8);
        ReadOnlySpan<short> vertical = T.SubpelFilters.Slice(FilterSet(filterY, h) * 16 * 8, 16 * 8);
        for (int r = 0; r < rows; r++)
        {
            ReadOnlySpan<TPixel> line = source.Slice(Math.Clamp((y >> 10) + r - 3, 0, lastY) * stride, lastX + 1);
            for (int c = 0; c < w; c++)
            {
                int p = x + (stepX * c);
                int left = (p >> 10) - 3;
                ReadOnlySpan<short> taps = horizontal.Slice(((p >> 6) & 15) * 8, 8);
                int s = 0;
                if (left >= 0 && left + 7 <= lastX)
                {
                    ReadOnlySpan<TPixel> at = line.Slice(left, 8);
                    for (int t = 0; t < 8; t++)
                    {
                        s += taps[t] * int.CreateTruncating(at[t]);
                    }
                }
                else
                {
                    for (int t = 0; t < 8; t++)
                    {
                        s += taps[t] * int.CreateTruncating(line[Math.Clamp(left + t, 0, lastX)]);
                    }
                }

                intermediate[(r * w) + c] = (s + (1 << (round0 - 1))) >> round0;
            }
        }

        for (int r = 0; r < h; r++)
        {
            int p = (y & 1023) + (stepY * r);
            ReadOnlySpan<short> taps = vertical.Slice(((p >> 6) & 15) * 8, 8);
            int first = (p >> 10) * w;
            for (int c = 0; c < w; c++)
            {
                int s = 0;
                for (int t = 0; t < 8; t++)
                {
                    s += taps[t] * intermediate[first + (t * w) + c];
                }

                pred[(r * w) + c] = (s + (1 << (round1 - 1))) >> round1;
            }
        }
    }
}
