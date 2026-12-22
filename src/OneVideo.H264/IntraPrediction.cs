namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// Intra prediction (clause 8.3), written in place: <c>d</c> is the top-left sample of the block in a picture whose decoded
/// neighbours surround it. Neighbours that are not available for prediction are never read.
/// </summary>
internal static unsafe class IntraPrediction
{
    [Flags]
    public enum Neighbors
    {
        None = 0,
        Left = 1,
        Top = 2,
        TopLeft = 4,
        TopRight = 8,
    }

    /// <summary>Intra_4x4 and Intra_8x8 sample prediction (clauses 8.3.1.2 and 8.3.2.2); n is 4 or 8.</summary>
    public static void PredictNxN(byte* d, int stride, int n, int mode, Neighbors available)
    {
        // Both arrays have p[-1, -1] at 0, then p[0.., -1] and p[-1, 0..].
        Span<int> top = stackalloc int[17];
        Span<int> left = stackalloc int[9];
        top.Clear();
        left.Clear();
        bool hasTop = (available & Neighbors.Top) != 0;
        bool hasLeft = (available & Neighbors.Left) != 0;
        bool hasCorner = (available & Neighbors.TopLeft) != 0;
        if (hasTop)
        {
            bool hasRight = (available & Neighbors.TopRight) != 0;
            for (int x = 0; x < 2 * n; x++)
            {
                top[x + 1] = x < n || hasRight ? d[x - stride] : d[n - 1 - stride];
            }
        }
        else
        {
            top[1..].Fill(128);
        }

        for (int y = 0; y < n; y++)
        {
            left[y + 1] = hasLeft ? d[(y * stride) - 1] : 128;
        }

        top[0] = left[0] = hasCorner ? d[-stride - 1] : 128;
        if (n == 8)
        {
            FilterReference(top, left, hasTop, hasLeft, hasCorner);
        }

        int log2 = n == 4 ? 2 : 3;
        for (int y = 0; y < n; y++)
        {
            byte* row = d + (y * stride);
            for (int x = 0; x < n; x++)
            {
                int value;
                switch (mode)
                {
                    case 0: // Vertical
                        value = top[x + 1];
                        break;
                    case 1: // Horizontal
                        value = left[y + 1];
                        break;
                    case 3: // Diagonal down left
                        value = x == n - 1 && y == n - 1
                            ? (top[(2 * n) - 1] + (3 * top[2 * n]) + 2) >> 2
                            : (top[x + y + 1] + (2 * top[x + y + 2]) + top[x + y + 3] + 2) >> 2;
                        break;
                    case 4: // Diagonal down right
                        value = x > y ? (top[x - y - 1] + (2 * top[x - y]) + top[x - y + 1] + 2) >> 2
                            : x < y ? (left[y - x - 1] + (2 * left[y - x]) + left[y - x + 1] + 2) >> 2
                            : (top[1] + (2 * top[0]) + left[1] + 2) >> 2;
                        break;
                    case 5: // Vertical right
                    {
                        int z = (2 * x) - y;
                        int i = x - (y >> 1);
                        value = z >= 0
                            ? (z & 1) == 0 ? (top[i] + top[i + 1] + 1) >> 1 : (top[i - 1] + (2 * top[i]) + top[i + 1] + 2) >> 2
                            : z == -1 ? (left[1] + (2 * left[0]) + top[1] + 2) >> 2
                            : (left[y - (2 * x)] + (2 * left[y - (2 * x) - 1]) + left[y - (2 * x) - 2] + 2) >> 2;
                        break;
                    }

                    case 6: // Horizontal down
                    {
                        int z = (2 * y) - x;
                        int i = y - (x >> 1);
                        value = z >= 0
                            ? (z & 1) == 0 ? (left[i] + left[i + 1] + 1) >> 1 : (left[i - 1] + (2 * left[i]) + left[i + 1] + 2) >> 2
                            : z == -1 ? (left[1] + (2 * left[0]) + top[1] + 2) >> 2
                            : (top[x - (2 * y)] + (2 * top[x - (2 * y) - 1]) + top[x - (2 * y) - 2] + 2) >> 2;
                        break;
                    }

                    case 7: // Vertical left
                    {
                        int i = x + (y >> 1);
                        value = (y & 1) == 0
                            ? (top[i + 1] + top[i + 2] + 1) >> 1
                            : (top[i + 1] + (2 * top[i + 2]) + top[i + 3] + 2) >> 2;
                        break;
                    }

                    case 8: // Horizontal up
                    {
                        int z = x + (2 * y);
                        int i = y + (x >> 1);
                        value = z > (2 * n) - 3 ? left[n]
                            : z == (2 * n) - 3 ? (left[n - 1] + (3 * left[n]) + 2) >> 2
                            : (z & 1) == 0 ? (left[i + 1] + left[i + 2] + 1) >> 1
                            : (left[i + 1] + (2 * left[i + 2]) + left[i + 3] + 2) >> 2;
                        break;
                    }

                    default: // DC
                    {
                        int sum = 0;
                        int shift = log2 - 1;
                        for (int i = 1; i <= n; i++)
                        {
                            sum += (hasTop ? top[i] : 0) + (hasLeft ? left[i] : 0);
                        }

                        shift += (hasTop ? 1 : 0) + (hasLeft ? 1 : 0);
                        value = hasTop || hasLeft ? (sum + (1 << (shift - 1))) >> shift : 128;
                        break;
                    }
                }

                row[x] = (byte)value;
            }
        }
    }

