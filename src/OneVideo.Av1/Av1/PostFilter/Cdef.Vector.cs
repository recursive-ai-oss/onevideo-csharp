using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using RecursiveAI.OneVideo.Av1.Kernels;

namespace RecursiveAI.OneVideo.Av1.PostFilter;

/// <summary>Working memory of one thread's CDEF: a row of 64x64 blocks of each plane, widened, with a border.</summary>
internal sealed class CdefScratch
{
    public short[] Rows = [];

    // Of each 8x8 block of the row, found on luma.
    public byte[] Directions = [];
}

// The vector form. A row of 64x64 blocks is first widened to 16 bits with two samples around it, those outside the plane
// marked, so that the filter reads any neighbour without a test.
internal static partial class Cdef
{
    // Above every sample, so that no minimum takes it; masked out of the maximum, and too far from any sample to pass the
    // constraint.
    private const short Outside = 30000;

    private static void FilterRowVector<T>(
        in CdefParams p, VideoFrame currFrame, VideoFrame cdefFrame, int row64, CdefScratch scratch, int bits)
        where T : unmanaged
    {
        int miRows = p.MiRows;
        int miCols = p.MiCols;
        ReadOnlySpan<sbyte> cdefIdx = p.CdefIdx.Span;
        ReadOnlySpan<bool> skips = p.Skips.Span;
        int coeffShift = currFrame.Format.BitDepth - 8;
        int numPlanes = PostFilterFrames.NumPlanes(currFrame);
        if (scratch.Directions.Length < 8 * (miCols >> 1))
        {
            scratch.Directions = new byte[8 * (miCols >> 1)];
        }

        // The 64x64 blocks of the row, and which of them have anything to filter in the plane at hand.
        int chunks = (miCols + 15) >> 4;
        Span<bool> filtered = stackalloc bool[chunks];
        for (int plane = 0; plane < numPlanes; plane++)
        {
            int subX = plane == 0 ? 0 : currFrame.Format.ChromaShiftX;
            int subY = plane == 0 ? 0 : currFrame.Format.ChromaShiftY;
            int unitX = 4 >> subX, unitY = 4 >> subY;
            int blockWidth = 2 * unitX, blockHeight = 2 * unitY;
            int width = miCols * unitX;
            int height = miRows * unitY;
            PlaneView<T> source = new(currFrame, (VideoPlane)plane, width, height);
            PlaneView<T> destination = new(cdefFrame, (VideoPlane)plane, width, height);
            int top = row64 * 16 * unitY;
            int rows = Math.Min(16 * unitY, height - top);

            ReadOnlySpan<int> primary = plane == 0 ? p.CdefYPriStrength.Span : p.CdefUvPriStrength.Span;
            ReadOnlySpan<int> secondary = plane == 0 ? p.CdefYSecStrength.Span : p.CdefUvSecStrength.Span;
            bool any = false;
            for (int i = 0; i < chunks; i++)
            {
                // An index without a strength counts, so that the blocks below see and refuse it.
                int idx = cdefIdx[(row64 * p.CdefIdxStride) + i];
                filtered[i] = idx != -1 && ((uint)idx >= (uint)primary.Length || (primary[idx] | secondary[idx]) != 0
                    || (plane == 0 && numPlanes > 1 && p.CdefUvPriStrength.Span[idx] != 0));
                any |= filtered[i];
            }

            if (!any)
            {
                for (int i = 0; i < rows; i++)
                {
                    source.Row(top + i).CopyTo(destination.Row(top + i));
                }

                continue;
            }

            // Column x of the plane is at x + 8 of a line, so that the copy can run past both ends.
            int stride = width + 32;
            if (scratch.Rows.Length < stride * (64 + (2 * Border)))
            {
                scratch.Rows = new short[stride * (64 + (2 * Border))];
            }

            Span<short> lines = scratch.Rows.AsSpan(0, stride * (rows + (2 * Border)));
            for (int i = -Border; i < rows + Border; i++)
            {
                Span<short> line = lines.Slice((i + Border) * stride, stride);
                int y = top + i;
                if ((uint)y >= (uint)height)
                {
                    line.Fill(Outside);
                    continue;
                }

                line[..8].Fill(Outside);
                line[(8 + width)..].Fill(Outside);

                // Only what the blocks to be filtered read: their columns and the border on each side.
                int chunkWidth = 16 * unitX;
                for (int first = 0; first < chunks; first++)
                {
                    if (!filtered[first])
                    {
                        continue;
                    }

                    int end = first + 1;
                    while (end < chunks && filtered[end])
                    {
                        end++;
                    }

                    int from = Math.Max(0, (first * chunkWidth) - Border);
                    int to = Math.Min(width, (end * chunkWidth) + Border);
                    Widen(source.Row(y)[from..to], line[(8 + from)..]);
                    first = end;
                }

                if (i >= 0 && i < rows)
                {
                    source.Row(y).CopyTo(destination.Row(y));
                }
            }

            for (int r = row64 * 16; r < Math.Min(miRows, (row64 + 1) * 16); r += 2)
            {
                for (int c = 0; c < miCols; c += 2)
                {
                    int idx = cdefIdx[((r >> 4) * p.CdefIdxStride) + (c >> 4)];
                    if (idx == -1 || !filtered[c >> 4])
                    {
                        continue;
                    }

                    if ((uint)idx >= (uint)p.CdefYPriStrength.Length)
                    {
                        throw new ArgumentException("cdef_idx names a strength that does not exist.", nameof(p));
                    }

                    int above = r * p.SkipsStride;
                    int below = above + p.SkipsStride;
                    if (skips[above + c] && skips[below + c] && skips[above + c + 1] && skips[below + c + 1])
                    {
                        continue;
                    }

                    int slot = (((r & 15) >> 1) * (miCols >> 1)) + (c >> 1);
                    int priStr = (plane == 0 ? p.CdefYPriStrength.Span[idx] : p.CdefUvPriStrength.Span[idx]) << coeffShift;
                    int secStr = (plane == 0 ? p.CdefYSecStrength.Span[idx] : p.CdefUvSecStrength.Span[idx]) << coeffShift;
                    int variance = 0;

                    // The direction comes from luma, which comes first; chroma may want it where luma does not filter.
                    if (plane == 0 && (priStr != 0 || (numPlanes > 1 && p.CdefUvPriStrength.Span[idx] != 0)))
                    {
                        ref T luma = ref MemoryMarshal.GetReference(source.Row((r * 4) + 7).Slice(c * 4, 8));
                        luma = ref Unsafe.Subtract(ref luma, 7 * source.Stride);
                        scratch.Directions[slot] = (byte)DirectionVector(ref luma, source.Stride, coeffShift, out variance);
                    }

                    if (priStr == 0 && secStr == 0)
                    {
                        continue;
                    }

                    int dir = priStr == 0 ? 0 : ChromaDirection(scratch.Directions[slot], subX, subY);
                    if (plane == 0)
                    {
                        int varStr = (variance >> 6) != 0 ? Math.Min(BitOperations.Log2((uint)(variance >> 6)), 12) : 0;
                        priStr = variance != 0 ? ((priStr * (4 + varStr)) + 8) >> 4 : 0;
                    }

                    int damping = p.CdefDamping + coeffShift - (plane == 0 ? 0 : 1);

                    int x0 = c * unitX;
                    int y0 = (r * unitY) - top;
                    ref short at = ref lines.Slice(((y0 + Border) * stride) + x0 + 8, ((blockHeight - 1) * stride) + blockWidth)[0];
                    ref T to = ref MemoryMarshal.GetReference(destination.Row(top + y0).Slice(x0, blockWidth));
                    Filter(ref at, stride, ref to, destination.Stride, blockWidth, blockHeight, priStr, secStr, damping, dir, coeffShift, bits);
                }
            }
        }
    }

