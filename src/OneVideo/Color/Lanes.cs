using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace RecursiveAI.OneVideo;

/// <summary>
/// A vector of 32-bit lanes of one width, so that each kernel is written once. The float operations treat the lanes as
/// single-precision bit patterns.
/// </summary>
internal unsafe interface ILanes<TSelf>
    where TSelf : unmanaged, ILanes<TSelf>
{
    static abstract int Count { get; }

    static abstract TSelf Create(int value);

    /// <summary>Widens <see cref="Count"/> bytes.</summary>
    static abstract TSelf Load8(byte* source);

    /// <summary>Widens <see cref="Count"/> 16-bit values.</summary>
    static abstract TSelf Load16(ushort* source);

    static abstract void Store(TSelf value, void* destination);

    static abstract TSelf operator +(TSelf a, TSelf b);

    static abstract TSelf operator -(TSelf a, TSelf b);

    static abstract TSelf operator *(TSelf a, TSelf b);

    static abstract TSelf operator &(TSelf a, TSelf b);

    static abstract TSelf operator |(TSelf a, TSelf b);

    static abstract TSelf operator <<(TSelf a, int count);

    static abstract TSelf operator >>(TSelf a, int count);

    static abstract TSelf Min(TSelf a, TSelf b);

    static abstract TSelf Max(TSelf a, TSelf b);

    static abstract TSelf AddFloat(TSelf a, TSelf b);

    static abstract TSelf SubtractFloat(TSelf a, TSelf b);

    static abstract TSelf MultiplyFloat(TSelf a, TSelf b);

    static abstract TSelf DivideFloat(TSelf a, TSelf b);

    static abstract TSelf MinFloat(TSelf a, TSelf b);

    static abstract TSelf MaxFloat(TSelf a, TSelf b);

    /// <summary>Per lane, <paramref name="ifNegative"/> where <paramref name="value"/> is below zero as a float.</summary>
    static abstract TSelf SelectNegative(TSelf value, TSelf ifNegative, TSelf otherwise);

    /// <summary>table[index] per lane; the caller keeps every index inside the table.</summary>
    static abstract TSelf Gather(int* table, TSelf index);
}

internal readonly unsafe struct Lanes128(Vector128<int> value) : ILanes<Lanes128>
{
    private readonly Vector128<int> _v = value;

    public static int Count => 4;

    public static Lanes128 Create(int value) => new(Vector128.Create(value));

    public static Lanes128 Load8(byte* source)
        => new(Vector128.WidenLower(Vector128.WidenLower(
            Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(source)).AsByte())).AsInt32());

    public static Lanes128 Load16(ushort* source)
        => new(Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(source)).AsUInt16()).AsInt32());

    public static void Store(Lanes128 value, void* destination) => value._v.Store((int*)destination);

    internal Vector128<int> Vector => _v;

    public static Lanes128 operator +(Lanes128 a, Lanes128 b) => new(a._v + b._v);

    public static Lanes128 operator -(Lanes128 a, Lanes128 b) => new(a._v - b._v);

    public static Lanes128 operator *(Lanes128 a, Lanes128 b) => new(a._v * b._v);

    public static Lanes128 operator &(Lanes128 a, Lanes128 b) => new(a._v & b._v);

    public static Lanes128 operator |(Lanes128 a, Lanes128 b) => new(a._v | b._v);

    public static Lanes128 operator <<(Lanes128 a, int count) => new(a._v << count);

    public static Lanes128 operator >>(Lanes128 a, int count) => new(a._v >> count);

    public static Lanes128 Min(Lanes128 a, Lanes128 b) => new(Vector128.Min(a._v, b._v));

    public static Lanes128 Max(Lanes128 a, Lanes128 b) => new(Vector128.Max(a._v, b._v));

    public static Lanes128 AddFloat(Lanes128 a, Lanes128 b) => new((a._v.AsSingle() + b._v.AsSingle()).AsInt32());

    public static Lanes128 SubtractFloat(Lanes128 a, Lanes128 b) => new((a._v.AsSingle() - b._v.AsSingle()).AsInt32());

    public static Lanes128 MultiplyFloat(Lanes128 a, Lanes128 b) => new((a._v.AsSingle() * b._v.AsSingle()).AsInt32());

    public static Lanes128 DivideFloat(Lanes128 a, Lanes128 b) => new((a._v.AsSingle() / b._v.AsSingle()).AsInt32());

    public static Lanes128 MinFloat(Lanes128 a, Lanes128 b) => new(Vector128.Min(a._v.AsSingle(), b._v.AsSingle()).AsInt32());

    public static Lanes128 MaxFloat(Lanes128 a, Lanes128 b) => new(Vector128.Max(a._v.AsSingle(), b._v.AsSingle()).AsInt32());

    public static Lanes128 SelectNegative(Lanes128 value, Lanes128 ifNegative, Lanes128 otherwise)
        => new(Vector128.ConditionalSelect(
            Vector128.LessThan(value._v.AsSingle(), Vector128<float>.Zero).AsInt32(), ifNegative._v, otherwise._v));

    public static Lanes128 Gather(int* table, Lanes128 index)
        => new(Vector128.Create(
            table[index._v.GetElement(0)],
            table[index._v.GetElement(1)],
            table[index._v.GetElement(2)],
            table[index._v.GetElement(3)]));
}

