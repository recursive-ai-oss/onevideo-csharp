using System.Runtime.CompilerServices;
using System.Numerics;
using RecursiveAI.OneVideo.Av1.Kernels;
using T = RecursiveAI.OneVideo.Av1.Av1Tables;

namespace RecursiveAI.OneVideo.Av1;

/// <summary>
/// The intra prediction processes of section 7.11.2. The edge arrays <c>aboveRow</c> and <c>leftCol</c> hold index
/// <c>i</c> of the specification's arrays at <c>i + Edge</c>. <c>vectorBits</c> is the width of the vector forms, or 0 for
/// the scalar code that follows the specification.
/// </summary>
internal static partial class IntraPrediction
{
    private const int Edge = 16;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Paeth<TPixel>(Span<TPixel> dst, int stride, ReadOnlySpan<int> above, ReadOnlySpan<int> left, int corner, int w, int h, int vectorBits)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        if (vectorBits != 0)
        {
            if (w >= 16 && vectorBits >= 512)
            {
                PaethVector<Av1IntLanes512, TPixel>(dst, stride, above, left, corner, w, h);
            }
            else if (w >= 8 && vectorBits >= 256)
            {
                PaethVector<Av1IntLanes256, TPixel>(dst, stride, above, left, corner, w, h);
            }
            else
            {
                PaethVector<Av1IntLanes128, TPixel>(dst, stride, above, left, corner, w, h);
            }

            return;
        }