    /// <summary>Reference sample filtering for Intra_8x8 (clause 8.3.2.2.1).</summary>
    private static void FilterReference(Span<int> top, Span<int> left, bool hasTop, bool hasLeft, bool hasCorner)
    {
        int corner = top[0];
        int filteredCorner = corner;
        if (hasCorner)
        {
            filteredCorner = (hasTop, hasLeft) switch
            {
                (true, true) => (top[1] + (2 * corner) + left[1] + 2) >> 2,
                (true, false) => ((3 * corner) + top[1] + 2) >> 2,
                (false, true) => ((3 * corner) + left[1] + 2) >> 2,
                _ => corner,
            };
        }

        if (hasTop)
        {
            int previous = hasCorner ? corner : top[1];
            for (int x = 1; x < 16; x++)
            {
                int current = top[x];
                top[x] = (previous + (2 * current) + top[x + 1] + 2) >> 2;
                previous = current;
            }

            top[16] = (previous + (3 * top[16]) + 2) >> 2;
        }

        if (hasLeft)
        {
            int previous = hasCorner ? corner : left[1];
            for (int y = 1; y < 8; y++)
            {
                int current = left[y];
                left[y] = (previous + (2 * current) + left[y + 1] + 2) >> 2;
                previous = current;
            }

            left[8] = (previous + (3 * left[8]) + 2) >> 2;
        }

        top[0] = left[0] = filteredCorner;
    }

    /// <summary>Intra_16x16 prediction (clause 8.3.3): vertical, horizontal, DC, plane.</summary>
    public static void Predict16x16(byte* d, int stride, int mode, Neighbors available)
    {
        bool hasTop = (available & Neighbors.Top) != 0;
        bool hasLeft = (available & Neighbors.Left) != 0;
        switch (mode)
        {
            case 0:
                Vertical(d, stride, 16, 16, hasTop);
                break;
            case 1:
                Horizontal(d, stride, 16, 16, hasLeft);
                break;
            case 2:
            {
                int sum = 0;
                for (int i = 0; i < 16; i++)
                {
                    sum += (hasTop ? d[i - stride] : 0) + (hasLeft ? d[(i * stride) - 1] : 0);
                }

                int value = hasTop && hasLeft ? (sum + 16) >> 5 : hasTop || hasLeft ? (sum + 8) >> 4 : 128;
                Fill(d, stride, 16, 16, (byte)value);
                break;
            }

            default:
                Plane(d, stride, 16, 5, available);
                break;
        }
    }

