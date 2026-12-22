using System.Numerics;
using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// The inverse transforms and reconstruction (VP9 specification 8.6.2 and 8.7). Holds the arrays T and S of the butterfly
/// descriptions, so one instance serves one thread.
/// </summary>
internal sealed class Vp9InverseTransform
{
    private const long SinPi19 = 5283;
    private const long SinPi29 = 9929;
    private const long SinPi39 = 13377;
    private const long SinPi49 = 15212;

    private readonly int[] _t = new int[32];
    private readonly long[] _s = new long[32];
    private readonly int[] _copy = new int[32];

    /// <summary>Transforms the block, adds it to the prediction and leaves <paramref name="coefficients"/> zeroed.</summary>
    /// <param name="coefficients">Dequantized, row by row, <c>1 &lt;&lt; log2</c> to a row.</param>
    /// <param name="rows">No row from this one on holds a nonzero coefficient.</param>
    /// <param name="destination">The plane from the block's first sample.</param>
    public void Reconstruct<TPixel>(int[] coefficients, int rows, int log2, int transformType, bool lossless, Span<TPixel> destination, int stride, int bitDepth)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int size = 1 << log2;
        Span<int> t = _t.AsSpan(0, size);
        for (int i = 0; i < rows; i++)
        {
            Span<int> row = coefficients.AsSpan(i << log2, size);
            if (row.ContainsAnyExcept(0))
            {
                row.CopyTo(t);
                if (lossless)
                {
                    WalshHadamard(2);
                }
                else if (transformType is DctDct or AdstDct)
                {
                    Dct(log2);
                }
                else
                {
                    Adst(log2);
                }

                t.CopyTo(row);
            }
        }

        int max = (1 << bitDepth) - 1;
        int shift = Math.Min(6, log2 + 2);
        for (int j = 0; j < size; j++)
        {
            for (int i = 0; i < size; i++)
            {
                t[i] = coefficients[(i << log2) + j];
            }

            if (lossless)
            {
                WalshHadamard(0);
            }
            else if (transformType is DctDct or DctAdst)
            {
                Dct(log2);
            }
            else
            {
                Adst(log2);
            }

            for (int i = 0; i < size; i++)
            {
                int residual = lossless ? t[i] : (t[i] + (1 << (shift - 1))) >> shift;
                ref TPixel sample = ref destination[(i * stride) + j];
                sample = TPixel.CreateTruncating(Math.Clamp(int.CreateTruncating(sample) + residual, 0, max));
            }
        }

