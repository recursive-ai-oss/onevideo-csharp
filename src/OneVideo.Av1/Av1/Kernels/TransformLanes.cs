using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.Av1.Kernels;

/// <summary>Several 32-bit values that the inverse transforms treat alike, one row or column each. The arithmetic wraps.</summary>
internal interface IAv1TransformLanes<TSelf>
    where TSelf : struct, IAv1TransformLanes<TSelf>
{
    static abstract int Count { get; }

    static abstract TSelf Create(int value);

    static abstract TSelf Load(ref int source);

    static abstract void Store(TSelf value, ref int destination);

    /// <summary>Round2( a * weightA + b * weightB, 12 ).</summary>
    static abstract TSelf Rotate(TSelf a, int weightA, TSelf b, int weightB);

    static abstract TSelf Clamp(TSelf value, TSelf low, TSelf high);

    static abstract TSelf ShiftRight(TSelf value, int count);

    /// <summary>Adds <see cref="Count"/> residuals to as many samples and clips them.</summary>
    static abstract void AddClipped(TSelf residual, ref byte samples);

    static abstract void AddClipped(TSelf residual, ref ushort samples, int max);

    static abstract TSelf operator +(TSelf a, TSelf b);

    static abstract TSelf operator -(TSelf a, TSelf b);

    static abstract TSelf operator *(TSelf a, TSelf b);
}