internal readonly unsafe struct Lanes256(Vector256<int> value) : ILanes<Lanes256>
{
    private readonly Vector256<int> _v = value;

    public static int Count => 8;

    public static Lanes256 Create(int value) => new(Vector256.Create(value));

    public static Lanes256 Load8(byte* source)
        => new(Avx2.IsSupported
            ? Avx2.ConvertToVector256Int32(source)
            : Vector256.Create(Lanes128.Load8(source).Vector, Lanes128.Load8(source + 4).Vector));

    public static Lanes256 Load16(ushort* source)
        => new(Avx2.IsSupported
            ? Avx2.ConvertToVector256Int32(source)
            : Vector256.Create(Lanes128.Load16(source).Vector, Lanes128.Load16(source + 4).Vector));

    public static void Store(Lanes256 value, void* destination) => value._v.Store((int*)destination);

    public static Lanes256 operator +(Lanes256 a, Lanes256 b) => new(a._v + b._v);

    public static Lanes256 operator -(Lanes256 a, Lanes256 b) => new(a._v - b._v);

    public static Lanes256 operator *(Lanes256 a, Lanes256 b) => new(a._v * b._v);

    public static Lanes256 operator &(Lanes256 a, Lanes256 b) => new(a._v & b._v);

    public static Lanes256 operator |(Lanes256 a, Lanes256 b) => new(a._v | b._v);

    public static Lanes256 operator <<(Lanes256 a, int count) => new(a._v << count);

    public static Lanes256 operator >>(Lanes256 a, int count) => new(a._v >> count);

    public static Lanes256 Min(Lanes256 a, Lanes256 b) => new(Vector256.Min(a._v, b._v));

    public static Lanes256 Max(Lanes256 a, Lanes256 b) => new(Vector256.Max(a._v, b._v));

    public static Lanes256 AddFloat(Lanes256 a, Lanes256 b) => new((a._v.AsSingle() + b._v.AsSingle()).AsInt32());

    public static Lanes256 SubtractFloat(Lanes256 a, Lanes256 b) => new((a._v.AsSingle() - b._v.AsSingle()).AsInt32());

    public static Lanes256 MultiplyFloat(Lanes256 a, Lanes256 b) => new((a._v.AsSingle() * b._v.AsSingle()).AsInt32());

    public static Lanes256 DivideFloat(Lanes256 a, Lanes256 b) => new((a._v.AsSingle() / b._v.AsSingle()).AsInt32());

    public static Lanes256 MinFloat(Lanes256 a, Lanes256 b) => new(Vector256.Min(a._v.AsSingle(), b._v.AsSingle()).AsInt32());

    public static Lanes256 MaxFloat(Lanes256 a, Lanes256 b) => new(Vector256.Max(a._v.AsSingle(), b._v.AsSingle()).AsInt32());

    public static Lanes256 SelectNegative(Lanes256 value, Lanes256 ifNegative, Lanes256 otherwise)
        => new(Vector256.ConditionalSelect(
            Vector256.LessThan(value._v.AsSingle(), Vector256<float>.Zero).AsInt32(), ifNegative._v, otherwise._v));

    public static Lanes256 Gather(int* table, Lanes256 index)
        => new(Avx2.IsSupported
            ? Avx2.GatherVector256(table, index._v, 4)
            : Vector256.Create(
                Lanes128.Gather(table, new Lanes128(index._v.GetLower())).Vector,
                Lanes128.Gather(table, new Lanes128(index._v.GetUpper())).Vector));

    internal Vector256<int> Vector => _v;
}