    internal static void Widen<T>(Span<T> source, Span<short> destination)
        where T : unmanaged
    {
        if (Unsafe.SizeOf<T>() == 2)
        {
            MemoryMarshal.Cast<T, short>(source).CopyTo(destination);
            return;
        }

        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(source);
        destination = destination[..bytes.Length];
        int i = 0;
        if (bytes.Length >= 16)
        {
            for (; i <= bytes.Length - 16; i += 16)
            {
                Vector128<byte> value = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(bytes), (nuint)i);
                Vector128.WidenLower(value).AsInt16().StoreUnsafe(ref destination[0], (nuint)i);
                Vector128.WidenUpper(value).AsInt16().StoreUnsafe(ref destination[0], (nuint)(i + 8));
            }
        }

        for (; i < bytes.Length; i++)
        {
            destination[i] = bytes[i];
        }
    }

    /// <summary>The filter process (section 7.15.3) for one block; <paramref name="source"/> is its first sample among the widened lines.</summary>
    internal static void Filter<T>(
        ref short source, int sourceStride, ref T destination, int destinationStride, int width, int height, int priStr, int secStr,
        int damping, int dir, int coeffShift, int bits)
        where T : unmanaged
    {
        if (width == 8 && bits >= 256)
        {
            Filter<Av1Lanes256, T>(ref source, sourceStride, ref destination, destinationStride, width, height, priStr, secStr, damping, dir, coeffShift);
        }
        else
        {
            Filter<Av1Lanes128, T>(ref source, sourceStride, ref destination, destinationStride, width, height, priStr, secStr, damping, dir, coeffShift);
        }
    }

    // Eight lanes hold a row of an 8 wide block or two rows of a 4 wide one; sixteen hold two rows of an 8 wide one.
    [SkipLocalsInit, MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Filter<TLanes, T>(
        ref short source, int sourceStride, ref T destination, int destinationStride, int width, int height, int priStr, int secStr,
        int damping, int dir, int coeffShift)
        where TLanes : struct, IAv1Lanes<TLanes>
        where T : unmanaged
    {
        int taps = ((priStr >> coeffShift) & 1) * 2;
        TLanes priTap0 = TLanes.Create((short)CdefPriTaps[taps]), priTap1 = TLanes.Create((short)CdefPriTaps[taps + 1]);
        TLanes secTap0 = TLanes.Create((short)CdefSecTaps[taps]), secTap1 = TLanes.Create((short)CdefSecTaps[taps + 1]);
        TLanes priThreshold = TLanes.Create((short)priStr), secThreshold = TLanes.Create((short)secStr);
        int priShift = priStr == 0 ? 0 : Math.Max(0, damping - BitOperations.Log2((uint)priStr));
        int secShift = secStr == 0 ? 0 : Math.Max(0, damping - BitOperations.Log2((uint)secStr));
        int pri0 = LineOffset(dir, 0, sourceStride), pri1 = LineOffset(dir, 1, sourceStride);
        int left0 = LineOffset((dir + 6) & 7, 0, sourceStride), left1 = LineOffset((dir + 6) & 7, 1, sourceStride);
        int right0 = LineOffset((dir + 2) & 7, 0, sourceStride), right1 = LineOffset((dir + 2) & 7, 1, sourceStride);
        int rowsAtOnce = TLanes.Count / width;
        TLanes zero = TLanes.Create(0);
        TLanes outside = TLanes.Create(Outside);
        TLanes eight = TLanes.Create(8);
        Unsafe.SkipInit(out Vector256<short> gathered);
        ref short gather = ref Unsafe.As<Vector256<short>, short>(ref gathered);
        for (int row = 0; row < height; row += rowsAtOnce)
        {
            ref short line = ref Unsafe.Add(ref source, row * sourceStride);
            TLanes x = Gather<TLanes>(ref line, sourceStride, width);
            TLanes sum = zero, low = x, high = x;

            Pair<TLanes>(ref line, pri0, sourceStride, width, x, priThreshold, priShift, priTap0, outside, ref sum, ref low, ref high);
            Pair<TLanes>(ref line, pri1, sourceStride, width, x, priThreshold, priShift, priTap1, outside, ref sum, ref low, ref high);
            Pair<TLanes>(ref line, left0, sourceStride, width, x, secThreshold, secShift, secTap0, outside, ref sum, ref low, ref high);
            Pair<TLanes>(ref line, left1, sourceStride, width, x, secThreshold, secShift, secTap1, outside, ref sum, ref low, ref high);
            Pair<TLanes>(ref line, right0, sourceStride, width, x, secThreshold, secShift, secTap0, outside, ref sum, ref low, ref high);
            Pair<TLanes>(ref line, right1, sourceStride, width, x, secThreshold, secShift, secTap1, outside, ref sum, ref low, ref high);

            // (8 + sum - (sum < 0)) >> 4
            sum = TLanes.ShiftRight(TLanes.Add(TLanes.Add(sum, TLanes.ShiftRight(sum, 15)), eight), 4);
            TLanes result = TLanes.Min(TLanes.Max(TLanes.Add(x, sum), low), high);
            TLanes.Store(result, ref gather);
            for (int i = 0; i < TLanes.Count; i += width)
            {
                Put(ref Unsafe.Add(ref gather, i), ref Unsafe.Add(ref destination, (row + (i / width)) * destinationStride), width);
            }
        }
    }

    // The two samples at plus and minus one offset.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Pair<TLanes>(
        ref short line, int offset, int stride, int width, TLanes x, TLanes threshold, int shift, TLanes tap,
        TLanes outside, ref TLanes sum, ref TLanes low, ref TLanes high)
        where TLanes : struct, IAv1Lanes<TLanes>
    {
        Tap(Gather<TLanes>(ref Unsafe.Add(ref line, offset), stride, width), x, threshold, shift, tap, outside, ref sum, ref low, ref high);
        Tap(Gather<TLanes>(ref Unsafe.Subtract(ref line, offset), stride, width), x, threshold, shift, tap, outside, ref sum, ref low, ref high);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Tap<TLanes>(
        TLanes sample, TLanes x, TLanes threshold, int shift, TLanes tap, TLanes outside, ref TLanes sum, ref TLanes low,
        ref TLanes high)
        where TLanes : struct, IAv1Lanes<TLanes>
    {
        TLanes zero = TLanes.Create(0);
        low = TLanes.Min(low, sample);
        high = TLanes.Max(high, TLanes.ClearEqual(sample, outside));
        TLanes difference = TLanes.Subtract(sample, x);
        TLanes magnitude = TLanes.Max(difference, TLanes.Subtract(zero, difference));
        TLanes limited = TLanes.Min(TLanes.Max(TLanes.Subtract(threshold, TLanes.ShiftRight(magnitude, shift)), zero), magnitude);
        TLanes constrained = TLanes.Max(TLanes.Min(difference, limited), TLanes.Subtract(zero, limited));
        sum = TLanes.Add(sum, TLanes.Multiply(constrained, tap));
    }

    // TLanes.Count samples of consecutive rows.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TLanes Gather<TLanes>(ref short line, int stride, int width)
        where TLanes : struct, IAv1Lanes<TLanes> =>
        width < TLanes.Count ? TLanes.Halves(ref line, ref Unsafe.Add(ref line, stride)) : TLanes.Load(ref line);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put<T>(ref short source, ref T destination, int width)
        where T : unmanaged
    {
        ref byte to = ref Unsafe.As<T, byte>(ref destination);
        ref byte from = ref Unsafe.As<short, byte>(ref source);
        if (Unsafe.SizeOf<T>() == 2)
        {
            Unsafe.CopyBlockUnaligned(ref to, ref from, (uint)(2 * width));
            return;
        }

        Vector128<ushort> value = width == 8
            ? Vector128.LoadUnsafe(ref from).AsUInt16()
            : Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref from)).AsUInt16();
        ulong bytes = Vector128.Narrow(value, value).AsUInt64().ToScalar();
        if (width == 8)
        {
            Unsafe.WriteUnaligned(ref to, bytes);
        }
        else
        {
            Unsafe.WriteUnaligned(ref to, (uint)bytes);
        }
    }

    private static int LineOffset(int dir, int k, int stride)
    {
        int at = ((dir * 2) + k) * 2;
        return (CdefDirections[at] * stride) + CdefDirections[at + 1];
    }

    /// <summary>The CDEF direction process, section 7.15.2, for the 8x8 block of luma samples at the reference.</summary>
    [SkipLocalsInit, MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static int DirectionVector<T>(ref T block, int stride, int coeffShift, out int variance)
        where T : unmanaged
    {
        // Eight lines of 15 or 11 sums each, in 16 lanes a line.
        Span<short> partial = stackalloc short[8 * 16];
        partial.Clear();
        ref short sums = ref partial[0];
        Vector128<short> half = Vector128.Create((short)128);
        Vector128<short> reversed = Vector128.Create((short)7, 6, 5, 4, 3, 2, 1, 0);
        Vector128<short> ones = Vector128<short>.One;
        Vector128<short> columns = Vector128<short>.Zero;
        Vector128<short> pairOfRows = default;
        for (int i = 0; i < 8; i++)
        {
            ref T from = ref Unsafe.Add(ref block, i * stride);
            Vector128<short> row = Unsafe.SizeOf<T>() == 1
                ? Av1Lanes128.Widen(ref Unsafe.As<T, byte>(ref from)).Value
                : Vector128.LoadUnsafe(ref Unsafe.As<T, short>(ref from));
            row = (row >> coeffShift) - half;
            Vector128<short> backwards = Vector128.Shuffle(row, reversed);
            columns += row;

            // Sums of neighbouring columns: row[2j] + row[2j + 1], in the low four lanes.
            Vector128<int> pairs = Av1Lanes128.Madd(new(row), new(ones)).Value.AsInt32();
            Vector128<short> halved = Vector128.Narrow(pairs, Vector128<int>.Zero);
            Vector128<short> halvedBack = Vector128.Shuffle(halved, Vector128.Create((short)3, 2, 1, 0, 4, 5, 6, 7));

            Add(ref sums, (0 * 16) + i, row);
            Add(ref sums, (1 * 16) + i, halved);
            partial[(2 * 16) + i] = Vector128.Sum(row);
            Add(ref sums, (3 * 16) + i, halvedBack);
            Add(ref sums, (4 * 16) + i, backwards);
            if ((i & 1) == 0)
            {
                pairOfRows = row;
            }
            else
            {
                // Rows i - 1 and i share a shift in lines 5 and 7.
                Vector128<short> both = pairOfRows + row;
                Add(ref sums, (5 * 16) + 3 - (i >> 1), both);
                Add(ref sums, (7 * 16) + (i >> 1), both);
            }
        }

        columns.StoreUnsafe(ref sums, 6 * 16);

        Span<int> cost = stackalloc int[8];
        for (int k = 0; k < 8; k++)
        {
            ReadOnlySpan<int> weights = DirectionWeights.AsSpan(((k & 1) != 0 ? 1 : (k & 2) != 0 ? 2 : 0) * 16, 16);
            Vector128<short> low = Vector128.LoadUnsafe(ref sums, (nuint)(k * 16));
            Vector128<short> high = Vector128.LoadUnsafe(ref sums, (nuint)((k * 16) + 8));
            Vector128<int> total = Weighted(Vector128.WidenLower(low), Vector128.Create(weights[..4]))
                + Weighted(Vector128.WidenUpper(low), Vector128.Create(weights[4..8]))
                + Weighted(Vector128.WidenLower(high), Vector128.Create(weights[8..12]))
                + Weighted(Vector128.WidenUpper(high), Vector128.Create(weights[12..]));
            cost[k] = Vector128.Sum(total);
        }

        int bestCost = 0;
        int yDir = 0;
        for (int i = 0; i < 8; i++)
        {
            if (cost[i] > bestCost)
            {
                bestCost = cost[i];
                yDir = i;
            }
        }

        variance = (bestCost - cost[(yDir + 4) & 7]) >> 10;
        return yDir;
    }

    // Div_Table by position along a line: the diagonals of 15 sums, the half slopes of 11 and the straight lines of 8.
    private static readonly int[] DirectionWeights =
    [
        840, 420, 280, 210, 168, 140, 120, 105, 120, 140, 168, 210, 280, 420, 840, 0,
        420, 210, 140, 105, 105, 105, 105, 105, 140, 210, 420, 0, 0, 0, 0, 0,
        105, 105, 105, 105, 105, 105, 105, 105, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(ref short sums, int at, Vector128<short> value) =>
        (Vector128.LoadUnsafe(ref sums, (nuint)at) + value).StoreUnsafe(ref sums, (nuint)at);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Weighted(Vector128<int> sum, Vector128<int> weight) => sum * sum * weight;
}
