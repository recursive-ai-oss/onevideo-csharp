using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using RecursiveAI.OneVideo.Av1.Kernels;
using T = RecursiveAI.OneVideo.Av1.Av1Tables;

namespace RecursiveAI.OneVideo.Av1;

// The vector form of the 2D inverse transform: several rows, then several columns, at a time, added to the prediction.
internal static partial class InverseTransform
{
    /// <summary>The ints of working memory <see cref="AddVector"/> takes.</summary>
    public const int WorkSize = (64 * 64) + (64 * 32);

    /// <summary>
    /// <see cref="Transform"/> followed by adding the residual to the prediction, flipped as the transform type says.
    /// Not for lossless blocks.
    /// </summary>
    /// <param name="dequant">64 wide, as <see cref="Transform"/> takes it.</param>
    /// <param name="rows">No row of <paramref name="dequant"/> from this one on holds a nonzero coefficient.</param>
    /// <param name="dcOnly">No coefficient but the first is nonzero.</param>
    /// <param name="destination">The plane from the block's first sample to its last.</param>
    /// <param name="bits">128, 256 or 512: the widest vectors to use.</param>
    public static void AddVector<TPixel>(
        int[] dequant, int rows, bool dcOnly, int[] work, int log2W, int log2H, int rowShift, int txType,
        Span<TPixel> destination, int stride, int bitDepth, int bits)
        where TPixel : unmanaged
    {
        int w = 1 << log2W;
        int h = 1 << log2H;
        ref TPixel to = ref MemoryMarshal.GetReference(destination[..(((h - 1) * stride) + w)]);
        if (dcOnly && txType == Av1Constants.DctDct)
        {
            AddConstant(Dc(dequant[0], log2W, log2H, rowShift, bitDepth), ref to, stride, w, h, (1 << bitDepth) - 1);
            return;
        }

        // Rows in groups no wider than are needed: the rows after the last nonzero one transform to zero.
        rows = Math.Clamp(rows, 1, Math.Min(h, 32));
        int rowLanes = bits >= 512 && rows > 8 && h >= 16 ? 16 : bits >= 256 && rows > 4 && h >= 8 ? 8 : 4;
        int used = (rows + rowLanes - 1) & ~(rowLanes - 1);
        ref int turned = ref MemoryMarshal.GetArrayDataReference(work);
        ref int block = ref Unsafe.Add(ref turned, 64 * 32);
        Transpose(ref MemoryMarshal.GetArrayDataReference(dequant), 64, ref turned, used, used, Math.Min(w, 32));
        bool flipLr = txType is Av1Constants.DctFlipAdst or Av1Constants.AdstFlipAdst or Av1Constants.HFlipAdst or Av1Constants.FlipAdstFlipAdst;
        switch (rowLanes)
        {
            case 16:
                Rows<Av1TransformLanes512>(ref turned, used, log2W, log2H, rowShift, RowKind[txType], flipLr, bitDepth);
                break;
            case 8:
                Rows<Av1TransformLanes256>(ref turned, used, log2W, log2H, rowShift, RowKind[txType], flipLr, bitDepth);
                break;
            default:
                Rows<Av1TransformLanes128>(ref turned, used, log2W, log2H, rowShift, RowKind[txType], flipLr, bitDepth);
                break;
        }

        // Turned back, for the columns.
        Transpose(ref turned, used, ref block, w, w, used);
        bool flipUd = txType is Av1Constants.FlipAdstDct or Av1Constants.FlipAdstAdst or Av1Constants.VFlipAdst or Av1Constants.FlipAdstFlipAdst;
        if (flipUd)
        {
            to = ref Unsafe.Add(ref to, (h - 1) * stride);
            stride = -stride;
        }

        if (bits >= 512 && w >= 16)
        {
            Columns<Av1TransformLanes512, TPixel>(ref block, used, w, log2H, ColumnKind[txType], ref to, stride, bitDepth);
        }
        else if (bits >= 256 && w >= 8)
        {
            Columns<Av1TransformLanes256, TPixel>(ref block, used, w, log2H, ColumnKind[txType], ref to, stride, bitDepth);
        }
        else
        {
            Columns<Av1TransformLanes128, TPixel>(ref block, used, w, log2H, ColumnKind[txType], ref to, stride, bitDepth);
        }
    }

