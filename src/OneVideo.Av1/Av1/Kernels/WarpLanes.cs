using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace RecursiveAI.OneVideo.Av1.Kernels;

/// <summary>What warped motion needs beyond <see cref="IAv1Lanes{TSelf}"/>. Everything works within each 128 bits.</summary>
internal interface IAv1WarpLanes<TSelf> : IAv1Lanes<TSelf>
    where TSelf : struct, IAv1WarpLanes<TSelf>
{
    /// <summary>16 bytes to each 128 bits, from places <paramref name="apart"/> bytes apart.</summary>
    static abstract TSelf Blocks(ref byte first, nint apart);

    /// <summary>
    /// To each 128 bits the 16 bytes of filter <c>position &gt;&gt; 10</c>, of a table with 16 bytes a filter, the position
    /// going on by <paramref name="step"/> from one 128 bits to the next.
    /// </summary>
    static abstract TSelf Filters(ref byte table, int position, int step);

    /// <summary>Stores each 128 bits <paramref name="apart"/> bytes after the last.</summary>
    static abstract void StoreBlocks(TSelf value, ref byte first, nint apart);

    /// <summary>Bytes picked by indices 0 to 15.</summary>
    static abstract TSelf ShuffleBytes(TSelf value, TSelf indices);

    /// <summary>
    /// The 16-bit sums of the products of each pair of unsigned and signed bytes, where those sums fit 16 bits.
    /// </summary>
    static abstract TSelf MaddBytes(TSelf unsigned, TSelf signed);

    static abstract TSelf UnpackLow32(TSelf a, TSelf b);

    static abstract TSelf UnpackHigh32(TSelf a, TSelf b);

    static abstract TSelf UnpackLow64(TSelf a, TSelf b);

    static abstract TSelf UnpackHigh64(TSelf a, TSelf b);
}

internal readonly partial struct Av1Lanes128 : IAv1WarpLanes<Av1Lanes128>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Blocks(ref byte first, nint apart) => new(Vector128.LoadUnsafe(ref first).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 Filters(ref byte table, int position, int step) =>
        new(Vector128.LoadUnsafe(ref Unsafe.Add(ref table, (nint)(position >> 10) * 16)).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StoreBlocks(Av1Lanes128 value, ref byte first, nint apart) => value._value.AsByte().StoreUnsafe(ref first);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 ShuffleBytes(Av1Lanes128 value, Av1Lanes128 indices)
    {
        if (Ssse3.IsSupported)
        {
            return new(Ssse3.Shuffle(value._value.AsByte(), indices._value.AsByte()).AsInt16());
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            return new(AdvSimd.Arm64.VectorTableLookup(value._value.AsByte(), indices._value.AsByte()).AsInt16());
        }

        return new(Vector128.Shuffle(value._value.AsByte(), indices._value.AsByte()).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 MaddBytes(Av1Lanes128 unsigned, Av1Lanes128 signed)
    {
        if (Ssse3.IsSupported)
        {
            return new(Ssse3.MultiplyAddAdjacent(unsigned._value.AsByte(), signed._value.AsSByte()));
        }

        Vector128<short> a = unsigned._value, b = signed._value;
        return new(((a & Vector128.Create((short)0xff)) * ((b << 8) >> 8)) + ((a >>> 8) * (b >> 8)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 UnpackLow32(Av1Lanes128 a, Av1Lanes128 b)
    {
        Vector128<int> x = a._value.AsInt32(), y = b._value.AsInt32();
        if (Sse2.IsSupported)
        {
            return new(Sse2.UnpackLow(x, y).AsInt16());
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            return new(AdvSimd.Arm64.ZipLow(x, y).AsInt16());
        }

        return new(Vector128.Create(x[0], y[0], x[1], y[1]).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 UnpackHigh32(Av1Lanes128 a, Av1Lanes128 b)
    {
        Vector128<int> x = a._value.AsInt32(), y = b._value.AsInt32();
        if (Sse2.IsSupported)
        {
            return new(Sse2.UnpackHigh(x, y).AsInt16());
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            return new(AdvSimd.Arm64.ZipHigh(x, y).AsInt16());
        }

        return new(Vector128.Create(x[2], y[2], x[3], y[3]).AsInt16());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 UnpackLow64(Av1Lanes128 a, Av1Lanes128 b) =>
        new(Vector128.Create(a._value.GetLower(), b._value.GetLower()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes128 UnpackHigh64(Av1Lanes128 a, Av1Lanes128 b)
    {
        if (Sse2.IsSupported)
        {
            return new(Sse2.UnpackHigh(a._value.AsInt64(), b._value.AsInt64()).AsInt16());
        }

        return new(Vector128.Create(a._value.GetUpper(), b._value.GetUpper()));
    }
}

// Only used where AVX2 is.
internal readonly partial struct Av1Lanes256 : IAv1WarpLanes<Av1Lanes256>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Blocks(ref byte first, nint apart) =>
        new(Vector256.Create(Vector128.LoadUnsafe(ref first), Vector128.LoadUnsafe(ref Unsafe.Add(ref first, apart))).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 Filters(ref byte table, int position, int step) =>
        new(Vector256.Create(
            Vector128.LoadUnsafe(ref Unsafe.Add(ref table, (nint)(position >> 10) * 16)),
            Vector128.LoadUnsafe(ref Unsafe.Add(ref table, (nint)((position + step) >> 10) * 16))).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void StoreBlocks(Av1Lanes256 value, ref byte first, nint apart)
    {
        value._value.GetLower().AsByte().StoreUnsafe(ref first);
        value._value.GetUpper().AsByte().StoreUnsafe(ref Unsafe.Add(ref first, apart));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 ShuffleBytes(Av1Lanes256 value, Av1Lanes256 indices) =>
        new(Avx2.Shuffle(value._value.AsByte(), indices._value.AsByte()).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 MaddBytes(Av1Lanes256 unsigned, Av1Lanes256 signed) =>
        new(Avx2.MultiplyAddAdjacent(unsigned._value.AsByte(), signed._value.AsSByte()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 UnpackLow32(Av1Lanes256 a, Av1Lanes256 b) =>
        new(Avx2.UnpackLow(a._value.AsInt32(), b._value.AsInt32()).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 UnpackHigh32(Av1Lanes256 a, Av1Lanes256 b) =>
        new(Avx2.UnpackHigh(a._value.AsInt32(), b._value.AsInt32()).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 UnpackLow64(Av1Lanes256 a, Av1Lanes256 b) =>
        new(Avx2.UnpackLow(a._value.AsInt64(), b._value.AsInt64()).AsInt16());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Av1Lanes256 UnpackHigh64(Av1Lanes256 a, Av1Lanes256 b) =>
        new(Avx2.UnpackHigh(a._value.AsInt64(), b._value.AsInt64()).AsInt16());
}
