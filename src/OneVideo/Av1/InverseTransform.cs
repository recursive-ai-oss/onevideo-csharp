using T = RecursiveAI.OneVideo.Av1.Av1Tables;

namespace RecursiveAI.OneVideo.Av1;

/// <summary>The inverse transforms of section 7.13.</summary>
/// <remarks>
/// Values are kept to 32 bits, which no valid stream exceeds (section 7.13.2); the vector code wraps the same way.
/// </remarks>
internal static partial class InverseTransform
{
    private static int CosLookup(int angle)
    {
        int a = angle & 255;
        if (a <= 64)
        {
            return T.Cos128[a];
        }

        if (a <= 128)
        {
            return -T.Cos128[128 - a];
        }

        return a <= 192 ? -T.Cos128[a - 128] : T.Cos128[256 - a];
    }

    private static int Sin(int angle) => CosLookup(angle - 64);

    private static int Round2(long x, int n) => n == 0 ? (int)x : (int)((x + (1L << (n - 1))) >> n);

    private static int Round12(int x) => (x + (1 << 11)) >> 12;

    // Butterfly rotation B( a, b, angle ).
    private static void B(Span<int> t, int a, int b, int angle)
    {
        int x = (t[a] * CosLookup(angle)) - (t[b] * Sin(angle));
        int y = (t[a] * Sin(angle)) + (t[b] * CosLookup(angle));
        t[a] = Round12(x);
        t[b] = Round12(y);
    }

    // Butterfly rotation with flip B( a, b, angle, flip ).
    private static void B(Span<int> t, int a, int b, int angle, int flip)
    {
        B(t, a, b, angle);
        if (flip != 0)
        {
            (t[a], t[b]) = (t[b], t[a]);
        }
    }

    // Hadamard rotation H( a, b, flip, r ).
    private static void H(Span<int> t, int a, int b, int flip, int r)
    {
        if (flip != 0)
        {
            (a, b) = (b, a);
        }

        int x = t[a];
        int y = t[b];
        int max = (1 << (r - 1)) - 1;
        t[a] = Math.Clamp(x + y, -max - 1, max);
        t[b] = Math.Clamp(x - y, -max - 1, max);
    }

    private static int BitReverse(int bits, int x)
    {
        int t = 0;
        for (int i = 0; i < bits; i++)
        {
            t += ((x >> i) & 1) << (bits - 1 - i);
        }

        return t;
    }