    // What a DCT in both directions makes of the first coefficient alone: each pass spreads it evenly.
    private static int Dc(int value, int log2W, int log2H, int rowShift, int bitDepth)
    {
        int rowMax = (1 << (bitDepth + 7)) - 1;
        int colMax = (1 << (Math.Max(bitDepth + 6, 16) - 1)) - 1;
        if (Math.Abs(log2W - log2H) == 1)
        {
            value = Round2((long)value * 2896, 12);
        }

        value = Math.Clamp(value, -rowMax - 1, rowMax);
        value = Round12(value * T.Cos128[32]);
        value = Math.Clamp(Round2(value, rowShift), -colMax - 1, colMax);
        value = Round12(value * T.Cos128[32]);
        return (value + 8) >> 4;
    }

    private static void AddConstant<TPixel>(int residual, ref TPixel destination, int stride, int w, int h, int max)
        where TPixel : unmanaged
    {
        if (residual == 0)
        {
            return;
        }

        residual = Math.Clamp(residual, -max, max);
        if (Unsafe.SizeOf<TPixel>() == 1)
        {
            Vector128<byte> up = Vector128.Create((byte)Math.Max(residual, 0));
            Vector128<byte> down = Vector128.Create((byte)Math.Max(-residual, 0));
            for (int y = 0; y < h; y++)
            {
                ref byte row = ref Unsafe.As<TPixel, byte>(ref Unsafe.Add(ref destination, y * stride));
                if (w >= 16)
                {
                    for (int x = 0; x < w; x += 16)
                    {
                        Saturate(Vector128.LoadUnsafe(ref row, (nuint)x), up, down).StoreUnsafe(ref row, (nuint)x);
                    }
                }
                else if (w == 8)
                {
                    Vector128<byte> held = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref row)).AsByte();
                    Unsafe.WriteUnaligned(ref row, Saturate(held, up, down).AsUInt64().ToScalar());
                }
                else
                {
                    Vector128<byte> held = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref row)).AsByte();
                    Unsafe.WriteUnaligned(ref row, Saturate(held, up, down).AsUInt32().ToScalar());
                }
            }

            return;
        }

        Vector128<short> add = Vector128.Create((short)residual);
        Vector128<short> high = Vector128.Create((short)max);
        for (int y = 0; y < h; y++)
        {
            ref short row = ref Unsafe.As<TPixel, short>(ref Unsafe.Add(ref destination, y * stride));
            if (w >= 8)
            {
                for (int x = 0; x < w; x += 8)
                {
                    Vector128<short> sum = Vector128.LoadUnsafe(ref row, (nuint)x) + add;
                    Vector128.Min(Vector128.Max(sum, Vector128<short>.Zero), high).StoreUnsafe(ref row, (nuint)x);
                }
            }
            else
            {
                ref byte at = ref Unsafe.As<short, byte>(ref row);
                Vector128<short> sum = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref at)).AsInt16() + add;
                sum = Vector128.Min(Vector128.Max(sum, Vector128<short>.Zero), high);
                Unsafe.WriteUnaligned(ref at, sum.AsUInt64().ToScalar());
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Saturate(Vector128<byte> samples, Vector128<byte> up, Vector128<byte> down)
    {
#if NET9_0_OR_GREATER
        return Vector128.SubtractSaturate(Vector128.AddSaturate(samples, up), down);
#else
        // Saturating arithmetic is not portable before .NET 9: a sum stops at 255 and a difference at 0.
        Vector128<byte> sum = Vector128.Min(samples, ~up) + up;
        return Vector128.Max(sum, down) - down;
#endif
    }

    // destination[c * destinationStride + r] = source[r * sourceStride + c], for r below rows and c below columns, both
    // multiples of 4.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Transpose(ref int source, int sourceStride, ref int destination, int destinationStride, int rows, int columns)
    {
        for (int r = 0; r < rows; r += 4)
        {
            for (int c = 0; c < columns; c += 4)
            {
                ref int from = ref Unsafe.Add(ref source, (r * sourceStride) + c);
                Vector128<int> a = Vector128.LoadUnsafe(ref from);
                Vector128<int> b = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, sourceStride));
                Vector128<int> d = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 3 * sourceStride));
                Vector128<int> e = Vector128.LoadUnsafe(ref Unsafe.Add(ref from, 2 * sourceStride));
                Transpose4(ref a, ref b, ref e, ref d);
                ref int to = ref Unsafe.Add(ref destination, (c * destinationStride) + r);
                a.StoreUnsafe(ref to);
                b.StoreUnsafe(ref Unsafe.Add(ref to, destinationStride));
                e.StoreUnsafe(ref Unsafe.Add(ref to, 2 * destinationStride));
                d.StoreUnsafe(ref Unsafe.Add(ref to, 3 * destinationStride));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Transpose4(ref Vector128<int> a, ref Vector128<int> b, ref Vector128<int> c, ref Vector128<int> d)
    {
        Vector128<long> ab = Interleave(a, b, false).AsInt64(), abHigh = Interleave(a, b, true).AsInt64();
        Vector128<long> cd = Interleave(c, d, false).AsInt64(), cdHigh = Interleave(c, d, true).AsInt64();
        a = Halves(ab, cd, false);
        b = Halves(ab, cd, true);
        c = Halves(abHigh, cdHigh, false);
        d = Halves(abHigh, cdHigh, true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Interleave(Vector128<int> a, Vector128<int> b, bool high)
    {
        if (System.Runtime.Intrinsics.X86.Sse2.IsSupported)
        {
            return high ? System.Runtime.Intrinsics.X86.Sse2.UnpackHigh(a, b) : System.Runtime.Intrinsics.X86.Sse2.UnpackLow(a, b);
        }

        if (System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported)
        {
            return high ? System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.ZipHigh(a, b) : System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.ZipLow(a, b);
        }

        int i = high ? 2 : 0;
        return Vector128.Create(a.GetElement(i), b.GetElement(i), a.GetElement(i + 1), b.GetElement(i + 1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Halves(Vector128<long> a, Vector128<long> b, bool high) =>
        (high ? Vector128.Create(a.GetUpper(), b.GetUpper()) : Vector128.Create(a.GetLower(), b.GetLower())).AsInt32();

    [InlineArray(64)]
    private struct Line<TLanes>
    {
        private TLanes _first;
    }

    // The row transforms. turned[j * used + i] is column j of row i; lane i of t[j] is that.
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Rows<TLanes>(
        ref int turned, int used, int log2W, int log2H, int rowShift, int kind, bool flipLr, int bitDepth)
        where TLanes : struct, IAv1TransformLanes<TLanes>
    {
        int w = 1 << log2W;
        int columns = Math.Min(w, 32);
        bool scale = Math.Abs(log2W - log2H) == 1;
        int rowMax = (1 << (bitDepth + 7)) - 1;
        int colMax = (1 << (Math.Max(bitDepth + 6, 16) - 1)) - 1;
        TLanes zero = TLanes.Create(0);
        TLanes low = TLanes.Create(-rowMax - 1);
        TLanes high = TLanes.Create(rowMax);
        TLanes outLow = TLanes.Create(-colMax - 1);
        TLanes outHigh = TLanes.Create(colMax);
        TLanes round = TLanes.Create(rowShift == 0 ? 0 : 1 << (rowShift - 1));
        Unsafe.SkipInit(out Line<TLanes> line);
        Span<TLanes> t = line;
        t = t[..w];
        for (int first = 0; first < used; first += TLanes.Count)
        {
            for (int j = 0; j < columns; j++)
            {
                TLanes value = TLanes.Load(ref Unsafe.Add(ref turned, (j * used) + first));
                if (scale)
                {
                    value = TLanes.Rotate(value, 2896, zero, 0);
                }

                t[j] = TLanes.Clamp(value, low, high);
            }

            t[columns..].Fill(zero);
            OneDimension(t, kind, log2W, low, high);
            for (int j = 0; j < w; j++)
            {
                TLanes value = TLanes.Clamp(TLanes.ShiftRight(t[j] + round, rowShift), outLow, outHigh);
                TLanes.Store(value, ref Unsafe.Add(ref turned, ((flipLr ? w - 1 - j : j) * used) + first));
            }
        }
    }

    // The column transforms, added to the samples. block[i * w + j] is row i of column j; rows from `used` on are zero.
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Columns<TLanes, TPixel>(
        ref int block, int used, int w, int log2H, int kind, ref TPixel destination, int stride, int bitDepth)
        where TLanes : struct, IAv1TransformLanes<TLanes>
        where TPixel : unmanaged
    {
        int h = 1 << log2H;
        int colMax = (1 << (Math.Max(bitDepth + 6, 16) - 1)) - 1;
        TLanes zero = TLanes.Create(0);
        TLanes low = TLanes.Create(-colMax - 1);
        TLanes high = TLanes.Create(colMax);
        TLanes round = TLanes.Create(8);
        Unsafe.SkipInit(out Line<TLanes> line);
        Span<TLanes> t = line;
        t = t[..h];
        for (int first = 0; first < w; first += TLanes.Count)
        {
            for (int i = 0; i < used; i++)
            {
                t[i] = TLanes.Load(ref Unsafe.Add(ref block, (i * w) + first));
            }

            t[used..].Fill(zero);
            OneDimension(t, kind, log2H, low, high);
            for (int i = 0; i < h; i++)
            {
                TLanes residual = TLanes.ShiftRight(t[i] + round, 4);
                ref TPixel to = ref Unsafe.Add(ref destination, (i * stride) + first);
                if (Unsafe.SizeOf<TPixel>() == 1)
                {
                    TLanes.AddClipped(residual, ref Unsafe.As<TPixel, byte>(ref to));
                }
                else
                {
                    TLanes.AddClipped(residual, ref Unsafe.As<TPixel, ushort>(ref to), (1 << bitDepth) - 1);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void OneDimension<TLanes>(Span<TLanes> t, int kind, int n, TLanes low, TLanes high)
        where TLanes : struct, IAv1TransformLanes<TLanes>
    {
        if (kind == 2)
        {
            TLanes zero = TLanes.Create(0);
            TLanes four = TLanes.Create(4);
            for (int i = 0; i < t.Length; i++)
            {
                t[i] = n switch
                {
                    2 => TLanes.Rotate(t[i], 5793, zero, 0),
                    3 => t[i] + t[i],
                    4 => TLanes.Rotate(t[i], 11586, zero, 0),
                    _ => t[i] * four,
                };
            }

            return;
        }

        switch (n)
        {
            case 2 when kind == 0:
                Av1Butterflies.Dct4(t, low, high);
                break;
            case 2:
                Adst4(t);
                break;
            case 3 when kind == 0:
                Av1Butterflies.Dct8(t, low, high);
                break;
            case 3:
                Av1Butterflies.Adst8(t, low, high);
                break;
            case 4 when kind == 0:
                Av1Butterflies.Dct16(t, low, high);
                break;
            case 4:
                Av1Butterflies.Adst16(t, low, high);
                break;
            case 5:
                Av1Butterflies.Dct32(t, low, high);
                break;
            default:
                Av1Butterflies.Dct64(t, low, high);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Adst4<TLanes>(Span<TLanes> t)
        where TLanes : struct, IAv1TransformLanes<TLanes>
    {
        TLanes s1 = TLanes.Create(1321), s2 = TLanes.Create(2482), s3 = TLanes.Create(3344), s4 = TLanes.Create(3803);
        TLanes zero = TLanes.Create(0);
        TLanes x0 = t[0], x1 = t[1], x2 = t[2], x3 = t[3];
        TLanes a = (s1 * x0) + (s4 * x2) + (s2 * x3);
        TLanes b = (s2 * x0) - (s1 * x2) - (s4 * x3);
        TLanes c = s3 * x1;
        t[0] = TLanes.Rotate(a + c, 1, zero, 0);
        t[1] = TLanes.Rotate(b + c, 1, zero, 0);
        t[2] = TLanes.Rotate(s3 * (x0 - x2 + x3), 1, zero, 0);
        t[3] = TLanes.Rotate(a + b - c, 1, zero, 0);
    }
}
