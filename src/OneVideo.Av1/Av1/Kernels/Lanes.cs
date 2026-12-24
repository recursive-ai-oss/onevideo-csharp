using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace RecursiveAI.OneVideo.Av1.Kernels;

/// <summary>
/// A vector of <see cref="Count"/> 16-bit lanes, or of half as many 32-bit lanes, for kernels written once for every width.
/// Interleaving and packing work within each 128 bits, as the instructions do, so that unpacking two vectors, working in 32
/// bits and packing the results leaves the lanes in their order.
/// </summary>
internal interface IAv1Lanes<TSelf>
    where TSelf : struct, IAv1Lanes<TSelf>
{
    static abstract int Count { get; }

    static abstract TSelf Load(ref short source);

    /// <summary>Loads <see cref="Count"/> bytes, each widened to 16 bits.</summary>
    static abstract TSelf Widen(ref byte source);

    static abstract void Store(TSelf value, ref short destination);

    /// <summary>Stores the lanes as bytes, clipped to 0..255.</summary>
    static abstract void Narrow(TSelf value, ref byte destination);

    static abstract TSelf Create(short value);

    /// <summary>16-bit lanes alternating between the two values.</summary>
    static abstract TSelf Pair(short even, short odd);

    static abstract TSelf Create32(int value);

    static abstract TSelf UnpackLow(TSelf a, TSelf b);

    static abstract TSelf UnpackHigh(TSelf a, TSelf b);

    /// <summary>The 32-bit sums of the products of each pair of 16-bit lanes.</summary>
    static abstract TSelf Madd(TSelf a, TSelf b);

    static abstract TSelf Add32(TSelf a, TSelf b);

    static abstract TSelf Shift32(TSelf value, int count);

    /// <summary>The 32-bit lanes of both, saturated to 16 bits.</summary>
    static abstract TSelf Pack(TSelf low, TSelf high);

    static abstract TSelf Add(TSelf a, TSelf b);

    static abstract TSelf Subtract(TSelf a, TSelf b);

    static abstract TSelf Multiply(TSelf a, TSelf b);

    static abstract TSelf Min(TSelf a, TSelf b);

    static abstract TSelf Max(TSelf a, TSelf b);

    static abstract TSelf ShiftLeft(TSelf value, int count);

    static abstract TSelf ShiftRight(TSelf value, int count);

    static abstract TSelf ShiftRightLogical(TSelf value, int count);

    /// <summary>The value, with 0 where it equals the marker.</summary>
    static abstract TSelf ClearEqual(TSelf value, TSelf marker);

    /// <summary>The first half of the lanes from one place, the second from another.</summary>
    static abstract TSelf Halves(ref short first, ref short second);

    /// <summary>(a * b + (1 &lt;&lt; 14)) &gt;&gt; 15 of each lane. Both at -32768 is not defined.</summary>
    static abstract TSelf MultiplyRoundScale(TSelf a, TSelf b);

    /// <summary>Loads twice <see cref="Count"/> bytes and gives the rounded average of each adjacent pair, in order.</summary>
    static abstract TSelf AveragePairs(ref byte source);

    /// <summary>Loads twice <see cref="Count"/> samples and gives the rounded average of each adjacent pair, in order.</summary>
    static abstract TSelf AveragePairs(ref short source);
}