        for (int i = 0; i < h; i++)
        {
            for (int j = 0; j < w; j++)
            {
                int b = above[j] + left[i] - corner;
                int pLeft = Math.Abs(b - left[i]);
                int pTop = Math.Abs(b - above[j]);
                int pTopLeft = Math.Abs(b - corner);
                int value = pLeft <= pTop && pLeft <= pTopLeft ? left[i] : pTop <= pTopLeft ? above[j] : corner;
                dst[(i * stride) + j] = TPixel.CreateTruncating(value);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Recursive<TPixel>(Span<TPixel> dst, int stride, int[] aboveRow, int[] leftCol, int w, int h, int mode, int bitDepth, int vectorBits)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        Span<int> p = stackalloc int[7];
        int max = (1 << bitDepth) - 1;
        ReadOnlySpan<sbyte> taps = T.IntraFilterTaps.Slice(mode * 8 * 7, 8 * 7);
        for (int i2 = 0; i2 < h >> 1; i2++)
        {
            for (int j4 = 0; j4 < w >> 2; j4++)
            {
                for (int i = 0; i < 7; i++)
                {
                    if (i < 5)
                    {
                        if (i2 == 0)
                        {
                            p[i] = aboveRow[Edge + (j4 << 2) + i - 1];
                        }
                        else if (j4 == 0 && i == 0)
                        {
                            p[i] = leftCol[Edge + (i2 << 1) - 1];
                        }
                        else
                        {
                            p[i] = int.CreateTruncating(dst[(((i2 << 1) - 1) * stride) + (j4 << 2) + i - 1]);
                        }
                    }
                    else if (j4 == 0)
                    {
                        p[i] = leftCol[Edge + (i2 << 1) + i - 5];
                    }
                    else
                    {
                        p[i] = int.CreateTruncating(dst[(((i2 << 1) + i - 5) * stride) + (j4 << 2) - 1]);
                    }
                }

                if (vectorBits != 0)
                {
                    Span<TPixel> top = dst.Slice(((i2 << 1) * stride) + (j4 << 2), 4);
                    Span<TPixel> bottom = dst.Slice((((i2 << 1) + 1) * stride) + (j4 << 2), 4);
                    if (vectorBits >= 256)
                    {
                        FilterPiece<Av1IntLanes256, TPixel>(top, bottom, p, mode, max);
                    }
                    else
                    {
                        FilterPiece<Av1IntLanes128, TPixel>(top, bottom, p, mode, max);
                    }

                    continue;
                }

                for (int n = 0; n < 8; n++)
                {
                    int sum = 0;
                    for (int i = 0; i < 7; i++)
                    {
                        sum += taps[(n * 7) + i] * p[i];
                    }

                    sum = sum >= 0 ? (sum + 8) >> 4 : -((-sum + 8) >> 4);
                    dst[(((i2 << 1) + (n >> 2)) * stride) + (j4 << 2) + (n & 3)] = TPixel.CreateTruncating(Math.Clamp(sum, 0, max));
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Dc<TPixel>(
        Span<TPixel> dst, int stride, ReadOnlySpan<int> above, ReadOnlySpan<int> left, bool haveLeft, bool haveAbove, int w, int h, int bitDepth)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int sum = 0;
        int count = 0;
        if (haveLeft)
        {
            for (int i = 0; i < h; i++)
            {
                sum += left[i];
            }

            count += h;
        }

        if (haveAbove)
        {
            for (int i = 0; i < w; i++)
            {
                sum += above[i];
            }

            count += w;
        }

        int average = count == 0 ? 1 << (bitDepth - 1) : (sum + (count >> 1)) / count;
        TPixel value = TPixel.CreateTruncating(average);
        for (int i = 0; i < h; i++)
        {
            dst.Slice(i * stride, w).Fill(value);
        }
    }

    private static ReadOnlySpan<byte> SmoothWeights(int log2) => log2 switch
    {
        2 => T.SmWeights4,
        3 => T.SmWeights8,
        4 => T.SmWeights16,
        5 => T.SmWeights32,
        _ => T.SmWeights64,
    };

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Smooth<TPixel>(Span<TPixel> dst, int stride, ReadOnlySpan<int> above, ReadOnlySpan<int> left, int mode, int log2W, int log2H, int vectorBits)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int w = 1 << log2W;
        int h = 1 << log2H;
        if (vectorBits != 0)
        {
            if (w >= 16 && vectorBits >= 512)
            {
                SmoothVector<Av1IntLanes512, TPixel>(dst, stride, above, left, mode, w, h);
            }
            else if (w >= 8 && vectorBits >= 256)
            {
                SmoothVector<Av1IntLanes256, TPixel>(dst, stride, above, left, mode, w, h);
            }
            else
            {
                SmoothVector<Av1IntLanes128, TPixel>(dst, stride, above, left, mode, w, h);
            }

            return;
        }

        ReadOnlySpan<byte> wx = SmoothWeights(log2W);
        ReadOnlySpan<byte> wy = SmoothWeights(log2H);
        for (int i = 0; i < h; i++)
        {
            for (int j = 0; j < w; j++)
            {
                int value;
                int vertical = (wy[i] * above[j]) + ((256 - wy[i]) * left[h - 1]);
                int horizontal = (wx[j] * left[i]) + ((256 - wx[j]) * above[w - 1]);
                if (mode == Av1Constants.SmoothPred)
                {
                    value = (vertical + horizontal + 256) >> 9;
                }
                else if (mode == Av1Constants.SmoothVPred)
                {
                    value = (vertical + 128) >> 8;
                }
                else
                {
                    value = (horizontal + 128) >> 8;
                }

                dst[(i * stride) + j] = TPixel.CreateTruncating(value);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Directional<TPixel>(
        Span<TPixel> dst,
        int stride,
        int[] aboveRow,
        int[] leftCol,
        int w,
        int h,
        int angle,
        bool haveLeft,
        bool haveAbove,
        bool edgeFilter,
        int filterType,
        int columnsInFrame,
        int rowsInFrame,
        int bitDepth,
        int vectorBits)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int upsampleAbove = 0;
        int upsampleLeft = 0;
        if (edgeFilter)
        {
            if (angle != 90 && angle != 180)
            {
                if (angle > 90 && angle < 180 && w + h >= 24)
                {
                    int corner = ((leftCol[Edge] * 5) + (aboveRow[Edge - 1] * 6) + (aboveRow[Edge] * 5) + 8) >> 4;
                    leftCol[Edge - 1] = corner;
                    aboveRow[Edge - 1] = corner;
                }

                if (haveAbove)
                {
                    int strength = FilterStrength(w, h, filterType, angle - 90);
                    int count = Math.Min(w, columnsInFrame) + (angle < 90 ? h : 0) + 1;
                    Filter(aboveRow, count, strength);
                }

                if (haveLeft)
                {
                    int strength = FilterStrength(w, h, filterType, angle - 180);
                    int count = Math.Min(h, rowsInFrame) + (angle > 180 ? w : 0) + 1;
                    Filter(leftCol, count, strength);
                }
            }

            if (UseUpsample(w, h, filterType, angle - 90))
            {
                upsampleAbove = 1;
                Upsample(aboveRow, w + (angle < 90 ? h : 0), bitDepth);
            }

            if (UseUpsample(w, h, filterType, angle - 180))
            {
                upsampleLeft = 1;
                Upsample(leftCol, h + (angle > 180 ? w : 0), bitDepth);
            }
        }

        int dx = 0;
        int dy = 0;
        if (angle < 90)
        {
            dx = T.DrIntraDerivative[angle];
        }
        else if (angle > 90 && angle < 180)
        {
            dx = T.DrIntraDerivative[180 - angle];
            dy = T.DrIntraDerivative[angle - 90];
        }
        else if (angle > 180)
        {
            dy = T.DrIntraDerivative[270 - angle];
        }

        // Upsampled edges are read two apart, which only small blocks do; they stay scalar where the step is along the row.
        if (vectorBits != 0)
        {
            if (angle < 90 && upsampleAbove == 0)
            {
                if (w >= 16 && vectorBits >= 512)
                {
                    DirectionalAbove<Av1IntLanes512, TPixel>(dst, stride, aboveRow, w, h, dx);
                }
                else if (w >= 8 && vectorBits >= 256)
                {
                    DirectionalAbove<Av1IntLanes256, TPixel>(dst, stride, aboveRow, w, h, dx);
                }
                else
                {
                    DirectionalAbove<Av1IntLanes128, TPixel>(dst, stride, aboveRow, w, h, dx);
                }

                return;
            }

            if (angle > 90 && angle < 180 && upsampleAbove == 0)
            {
                if (w >= 16 && vectorBits >= 512)
                {
                    DirectionalBoth<Av1IntLanes512, TPixel>(dst, stride, aboveRow, leftCol, w, h, dx, dy, upsampleLeft);
                }
                else if (w >= 8 && vectorBits >= 256)
                {
                    DirectionalBoth<Av1IntLanes256, TPixel>(dst, stride, aboveRow, leftCol, w, h, dx, dy, upsampleLeft);
                }
                else
                {
                    DirectionalBoth<Av1IntLanes128, TPixel>(dst, stride, aboveRow, leftCol, w, h, dx, dy, upsampleLeft);
                }

                return;
            }

            if (angle > 180 && upsampleLeft == 0)
            {
                if (h >= 16 && vectorBits >= 512)
                {
                    DirectionalLeft<Av1IntLanes512, TPixel>(dst, stride, leftCol, w, h, dy);
                }
                else if (h >= 8 && vectorBits >= 256)
                {
                    DirectionalLeft<Av1IntLanes256, TPixel>(dst, stride, leftCol, w, h, dy);
                }
                else
                {
                    DirectionalLeft<Av1IntLanes128, TPixel>(dst, stride, leftCol, w, h, dy);
                }

                return;
            }
        }

        for (int i = 0; i < h; i++)
        {
            for (int j = 0; j < w; j++)
            {
                int value;
                if (angle < 90)
                {
                    int idx = (i + 1) * dx;
                    int b = (idx >> (6 - upsampleAbove)) + (j << upsampleAbove);
                    int shift = ((idx << upsampleAbove) >> 1) & 0x1F;
                    int maxBase = (w + h - 1) << upsampleAbove;
                    value = b < maxBase
                        ? ((aboveRow[Edge + b] * (32 - shift)) + (aboveRow[Edge + b + 1] * shift) + 16) >> 5
                        : aboveRow[Edge + maxBase];
                }
                else if (angle > 90 && angle < 180)
                {
                    int idx = (j << 6) - ((i + 1) * dx);
                    int b = idx >> (6 - upsampleAbove);
                    if (b >= -(1 << upsampleAbove))
                    {
                        int shift = ((idx << upsampleAbove) >> 1) & 0x1F;
                        value = ((aboveRow[Edge + b] * (32 - shift)) + (aboveRow[Edge + b + 1] * shift) + 16) >> 5;
                    }
                    else
                    {
                        idx = (i << 6) - ((j + 1) * dy);
                        b = idx >> (6 - upsampleLeft);
                        int shift = ((idx << upsampleLeft) >> 1) & 0x1F;
                        value = ((leftCol[Edge + b] * (32 - shift)) + (leftCol[Edge + b + 1] * shift) + 16) >> 5;
                    }
                }
                else if (angle > 180)
                {
                    int idx = (j + 1) * dy;
                    int b = (idx >> (6 - upsampleLeft)) + (i << upsampleLeft);
                    int shift = ((idx << upsampleLeft) >> 1) & 0x1F;
                    value = ((leftCol[Edge + b] * (32 - shift)) + (leftCol[Edge + b + 1] * shift) + 16) >> 5;
                }
                else if (angle == 90)
                {
                    value = aboveRow[Edge + j];
                }
                else
                {
                    value = leftCol[Edge + i];
                }

                dst[(i * stride) + j] = TPixel.CreateTruncating(value);
            }
        }
    }

    private static int FilterStrength(int w, int h, int filterType, int delta)
    {
        int d = Math.Abs(delta);
        int sum = w + h;
        int strength = 0;
        if (filterType == 0)
        {
            if (sum <= 8)
            {
                if (d >= 56)
                {
                    strength = 1;
                }
            }
            else if (sum <= 16)
            {
                if (d >= 40)
                {
                    strength = 1;
                }
            }
            else if (sum <= 24)
            {
                strength = d >= 32 ? 3 : d >= 16 ? 2 : d >= 8 ? 1 : 0;
            }
            else if (sum <= 32)
            {
                strength = d >= 32 ? 3 : d >= 4 ? 2 : 1;
            }
            else
            {
                strength = 3;
            }
        }
        else if (sum <= 8)
        {
            strength = d >= 64 ? 2 : d >= 40 ? 1 : 0;
        }
        else if (sum <= 16)
        {
            strength = d >= 48 ? 2 : d >= 20 ? 1 : 0;
        }
        else if (sum <= 24)
        {
            strength = d >= 4 ? 3 : 0;
        }
        else
        {
            strength = 3;
        }

        return strength;
    }

    private static bool UseUpsample(int w, int h, int filterType, int delta)
    {
        int d = Math.Abs(delta);
        return d > 0 && d < 40 && w + h <= (filterType == 0 ? 16 : 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Upsample(int[] buf, int count, int bitDepth)
    {
        Span<int> dup = stackalloc int[count + 3];
        dup[0] = buf[Edge - 1];
        for (int i = -1; i < count; i++)
        {
            dup[i + 2] = buf[Edge + i];
        }

        dup[count + 2] = buf[Edge + count - 1];
        int max = (1 << bitDepth) - 1;
        buf[Edge - 2] = dup[0];
        for (int i = 0; i < count; i++)
        {
            int s = -dup[i] + (9 * dup[i + 1]) + (9 * dup[i + 2]) - dup[i + 3];
            buf[Edge + (2 * i) - 1] = Math.Clamp((s + 8) >> 4, 0, max);
            buf[Edge + (2 * i)] = dup[i + 2];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Filter(int[] buf, int size, int strength)
    {
        if (strength == 0)
        {
            return;
        }

        Span<int> edge = stackalloc int[size];
        for (int i = 0; i < size; i++)
        {
            edge[i] = buf[Edge + i - 1];
        }

        ReadOnlySpan<byte> kernel = [0, 4, 8, 4, 0, 0, 5, 6, 5, 0, 2, 4, 4, 4, 2];
        for (int i = 1; i < size; i++)
        {
            int s = 0;
            for (int j = 0; j < 5; j++)
            {
                s += kernel[((strength - 1) * 5) + j] * edge[Math.Clamp(i - 2 + j, 0, size - 1)];
            }

            buf[Edge + i - 1] = (s + 8) >> 4;
        }
    }
}
