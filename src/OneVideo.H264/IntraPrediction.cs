using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// Intra prediction (clause 8.3), written in place: <c>d</c> is the top-left sample of the block in a picture whose decoded
/// neighbours surround it. Neighbours that are not available for prediction are never read.
///
/// Samples are bytes at 8 bits and 16-bit values above that; strides are in samples.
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

        /// <summary>For chroma DC: only the upper or lower half of the left edge is there, as beside an MBAFF pair.</summary>
        LeftUpper = 16,
        LeftLower = 32,
    }

    /// <summary>Intra_4x4 and Intra_8x8 sample prediction (clauses 8.3.1.2 and 8.3.2.2); n is 4 or 8.</summary>
    public static void PredictNxN<T>(T* d, int stride, int n, int mode, Neighbors available, int bitDepth = 8)
        where T : unmanaged, IBinaryInteger<T>
    {
        Span<int> top = stackalloc int[17];
        Span<int> left = stackalloc int[9];
        int mid = 1 << (bitDepth - 1);
        GatherNeighbors(d, stride, n, available, top, left, mid);
        FillFromLines(d, stride, n, mode, top, left, available, mid);
    }

    /// <summary>The reference for <see cref="PredictNxN"/>: every sample by its own formula.</summary>
    public static void PredictNxNScalar<T>(T* d, int stride, int n, int mode, Neighbors available, int bitDepth = 8)
        where T : unmanaged, IBinaryInteger<T>
    {
        Span<int> top = stackalloc int[17];
        Span<int> left = stackalloc int[9];
        int mid = 1 << (bitDepth - 1);
        GatherNeighbors(d, stride, n, available, top, left, mid);
        bool hasTop = (available & Neighbors.Top) != 0;
        bool hasLeft = (available & Neighbors.Left) != 0;
        int log2 = n == 4 ? 2 : 3;
        for (int y = 0; y < n; y++)
        {
            T* row = d + (y * stride);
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
                        value = hasTop || hasLeft ? (sum + (1 << (shift - 1))) >> shift : mid;
                        break;
                    }
                }

                row[x] = T.CreateTruncating(value);
            }
        }
    }

    /// <summary>
    /// The neighbouring samples, filtered for 8x8 blocks. Both arrays have p[-1, -1] at 0; then <c>top</c> has p[0.., -1] and
    /// <c>left</c> has p[-1, 0..].
    /// </summary>
    private static void GatherNeighbors<T>(T* d, int stride, int n, Neighbors available, Span<int> top, Span<int> left, int mid)
        where T : unmanaged, IBinaryInteger<T>
    {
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
                top[x + 1] = int.CreateTruncating(x < n || hasRight ? d[x - stride] : d[n - 1 - stride]);
            }
        }
        else
        {
            top[1..].Fill(mid);
        }

        for (int y = 0; y < n; y++)
        {
            left[y + 1] = hasLeft ? int.CreateTruncating(d[(y * stride) - 1]) : mid;
        }

        top[0] = left[0] = hasCorner ? int.CreateTruncating(d[-stride - 1]) : mid;
        if (n == 8)
        {
            FilterReference(top, left, hasTop, hasLeft, hasCorner);
        }
    }

    /// <summary>
    /// Every sample of a directional mode is a 2 or 3 tap filter at some position of the edge that runs up the left side,
    /// through the corner and along the top. So the edge is filtered once and the rows are copied from it.
    /// </summary>
    private static void FillFromLines<T>(T* d, int stride, int n, int mode, ReadOnlySpan<int> top, ReadOnlySpan<int> left, Neighbors available, int mid)
        where T : unmanaged, IBinaryInteger<T>
    {
        // edge[n] is the corner, edge[n + 1 + x] is p[x, -1] and edge[n - 1 - y] is p[-1, y]; one repeated sample pads each end.
        int* edge = stackalloc int[(3 * 8) + 3];
        edge++;
        edge[n] = top[0];
        for (int x = 0; x < 2 * n; x++)
        {
            edge[n + 1 + x] = top[x + 1];
        }

        for (int y = 0; y < n; y++)
        {
            edge[n - 1 - y] = left[y + 1];
        }

        edge[-1] = edge[0];
        edge[(3 * n) + 1] = edge[3 * n];

        // two[k] averages edge[k] and edge[k + 1]; three[k] is the 1-2-1 filter centred on edge[k].
        T* two = stackalloc T[(3 * 8) + 1];
        T* three = stackalloc T[(3 * 8) + 1];
        for (int k = 0; k <= 3 * n; k++)
        {
            two[k] = T.CreateTruncating((edge[k] + edge[k + 1] + 1) >> 1);
            three[k] = T.CreateTruncating((edge[k - 1] + (2 * edge[k]) + edge[k + 1] + 2) >> 2);
        }

        switch (mode)
        {
            case 0: // Vertical
                T* above = stackalloc T[8];
                for (int x = 0; x < n; x++)
                {
                    above[x] = T.CreateTruncating(edge[n + 1 + x]);
                }

                for (int y = 0; y < n; y++)
                {
                    CopyRow(above, d + (y * stride), n);
                }

                break;
            case 1: // Horizontal
                for (int y = 0; y < n; y++)
                {
                    FillRow(d + (y * stride), n, edge[n - 1 - y]);
                }

                break;
            case 3: // Diagonal down left
                for (int y = 0; y < n; y++)
                {
                    CopyRow(three + n + 2 + y, d + (y * stride), n);
                }

                break;
            case 4: // Diagonal down right
                for (int y = 0; y < n; y++)
                {
                    CopyRow(three + n - y, d + (y * stride), n);
                }

                break;
            case 5: // Vertical right
                for (int y = 0; y < n; y++)
                {
                    T* row = d + (y * stride);
                    T* line = (y & 1) == 0 ? two : three;
                    for (int x = 0; x < n; x++)
                    {
                        row[x] = x < y >> 1 ? three[n + 1 + (2 * x) - y] : line[n + x - (y >> 1)];
                    }
                }

                break;
            case 6: // Horizontal down
                for (int y = 0; y < n; y++)
                {
                    T* row = d + (y * stride);
                    for (int x = 0; x < n; x++)
                    {
                        int z = (2 * y) - x;
                        int i = y - (x >> 1);
                        row[x] = z < 0 ? three[n - 1 - z] : (z & 1) == 0 ? two[n - i - 1] : three[n - i];
                    }
                }

                break;
            case 7: // Vertical left
                for (int y = 0; y < n; y++)
                {
                    CopyRow((y & 1) == 0 ? two + n + 1 + (y >> 1) : three + n + 2 + (y >> 1), d + (y * stride), n);
                }

                break;
            case 8: // Horizontal up
                for (int y = 0; y < n; y++)
                {
                    T* row = d + (y * stride);
                    for (int x = 0; x < n; x++)
                    {
                        int z = x + (2 * y);
                        int i = y + (x >> 1);
                        row[x] = z > (2 * n) - 3 ? T.CreateTruncating(edge[0])
                            : z == (2 * n) - 3 ? three[0]
                            : (z & 1) == 0 ? two[n - i - 2] : three[n - i - 2];
                    }
                }

                break;
            default: // DC
            {
                bool hasTop = (available & Neighbors.Top) != 0;
                bool hasLeft = (available & Neighbors.Left) != 0;
                int sum = 0;
                for (int i = 0; i < n; i++)
                {
                    sum += (hasTop ? edge[n + 1 + i] : 0) + (hasLeft ? edge[n - 1 - i] : 0);
                }

                int shift = (n == 4 ? 1 : 2) + (hasTop ? 1 : 0) + (hasLeft ? 1 : 0);
                Fill(d, stride, n, n, hasTop || hasLeft ? (sum + (1 << (shift - 1))) >> shift : mid);
                break;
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
    public static void Predict16x16<T>(T* d, int stride, int mode, Neighbors available, int bitDepth = 8)
        where T : unmanaged, IBinaryInteger<T>
    {
        bool hasTop = (available & Neighbors.Top) != 0;
        bool hasLeft = (available & Neighbors.Left) != 0;
        int mid = 1 << (bitDepth - 1);
        switch (mode)
        {
            case 0:
                Vertical(d, stride, 16, 16, hasTop, mid);
                break;
            case 1:
                Horizontal(d, stride, 16, 16, hasLeft, mid);
                break;
            case 2:
            {
                int sum = 0;
                for (int i = 0; i < 16; i++)
                {
                    sum += (hasTop ? int.CreateTruncating(d[i - stride]) : 0) + (hasLeft ? int.CreateTruncating(d[(i * stride) - 1]) : 0);
                }

                int value = hasTop && hasLeft ? (sum + 16) >> 5 : hasTop || hasLeft ? (sum + 8) >> 4 : mid;
                Fill(d, stride, 16, 16, value);
                break;
            }

            default:
                Plane(d, stride, 16, 5, available, bitDepth);
                break;
        }
    }

    /// <summary>Intra chroma prediction for 4:2:0 (clause 8.3.4): DC, horizontal, vertical, plane.</summary>
    public static void PredictChroma<T>(T* d, int stride, int mode, Neighbors available, int bitDepth = 8)
        where T : unmanaged, IBinaryInteger<T>
    {
        bool hasTop = (available & Neighbors.Top) != 0;
        bool hasLeft = (available & Neighbors.Left) != 0;
        int mid = 1 << (bitDepth - 1);
        switch (mode)
        {
            case 1:
                Horizontal(d, stride, 8, 8, hasLeft, mid);
                break;
            case 2:
                Vertical(d, stride, 8, 8, hasTop, mid);
                break;
            case 3:
                Plane(d, stride, 8, 34, available, bitDepth);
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
                        sumTop += hasTop ? int.CreateTruncating(d[xo + i - stride]) : 0;
                        sumLeft += hasLeft ? int.CreateTruncating(d[((yo + i) * stride) - 1]) : 0;
                    }

                    bool left = hasLeft;
                    if (!hasLeft && (available & (block < 2 ? Neighbors.LeftUpper : Neighbors.LeftLower)) != 0)
                    {
                        left = true;
                        for (int i = 0; i < 4; i++)
                        {
                            sumLeft += int.CreateTruncating(d[((yo + i) * stride) - 1]);
                        }
                    }

                    bool both = block is 0 or 3;
                    bool preferTop = block == 1;
                    values[block] = both && hasTop && left ? (sumTop + sumLeft + 4) >> 3
                        : hasTop && (preferTop || !left) ? (sumTop + 2) >> 2
                        : left ? (sumLeft + 2) >> 2
                        : mid;
                }

                for (int block = 0; block < 4; block++)
                {
                    Fill(d + ((block >> 1) * 4 * stride) + ((block & 1) * 4), stride, 4, 4, values[block]);
                }

                break;
        }
    }

    /// <summary>A row of 4, 8 or 16 samples of one value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillRow<T>(T* row, int width, int value)
        where T : unmanaged, IBinaryInteger<T>
    {
        ulong repeated = sizeof(T) == 1 ? (byte)value * 0x0101010101010101UL : (ushort)value * 0x0001000100010001UL;
        int bytes = width * sizeof(T);
        if (bytes == 4)
        {
            Unsafe.WriteUnaligned(row, (uint)repeated);
            return;
        }

        for (int at = 0; at < bytes; at += 8)
        {
            Unsafe.WriteUnaligned((byte*)row + at, repeated);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyRow<T>(T* from, T* to, int width)
        where T : unmanaged, IBinaryInteger<T>
    {
        int bytes = width * sizeof(T);
        if (bytes == 4)
        {
            Unsafe.WriteUnaligned(to, Unsafe.ReadUnaligned<uint>(from));
            return;
        }

        for (int at = 0; at < bytes; at += 8)
        {
            Unsafe.WriteUnaligned((byte*)to + at, Unsafe.ReadUnaligned<ulong>((byte*)from + at));
        }
    }

    private static void Fill<T>(T* d, int stride, int width, int height, int value)
        where T : unmanaged, IBinaryInteger<T>
    {
        for (int y = 0; y < height; y++)
        {
            FillRow(d + (y * stride), width, value);
        }
    }

    private static void Vertical<T>(T* d, int stride, int width, int height, bool available, int mid)
        where T : unmanaged, IBinaryInteger<T>
    {
        if (!available)
        {
            Fill(d, stride, width, height, mid);
            return;
        }

        for (int y = 0; y < height; y++)
        {
            CopyRow(d - stride, d + (y * stride), width);
        }
    }

    private static void Horizontal<T>(T* d, int stride, int width, int height, bool available, int mid)
        where T : unmanaged, IBinaryInteger<T>
    {
        for (int y = 0; y < height; y++)
        {
            T* row = d + (y * stride);
            FillRow(row, width, available ? int.CreateTruncating(row[-1]) : mid);
        }
    }

    private static void Plane<T>(T* d, int stride, int size, int factor, Neighbors available, int bitDepth)
        where T : unmanaged, IBinaryInteger<T>
    {
        const Neighbors needed = Neighbors.Left | Neighbors.Top | Neighbors.TopLeft;
        if ((available & needed) != needed)
        {
            Fill(d, stride, size, size, 1 << (bitDepth - 1));
            return;
        }

        int half = size / 2;
        int h = 0;
        int v = 0;
        for (int i = 0; i < half; i++)
        {
            h += (i + 1) * (int.CreateTruncating(d[half + i - stride]) - int.CreateTruncating(d[half - 2 - i - stride]));
            v += (i + 1) * (int.CreateTruncating(d[((half + i) * stride) - 1]) - int.CreateTruncating(d[((half - 2 - i) * stride) - 1]));
        }

        int a = 16 * (int.CreateTruncating(d[((size - 1) * stride) - 1]) + int.CreateTruncating(d[size - 1 - stride]));
        int b = ((factor * h) + 32) >> 6;
        int c = ((factor * v) + 32) >> 6;
        // The vector form works in 16 bits, which only 8-bit samples leave room for.
        if (sizeof(T) == 1 && Vector128.IsHardwareAccelerated)
        {
            PlaneVector((byte*)d, stride, size, a, b, c);
        }
        else
        {
            PlaneScalar(d, stride, size, a, b, c, (1 << bitDepth) - 1);
        }
    }

    public static void PlaneScalar<T>(T* d, int stride, int size, int a, int b, int c, int max = 255)
        where T : unmanaged, IBinaryInteger<T>
    {
        int half = size / 2;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                d[(y * stride) + x] = T.CreateTruncating(Math.Clamp((a + (b * (x - half + 1)) + (c * (y - half + 1)) + 16) >> 5, 0, max));
            }
        }
    }

    /// <summary>Eight samples at a time; the sums of any picture stay well within 16 bits.</summary>
    public static void PlaneVector(byte* d, int stride, int size, int a, int b, int c)
    {
        int half = size / 2;
        Vector128<short> column = Vector128<short>.Indices - Vector128.Create((short)(half - 1));
        Vector128<short> row = Vector128.Create((short)(a + 16 - (c * (half - 1)))) + (column * (short)b);
        Vector128<short> step = Vector128.Create((short)c);
        Vector128<short> far = Vector128.Create((short)(8 * b));
        Vector128<short> max = Vector128.Create((short)255);
        for (int y = 0; y < size; y++, d += stride, row += step)
        {
            Vector128<short> left = Vector128.Min(Vector128.Max(row >> 5, Vector128<short>.Zero), max);
            Vector128<short> right = size == 16 ? Vector128.Min(Vector128.Max((row + far) >> 5, Vector128<short>.Zero), max) : left;
            Vector128<byte> bytes = Vector128.Narrow(left.AsUInt16(), right.AsUInt16());
            if (size == 16)
            {
                bytes.Store(d);
            }
            else
            {
                Unsafe.WriteUnaligned(d, bytes.AsUInt64().ToScalar());
            }
        }
    }
}
