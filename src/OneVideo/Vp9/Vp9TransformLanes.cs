using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>Several 32-bit values that the inverse transforms treat alike, one row or column each. The arithmetic wraps.</summary>
internal interface ITransformLanes<TSelf>
    where TSelf : struct, ITransformLanes<TSelf>
{
    static abstract int Count { get; }

    static abstract TSelf Create(int value);

    static abstract TSelf Load(ref int source);

    static abstract void Store(TSelf value, ref int destination);

    /// <summary>Round2( value, 14 ).</summary>
    static abstract TSelf Round14(TSelf value);

    /// <summary>Adds Round2( residual, shift ) to <see cref="Count"/> samples and clips them to 8 bits.</summary>
    static abstract void AddClipped(TSelf residual, int shift, ref byte samples);

    /// <summary>The same for 16-bit samples of at most <paramref name="max"/>.</summary>
    static abstract void AddClipped16(TSelf residual, int shift, int max, ref byte samples);

    static abstract TSelf operator +(TSelf a, TSelf b);

    static abstract TSelf operator -(TSelf a, TSelf b);

    static abstract TSelf operator *(TSelf a, TSelf b);
}

internal readonly struct TransformLanes4(Vector128<int> value) : ITransformLanes<TransformLanes4>
{
    private readonly Vector128<int> _value = value;

    public static int Count => 4;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes4 Create(int value) => new(Vector128.Create(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes4 Load(ref int source) => new(Vector128.LoadUnsafe(ref source));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(TransformLanes4 value, ref int destination) => value._value.StoreUnsafe(ref destination);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes4 Round14(TransformLanes4 value) => new((value._value + Vector128.Create(1 << 13)) >> 14);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddClipped(TransformLanes4 residual, int shift, ref byte samples)
    {
        Vector128<int> add = (residual._value + Vector128.Create(1 << (shift - 1))) >> shift;
        Vector128<byte> bytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref samples)).AsByte();
        Vector128<int> sum = Vector128.WidenLower(Vector128.WidenLower(bytes)).AsInt32() + add;
        sum = Vector128.Min(Vector128.Max(sum, Vector128<int>.Zero), Vector128.Create(255));
        Vector128<ushort> words = Vector128.Narrow(sum.AsUInt32(), sum.AsUInt32());
        Unsafe.WriteUnaligned(ref samples, Vector128.Narrow(words, words).AsUInt32().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddClipped16(TransformLanes4 residual, int shift, int max, ref byte samples)
    {
        Vector128<int> add = (residual._value + Vector128.Create(1 << (shift - 1))) >> shift;
        Vector128<ushort> words = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref samples)).AsUInt16();
        Vector128<int> sum = Vector128.WidenLower(words).AsInt32() + add;
        sum = Vector128.Min(Vector128.Max(sum, Vector128<int>.Zero), Vector128.Create(max));
        Unsafe.WriteUnaligned(ref samples, Vector128.Narrow(sum.AsUInt32(), sum.AsUInt32()).AsUInt64().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes4 operator +(TransformLanes4 a, TransformLanes4 b) => new(a._value + b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes4 operator -(TransformLanes4 a, TransformLanes4 b) => new(a._value - b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes4 operator *(TransformLanes4 a, TransformLanes4 b) => new(a._value * b._value);
}

internal readonly struct TransformLanes8(Vector256<int> value) : ITransformLanes<TransformLanes8>
{
    private readonly Vector256<int> _value = value;

    public static int Count => 8;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes8 Create(int value) => new(Vector256.Create(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes8 Load(ref int source) => new(Vector256.LoadUnsafe(ref source));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(TransformLanes8 value, ref int destination) => value._value.StoreUnsafe(ref destination);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes8 Round14(TransformLanes8 value) => new((value._value + Vector256.Create(1 << 13)) >> 14);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddClipped(TransformLanes8 residual, int shift, ref byte samples)
    {
        Vector256<int> add = (residual._value + Vector256.Create(1 << (shift - 1))) >> shift;
        Vector128<byte> bytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref samples)).AsByte();
        Vector256<int> held = Avx2.IsSupported
            ? Avx2.ConvertToVector256Int32(bytes)
            : Vector256.Create(
                Vector128.WidenLower(Vector128.WidenLower(bytes)).AsInt32(),
                Vector128.WidenUpper(Vector128.WidenLower(bytes)).AsInt32());
        Vector256<int> sum = Vector256.Min(Vector256.Max(held + add, Vector256<int>.Zero), Vector256.Create(255));
        Vector128<ushort> words = Vector128.Narrow(sum.GetLower().AsUInt32(), sum.GetUpper().AsUInt32());
        Unsafe.WriteUnaligned(ref samples, Vector128.Narrow(words, words).AsUInt64().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddClipped16(TransformLanes8 residual, int shift, int max, ref byte samples)
    {
        Vector256<int> add = (residual._value + Vector256.Create(1 << (shift - 1))) >> shift;
        Vector128<ushort> words = Vector128.LoadUnsafe(ref samples).AsUInt16();
        Vector256<int> held = Vector256.Create(Vector128.WidenLower(words), Vector128.WidenUpper(words)).AsInt32();
        Vector256<int> sum = Vector256.Min(Vector256.Max(held + add, Vector256<int>.Zero), Vector256.Create(max));
        Vector128.Narrow(sum.GetLower().AsUInt32(), sum.GetUpper().AsUInt32()).AsByte().StoreUnsafe(ref samples);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes8 operator +(TransformLanes8 a, TransformLanes8 b) => new(a._value + b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes8 operator -(TransformLanes8 a, TransformLanes8 b) => new(a._value - b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes8 operator *(TransformLanes8 a, TransformLanes8 b) => new(a._value * b._value);
}

internal readonly struct TransformLanes16(Vector512<int> value) : ITransformLanes<TransformLanes16>
{
    private readonly Vector512<int> _value = value;

    public static int Count => 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes16 Create(int value) => new(Vector512.Create(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes16 Load(ref int source) => new(Vector512.LoadUnsafe(ref source));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(TransformLanes16 value, ref int destination) => value._value.StoreUnsafe(ref destination);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes16 Round14(TransformLanes16 value) => new((value._value + Vector512.Create(1 << 13)) >> 14);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddClipped(TransformLanes16 residual, int shift, ref byte samples)
    {
        Vector512<int> add = (residual._value + Vector512.Create(1 << (shift - 1))) >> shift;
        Vector128<byte> bytes = Vector128.LoadUnsafe(ref samples);
        Vector512<int> held = Avx512F.IsSupported
            ? Avx512F.ConvertToVector512Int32(bytes)
            : Vector512.Create(
                Vector256.Create(
                    Vector128.WidenLower(Vector128.WidenLower(bytes)).AsInt32(),
                    Vector128.WidenUpper(Vector128.WidenLower(bytes)).AsInt32()),
                Vector256.Create(
                    Vector128.WidenLower(Vector128.WidenUpper(bytes)).AsInt32(),
                    Vector128.WidenUpper(Vector128.WidenUpper(bytes)).AsInt32()));
        Vector512<int> sum = Vector512.Min(Vector512.Max(held + add, Vector512<int>.Zero), Vector512.Create(255));
        Vector256<ushort> words = Vector256.Narrow(sum.GetLower().AsUInt32(), sum.GetUpper().AsUInt32());
        Vector128.Narrow(words.GetLower(), words.GetUpper()).StoreUnsafe(ref samples);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddClipped16(TransformLanes16 residual, int shift, int max, ref byte samples)
    {
        Vector512<int> add = (residual._value + Vector512.Create(1 << (shift - 1))) >> shift;
        Vector256<ushort> words = Vector256.LoadUnsafe(ref samples).AsUInt16();
        Vector512<int> held = Vector512.Create(Vector256.WidenLower(words), Vector256.WidenUpper(words)).AsInt32();
        Vector512<int> sum = Vector512.Min(Vector512.Max(held + add, Vector512<int>.Zero), Vector512.Create(max));
        Vector256.Narrow(sum.GetLower().AsUInt32(), sum.GetUpper().AsUInt32()).AsByte().StoreUnsafe(ref samples);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes16 operator +(TransformLanes16 a, TransformLanes16 b) => new(a._value + b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes16 operator -(TransformLanes16 a, TransformLanes16 b) => new(a._value - b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TransformLanes16 operator *(TransformLanes16 a, TransformLanes16 b) => new(a._value * b._value);
}

internal static class Vp9Transpose
{
    /// <summary>
    /// Writes the transpose of the first <paramref name="rows"/> rows of a square block, as far as its first
    /// <paramref name="columns"/> columns, into another. Both counts are multiples of 4.
    /// </summary>
    public static void Transpose(ReadOnlySpan<int> source, Span<int> destination, int size, int rows, int columns)
    {
        ref int from = ref MemoryMarshal.GetReference(source[..(size * rows)]);
        ref int to = ref MemoryMarshal.GetReference(destination[..(size * size)]);
        for (int row = 0; row < rows; row += 4)
        {
            for (int column = 0; column < columns; column += 4)
            {
                ref int block = ref Unsafe.Add(ref from, (row * size) + column);
                Vector128<int> a = Vector128.LoadUnsafe(ref block);
                Vector128<int> b = Vector128.LoadUnsafe(ref block, (nuint)size);
                Vector128<int> c = Vector128.LoadUnsafe(ref block, (nuint)(2 * size));
                Vector128<int> d = Vector128.LoadUnsafe(ref block, (nuint)(3 * size));
                Transpose4(ref a, ref b, ref c, ref d);
                ref int into = ref Unsafe.Add(ref to, (column * size) + row);
                a.StoreUnsafe(ref into);
                b.StoreUnsafe(ref into, (nuint)size);
                c.StoreUnsafe(ref into, (nuint)(2 * size));
                d.StoreUnsafe(ref into, (nuint)(3 * size));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4(ref Vector128<int> a, ref Vector128<int> b, ref Vector128<int> c, ref Vector128<int> d)
    {
        if (Sse2.IsSupported)
        {
            Vector128<long> ab = Sse2.UnpackLow(a, b).AsInt64();
            Vector128<long> cd = Sse2.UnpackLow(c, d).AsInt64();
            Vector128<long> abHigh = Sse2.UnpackHigh(a, b).AsInt64();
            Vector128<long> cdHigh = Sse2.UnpackHigh(c, d).AsInt64();
            a = Sse2.UnpackLow(ab, cd).AsInt32();
            b = Sse2.UnpackHigh(ab, cd).AsInt32();
            c = Sse2.UnpackLow(abHigh, cdHigh).AsInt32();
            d = Sse2.UnpackHigh(abHigh, cdHigh).AsInt32();
        }
        else if (AdvSimd.Arm64.IsSupported)
        {
            Vector128<long> ab = AdvSimd.Arm64.ZipLow(a, b).AsInt64();
            Vector128<long> cd = AdvSimd.Arm64.ZipLow(c, d).AsInt64();
            Vector128<long> abHigh = AdvSimd.Arm64.ZipHigh(a, b).AsInt64();
            Vector128<long> cdHigh = AdvSimd.Arm64.ZipHigh(c, d).AsInt64();
            a = AdvSimd.Arm64.ZipLow(ab, cd).AsInt32();
            b = AdvSimd.Arm64.ZipHigh(ab, cd).AsInt32();
            c = AdvSimd.Arm64.ZipLow(abHigh, cdHigh).AsInt32();
            d = AdvSimd.Arm64.ZipHigh(abHigh, cdHigh).AsInt32();
        }
        else
        {
            Vector128<int> w = a, x = b, y = c, z = d;
            a = Vector128.Create(w[0], x[0], y[0], z[0]);
            b = Vector128.Create(w[1], x[1], y[1], z[1]);
            c = Vector128.Create(w[2], x[2], y[2], z[2]);
            d = Vector128.Create(w[3], x[3], y[3], z[3]);
        }
    }
}