    private static void Dct(Span<int> t, Span<int> copy, int n, int r)
    {
        int length = 1 << n;
        t[..length].CopyTo(copy);
        for (int i = 0; i < length; i++)
        {
            t[i] = copy[BitReverse(n, i)];
        }

        if (n == 6)
        {
            for (int i = 0; i < 16; i++)
            {
                B(t, 32 + i, 63 - i, 63 - (4 * BitReverse(4, i)));
            }
        }

        if (n >= 5)
        {
            for (int i = 0; i < 8; i++)
            {
                B(t, 16 + i, 31 - i, 6 + (BitReverse(3, 7 - i) << 3));
            }
        }

        if (n == 6)
        {
            for (int i = 0; i < 16; i++)
            {
                H(t, 32 + (i * 2), 33 + (i * 2), i & 1, r);
            }
        }

        if (n >= 4)
        {
            for (int i = 0; i < 4; i++)
            {
                B(t, 8 + i, 15 - i, 12 + (BitReverse(2, 3 - i) << 4));
            }
        }

        if (n >= 5)
        {
            for (int i = 0; i < 8; i++)
            {
                H(t, 16 + (2 * i), 17 + (2 * i), i & 1, r);
            }
        }

        if (n == 6)
        {
            for (int i = 0; i < 4; i++)
            {
                for (int j = 0; j < 2; j++)
                {
                    B(t, 62 - (i * 4) - j, 33 + (i * 4) + j, 60 - (16 * BitReverse(2, i)) + (64 * j), 1);
                }
            }
        }

        if (n >= 3)
        {
            for (int i = 0; i < 2; i++)
            {
                B(t, 4 + i, 7 - i, 56 - (32 * i));
            }
        }

        if (n >= 4)
        {
            for (int i = 0; i < 4; i++)
            {
                H(t, 8 + (2 * i), 9 + (2 * i), i & 1, r);
            }
        }

        if (n >= 5)
        {
            for (int i = 0; i < 2; i++)
            {
                for (int j = 0; j < 2; j++)
                {
                    B(t, 30 - (4 * i) - j, 17 + (4 * i) + j, 24 + (j << 6) + ((1 - i) << 5), 1);
                }
            }
        }

        if (n == 6)
        {
            for (int i = 0; i < 8; i++)
            {
                for (int j = 0; j < 2; j++)
                {
                    H(t, 32 + (i * 4) + j, 35 + (i * 4) - j, i & 1, r);
                }
            }
        }

        for (int i = 0; i < 2; i++)
        {
            B(t, 2 * i, (2 * i) + 1, 32 + (16 * i), 1 - i);
        }

        if (n >= 3)
        {
            for (int i = 0; i < 2; i++)
            {
                H(t, 4 + (2 * i), 5 + (2 * i), i, r);
            }
        }

        if (n >= 4)
        {
            for (int i = 0; i < 2; i++)
            {
                B(t, 14 - i, 9 + i, 48 + (64 * i), 1);
            }
        }

        if (n >= 5)
        {
            for (int i = 0; i < 4; i++)
            {
                for (int j = 0; j < 2; j++)
                {
                    H(t, 16 + (4 * i) + j, 19 + (4 * i) - j, i & 1, r);
                }
            }
        }

        if (n == 6)
        {
            for (int i = 0; i < 2; i++)
            {
                for (int j = 0; j < 4; j++)
                {
                    B(t, 61 - (i * 8) - j, 34 + (i * 8) + j, 56 - (i * 32) + ((j >> 1) * 64), 1);
                }
            }
        }

        for (int i = 0; i < 2; i++)
        {
            H(t, i, 3 - i, 0, r);
        }

        if (n >= 3)
        {
            B(t, 6, 5, 32, 1);
        }

        if (n >= 4)
        {
            for (int i = 0; i < 2; i++)
            {
                for (int j = 0; j < 2; j++)
                {
                    H(t, 8 + (4 * i) + j, 11 + (4 * i) - j, i, r);
                }
            }
        }

        if (n >= 5)
        {
            for (int i = 0; i < 4; i++)
            {
                B(t, 29 - i, 18 + i, 48 + ((i >> 1) * 64), 1);
            }
        }

        if (n == 6)
        {
            for (int i = 0; i < 4; i++)
            {
                for (int j = 0; j < 4; j++)
                {
                    H(t, 32 + (8 * i) + j, 39 + (8 * i) - j, i & 1, r);
                }
            }
        }

        if (n >= 3)
        {
            for (int i = 0; i < 4; i++)
            {
                H(t, i, 7 - i, 0, r);
            }
        }

        if (n >= 4)
        {
            for (int i = 0; i < 2; i++)
            {
                B(t, 13 - i, 10 + i, 32, 1);
            }
        }

        if (n >= 5)
        {
            for (int i = 0; i < 2; i++)
            {
                for (int j = 0; j < 4; j++)
                {
                    H(t, 16 + (i * 8) + j, 23 + (i * 8) - j, i, r);
                }
            }
        }

        if (n == 6)
        {
            for (int i = 0; i < 8; i++)
            {
                B(t, 59 - i, 36 + i, i < 4 ? 48 : 112, 1);
            }
        }

        if (n >= 4)
        {
            for (int i = 0; i < 8; i++)
            {
                H(t, i, 15 - i, 0, r);
            }
        }

        if (n >= 5)
        {
            for (int i = 0; i < 4; i++)
            {
                B(t, 27 - i, 20 + i, 32, 1);
            }
        }

        if (n == 6)
        {
            for (int i = 0; i < 8; i++)
            {
                H(t, 32 + i, 47 - i, 0, r);
                H(t, 48 + i, 63 - i, 1, r);
            }
        }

        if (n >= 5)
        {
            for (int i = 0; i < 16; i++)
            {
                H(t, i, 31 - i, 0, r);
            }
        }

        if (n == 6)
        {
            for (int i = 0; i < 8; i++)
            {
                B(t, 55 - i, 40 + i, 32, 1);
            }

            for (int i = 0; i < 32; i++)
            {
                H(t, i, 63 - i, 0, r);
            }
        }
    }

