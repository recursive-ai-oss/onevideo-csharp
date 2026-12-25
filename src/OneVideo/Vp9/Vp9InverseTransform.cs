using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// The inverse transforms and reconstruction (VP9 specification 8.6.2 and 8.7). Holds scratch arrays, so one instance serves one
/// thread.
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

    private readonly int[] _rows = new int[32 * 32];

    // Whether values are kept to 32 bits, with wrapping. Up to 10 bits a valid stream stores no more than 18 bits in T, so
    // every result of a rounded product sum fits, and arithmetic modulo 2^32 gives it exactly (8.7.1). The vector code is this.
    // At 12 bits the sums need 64, and only the scalar code runs.
    private bool _narrow;

    /// <summary>The widest vectors the transforms use here, in bits; 0 for the scalar code.</summary>
    public static int VectorBits => Vp9InterKernels.VectorBits;

    /// <summary>Transforms the block, adds it to the prediction and leaves <paramref name="coefficients"/> zeroed.</summary>
    /// <param name="coefficients">Dequantized, row by row, <c>1 &lt;&lt; log2</c> to a row.</param>
    /// <param name="rows">No row from this one on holds a nonzero coefficient.</param>
    /// <param name="dcOnly">No coefficient but the first is nonzero.</param>
    /// <param name="destination">The plane from the block's first sample.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Reconstruct<TPixel>(
        int[] coefficients, int rows, bool dcOnly, int log2, int transformType, bool lossless, Span<TPixel> destination, int stride, int bitDepth)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        _narrow = bitDepth <= 10;
        if (_narrow && !lossless && (typeof(TPixel) == typeof(byte) ? bitDepth == 8 : typeof(TPixel) == typeof(ushort)) && Vector128.IsHardwareAccelerated)
        {
            int size = 1 << log2;
            Span<byte> samples = MemoryMarshal.AsBytes(destination[..(((size - 1) * stride) + size)]);
            int max = (1 << bitDepth) - 1;
            if (dcOnly && transformType == DctDct)
            {
                AddConstant(coefficients, log2, samples, stride, max);
            }
            else
            {
                ReconstructVector(coefficients, rows, log2, transformType, samples, stride, Vector512.IsHardwareAccelerated ? 16 : Vector256.IsHardwareAccelerated ? 8 : 4, bitDepth);
            }

            return;
        }

        ReconstructScalar(coefficients, rows, log2, transformType, lossless, destination, stride, bitDepth);
    }

    // A block with only the first coefficient: both passes of the DCT spread it evenly.
    private static void AddConstant(int[] coefficients, int log2, Span<byte> destination, int stride, int max)
    {
        int cos = Cos64(16);
        int value = ((coefficients[0] * cos) + (1 << 13)) >> 14;
        value = ((value * cos) + (1 << 13)) >> 14;
        coefficients[0] = 0;
        int shift = Math.Min(6, log2 + 2);
        int residual = Math.Clamp((value + (1 << (shift - 1))) >> shift, -max, max);
        if (residual == 0)
        {
            return;
        }

        int size = 1 << log2;
        if (max > 255)
        {
            AddConstant16(residual, size, MemoryMarshal.Cast<byte, ushort>(destination), stride, max);
            return;
        }

        Vector128<byte> up = Vector128.Create((byte)Math.Max(residual, 0));
        Vector128<byte> down = Vector128.Create((byte)Math.Max(-residual, 0));
        for (int y = 0; y < size; y++)
        {
            ref byte row = ref MemoryMarshal.GetReference(destination.Slice(y * stride, size));
            if (size >= 16)
            {
                for (int x = 0; x < size; x += 16)
                {
                    Vector128.SubtractSaturate(Vector128.AddSaturate(Vector128.LoadUnsafe(ref row, (nuint)x), up), down).StoreUnsafe(ref row, (nuint)x);
                }
            }
            else if (size == 8)
            {
                Vector128<byte> held = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref row)).AsByte();
                Unsafe.WriteUnaligned(ref row, Vector128.SubtractSaturate(Vector128.AddSaturate(held, up), down).AsUInt64().ToScalar());
            }
            else
            {
                Vector128<byte> held = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref row)).AsByte();
                Unsafe.WriteUnaligned(ref row, Vector128.SubtractSaturate(Vector128.AddSaturate(held, up), down).AsUInt32().ToScalar());
            }
        }
    }

    private static void AddConstant16(int residual, int size, Span<ushort> destination, int stride, int max)
    {
        Vector128<ushort> up = Vector128.Create((ushort)Math.Max(residual, 0));
        Vector128<ushort> down = Vector128.Create((ushort)Math.Max(-residual, 0));
        Vector128<ushort> highest = Vector128.Create((ushort)max);
        for (int y = 0; y < size; y++)
        {
            ref ushort row = ref MemoryMarshal.GetReference(destination.Slice(y * stride, size));
            if (size >= 8)
            {
                for (int x = 0; x < size; x += 8)
                {
                    Add(Vector128.LoadUnsafe(ref row, (nuint)x), up, down, highest).StoreUnsafe(ref row, (nuint)x);
                }
            }
            else
            {
                ref byte bytes = ref Unsafe.As<ushort, byte>(ref row);
                Vector128<ushort> held = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref bytes)).AsUInt16();
                Unsafe.WriteUnaligned(ref bytes, Add(held, up, down, highest).AsUInt64().ToScalar());
            }
        }

        static Vector128<ushort> Add(Vector128<ushort> held, Vector128<ushort> up, Vector128<ushort> down, Vector128<ushort> highest) =>
            Vector128.Min(Vector128.SubtractSaturate(Vector128.AddSaturate(held, up), down), highest);
    }

    /// <param name="destination">Exactly the rows of the block, as bytes; the stride is in samples.</param>
    /// <param name="lanes">The most columns to transform at once: 4, 8 or 16.</param>
    internal void ReconstructVector(int[] coefficients, int rows, int log2, int transformType, Span<byte> destination, int stride, int lanes, int bitDepth = 8)
    {
        if (log2 >= 4 && lanes >= 16)
        {
            Passes<TransformLanes16>(coefficients, rows, log2, transformType, destination, stride, bitDepth);
        }
        else if (log2 >= 3 && lanes >= 8)
        {
            Passes<TransformLanes8>(coefficients, rows, log2, transformType, destination, stride, bitDepth);
        }
        else
        {
            Passes<TransformLanes4>(coefficients, rows, log2, transformType, destination, stride, bitDepth);
        }
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Passes<TLanes>(int[] coefficients, int rows, int log2, int transformType, Span<byte> destination, int stride, int bitDepth)
        where TLanes : struct, ITransformLanes<TLanes>
    {
        int size = 1 << log2;
        int lanes = TLanes.Count;
        int used = (rows + lanes - 1) & ~(lanes - 1);
        Span<int> block = coefficients.AsSpan(0, size * size);
        Span<int> turned = _rows.AsSpan(0, size * size);
        Unsafe.SkipInit(out TransformBuffer<TLanes> buffer);
        Span<TLanes> t = buffer;
        t = t[..size];

        // The row transforms, each lane a row: turned so that a row's values are a column. The rows after the last nonzero one
        // transform to zero.
        Vp9Transpose.Transpose(block, turned, size, used, size);
        bool adstRows = transformType is not (DctDct or AdstDct);
        for (int first = 0; first < used; first += lanes)
        {
            for (int i = 0; i < size; i++)
            {
                t[i] = TLanes.Load(ref turned[(i * size) + first]);
            }

            Transform(t, log2, adstRows);
            for (int i = 0; i < size; i++)
            {
                TLanes.Store(t[i], ref turned[(i * size) + first]);
            }
        }

        // Turned back, for the column transforms, each lane a column. Only the rows that were transformed: the others are zero,
        // and are given to the column transforms as that.
        Vp9Transpose.Transpose(turned, block, size, size, used);
        bool adstColumns = transformType is not (DctDct or DctAdst);
        int shift = Math.Min(6, log2 + 2);
        for (int first = 0; first < size; first += lanes)
        {
            for (int i = 0; i < used; i++)
            {
                t[i] = TLanes.Load(ref block[(i * size) + first]);
            }

            for (int i = used; i < size; i++)
            {
                t[i] = TLanes.Create(0);
            }

            Transform(t, log2, adstColumns);
            for (int i = 0; i < size; i++)
            {
                if (bitDepth == 8)
                {
                    TLanes.AddClipped(t[i], shift, ref destination[(i * stride) + first]);
                }
                else
                {
                    TLanes.AddClipped16(t[i], shift, (1 << bitDepth) - 1, ref destination[((i * stride) + first) * 2]);
                }
            }
        }

        // The coefficients and what was turned back into their place lie in the first rows.
        block[..(used * size)].Clear();
    }

    private static void Transform<TLanes>(Span<TLanes> t, int log2, bool adst)
        where TLanes : struct, ITransformLanes<TLanes>
    {
        switch (log2)
        {
            case 2 when adst:
                Vp9Butterflies.Adst4(t);
                break;
            case 2:
                Vp9Butterflies.Dct4(t);
                break;
            case 3 when adst:
                Vp9Butterflies.Adst8(t);
                break;
            case 3:
                Vp9Butterflies.Dct8(t);
                break;
            case 4 when adst:
                Vp9Butterflies.Adst16(t);
                break;
            case 4:
                Vp9Butterflies.Dct16(t);
                break;
            default:
                Vp9Butterflies.Dct32(t);
                break;
        }
    }

    [InlineArray(32)]
    private struct TransformBuffer<T>
    {
        private T _first;
    }

    // The specification's steps as written, one row or column at a time: what the vector code is checked against.
    internal void ReconstructScalar<TPixel>(
        int[] coefficients, int rows, int log2, int transformType, bool lossless, Span<TPixel> destination, int stride, int bitDepth)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        _narrow = bitDepth <= 10;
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

    // Round2( value, 14 ) of a sum of products.
    private int Rounded(long value) => _narrow ? ((int)value + (1 << 13)) >> 14 : Round14(value);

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
        t[a] = Rounded(flip ? y : x);
        t[b] = Rounded(flip ? x : y);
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
        _t[a] = Rounded(_s[a] + _s[b]);
        _t[b] = Rounded(_s[a] - _s[b]);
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
        long s7 = SinPi39 * unchecked(t[0] - t[2] + t[3]);
        long x0 = s0 + s3 + s5;
        long x1 = s1 - s4 - s6;
        t[0] = Rounded(x0 + s2);
        t[1] = Rounded(x1 + s2);
        t[2] = Rounded(s7);
        t[3] = Rounded(x0 + x1 - s2);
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