        coefficients.AsSpan(0, rows << log2).Clear();
    }

    private static int Round14(long value) => (int)((value + (1 << 13)) >> 14);

    private static int Cos64(int angle)
    {
        int a = angle & 127;
        ReadOnlySpan<short> lookup = Vp9Tables.Cos64;
        return a <= 32 ? lookup[a] : a <= 64 ? -lookup[64 - a] : a <= 96 ? -lookup[a - 64] : lookup[128 - a];
    }

    private static int Sin64(int angle) => Cos64(angle - 32);

    // B( a, b, angle, flip ): a butterfly rotation, the results exchanged when flip is set.
    private void B(int a, int b, int angle, bool flip = false)
    {
        int[] t = _t;
        long x = ((long)t[a] * Cos64(angle)) - ((long)t[b] * Sin64(angle));
        long y = ((long)t[a] * Sin64(angle)) + ((long)t[b] * Cos64(angle));
        t[a] = Round14(flip ? y : x);
        t[b] = Round14(flip ? x : y);
    }

    // H( a, b, flip ): a Hadamard rotation.
    private void H(int a, int b, int flip = 0)
    {
        if (flip != 0)
        {
            (a, b) = (b, a);
        }

        int[] t = _t;
        int x = t[a];
        int y = t[b];
        t[a] = x + y;
        t[b] = x - y;
    }

    // SB( a, b, angle, 1 ); every use in the specification flips.
    private void Sb(int a, int b, int angle)
    {
        long x = ((long)_t[a] * Cos64(angle)) - ((long)_t[b] * Sin64(angle));
        long y = ((long)_t[a] * Sin64(angle)) + ((long)_t[b] * Cos64(angle));
        _s[a] = y;
        _s[b] = x;
    }

    private void Sh(int a, int b)
    {
        _t[a] = Round14(_s[a] + _s[b]);
        _t[b] = Round14(_s[a] - _s[b]);
    }

    private static int BitReverse(int bits, int x)
    {
        int result = 0;
        for (int i = 0; i < bits; i++)
        {
            result |= ((x >> i) & 1) << (bits - 1 - i);
        }

        return result;
    }

    private void Dct(int n)
    {
        int length = 1 << n;
        _t.AsSpan(0, length).CopyTo(_copy);
        for (int i = 0; i < length; i++)
        {
            _t[i] = _copy[BitReverse(n, i)];
        }

        DctStages(n);
    }

    private void DctStages(int n)
    {
        int n0 = 1 << n;
        int n1 = 1 << (n - 1);
        int n2 = 1 << (n - 2);
        if (n == 2)
        {
            B(0, 1, 16, true);
        }
        else
        {
            DctStages(n - 1);
        }

        for (int i = 0; i < n2; i++)
        {
            B(n1 + i, n0 - 1 - i, 32 - BitReverse(5, n1 + i));
        }

        if (n >= 3)
        {
            int n3 = 1 << (n - 3);
            for (int i = 0; i < n3; i++)
            {
                for (int j = 0; j < 2; j++)
                {
                    H(n1 + (4 * i) + (2 * j), n1 + 1 + (4 * i) + (2 * j), j);
                }
            }

            if (n == 5)
            {
                for (int i = 0; i < 2; i++)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        B(n0 - n + 3 - (n2 * j) - (4 * i), n1 + n - 4 + (n2 * j) + (4 * i), 28 - (16 * i) + (56 * j), true);
                    }
                }

                for (int i = 0; i < 2; i++)
                {
                    for (int j = 0; j < 4; j++)
                    {
                        H(n1 + (n3 * j) + i, n1 + n2 - 5 + (n3 * j) - i, j & 1);
                    }
                }
            }

            if (n >= 4)
            {
                for (int i = 0; i <= (n == 5 ? 1 : 0); i++)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        B(n0 - n + 2 - i - (n2 * j), n1 + n - 3 + i + (n2 * j), 24 + (48 * j), true);
                    }
                }

                for (int i = 0; i <= (2 * n) - 7; i++)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        H(n1 + (n2 * j) + i, n1 + n2 - 1 + (n2 * j) - i, j & 1);
                    }
                }
            }

            for (int i = 0; i < n3; i++)
            {
                B(n0 - n3 - 1 - i, n1 + n3 + i, 16, true);
            }
        }

        for (int i = 0; i < n1; i++)
        {
            H(i, n0 - 1 - i);
        }
    }

    private void Adst(int n)
    {
        switch (n)
        {
            case 2:
                Adst4();
                break;
            case 3:
                Adst8();
                break;
            default:
                Adst16();
                break;
        }
    }

    private void AdstInput(int length)
    {
        _t.AsSpan(0, length).CopyTo(_copy);
        for (int i = 0; i < length / 2; i++)
        {
            _t[2 * i] = _copy[length - 1 - (2 * i)];
            _t[(2 * i) + 1] = _copy[2 * i];
        }
    }

    private void Adst4()
    {
        int[] t = _t;
        long s0 = SinPi19 * t[0];
        long s1 = SinPi29 * t[0];
        long s2 = SinPi39 * t[1];
        long s3 = SinPi49 * t[2];
        long s4 = SinPi19 * t[2];
        long s5 = SinPi29 * t[3];
        long s6 = SinPi49 * t[3];
        long s7 = SinPi39 * (t[0] - t[2] + t[3]);
        long x0 = s0 + s3 + s5;
        long x1 = s1 - s4 - s6;
        t[0] = Round14(x0 + s2);
        t[1] = Round14(x1 + s2);
        t[2] = Round14(s7);
        t[3] = Round14(x0 + x1 - s2);
    }

    private void Adst8()
    {
        AdstInput(8);
        for (int i = 0; i < 4; i++)
        {
            Sb(2 * i, 1 + (2 * i), 30 - (8 * i));
        }

        for (int i = 0; i < 4; i++)
        {
            Sh(i, 4 + i);
        }

        for (int i = 0; i < 2; i++)
        {
            Sb(4 + (3 * i), 5 + i, 24 - (16 * i));
        }

        for (int i = 0; i < 2; i++)
        {
            Sh(4 + i, 6 + i);
        }

        for (int i = 0; i < 2; i++)
        {
            H(i, 2 + i);
        }

        for (int i = 0; i < 2; i++)
        {
            B(2 + (4 * i), 3 + (4 * i), 16, true);
        }

        _t.AsSpan(0, 8).CopyTo(_copy);
        for (int a = 0; a < 2; a++)
        {
            for (int b = 0; b < 2; b++)
            {
                for (int c = 0; c < 2; c++)
                {
                    _t[(4 * a) + (2 * b) + c] = _copy[(4 * (c ^ b)) + (2 * (b ^ a)) + a];
                }
            }
        }

        for (int i = 0; i < 4; i++)
        {
            _t[1 + (2 * i)] = -_t[1 + (2 * i)];
        }
    }

    private void Adst16()
    {
        AdstInput(16);
        for (int i = 0; i < 8; i++)
        {
            Sb(2 * i, 1 + (2 * i), 31 - (4 * i));
        }

        for (int i = 0; i < 8; i++)
        {
            Sh(i, 8 + i);
        }

        for (int i = 0; i < 4; i++)
        {
            Sb(8 + (2 * i), 9 + (2 * i), 28 - (16 * i));
        }

        for (int i = 0; i < 4; i++)
        {
            Sh(8 + i, 12 + i);
        }

        for (int i = 0; i < 4; i++)
        {
            H(i, 4 + i);
        }

        for (int i = 0; i < 2; i++)
        {
            for (int j = 0; j < 2; j++)
            {
                Sb(4 + (8 * i) + (3 * j), 5 + (8 * i) + j, 24 - (16 * j));
            }
        }

        for (int i = 0; i < 2; i++)
        {
            for (int j = 0; j < 2; j++)
            {
                Sh(4 + (8 * j) + i, 6 + (8 * j) + i);
            }
        }

        for (int i = 0; i < 2; i++)
        {
            for (int j = 0; j < 2; j++)
            {
                H((8 * j) + i, 2 + (8 * j) + i);
            }
        }

        for (int i = 0; i < 2; i++)
        {
            for (int j = 0; j < 2; j++)
            {
                B(2 + (4 * j) + (8 * i), 3 + (4 * j) + (8 * i), 48 + (64 * (i ^ j)));
            }
        }

        _t.AsSpan(0, 16).CopyTo(_copy);
        for (int a = 0; a < 2; a++)
        {
            for (int b = 0; b < 2; b++)
            {
                for (int c = 0; c < 2; c++)
                {
                    for (int d = 0; d < 2; d++)
                    {
                        _t[(8 * a) + (4 * b) + (2 * c) + d] = _copy[(8 * (d ^ c)) + (4 * (c ^ b)) + (2 * (b ^ a)) + a];
                    }
                }
            }
        }

        for (int i = 0; i < 2; i++)
        {
            for (int j = 0; j < 2; j++)
            {
                _t[1 + (12 * j) + (2 * i)] = -_t[1 + (12 * j) + (2 * i)];
            }
        }
    }

    private void WalshHadamard(int shift)
    {
        int[] t = _t;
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
}
