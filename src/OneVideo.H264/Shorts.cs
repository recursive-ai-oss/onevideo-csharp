using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace RecursiveAI.OneVideo.H264;

/// <summary>A vector of 16-bit lanes of one width, so that each sample kernel is written once.</summary>
internal unsafe interface IShorts<TSelf>
    where TSelf : struct, IShorts<TSelf>
{
    static abstract int Count { get; }

    static abstract TSelf Create(int value);

    /// <summary>Widens exactly <see cref="Count"/> bytes.</summary>
    static abstract TSelf Load(byte* source);

    /// <summary>Loads exactly <see cref="Count"/> 16-bit values.</summary>
    static abstract TSelf Load(short* source);

    /// <summary>Stores <see cref="Count"/> bytes; every lane must already be within 0 to 255.</summary>
    static abstract void Store(TSelf value, byte* destination);

    static abstract void Store(TSelf value, short* destination);

    static abstract TSelf operator +(TSelf a, TSelf b);

    static abstract TSelf operator -(TSelf a, TSelf b);

    static abstract TSelf operator *(TSelf a, TSelf b);

    static abstract TSelf operator &(TSelf a, TSelf b);

    static abstract TSelf operator <<(TSelf a, int count);

    /// <summary>Arithmetic shift.</summary>
    static abstract TSelf operator >>(TSelf a, int count);

    /// <summary>Logical shift, for sums read as unsigned.</summary>
    static abstract TSelf ShiftRightLogical(TSelf a, int count);

    static abstract TSelf AddSaturate(TSelf a, TSelf b);

    static abstract TSelf Min(TSelf a, TSelf b);

    static abstract TSelf Max(TSelf a, TSelf b);

    /// <summary>All ones in the lanes where <paramref name="a"/> is below <paramref name="b"/>.</summary>
    static abstract TSelf LessThan(TSelf a, TSelf b);

    static abstract TSelf Select(TSelf mask, TSelf ifSet, TSelf otherwise);

    static abstract bool IsZero(TSelf value);
}