internal readonly unsafe struct Lanes512(Vector512<int> value) : ILanes<Lanes512>
{
    private readonly Vector512<int> _v = value;

    public static int Count => 16;

    public static Lanes512 Create(int value) => new(Vector512.Create(value));

    public static Lanes512 Load8(byte* source)
        => new(Avx512F.IsSupported
            ? Avx512F.ConvertToVector512Int32(Sse2.LoadVector128(source))
            : Vector512.Create(Lanes256.Load8(source).Vector, Lanes256.Load8(source + 8).Vector));

    public static Lanes512 Load16(ushort* source)
        => new(Avx512F.IsSupported
            ? Avx512F.ConvertToVector512Int32(Avx.LoadVector256(source))
            : Vector512.Create(Lanes256.Load16(source).Vector, Lanes256.Load16(source + 8).Vector));

    public static void Store(Lanes512 value, void* destination) => value._v.Store((int*)destination);

    public static Lanes512 operator +(Lanes512 a, Lanes512 b) => new(a._v + b._v);

    public static Lanes512 operator -(Lanes512 a, Lanes512 b) => new(a._v - b._v);

    public static Lanes512 operator *(Lanes512 a, Lanes512 b) => new(a._v * b._v);

    public static Lanes512 operator &(Lanes512 a, Lanes512 b) => new(a._v & b._v);

    public static Lanes512 operator |(Lanes512 a, Lanes512 b) => new(a._v | b._v);

    public static Lanes512 operator <<(Lanes512 a, int count) => new(a._v << count);

    public static Lanes512 operator >>(Lanes512 a, int count) => new(a._v >> count);

    public static Lanes512 Min(Lanes512 a, Lanes512 b) => new(Vector512.Min(a._v, b._v));

    public static Lanes512 Max(Lanes512 a, Lanes512 b) => new(Vector512.Max(a._v, b._v));

    public static Lanes512 AddFloat(Lanes512 a, Lanes512 b) => new((a._v.AsSingle() + b._v.AsSingle()).AsInt32());

    public static Lanes512 SubtractFloat(Lanes512 a, Lanes512 b) => new((a._v.AsSingle() - b._v.AsSingle()).AsInt32());

    public static Lanes512 MultiplyFloat(Lanes512 a, Lanes512 b) => new((a._v.AsSingle() * b._v.AsSingle()).AsInt32());

    public static Lanes512 DivideFloat(Lanes512 a, Lanes512 b) => new((a._v.AsSingle() / b._v.AsSingle()).AsInt32());

    public static Lanes512 MinFloat(Lanes512 a, Lanes512 b) => new(Vector512.Min(a._v.AsSingle(), b._v.AsSingle()).AsInt32());

    public static Lanes512 MaxFloat(Lanes512 a, Lanes512 b) => new(Vector512.Max(a._v.AsSingle(), b._v.AsSingle()).AsInt32());

    public static Lanes512 SelectNegative(Lanes512 value, Lanes512 ifNegative, Lanes512 otherwise)
        => new(Vector512.ConditionalSelect(
            Vector512.LessThan(value._v.AsSingle(), Vector512<float>.Zero).AsInt32(), ifNegative._v, otherwise._v));

    public static Lanes512 Gather(int* table, Lanes512 index)
        => new(Vector512.Create(
            Lanes256.Gather(table, new Lanes256(index._v.GetLower())).Vector,
            Lanes256.Gather(table, new Lanes256(index._v.GetUpper())).Vector));
}
