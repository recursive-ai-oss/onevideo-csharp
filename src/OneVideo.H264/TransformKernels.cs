using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// The vector forms of the residual transforms in <see cref="Transforms"/>, four 32-bit lanes at a time, with the same
/// results including the wrap-around of values no valid stream produces.
/// </summary>
internal static unsafe class TransformKernels
{
    /// <summary>Scaling and the 4x4 transform (clauses 8.5.12.1 and 8.5.12.2), added to the prediction.</summary>
    public static void Add4x4(byte* d, int stride, Span<int> c, ReadOnlySpan<int> scale, int qp, bool hasDc, int max = 255)
    {
        ref int levels = ref MemoryMarshal.GetReference(c[..16]);
        ref int scales = ref MemoryMarshal.GetReference(scale[..16]);
        int shift = qp / 6;
        Vector128<int> r0 = Scale4(ref levels, ref scales, 0, shift);
        Vector128<int> r1 = Scale4(ref levels, ref scales, 4, shift);
        Vector128<int> r2 = Scale4(ref levels, ref scales, 8, shift);
        Vector128<int> r3 = Scale4(ref levels, ref scales, 12, shift);
        if (hasDc)
        {
            r0 = r0.WithElement(0, levels);
        }

        c[..16].Clear();

        // A lone DC value adds the same amount to all sixteen samples.
        if (((r0 & Vector128.Create(0, -1, -1, -1)) | r1 | r2 | r3) == Vector128<int>.Zero)
        {
            AddFlat(d, stride, 4, (r0.ToScalar() + 32) >> 6, max);
            return;
        }

        // Each pass works on columns held as vectors: first the columns of d, which transforms the rows.
        Transpose(ref r0, ref r1, ref r2, ref r3);
        Pass4(ref r0, ref r1, ref r2, ref r3);
        Transpose(ref r0, ref r1, ref r2, ref r3);
        Pass4(ref r0, ref r1, ref r2, ref r3);

        Vector128<int> round = Vector128.Create(32);
        Add4(d, (r0 + round) >> 6, max);
        Add4(d + stride, (r1 + round) >> 6, max);
        Add4(d + (2 * stride), (r2 + round) >> 6, max);
        Add4(d + (3 * stride), (r3 + round) >> 6, max);
    }

    /// <summary>Scaling and the 8x8 transform (clause 8.5.13), added to the prediction.</summary>
    [SkipLocalsInit]
    public static void Add8x8(byte* d, int stride, Span<int> c, ReadOnlySpan<int> scale, int qp, int max = 255)
    {
        ref int levels = ref MemoryMarshal.GetReference(c[..64]);
        ref int scales = ref MemoryMarshal.GetReference(scale[..64]);
        int shift = qp / 6;

        // Row y is rows[2y] (left half) and rows[2y + 1] (right half).
        Vector128<int>* rows = stackalloc Vector128<int>[16];
        Vector128<int> any = default;
        for (int i = 0; i < 16; i++)
        {
            Vector128<int> v = Vector128.LoadUnsafe(ref levels, (nuint)(i * 4)) * Vector128.LoadUnsafe(ref scales, (nuint)(i * 4));
            v = shift >= 6 ? v << (shift - 6) : (v + Vector128.Create(1 << (5 - shift))) >> (6 - shift);
            rows[i] = v;
            any |= i == 0 ? v & Vector128.Create(0, -1, -1, -1) : v;
        }

        c[..64].Clear();
        if (any == Vector128<int>.Zero)
        {
            AddFlat(d, stride, 8, (rows[0].ToScalar() + 32) >> 6, max);
            return;
        }

        // Rows first: transpose so that each vector holds four rows' worth of one column.
        Vector128<int>* columns = stackalloc Vector128<int>[16];
        Transpose8(rows, columns);
        Pass8(columns);
        Pass8(columns + 1);
        Transpose8(columns, rows);
        Pass8(rows);
        Pass8(rows + 1);

        Vector128<int> round = Vector128.Create(32);
        for (int y = 0; y < 8; y++, d += stride)
        {
            Add4(d, (rows[2 * y] + round) >> 6, max);
            Add4(d + (max == 255 ? 4 : 8), (rows[(2 * y) + 1] + round) >> 6, max);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Scale4(ref int levels, ref int scales, int at, int shift)
    {
        Vector128<int> v = Vector128.LoadUnsafe(ref levels, (nuint)at) * Vector128.LoadUnsafe(ref scales, (nuint)at);
        return shift >= 4 ? v << (shift - 4) : (v + Vector128.Create(1 << (3 - shift))) >> (4 - shift);
    }

    /// <summary>Adds <paramref name="value"/> to every sample of a square block of 4 or 8.</summary>
    private static void AddFlat(byte* d, int stride, int size, int value, int max)
    {
        if (max != 255)
        {
            Vector128<int> residual = Vector128.Create(Math.Clamp(value, -max, max));
            for (int y = 0; y < size; y++, d += stride)
            {
                Add4(d, residual, max);
                if (size == 8)
                {
                    Add4(d + 8, residual, max);
                }
            }

            return;
        }

        // Beyond +-255 every sample saturates anyway.
        Vector128<short> add = Vector128.Create((short)Math.Clamp(value, -255, 255));
        Vector128<short> most = Vector128.Create((short)255);
        for (int y = 0; y < size; y++, d += stride)
        {
            Vector128<byte> bytes = size == 8
                ? Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(d)).AsByte()
                : Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(d)).AsByte();
            Vector128<short> sum = Vector128.Min(Vector128.Max(Vector128.WidenLower(bytes).AsInt16() + add, Vector128<short>.Zero), most);
            Vector128<byte> result = Vector128.Narrow(sum.AsUInt16(), sum.AsUInt16());
            if (size == 8)
            {
                Unsafe.WriteUnaligned(d, result.AsUInt64().ToScalar());
            }
            else
            {
                Unsafe.WriteUnaligned(d, result.AsUInt32().ToScalar());
            }
        }
    }