/// <summary>Two, four or eight lanes in a 128-bit vector; <typeparamref name="TWidth"/> names how many are used.</summary>
internal readonly unsafe struct Shorts128<TWidth>(Vector128<short> value) : IShorts<Shorts128<TWidth>>
    where TWidth : struct, ILaneCount
{
    private readonly Vector128<short> _v = value;

    public static int Count => TWidth.Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Shorts128<TWidth> Create(int value) => new(Vector128.Create((short)value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Shorts128<TWidth> Load(byte* source)
    {
        Vector128<byte> bytes = TWidth.Count == 8 ? Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(source)).AsByte()
            : TWidth.Count == 4 ? Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(source)).AsByte()
            : Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ushort>(source)).AsByte();
        return new(Vector128.WidenLower(bytes).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Shorts128<TWidth> Load(short* source) => new(
        TWidth.Count == 8 ? Vector128.Load(source)
        : TWidth.Count == 4 ? Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(source)).AsInt16()
        : Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(source)).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Shorts128<TWidth> value, byte* destination)
    {
        Vector128<byte> bytes = Vector128.Narrow(value._v.AsUInt16(), value._v.AsUInt16());
        if (TWidth.Count == 8)
        {
            Unsafe.WriteUnaligned(destination, bytes.AsUInt64().ToScalar());
        }
        else if (TWidth.Count == 4)
        {
            Unsafe.WriteUnaligned(destination, bytes.AsUInt32().ToScalar());
        }
        else
        {
            Unsafe.WriteUnaligned(destination, bytes.AsUInt16().ToScalar());
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Shorts128<TWidth> value, short* destination)
    {
        if (TWidth.Count == 8)
        {
            value._v.Store(destination);
        }
        else if (TWidth.Count == 4)
        {
            Unsafe.WriteUnaligned(destination, value._v.AsUInt64().ToScalar());
        }
        else
        {
            Unsafe.WriteUnaligned(destination, value._v.AsUInt32().ToScalar());
        }
    }

    public static Shorts128<TWidth> operator +(Shorts128<TWidth> a, Shorts128<TWidth> b) => new(a._v + b._v);

    public static Shorts128<TWidth> operator -(Shorts128<TWidth> a, Shorts128<TWidth> b) => new(a._v - b._v);

    public static Shorts128<TWidth> operator *(Shorts128<TWidth> a, Shorts128<TWidth> b) => new(a._v * b._v);

    public static Shorts128<TWidth> operator &(Shorts128<TWidth> a, Shorts128<TWidth> b) => new(a._v & b._v);

    public static Shorts128<TWidth> operator <<(Shorts128<TWidth> a, int count) => new(a._v << count);

    public static Shorts128<TWidth> operator >>(Shorts128<TWidth> a, int count) => new(a._v >> count);

    public static Shorts128<TWidth> ShiftRightLogical(Shorts128<TWidth> a, int count) => new(Vector128.ShiftRightLogical(a._v.AsUInt16(), count).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Shorts128<TWidth> AddSaturate(Shorts128<TWidth> a, Shorts128<TWidth> b)
    {
        if (Sse2.IsSupported)
        {
            return new(Sse2.AddSaturate(a._v, b._v));
        }

        if (AdvSimd.IsSupported)
        {
            return new(AdvSimd.AddSaturate(a._v, b._v));
        }

        Vector128<short> sum = a._v + b._v;
        Vector128<short> overflow = Vector128.LessThan((a._v ^ sum) & (b._v ^ sum), Vector128<short>.Zero);
        Vector128<short> limit = (a._v >> 15) ^ Vector128.Create(short.MaxValue);
        return new(Vector128.ConditionalSelect(overflow, limit, sum));
    }

    public static Shorts128<TWidth> Min(Shorts128<TWidth> a, Shorts128<TWidth> b) => new(Vector128.Min(a._v, b._v));

    public static Shorts128<TWidth> Max(Shorts128<TWidth> a, Shorts128<TWidth> b) => new(Vector128.Max(a._v, b._v));

    public static Shorts128<TWidth> LessThan(Shorts128<TWidth> a, Shorts128<TWidth> b) => new(Vector128.LessThan(a._v, b._v));

    public static Shorts128<TWidth> Select(Shorts128<TWidth> mask, Shorts128<TWidth> ifSet, Shorts128<TWidth> otherwise) =>
        new(Vector128.ConditionalSelect(mask._v, ifSet._v, otherwise._v));

    public static bool IsZero(Shorts128<TWidth> value) => value._v == Vector128<short>.Zero;
}

internal interface ILaneCount
{
    static abstract int Count { get; }
}

internal readonly struct Two : ILaneCount
{
    public static int Count => 2;
}

internal readonly struct Four : ILaneCount
{
    public static int Count => 4;
}

internal readonly struct Eight : ILaneCount
{
    public static int Count => 8;
}

/// <summary>Sixteen lanes in a 256-bit vector.</summary>
internal readonly unsafe struct Shorts16(Vector256<short> value) : IShorts<Shorts16>
{
    private readonly Vector256<short> _v = value;

    public static int Count => 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Shorts16 Create(int value) => new(Vector256.Create((short)value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Shorts16 Load(byte* source)
    {
        if (Avx2.IsSupported)
        {
            return new(Avx2.ConvertToVector256Int16(source));
        }

        Vector128<byte> bytes = Vector128.Load(source);
        return new(Vector256.Create(Vector128.WidenLower(bytes), Vector128.WidenUpper(bytes)).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Shorts16 Load(short* source) => new(Vector256.Load(source));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Shorts16 value, byte* destination) =>
        Vector128.Narrow(value._v.GetLower().AsUInt16(), value._v.GetUpper().AsUInt16()).Store(destination);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Shorts16 value, short* destination) => value._v.Store(destination);

    public static Shorts16 operator +(Shorts16 a, Shorts16 b) => new(a._v + b._v);

    public static Shorts16 operator -(Shorts16 a, Shorts16 b) => new(a._v - b._v);

    public static Shorts16 operator *(Shorts16 a, Shorts16 b) => new(a._v * b._v);

    public static Shorts16 operator &(Shorts16 a, Shorts16 b) => new(a._v & b._v);

    public static Shorts16 operator <<(Shorts16 a, int count) => new(a._v << count);

    public static Shorts16 operator >>(Shorts16 a, int count) => new(a._v >> count);

    public static Shorts16 ShiftRightLogical(Shorts16 a, int count) => new(Vector256.ShiftRightLogical(a._v.AsUInt16(), count).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Shorts16 AddSaturate(Shorts16 a, Shorts16 b)
    {
        if (Avx2.IsSupported)
        {
            return new(Avx2.AddSaturate(a._v, b._v));
        }

        Vector256<short> sum = a._v + b._v;
        Vector256<short> overflow = Vector256.LessThan((a._v ^ sum) & (b._v ^ sum), Vector256<short>.Zero);
        Vector256<short> limit = (a._v >> 15) ^ Vector256.Create(short.MaxValue);
        return new(Vector256.ConditionalSelect(overflow, limit, sum));
    }

    public static Shorts16 Min(Shorts16 a, Shorts16 b) => new(Vector256.Min(a._v, b._v));

    public static Shorts16 Max(Shorts16 a, Shorts16 b) => new(Vector256.Max(a._v, b._v));

    public static Shorts16 LessThan(Shorts16 a, Shorts16 b) => new(Vector256.LessThan(a._v, b._v));

    public static Shorts16 Select(Shorts16 mask, Shorts16 ifSet, Shorts16 otherwise) =>
        new(Vector256.ConditionalSelect(mask._v, ifSet._v, otherwise._v));

    public static bool IsZero(Shorts16 value) => value._v == Vector256<short>.Zero;
}

/// <summary>Interleaving of two vectors, the building block of the transposes.</summary>
internal static class Zip
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Low8(Vector128<byte> a, Vector128<byte> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a, b)
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(a, b)
        : Portable(a, b, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> High8(Vector128<byte> a, Vector128<byte> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a, b)
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(a, b)
        : Portable(a, b, 8);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> Low16(Vector128<ushort> a, Vector128<ushort> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a, b)
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(a, b)
        : Portable(a, b, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ushort> High16(Vector128<ushort> a, Vector128<ushort> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a, b)
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(a, b)
        : Portable(a, b, 4);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> Low32(Vector128<uint> a, Vector128<uint> b) =>
        Sse2.IsSupported ? Sse2.UnpackLow(a, b)
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(a, b)
        : Portable(a, b, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<uint> High32(Vector128<uint> a, Vector128<uint> b) =>
        Sse2.IsSupported ? Sse2.UnpackHigh(a, b)
        : AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(a, b)
        : Portable(a, b, 2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> Low64(Vector128<ulong> a, Vector128<ulong> b) => Vector128.Create(a.GetLower(), b.GetLower());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<ulong> High64(Vector128<ulong> a, Vector128<ulong> b) => Vector128.Create(a.GetUpper(), b.GetUpper());

    private static Vector128<T> Portable<T>(Vector128<T> a, Vector128<T> b, int from)
        where T : struct
    {
        Vector128<T> result = default;
        for (int i = 0; i < Vector128<T>.Count / 2; i++)
        {
            result = result.WithElement(2 * i, a.GetElement(from + i)).WithElement((2 * i) + 1, b.GetElement(from + i));
        }

        return result;
    }
}