internal readonly struct Av1TransformLanes128(Vector128<int> value) : IAv1TransformLanes<Av1TransformLanes128>
{
    private readonly Vector128<int> _value = value;

    public static int Count => 4;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes128 Create(int value) => new(Vector128.Create(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes128 Load(ref int source) => new(Vector128.LoadUnsafe(ref source));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Av1TransformLanes128 value, ref int destination) => value._value.StoreUnsafe(ref destination);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes128 Rotate(Av1TransformLanes128 a, int weightA, Av1TransformLanes128 b, int weightB) =>
        new(((a._value * weightA) + (b._value * weightB) + Vector128.Create(1 << 11)) >> 12);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes128 Clamp(Av1TransformLanes128 value, Av1TransformLanes128 low, Av1TransformLanes128 high) =>
        new(Vector128.Min(Vector128.Max(value._value, low._value), high._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes128 ShiftRight(Av1TransformLanes128 value, int count) => new(value._value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddClipped(Av1TransformLanes128 residual, ref byte samples)
    {
        Vector128<byte> bytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref samples)).AsByte();
        Vector128<int> sum = Vector128.WidenLower(Vector128.WidenLower(bytes)).AsInt32() + residual._value;
        sum = Vector128.Min(Vector128.Max(sum, Vector128<int>.Zero), Vector128.Create(255));
        Vector128<ushort> words = Vector128.Narrow(sum.AsUInt32(), sum.AsUInt32());
        Unsafe.WriteUnaligned(ref samples, Vector128.Narrow(words, words).AsUInt32().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddClipped(Av1TransformLanes128 residual, ref ushort samples, int max)
    {
        ref byte at = ref Unsafe.As<ushort, byte>(ref samples);
        Vector128<ushort> held = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref at)).AsUInt16();
        Vector128<int> sum = Vector128.WidenLower(held).AsInt32() + residual._value;
        sum = Vector128.Min(Vector128.Max(sum, Vector128<int>.Zero), Vector128.Create(max));
        Unsafe.WriteUnaligned(ref at, Vector128.Narrow(sum.AsUInt32(), sum.AsUInt32()).AsUInt64().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes128 operator +(Av1TransformLanes128 a, Av1TransformLanes128 b) => new(a._value + b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes128 operator -(Av1TransformLanes128 a, Av1TransformLanes128 b) => new(a._value - b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes128 operator *(Av1TransformLanes128 a, Av1TransformLanes128 b) => new(a._value * b._value);
}

internal readonly struct Av1TransformLanes256(Vector256<int> value) : IAv1TransformLanes<Av1TransformLanes256>
{
    private readonly Vector256<int> _value = value;

    public static int Count => 8;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes256 Create(int value) => new(Vector256.Create(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes256 Load(ref int source) => new(Vector256.LoadUnsafe(ref source));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Av1TransformLanes256 value, ref int destination) => value._value.StoreUnsafe(ref destination);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes256 Rotate(Av1TransformLanes256 a, int weightA, Av1TransformLanes256 b, int weightB) =>
        new(((a._value * weightA) + (b._value * weightB) + Vector256.Create(1 << 11)) >> 12);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes256 Clamp(Av1TransformLanes256 value, Av1TransformLanes256 low, Av1TransformLanes256 high) =>
        new(Vector256.Min(Vector256.Max(value._value, low._value), high._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes256 ShiftRight(Av1TransformLanes256 value, int count) => new(value._value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddClipped(Av1TransformLanes256 residual, ref byte samples)
    {
        Vector128<byte> bytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref samples)).AsByte();
        Vector128<ushort> words = Vector128.WidenLower(bytes);
        Vector256<int> sum = Vector256.Create(Vector128.WidenLower(words), Vector128.WidenUpper(words)).AsInt32() + residual._value;
        sum = Vector256.Min(Vector256.Max(sum, Vector256<int>.Zero), Vector256.Create(255));
        Vector128<ushort> narrowed = Vector128.Narrow(sum.GetLower().AsUInt32(), sum.GetUpper().AsUInt32());
        Unsafe.WriteUnaligned(ref samples, Vector128.Narrow(narrowed, narrowed).AsUInt64().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddClipped(Av1TransformLanes256 residual, ref ushort samples, int max)
    {
        Vector128<ushort> held = Vector128.LoadUnsafe(ref samples);
        Vector256<int> sum = Vector256.Create(Vector128.WidenLower(held), Vector128.WidenUpper(held)).AsInt32() + residual._value;
        sum = Vector256.Min(Vector256.Max(sum, Vector256<int>.Zero), Vector256.Create(max));
        Vector128.Narrow(sum.GetLower().AsUInt32(), sum.GetUpper().AsUInt32()).StoreUnsafe(ref samples);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes256 operator +(Av1TransformLanes256 a, Av1TransformLanes256 b) => new(a._value + b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes256 operator -(Av1TransformLanes256 a, Av1TransformLanes256 b) => new(a._value - b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes256 operator *(Av1TransformLanes256 a, Av1TransformLanes256 b) => new(a._value * b._value);
}

internal readonly struct Av1TransformLanes512(Vector512<int> value) : IAv1TransformLanes<Av1TransformLanes512>
{
    private readonly Vector512<int> _value = value;

    public static int Count => 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes512 Create(int value) => new(Vector512.Create(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes512 Load(ref int source) => new(Vector512.LoadUnsafe(ref source));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Av1TransformLanes512 value, ref int destination) => value._value.StoreUnsafe(ref destination);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes512 Rotate(Av1TransformLanes512 a, int weightA, Av1TransformLanes512 b, int weightB) =>
        new(((a._value * weightA) + (b._value * weightB) + Vector512.Create(1 << 11)) >> 12);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes512 Clamp(Av1TransformLanes512 value, Av1TransformLanes512 low, Av1TransformLanes512 high) =>
        new(Vector512.Min(Vector512.Max(value._value, low._value), high._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes512 ShiftRight(Av1TransformLanes512 value, int count) => new(value._value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddClipped(Av1TransformLanes512 residual, ref byte samples)
    {
        Vector128<byte> bytes = Vector128.LoadUnsafe(ref samples);
        Vector256<ushort> words = Vector256.Create(Vector128.WidenLower(bytes), Vector128.WidenUpper(bytes));
        Vector512<int> sum = Vector512.Create(Vector256.WidenLower(words), Vector256.WidenUpper(words)).AsInt32() + residual._value;
        sum = Vector512.Min(Vector512.Max(sum, Vector512<int>.Zero), Vector512.Create(255));
        Vector256<ushort> narrowed = Vector256.Narrow(sum.GetLower().AsUInt32(), sum.GetUpper().AsUInt32());
        Vector128.Narrow(narrowed.GetLower(), narrowed.GetUpper()).StoreUnsafe(ref samples);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddClipped(Av1TransformLanes512 residual, ref ushort samples, int max)
    {
        Vector256<ushort> held = Vector256.LoadUnsafe(ref samples);
        Vector512<int> sum = Vector512.Create(Vector256.WidenLower(held), Vector256.WidenUpper(held)).AsInt32() + residual._value;
        sum = Vector512.Min(Vector512.Max(sum, Vector512<int>.Zero), Vector512.Create(max));
        Vector256.Narrow(sum.GetLower().AsUInt32(), sum.GetUpper().AsUInt32()).StoreUnsafe(ref samples);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes512 operator +(Av1TransformLanes512 a, Av1TransformLanes512 b) => new(a._value + b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes512 operator -(Av1TransformLanes512 a, Av1TransformLanes512 b) => new(a._value - b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1TransformLanes512 operator *(Av1TransformLanes512 a, Av1TransformLanes512 b) => new(a._value * b._value);
}