    private static void Adst4(Span<int> t)
    {
        const int S1 = 1321;
        const int S2 = 2482;
        const int S3 = 3344;
        const int S4 = 3803;
        int s0 = S1 * t[0];
        int s1 = S2 * t[0];
        int s2 = S3 * t[1];
        int s3 = S4 * t[2];
        int s4 = S1 * t[2];
        int s5 = S2 * t[3];
        int s6 = S4 * t[3];
        int b7 = t[0] - t[2] + t[3];
        s0 += s3;
        s1 -= s4;
        s3 = s2;
        s2 = S3 * b7;
        s0 += s5;
        s1 -= s6;
        t[0] = Round12(s0 + s3);
        t[1] = Round12(s1 + s3);
        t[2] = Round12(s2);
        t[3] = Round12(s0 + s1 - s3);
    }

    private static void AdstInput(Span<int> t, Span<int> copy, int n0)
    {
        t[..n0].CopyTo(copy);
        for (int i = 0; i < n0; i++)
        {
            t[i] = copy[(i & 1) != 0 ? i - 1 : n0 - i - 1];
        }
    }

    private static void AdstOutput(Span<int> t, Span<int> copy, int n)
    {
        int n0 = 1 << n;
        t[..n0].CopyTo(copy);
        for (int i = 0; i < n0; i++)
        {
            int a = (i >> 3) & 1;
            int b = ((i >> 2) & 1) ^ ((i >> 3) & 1);
            int c = ((i >> 1) & 1) ^ ((i >> 2) & 1);
            int d = (i & 1) ^ ((i >> 1) & 1);
            int idx = ((d << 3) | (c << 2) | (b << 1) | a) >> (4 - n);
            t[i] = (i & 1) != 0 ? -copy[idx] : copy[idx];
        }
    }

    private static void Adst8(Span<int> t, Span<int> copy, int r)
    {
        AdstInput(t, copy, 8);
        for (int i = 0; i < 4; i++)
        {
            B(t, 2 * i, (2 * i) + 1, 60 - (16 * i), 1);
        }

        for (int i = 0; i < 4; i++)
        {
            H(t, i, 4 + i, 0, r);
        }

        for (int i = 0; i < 2; i++)
        {
            B(t, 4 + (3 * i), 5 + i, 48 - (32 * i), 1);
        }

        for (int i = 0; i < 2; i++)
        {
            for (int j = 0; j < 2; j++)
            {
                H(t, (4 * j) + i, 2 + (4 * j) + i, 0, r);
            }
        }

        for (int i = 0; i < 2; i++)
        {
            B(t, 2 + (4 * i), 3 + (4 * i), 32, 1);
        }

        AdstOutput(t, copy, 3);
    }