internal readonly partial struct Av1Lanes128(Vector128<short> value) : IAv1Lanes<Av1Lanes128>
{
    private readonly Vector128<short> _value = value;

    public Vector128<short> Value => _value;

    public static int Count => 8;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Load(ref short source) => new(Vector128.LoadUnsafe(ref source));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Widen(ref byte source) =>
        new(Vector128.WidenLower(Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref source)).AsByte()).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Av1Lanes128 value, ref short destination) => value._value.StoreUnsafe(ref destination);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Narrow(Av1Lanes128 value, ref byte destination)
    {
        Vector128<short> v = value._value;
        Vector128<byte> bytes;
        if (Sse2.IsSupported)
        {
            bytes = Sse2.PackUnsignedSaturate(v, v);
        }
        else if (AdvSimd.IsSupported)
        {
            Vector64<byte> clipped = AdvSimd.ExtractNarrowingSaturateUnsignedLower(v);
            bytes = Vector128.Create(clipped, clipped);
        }
        else
        {
            v = Vector128.Min(Vector128.Max(v, Vector128<short>.Zero), Vector128.Create((short)255));
            bytes = Vector128.Narrow(v.AsUInt16(), v.AsUInt16());
        }

        Unsafe.WriteUnaligned(ref destination, bytes.AsUInt64().ToScalar());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Create(short value) => new(Vector128.Create(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Pair(short even, short odd) => new(Vector128.Create((ushort)even | (odd << 16)).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Create32(int value) => new(Vector128.Create(value).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 UnpackLow(Av1Lanes128 a, Av1Lanes128 b)
    {
        if (Sse2.IsSupported)
        {
            return new(Sse2.UnpackLow(a._value, b._value));
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            return new(AdvSimd.Arm64.ZipLow(a._value, b._value));
        }

        return new(Vector128.Create(
            a._value[0], b._value[0], a._value[1], b._value[1], a._value[2], b._value[2], a._value[3], b._value[3]));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 UnpackHigh(Av1Lanes128 a, Av1Lanes128 b)
    {
        if (Sse2.IsSupported)
        {
            return new(Sse2.UnpackHigh(a._value, b._value));
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            return new(AdvSimd.Arm64.ZipHigh(a._value, b._value));
        }

        return new(Vector128.Create(
            a._value[4], b._value[4], a._value[5], b._value[5], a._value[6], b._value[6], a._value[7], b._value[7]));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Madd(Av1Lanes128 a, Av1Lanes128 b)
    {
        if (Sse2.IsSupported)
        {
            return new(Sse2.MultiplyAddAdjacent(a._value, b._value).AsInt16());
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            Vector128<int> low = AdvSimd.MultiplyWideningLower(a._value.GetLower(), b._value.GetLower());
            Vector128<int> high = AdvSimd.MultiplyWideningUpper(a._value, b._value);
            return new(AdvSimd.Arm64.AddPairwise(low, high).AsInt16());
        }

        Vector128<int> x = a._value.AsInt32(), y = b._value.AsInt32();
        return new((((x << 16) >> 16) * ((y << 16) >> 16) + ((x >> 16) * (y >> 16))).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Add32(Av1Lanes128 a, Av1Lanes128 b) => new((a._value.AsInt32() + b._value.AsInt32()).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Shift32(Av1Lanes128 value, int count) => new((value._value.AsInt32() >> count).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Pack(Av1Lanes128 low, Av1Lanes128 high)
    {
        if (Sse2.IsSupported)
        {
            return new(Sse2.PackSignedSaturate(low._value.AsInt32(), high._value.AsInt32()));
        }

        if (AdvSimd.IsSupported)
        {
            return new(AdvSimd.ExtractNarrowingSaturateUpper(
                AdvSimd.ExtractNarrowingSaturateLower(low._value.AsInt32()), high._value.AsInt32()));
        }

        Vector128<int> min = Vector128.Create((int)short.MinValue), max = Vector128.Create((int)short.MaxValue);
        return new(Vector128.Narrow(
            Vector128.Min(Vector128.Max(low._value.AsInt32(), min), max), Vector128.Min(Vector128.Max(high._value.AsInt32(), min), max)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Add(Av1Lanes128 a, Av1Lanes128 b) => new(a._value + b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Subtract(Av1Lanes128 a, Av1Lanes128 b) => new(a._value - b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Multiply(Av1Lanes128 a, Av1Lanes128 b) => new(a._value * b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Min(Av1Lanes128 a, Av1Lanes128 b) => new(Vector128.Min(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Max(Av1Lanes128 a, Av1Lanes128 b) => new(Vector128.Max(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 ShiftLeft(Av1Lanes128 value, int count) => new(value._value << count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 ShiftRight(Av1Lanes128 value, int count) => new(value._value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 ShiftRightLogical(Av1Lanes128 value, int count) => new(Vector128.ShiftRightLogical(value._value, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 ClearEqual(Av1Lanes128 value, Av1Lanes128 marker) =>
        new(Vector128.AndNot(value._value, Vector128.Equals(value._value, marker._value)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Halves(ref short first, ref short second) =>
        new(Vector128.Create(
        Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<short, byte>(ref first)),
        Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<short, byte>(ref second))).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 MultiplyRoundScale(Av1Lanes128 a, Av1Lanes128 b)
    {
        if (Ssse3.IsSupported)
        {
            return new(Ssse3.MultiplyHighRoundScale(a._value, b._value));
        }

        if (AdvSimd.IsSupported)
        {
            return new(AdvSimd.MultiplyRoundedDoublingSaturateHigh(a._value, b._value));
        }

        (Vector128<int> low, Vector128<int> high) = Vector128.Widen(a._value);
        (Vector128<int> otherLow, Vector128<int> otherHigh) = Vector128.Widen(b._value);
        Vector128<int> half = Vector128.Create(1 << 14);
        return new(Vector128.Narrow(((low * otherLow) + half) >> 15, ((high * otherHigh) + half) >> 15));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 AveragePairs(ref byte source)
    {
        Vector128<ushort> pairs = Vector128.LoadUnsafe(ref source).AsUInt16();
        return new(Vector128.ShiftRightLogical((pairs & Vector128.Create((ushort)0xff)) + Vector128.ShiftRightLogical(pairs, 8) + Vector128<ushort>.One, 1).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 AveragePairs(ref short source)
    {
        Vector128<uint> first = Vector128.LoadUnsafe(ref source).AsUInt32();
        Vector128<uint> second = Vector128.LoadUnsafe(ref source, (nuint)Count).AsUInt32();
        Vector128<uint> mask = Vector128.Create(0xffffu);
        first = Vector128.ShiftRightLogical((first & mask) + Vector128.ShiftRightLogical(first, 16) + Vector128<uint>.One, 1);
        second = Vector128.ShiftRightLogical((second & mask) + Vector128.ShiftRightLogical(second, 16) + Vector128<uint>.One, 1);
        return new(Vector128.Narrow(first, second).AsInt16());
    }
}

internal readonly partial struct Av1Lanes256(Vector256<short> value) : IAv1Lanes<Av1Lanes256>
{
    private readonly Vector256<short> _value = value;

    public static int Count => 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Load(ref short source) => new(Vector256.LoadUnsafe(ref source));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Widen(ref byte source)
    {
        Vector128<byte> bytes = Vector128.LoadUnsafe(ref source);
        return new(Avx2.IsSupported
            ? Avx2.ConvertToVector256Int16(bytes)
            : Vector256.Create(Vector128.WidenLower(bytes), Vector128.WidenUpper(bytes)).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Av1Lanes256 value, ref short destination) => value._value.StoreUnsafe(ref destination);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Narrow(Av1Lanes256 value, ref byte destination)
    {
        Vector256<short> v = Vector256.Min(Vector256.Max(value._value, Vector256<short>.Zero), Vector256.Create((short)255));
        Vector128.Narrow(v.GetLower().AsUInt16(), v.GetUpper().AsUInt16()).StoreUnsafe(ref destination);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Create(short value) => new(Vector256.Create(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Pair(short even, short odd) => new(Vector256.Create((ushort)even | (odd << 16)).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Create32(int value) => new(Vector256.Create(value).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 UnpackLow(Av1Lanes256 a, Av1Lanes256 b) => new(Avx2.IsSupported
        ? Avx2.UnpackLow(a._value, b._value)
        : Vector256.Create(
            Av1Lanes128.UnpackLow(new(a._value.GetLower()), new(b._value.GetLower())).Value,
            Av1Lanes128.UnpackLow(new(a._value.GetUpper()), new(b._value.GetUpper())).Value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 UnpackHigh(Av1Lanes256 a, Av1Lanes256 b) => new(Avx2.IsSupported
        ? Avx2.UnpackHigh(a._value, b._value)
        : Vector256.Create(
            Av1Lanes128.UnpackHigh(new(a._value.GetLower()), new(b._value.GetLower())).Value,
            Av1Lanes128.UnpackHigh(new(a._value.GetUpper()), new(b._value.GetUpper())).Value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Madd(Av1Lanes256 a, Av1Lanes256 b)
    {
        if (Avx2.IsSupported)
        {
            return new(Avx2.MultiplyAddAdjacent(a._value, b._value).AsInt16());
        }

        Vector256<int> x = a._value.AsInt32(), y = b._value.AsInt32();
        return new((((x << 16) >> 16) * ((y << 16) >> 16) + ((x >> 16) * (y >> 16))).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Add32(Av1Lanes256 a, Av1Lanes256 b) => new((a._value.AsInt32() + b._value.AsInt32()).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Shift32(Av1Lanes256 value, int count) => new((value._value.AsInt32() >> count).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Pack(Av1Lanes256 low, Av1Lanes256 high) => new(Avx2.IsSupported
        ? Avx2.PackSignedSaturate(low._value.AsInt32(), high._value.AsInt32())
        : Vector256.Create(
            Av1Lanes128.Pack(new(low._value.GetLower()), new(high._value.GetLower())).Value,
            Av1Lanes128.Pack(new(low._value.GetUpper()), new(high._value.GetUpper())).Value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Add(Av1Lanes256 a, Av1Lanes256 b) => new(a._value + b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Subtract(Av1Lanes256 a, Av1Lanes256 b) => new(a._value - b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Multiply(Av1Lanes256 a, Av1Lanes256 b) => new(a._value * b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Min(Av1Lanes256 a, Av1Lanes256 b) => new(Vector256.Min(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Max(Av1Lanes256 a, Av1Lanes256 b) => new(Vector256.Max(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 ShiftLeft(Av1Lanes256 value, int count) => new(value._value << count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 ShiftRight(Av1Lanes256 value, int count) => new(value._value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 ShiftRightLogical(Av1Lanes256 value, int count) => new(Vector256.ShiftRightLogical(value._value, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 ClearEqual(Av1Lanes256 value, Av1Lanes256 marker) =>
        new(Vector256.AndNot(value._value, Vector256.Equals(value._value, marker._value)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Halves(ref short first, ref short second) =>
        new(Vector256.Create(Vector128.LoadUnsafe(ref first), Vector128.LoadUnsafe(ref second)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 MultiplyRoundScale(Av1Lanes256 a, Av1Lanes256 b)
    {
        if (Avx2.IsSupported)
        {
            return new(Avx2.MultiplyHighRoundScale(a._value, b._value));
        }

        (Vector256<int> low, Vector256<int> high) = Vector256.Widen(a._value);
        (Vector256<int> otherLow, Vector256<int> otherHigh) = Vector256.Widen(b._value);
        Vector256<int> half = Vector256.Create(1 << 14);
        return new(Vector256.Narrow(((low * otherLow) + half) >> 15, ((high * otherHigh) + half) >> 15));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 AveragePairs(ref byte source)
    {
        Vector256<ushort> pairs = Vector256.LoadUnsafe(ref source).AsUInt16();
        return new(Vector256.ShiftRightLogical((pairs & Vector256.Create((ushort)0xff)) + Vector256.ShiftRightLogical(pairs, 8) + Vector256<ushort>.One, 1).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 AveragePairs(ref short source)
    {
        Vector256<uint> first = Vector256.LoadUnsafe(ref source).AsUInt32();
        Vector256<uint> second = Vector256.LoadUnsafe(ref source, (nuint)Count).AsUInt32();
        Vector256<uint> mask = Vector256.Create(0xffffu);
        first = Vector256.ShiftRightLogical((first & mask) + Vector256.ShiftRightLogical(first, 16) + Vector256<uint>.One, 1);
        second = Vector256.ShiftRightLogical((second & mask) + Vector256.ShiftRightLogical(second, 16) + Vector256<uint>.One, 1);
        return new(Vector256.Narrow(first, second).AsInt16());
    }
}

// Used only where Vector512 is accelerated, which in .NET means AVX-512BW is there too.
internal readonly partial struct Av1Lanes512(Vector512<short> value) : IAv1Lanes<Av1Lanes512>
{
    private readonly Vector512<short> _value = value;

    public static int Count => 32;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 Load(ref short source) => new(Vector512.LoadUnsafe(ref source));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 Widen(ref byte source)
    {
        Vector256<byte> bytes = Vector256.LoadUnsafe(ref source);
        return new(Avx512BW.IsSupported
            ? Avx512BW.ConvertToVector512UInt16(bytes).AsInt16()
            : Vector512.Create(Vector256.WidenLower(bytes), Vector256.WidenUpper(bytes)).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(Av1Lanes512 value, ref short destination) => value._value.StoreUnsafe(ref destination);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Narrow(Av1Lanes512 value, ref byte destination)
    {
        Vector512<short> v = Vector512.Min(Vector512.Max(value._value, Vector512<short>.Zero), Vector512.Create((short)255));
        Vector256.Narrow(v.GetLower().AsUInt16(), v.GetUpper().AsUInt16()).StoreUnsafe(ref destination);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 Create(short value) => new(Vector512.Create(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 Pair(short even, short odd) => new(Vector512.Create((ushort)even | (odd << 16)).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 Create32(int value) => new(Vector512.Create(value).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 UnpackLow(Av1Lanes512 a, Av1Lanes512 b) => new(Avx512BW.UnpackLow(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 UnpackHigh(Av1Lanes512 a, Av1Lanes512 b) => new(Avx512BW.UnpackHigh(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 Madd(Av1Lanes512 a, Av1Lanes512 b) => new(Avx512BW.MultiplyAddAdjacent(a._value, b._value).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 Add32(Av1Lanes512 a, Av1Lanes512 b) => new((a._value.AsInt32() + b._value.AsInt32()).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 Shift32(Av1Lanes512 value, int count) => new((value._value.AsInt32() >> count).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 Pack(Av1Lanes512 low, Av1Lanes512 high) => new(Avx512BW.PackSignedSaturate(low._value.AsInt32(), high._value.AsInt32()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 Add(Av1Lanes512 a, Av1Lanes512 b) => new(a._value + b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 Subtract(Av1Lanes512 a, Av1Lanes512 b) => new(a._value - b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 Multiply(Av1Lanes512 a, Av1Lanes512 b) => new(a._value * b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 Min(Av1Lanes512 a, Av1Lanes512 b) => new(Vector512.Min(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 Max(Av1Lanes512 a, Av1Lanes512 b) => new(Vector512.Max(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 ShiftLeft(Av1Lanes512 value, int count) => new(value._value << count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 ShiftRight(Av1Lanes512 value, int count) => new(value._value >> count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 ShiftRightLogical(Av1Lanes512 value, int count) => new(Vector512.ShiftRightLogical(value._value, count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 ClearEqual(Av1Lanes512 value, Av1Lanes512 marker) =>
        new(Vector512.AndNot(value._value, Vector512.Equals(value._value, marker._value)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 Halves(ref short first, ref short second) =>
        new(Vector512.Create(Vector256.LoadUnsafe(ref first), Vector256.LoadUnsafe(ref second)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 MultiplyRoundScale(Av1Lanes512 a, Av1Lanes512 b)
    {
        if (Avx512BW.IsSupported)
        {
            return new(Avx512BW.MultiplyHighRoundScale(a._value, b._value));
        }

        (Vector512<int> low, Vector512<int> high) = Vector512.Widen(a._value);
        (Vector512<int> otherLow, Vector512<int> otherHigh) = Vector512.Widen(b._value);
        Vector512<int> half = Vector512.Create(1 << 14);
        return new(Vector512.Narrow(((low * otherLow) + half) >> 15, ((high * otherHigh) + half) >> 15));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 AveragePairs(ref byte source)
    {
        Vector512<ushort> pairs = Vector512.LoadUnsafe(ref source).AsUInt16();
        return new(Vector512.ShiftRightLogical((pairs & Vector512.Create((ushort)0xff)) + Vector512.ShiftRightLogical(pairs, 8) + Vector512<ushort>.One, 1).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes512 AveragePairs(ref short source)
    {
        Vector512<uint> first = Vector512.LoadUnsafe(ref source).AsUInt32();
        Vector512<uint> second = Vector512.LoadUnsafe(ref source, (nuint)Count).AsUInt32();
        Vector512<uint> mask = Vector512.Create(0xffffu);
        first = Vector512.ShiftRightLogical((first & mask) + Vector512.ShiftRightLogical(first, 16) + Vector512<uint>.One, 1);
        second = Vector512.ShiftRightLogical((second & mask) + Vector512.ShiftRightLogical(second, 16) + Vector512<uint>.One, 1);
        return new(Vector512.Narrow(first, second).AsInt16());
    }
}
