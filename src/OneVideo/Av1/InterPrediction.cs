using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RecursiveAI.OneVideo.Av1.Kernels;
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

    /// <summary>The offset of the filter phase at <paramref name="position"/> in <see cref="Av1Tables.SubpelFilters"/>.</summary>
    public static int FilterOffset(int filter, int size, int position) => ((FilterSet(filter, size) * 16) + ((position >> 6) & 15)) * 8;

    /// <summary>
    /// Fills <paramref name="pred"/>, <see cref="Av1InterKernels.PredictionStride"/> to a row, with the block's prediction;
    /// compound ones less <see cref="Av1InterKernels.CompoundBias"/>. The reference plane is read only inside
    /// 0..<paramref name="lastX"/> and 0..<paramref name="lastY"/>.
    /// </summary>
    /// <param name="bits">The vector width to use, 0 for the specification's steps one sample at a time.</param>
    public static void Predict<TPixel>(
        ReadOnlySpan<TPixel> source, int stride, int lastX, int lastY, int x, int y, int stepX, int stepY, int w, int h,
        int filterX, int filterY, int round1, InterScratch scratch, short[] pred, int bits)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        // Scaled references are rare: they keep the scalar code.
        if (bits == 0 || stepX != 1 << 10 || stepY != 1 << 10)
        {
            Block(source, stride, lastX, lastY, x, y, stepX, stepY, w, h, filterX, filterY, round1, scratch.Intermediate, pred);
            return;
        }

        int rows = h + 7;
        int columns = Av1InterKernels.PredictionStride(w) + 7;
        ReadOnlySpan<TPixel> window = Window(source, stride, lastX, lastY, (x >> 10) - 3, (y >> 10) - 3, columns, rows, scratch, out int windowStride);
        ref short filters = ref MemoryMarshal.GetReference(T.SubpelFilters);
        ref short mid = ref MemoryMarshal.GetArrayDataReference(scratch.Mid);
        Av1InterKernels.Horizontal(
            ref MemoryMarshal.GetReference(window), windowStride, ref mid, w, rows, ref Unsafe.Add(ref filters, FilterOffset(filterX, w, x)), bits);
        Av1InterKernels.Vertical(
            ref mid, ref MemoryMarshal.GetArrayDataReference(pred), w, h, ref Unsafe.Add(ref filters, FilterOffset(filterY, h, y)),
            round1, round1 == Av1InterKernels.CompoundRound1 ? Av1InterKernels.CompoundBias : 0, bits);
    }

    /// <summary>
    /// The <paramref name="columns"/> by <paramref name="rows"/> samples at (left, top), where samples outside the plane are
    /// those of its nearest edge: the plane itself when it holds them all, else a copy in the scratch memory.
    /// </summary>
    public static ReadOnlySpan<TPixel> Window<TPixel>(
        ReadOnlySpan<TPixel> source, int stride, int lastX, int lastY, int left, int top, int columns, int rows,
        InterScratch scratch, out int windowStride)
        where TPixel : unmanaged
    {
        if (left >= 0 && top >= 0 && left <= lastX - columns + 1 && top <= lastY - rows + 1)
        {
            windowStride = stride;
            return source.Slice((top * stride) + left, ((rows - 1) * stride) + columns);
        }

        Span<TPixel> edge = MemoryMarshal.Cast<byte, TPixel>(scratch.Edge.AsSpan())[..(rows * columns)];
        int before = Math.Clamp(-left, 0, columns);
        int after = Math.Clamp(left + columns - 1 - lastX, 0, columns - before);
        int inside = columns - before - after;
        for (int r = 0; r < rows; r++)
        {
            ReadOnlySpan<TPixel> line = source.Slice(Math.Clamp(top + r, 0, lastY) * stride, lastX + 1);
            Span<TPixel> to = edge.Slice(r * columns, columns);
            to[..before].Fill(line[0]);
            if (inside > 0)
            {
                line.Slice(left + before, inside).CopyTo(to[before..]);
            }

            to[(columns - after)..].Fill(line[lastX]);
        }

        windowStride = columns;
        return edge;
    }

    /// <summary>The block inter prediction process as the specification writes it (section 7.11.3.4).</summary>
    public static void Block<TPixel>(
        ReadOnlySpan<TPixel> source, int stride, int lastX, int lastY, int x, int y, int stepX, int stepY, int w, int h,
        int filterX, int filterY, int round1, int[] intermediate, short[] pred)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        const int round0 = Av1InterKernels.Round0;
        int predStride = Av1InterKernels.PredictionStride(w);
        int bias = round1 == Av1InterKernels.CompoundRound1 ? Av1InterKernels.CompoundBias : 0;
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

                pred[(r * predStride) + c] = (short)(((s + (1 << (round1 - 1))) >> round1) - bias);
            }
        }
    }
}

/// <summary>Working memory of one thread's inter prediction.</summary>
internal sealed class InterScratch
{
    /// <summary>The scalar filter's first pass: up to 263 rows of a scaled block of 128 by 128.</summary>
    public readonly int[] Intermediate = new int[(256 + 16) * 128];

    /// <summary>The vector filter's first pass.</summary>
    public readonly short[] Mid = new short[(128 + 7) * 128];

    /// <summary>A reference block that reaches past the plane, extended; up to two bytes a sample.</summary>
    public readonly byte[] Edge = new byte[(128 + 15) * (128 + 7) * 2];
}