    private static void Adst16(Span<int> t, Span<int> copy, int r)
    {
        AdstInput(t, copy, 16);
        for (int i = 0; i < 8; i++)
        {
            B(t, 2 * i, (2 * i) + 1, 62 - (8 * i), 1);
        }

        for (int i = 0; i < 8; i++)
        {
            H(t, i, 8 + i, 0, r);
        }

        for (int i = 0; i < 2; i++)
        {
            B(t, 8 + (2 * i), 9 + (2 * i), 56 - (32 * i), 1);
            B(t, 13 + (2 * i), 12 + (2 * i), 8 + (32 * i), 1);
        }

        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 2; j++)
            {
                H(t, (8 * j) + i, 4 + (8 * j) + i, 0, r);
            }
        }

        for (int i = 0; i < 2; i++)
        {
            for (int j = 0; j < 2; j++)
            {
                B(t, 4 + (8 * j) + (3 * i), 5 + (8 * j) + i, 48 - (32 * i), 1);
            }
        }

        for (int i = 0; i < 2; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                H(t, (4 * j) + i, 2 + (4 * j) + i, 0, r);
            }
        }

        for (int i = 0; i < 4; i++)
        {
            B(t, 2 + (4 * i), 3 + (4 * i), 32, 1);
        }

        AdstOutput(t, copy, 4);
    }

    private static void Wht(Span<int> t, int shift)
    {
        int a = t[0] >> shift;
        int c = t[1] >> shift;
        int d = t[2] >> shift;
        int b = t[3] >> shift;
        a += c;
        d -= b;
        int e = (a - d) >> 1;
        b = e - b;
        c = e - c;
        a -= b;
        d += c;
        t[0] = a;
        t[1] = b;
        t[2] = c;
        t[3] = d;
    }

    private static void IdentityTransform(Span<int> t, int n)
    {
        int length = 1 << n;
        for (int i = 0; i < length; i++)
        {
            t[i] = n switch
            {
                2 => Round12(t[i] * 5793),
                3 => t[i] * 2,
                4 => Round12(t[i] * 11586),
                _ => t[i] * 4,
            };
        }
    }

    // Kind of one dimension: 0 DCT, 1 ADST (flipped or not), 2 identity.
    private static void OneDimension(Span<int> t, Span<int> copy, int kind, int n, int r)
    {
        if (kind == 0)
        {
            Dct(t, copy, n, r);
        }
        else if (kind == 2)
        {
            IdentityTransform(t, n);
        }
        else if (n == 2)
        {
            Adst4(t);
        }
        else if (n == 3)
        {
            Adst8(t, copy, r);
        }
        else
        {
            Adst16(t, copy, r);
        }
    }

    // By PlaneTxType: the horizontal (row) and vertical (column) transform.
    internal static ReadOnlySpan<byte> RowKind => [0, 0, 1, 1, 0, 1, 1, 1, 1, 2, 2, 0, 2, 1, 2, 1];

    internal static ReadOnlySpan<byte> ColumnKind => [0, 1, 0, 1, 1, 0, 1, 1, 1, 2, 0, 2, 1, 2, 1, 2];

    /// <summary>
    /// The 2D inverse transform (section 7.13.3). <paramref name="dequant"/> is 64 wide; <paramref name="residual"/> receives
    /// rows of the transform's width.
    /// </summary>
    public static void Transform(int[] dequant, int[] residual, int[] scratch, int log2W, int log2H, int rowShift, int txType, bool lossless, int bitDepth)
    {
        int w = 1 << log2W;
        int h = 1 << log2H;
        if (lossless)
        {
            rowShift = 0;
        }

        int colShift = lossless ? 0 : 4;
        int rowClampRange = bitDepth + 8;
        int colClampRange = Math.Max(bitDepth + 6, 16);
        Span<int> t = scratch.AsSpan(0, 64);
        Span<int> copy = scratch.AsSpan(64, 64);
        int rowMax = (1 << (rowClampRange - 1)) - 1;
        int colMax = (1 << (colClampRange - 1)) - 1;
        for (int i = 0; i < h; i++)
        {
            Span<int> output = residual.AsSpan(i * w, w);
            t[..w].Clear();
            bool any = false;
            if (i < 32)
            {
                ReadOnlySpan<int> input = dequant.AsSpan(i * 64, Math.Min(w, 32));
                any = input.ContainsAnyExcept(0);
                input.CopyTo(t);
            }

            // Every transform maps zeros to zeros.
            if (!any)
            {
                output.Clear();
                continue;
            }

            if (Math.Abs(log2W - log2H) == 1)
            {
                for (int j = 0; j < w; j++)
                {
                    t[j] = Round2((long)t[j] * 2896, 12);
                }
            }

            if (lossless)
            {
                Wht(t, 2);
            }
            else
            {
                for (int j = 0; j < w; j++)
                {
                    t[j] = Math.Clamp(t[j], -rowMax - 1, rowMax);
                }

                OneDimension(t, copy, RowKind[txType], log2W, rowClampRange);
            }

            for (int j = 0; j < w; j++)
            {
                output[j] = Math.Clamp(Round2(t[j], rowShift), -colMax - 1, colMax);
            }
        }

        for (int j = 0; j < w; j++)
        {
            for (int i = 0; i < h; i++)
            {
                t[i] = residual[(i * w) + j];
            }

            if (lossless)
            {
                Wht(t, 0);
            }
            else
            {
                OneDimension(t, copy, ColumnKind[txType], log2H, colClampRange);
            }

            for (int i = 0; i < h; i++)
            {
                residual[(i * w) + j] = Round2(t[i], colShift);
            }
        }
    }
}
