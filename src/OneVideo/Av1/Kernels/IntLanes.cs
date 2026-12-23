using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.Av1.Kernels;

/// <summary>A vector of <see cref="Count"/> 32-bit lanes, for kernels over the 32-bit edges of intra prediction.</summary>
internal interface IAv1IntLanes<TSelf>
    where TSelf : struct, IAv1IntLanes<TSelf>
{
    static abstract int Count { get; }

    static abstract TSelf Load(ref int source);

    static abstract TSelf Create(int value);

    static abstract TSelf Add(TSelf a, TSelf b);

    static abstract TSelf Subtract(TSelf a, TSelf b);

    static abstract TSelf Multiply(TSelf a, TSelf b);

    static abstract TSelf ShiftRight(TSelf value, int count);

    static abstract TSelf Min(TSelf a, TSelf b);

    static abstract TSelf Max(TSelf a, TSelf b);

    static abstract TSelf Abs(TSelf value);

    /// <summary>first where a &lt;= b, else second.</summary>
    static abstract TSelf SelectLessOrEqual(TSelf a, TSelf b, TSelf first, TSelf second);

    /// <summary>Stores the lanes, which are within the pixel type's range, as <see cref="Count"/> pixels.</summary>
    static abstract void Store<TPixel>(TSelf value, ref TPixel destination)
        where TPixel : unmanaged;
}

internal readonly struct Av1IntLanes128(Vector128<int> value) : IAv1IntLanes<Av1IntLanes128>
{
    private readonly Vector128<int> _value = value;

    public static int Count => 4;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes128 Load(ref int source) => new(Vector128.LoadUnsafe(ref source));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes128 Create(int value) => new(Vector128.Create(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes128 Add(Av1IntLanes128 a, Av1IntLanes128 b) => new(a._value + b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes128 Subtract(Av1IntLanes128 a, Av1IntLanes128 b) => new(a._value - b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes128 Multiply(Av1IntLanes128 a, Av1IntLanes128 b) => new(a._value * b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes128 ShiftRight(Av1IntLanes128 value, int count) => new(value._value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes128 Min(Av1IntLanes128 a, Av1IntLanes128 b) => new(Vector128.Min(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes128 Max(Av1IntLanes128 a, Av1IntLanes128 b) => new(Vector128.Max(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes128 Abs(Av1IntLanes128 value) => new(Vector128.Abs(value._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes128 SelectLessOrEqual(Av1IntLanes128 a, Av1IntLanes128 b, Av1IntLanes128 first, Av1IntLanes128 second) =>
        new(Vector128.ConditionalSelect(Vector128.LessThanOrEqual(a._value, b._value), first._value, second._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store<TPixel>(Av1IntLanes128 value, ref TPixel destination)
        where TPixel : unmanaged
    {
        Vector128<ushort> words = Vector128.Narrow(value._value.AsUInt32(), value._value.AsUInt32());
        ref byte d = ref Unsafe.As<TPixel, byte>(ref destination);
        if (Unsafe.SizeOf<TPixel>() == 1)
        {
            Unsafe.WriteUnaligned(ref d, Vector128.Narrow(words, words).AsUInt32().ToScalar());
        }
        else
        {
            Unsafe.WriteUnaligned(ref d, words.AsUInt64().ToScalar());
        }
    }
}

internal readonly struct Av1IntLanes256(Vector256<int> value) : IAv1IntLanes<Av1IntLanes256>
{
    private readonly Vector256<int> _value = value;

    public static int Count => 8;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes256 Load(ref int source) => new(Vector256.LoadUnsafe(ref source));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes256 Create(int value) => new(Vector256.Create(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes256 Add(Av1IntLanes256 a, Av1IntLanes256 b) => new(a._value + b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes256 Subtract(Av1IntLanes256 a, Av1IntLanes256 b) => new(a._value - b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes256 Multiply(Av1IntLanes256 a, Av1IntLanes256 b) => new(a._value * b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes256 ShiftRight(Av1IntLanes256 value, int count) => new(value._value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes256 Min(Av1IntLanes256 a, Av1IntLanes256 b) => new(Vector256.Min(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes256 Max(Av1IntLanes256 a, Av1IntLanes256 b) => new(Vector256.Max(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes256 Abs(Av1IntLanes256 value) => new(Vector256.Abs(value._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes256 SelectLessOrEqual(Av1IntLanes256 a, Av1IntLanes256 b, Av1IntLanes256 first, Av1IntLanes256 second) =>
        new(Vector256.ConditionalSelect(Vector256.LessThanOrEqual(a._value, b._value), first._value, second._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store<TPixel>(Av1IntLanes256 value, ref TPixel destination)
        where TPixel : unmanaged
    {
        Vector128<ushort> words = Vector128.Narrow(value._value.GetLower().AsUInt32(), value._value.GetUpper().AsUInt32());
        ref byte d = ref Unsafe.As<TPixel, byte>(ref destination);
        if (Unsafe.SizeOf<TPixel>() == 1)
        {
            Unsafe.WriteUnaligned(ref d, Vector128.Narrow(words, words).AsUInt64().ToScalar());
        }
        else
        {
            words.AsByte().StoreUnsafe(ref d);
        }
    }
}

internal readonly struct Av1IntLanes512(Vector512<int> value) : IAv1IntLanes<Av1IntLanes512>
{
    private readonly Vector512<int> _value = value;

    public static int Count => 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes512 Load(ref int source) => new(Vector512.LoadUnsafe(ref source));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes512 Create(int value) => new(Vector512.Create(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes512 Add(Av1IntLanes512 a, Av1IntLanes512 b) => new(a._value + b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes512 Subtract(Av1IntLanes512 a, Av1IntLanes512 b) => new(a._value - b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes512 Multiply(Av1IntLanes512 a, Av1IntLanes512 b) => new(a._value * b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes512 ShiftRight(Av1IntLanes512 value, int count) => new(value._value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes512 Min(Av1IntLanes512 a, Av1IntLanes512 b) => new(Vector512.Min(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes512 Max(Av1IntLanes512 a, Av1IntLanes512 b) => new(Vector512.Max(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes512 Abs(Av1IntLanes512 value) => new(Vector512.Abs(value._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1IntLanes512 SelectLessOrEqual(Av1IntLanes512 a, Av1IntLanes512 b, Av1IntLanes512 first, Av1IntLanes512 second) =>
        new(Vector512.ConditionalSelect(Vector512.LessThanOrEqual(a._value, b._value), first._value, second._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store<TPixel>(Av1IntLanes512 value, ref TPixel destination)
        where TPixel : unmanaged
    {
        Vector256<ushort> words = Vector256.Narrow(value._value.GetLower().AsUInt32(), value._value.GetUpper().AsUInt32());
        ref byte d = ref Unsafe.As<TPixel, byte>(ref destination);
        if (Unsafe.SizeOf<TPixel>() == 1)
        {
            Vector128.Narrow(words.GetLower(), words.GetUpper()).StoreUnsafe(ref d);
        }
        else
        {
            words.AsByte().StoreUnsafe(ref d);
        }
    }
}