    /// <summary>Intra chroma prediction for 4:2:0 (clause 8.3.4): DC, horizontal, vertical, plane.</summary>
    public static void PredictChroma(byte* d, int stride, int mode, Neighbors available)
    {
        bool hasTop = (available & Neighbors.Top) != 0;
        bool hasLeft = (available & Neighbors.Left) != 0;
        switch (mode)
        {
            case 1:
                Horizontal(d, stride, 8, 8, hasLeft);
                break;
            case 2:
                Vertical(d, stride, 8, 8, hasTop);
                break;
            case 3:
                Plane(d, stride, 8, 34, available);
                break;
            default:
                // Each 4x4 block has its own DC, from the edges it prefers.
                Span<int> values = stackalloc int[4];
                for (int block = 0; block < 4; block++)
                {
                    int xo = (block & 1) * 4;
                    int yo = (block >> 1) * 4;
                    int sumTop = 0;
                    int sumLeft = 0;
                    for (int i = 0; i < 4; i++)
                    {
                        sumTop += hasTop ? d[xo + i - stride] : 0;
                        sumLeft += hasLeft ? d[((yo + i) * stride) - 1] : 0;
                    }

                    bool both = block is 0 or 3;
                    bool preferTop = block == 1;
                    values[block] = both && hasTop && hasLeft ? (sumTop + sumLeft + 4) >> 3
                        : hasTop && (preferTop || !hasLeft) ? (sumTop + 2) >> 2
                        : hasLeft ? (sumLeft + 2) >> 2
                        : 128;
                }

                for (int block = 0; block < 4; block++)
                {
                    Fill(d + ((block >> 1) * 4 * stride) + ((block & 1) * 4), stride, 4, 4, (byte)values[block]);
                }

                break;
        }
    }

    private static void Fill(byte* d, int stride, int width, int height, byte value)
    {
        for (int y = 0; y < height; y++)
        {
            new Span<byte>(d + (y * stride), width).Fill(value);
        }
    }

    private static void Vertical(byte* d, int stride, int width, int height, bool available)
    {
        if (!available)
        {
            Fill(d, stride, width, height, 128);
            return;
        }

        for (int y = 0; y < height; y++)
        {
            new ReadOnlySpan<byte>(d - stride, width).CopyTo(new Span<byte>(d + (y * stride), width));
        }
    }

    private static void Horizontal(byte* d, int stride, int width, int height, bool available)
    {
        for (int y = 0; y < height; y++)
        {
            byte* row = d + (y * stride);
            new Span<byte>(row, width).Fill(available ? row[-1] : (byte)128);
        }
    }

    private static void Plane(byte* d, int stride, int size, int factor, Neighbors available)
    {
        const Neighbors needed = Neighbors.Left | Neighbors.Top | Neighbors.TopLeft;
        if ((available & needed) != needed)
        {
            Fill(d, stride, size, size, 128);
            return;
        }

        int half = size / 2;
        int h = 0;
        int v = 0;
        for (int i = 0; i < half; i++)
        {
            h += (i + 1) * (d[half + i - stride] - d[half - 2 - i - stride]);
            v += (i + 1) * (d[((half + i) * stride) - 1] - d[((half - 2 - i) * stride) - 1]);
        }

        int a = 16 * (d[((size - 1) * stride) - 1] + d[size - 1 - stride]);
        int b = ((factor * h) + 32) >> 6;
        int c = ((factor * v) + 32) >> 6;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                d[(y * stride) + x] = (byte)Math.Clamp((a + (b * (x - half + 1)) + (c * (y - half + 1)) + 16) >> 5, 0, 255);
            }
        }
    }
}
