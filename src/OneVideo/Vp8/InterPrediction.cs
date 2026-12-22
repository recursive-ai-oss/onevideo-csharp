namespace RecursiveAI.OneVideo.Vp8;

/// <summary>Sub-pixel motion compensation (RFC 6386 section 18).</summary>
internal static class InterPrediction
{
    private const int MaxBlock = 16;
    private const int Window = MaxBlock + 5;

    /// <summary>Predicts a block of up to 16x16 samples from a reference plane.</summary>
    /// <param name="reference">The reference's whole plane, its borders holding copies of the edge samples.</param>
    /// <param name="layout">The layout of both planes.</param>
    /// <param name="destination">The plane being decoded.</param>
    /// <param name="x">Column of the block in the picture.</param>
    /// <param name="y">Row of the block in the picture.</param>
    /// <param name="width">Block width.</param>
    /// <param name="height">Block height.</param>
    /// <param name="mvX">Horizontal displacement in eighths of a sample of this plane.</param>
    /// <param name="mvY">Vertical displacement, likewise.</param>
    /// <param name="bilinear">Selects the bilinear filter instead of the six-tap one.</param>
    public static void Predict(
        ReadOnlySpan<byte> reference,
        in VideoPlaneLayout layout,
        Span<byte> destination,
        int x,
        int y,
        int width,
        int height,
        int mvX,
        int mvY,
        bool bilinear)
    {
        int sourceX = x + (mvX >> 3);
        int sourceY = y + (mvY >> 3);
        int fractionX = mvX & 7;
        int fractionY = mvY & 7;
        int stride = layout.Stride;
        int at = layout.Origin + (y * stride) + x;

        // The filters reach two samples before the block and three after it.
        bool inside = sourceX - 2 >= -layout.BorderX && sourceX + width + 3 <= stride - layout.BorderX
            && sourceY - 2 >= -layout.BorderY && sourceY + height + 3 <= layout.Height + layout.BorderY;

        Span<byte> edge = stackalloc byte[Window * Window];
        scoped ReadOnlySpan<byte> source;
        int from;
        int sourceStride;
        if (inside)
        {
            source = reference;
            sourceStride = stride;
            from = layout.Origin + (sourceY * stride) + sourceX;
        }
        else
        {
            // The vector leads beyond the border: the picture's edges repeat without limit.
            for (int row = 0; row < height + 5; row++)
            {
                int line = layout.Origin + (Math.Clamp(sourceY + row - 2, 0, layout.Height - 1) * stride);
                for (int column = 0; column < width + 5; column++)
                {
                    edge[(row * Window) + column] = reference[line + Math.Clamp(sourceX + column - 2, 0, layout.Width - 1)];
                }
            }

            source = edge;
            sourceStride = Window;
            from = (2 * Window) + 2;
        }

        if ((fractionX | fractionY) == 0)
        {
            for (int row = 0; row < height; row++)
            {
                source.Slice(from + (row * sourceStride), width).CopyTo(destination.Slice(at + (row * stride), width));
            }
        }
        else if (bilinear)
        {
            Bilinear(source, from, sourceStride, destination, at, stride, width, height, fractionX, fractionY);
        }
        else
        {
            SixTap(source, from, sourceStride, destination, at, stride, width, height, fractionX, fractionY);
        }
    }

    private static void SixTap(
        ReadOnlySpan<byte> source, int from, int sourceStride, Span<byte> destination, int at, int stride, int width, int height, int fractionX, int fractionY)
    {
        // Horizontally first, over the rows the vertical filter needs; a zero fraction is the identity filter.
        Span<byte> temp = stackalloc byte[MaxBlock * Window];
        ReadOnlySpan<short> taps = Tables.SixTapFilters.Slice(fractionX * 6, 6);
        int first = fractionY == 0 ? 0 : -2;
        int last = fractionY == 0 ? height : height + 3;
        for (int row = first; row < last; row++)
        {
            ReadOnlySpan<byte> s = source.Slice(from + (row * sourceStride) - 2, width + 5);
            Span<byte> t = temp.Slice((row + 2) * MaxBlock, width);
            for (int column = 0; column < t.Length; column++)
            {
                int sum = (s[column] * taps[0]) + (s[column + 1] * taps[1]) + (s[column + 2] * taps[2])
                    + (s[column + 3] * taps[3]) + (s[column + 4] * taps[4]) + (s[column + 5] * taps[5]);
                t[column] = Transforms.Clamp((sum + 64) >> 7);
            }
        }

        if (fractionY == 0)
        {
            for (int row = 0; row < height; row++)
            {
                temp.Slice((row + 2) * MaxBlock, width).CopyTo(destination.Slice(at + (row * stride), width));
            }

            return;
        }

        taps = Tables.SixTapFilters.Slice(fractionY * 6, 6);
        for (int row = 0; row < height; row++)
        {
            Span<byte> d = destination.Slice(at + (row * stride), width);
            int t = row * MaxBlock;
            for (int column = 0; column < d.Length; column++)
            {
                int i = t + column;
                int sum = (temp[i] * taps[0]) + (temp[i + MaxBlock] * taps[1]) + (temp[i + (2 * MaxBlock)] * taps[2])
                    + (temp[i + (3 * MaxBlock)] * taps[3]) + (temp[i + (4 * MaxBlock)] * taps[4]) + (temp[i + (5 * MaxBlock)] * taps[5]);
                d[column] = Transforms.Clamp((sum + 64) >> 7);
            }
        }
    }

    private static void Bilinear(
        ReadOnlySpan<byte> source, int from, int sourceStride, Span<byte> destination, int at, int stride, int width, int height, int fractionX, int fractionY)
    {
        Span<byte> temp = stackalloc byte[MaxBlock * (MaxBlock + 1)];
        int second = fractionX * 16;
        int rows = fractionY == 0 ? height : height + 1;
        for (int row = 0; row < rows; row++)
        {
            ReadOnlySpan<byte> s = source.Slice(from + (row * sourceStride), width + 1);
            Span<byte> t = temp.Slice(row * MaxBlock, width);
            for (int column = 0; column < t.Length; column++)
            {
                t[column] = (byte)(((s[column] * (128 - second)) + (s[column + 1] * second) + 64) >> 7);
            }
        }

        second = fractionY * 16;
        for (int row = 0; row < height; row++)
        {
            Span<byte> d = destination.Slice(at + (row * stride), width);
            ReadOnlySpan<byte> t = temp.Slice(row * MaxBlock, width);
            if (second == 0)
            {
                t.CopyTo(d);
                continue;
            }

            ReadOnlySpan<byte> below = temp.Slice((row + 1) * MaxBlock, width);
            for (int column = 0; column < d.Length; column++)
            {
                d[column] = (byte)(((t[column] * (128 - second)) + (below[column] * second) + 64) >> 7);
            }
        }
    }
}