    /// <summary>Adds four residual values to four samples, of 8 bits when <paramref name="max"/> is 255 and of 16 otherwise.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add4(byte* d, Vector128<int> residual, int max)
    {
        Vector128<int> samples = max == 255
            ? Vector128.WidenLower(Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(d)).AsByte())).AsInt32()
            : Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(d)).AsUInt16()).AsInt32();
        Vector128<uint> sum = Vector128.Min(Vector128.Max(samples + residual, Vector128<int>.Zero), Vector128.Create(max)).AsUInt32();
        Vector128<ushort> narrow = Vector128.Narrow(sum, sum);
        if (max == 255)
        {
            Unsafe.WriteUnaligned(d, Vector128.Narrow(narrow, narrow).AsUInt32().ToScalar());
        }
        else
        {
            Unsafe.WriteUnaligned(d, narrow.AsUInt64().ToScalar());
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose(ref Vector128<int> r0, ref Vector128<int> r1, ref Vector128<int> r2, ref Vector128<int> r3)
    {
        Vector128<uint> t0 = Zip.Low32(r0.AsUInt32(), r1.AsUInt32());
        Vector128<uint> t1 = Zip.Low32(r2.AsUInt32(), r3.AsUInt32());
        Vector128<uint> t2 = Zip.High32(r0.AsUInt32(), r1.AsUInt32());
        Vector128<uint> t3 = Zip.High32(r2.AsUInt32(), r3.AsUInt32());
        r0 = Zip.Low64(t0.AsUInt64(), t1.AsUInt64()).AsInt32();
        r1 = Zip.High64(t0.AsUInt64(), t1.AsUInt64()).AsInt32();
        r2 = Zip.Low64(t2.AsUInt64(), t3.AsUInt64()).AsInt32();
        r3 = Zip.High64(t2.AsUInt64(), t3.AsUInt64()).AsInt32();
    }

    /// <summary>Transposes an 8x8 matrix held as eight pairs of half rows, as four 4x4 transposes.</summary>
    private static void Transpose8(Vector128<int>* from, Vector128<int>* to)
    {
        for (int row = 0; row < 2; row++)
        {
            for (int column = 0; column < 2; column++)
            {
                Vector128<int> r0 = from[(8 * row) + column];
                Vector128<int> r1 = from[(8 * row) + 2 + column];
                Vector128<int> r2 = from[(8 * row) + 4 + column];
                Vector128<int> r3 = from[(8 * row) + 6 + column];
                Transpose(ref r0, ref r1, ref r2, ref r3);
                to[(8 * column) + row] = r0;
                to[(8 * column) + 2 + row] = r1;
                to[(8 * column) + 4 + row] = r2;
                to[(8 * column) + 6 + row] = r3;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pass4(ref Vector128<int> d0, ref Vector128<int> d1, ref Vector128<int> d2, ref Vector128<int> d3)
    {
        Vector128<int> e = d0 + d2;
        Vector128<int> f = d0 - d2;
        Vector128<int> g = (d1 >> 1) - d3;
        Vector128<int> h = d1 + (d3 >> 1);
        d0 = e + h;
        d1 = f + g;
        d2 = f - g;
        d3 = e - h;
    }

    /// <summary>The 8 point transform of four lines at once; line i of the input is <c>v[2 * i]</c>.</summary>
    private static void Pass8(Vector128<int>* v)
    {
        Vector128<int> d0 = v[0], d1 = v[2], d2 = v[4], d3 = v[6];
        Vector128<int> d4 = v[8], d5 = v[10], d6 = v[12], d7 = v[14];
        Vector128<int> e0 = d0 + d4;
        Vector128<int> e1 = d5 - d3 - d7 - (d7 >> 1);
        Vector128<int> e2 = d0 - d4;
        Vector128<int> e3 = d1 + d7 - d3 - (d3 >> 1);
        Vector128<int> e4 = (d2 >> 1) - d6;
        Vector128<int> e5 = d7 - d1 + d5 + (d5 >> 1);
        Vector128<int> e6 = d2 + (d6 >> 1);
        Vector128<int> e7 = d3 + d5 + d1 + (d1 >> 1);
        Vector128<int> f0 = e0 + e6;
        Vector128<int> f1 = e1 + (e7 >> 2);
        Vector128<int> f2 = e2 + e4;
        Vector128<int> f3 = e3 + (e5 >> 2);
        Vector128<int> f4 = e2 - e4;
        Vector128<int> f5 = (e3 >> 2) - e5;
        Vector128<int> f6 = e0 - e6;
        Vector128<int> f7 = e7 - (e1 >> 2);
        v[0] = f0 + f7;
        v[2] = f2 + f5;
        v[4] = f4 + f3;
        v[6] = f6 + f1;
        v[8] = f6 - f1;
        v[10] = f4 - f3;
        v[12] = f2 - f5;
        v[14] = f0 - f7;
    }
}
