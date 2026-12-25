using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RecursiveAI.OneVideo.Av1.Kernels;
using T = RecursiveAI.OneVideo.Av1.Av1Tables;

namespace RecursiveAI.OneVideo.Av1;

// Vector forms of the predictors. Every block width is a multiple of 4, so a row is whole vectors of the widest kind that
// fits it, up to the width asked for.
internal static partial class IntraPrediction
{
    // Sm_Weights_Tx_NxN widened, the block size n starting at n - 4.
    private static readonly int[] WideSmoothWeights = WidenSmoothWeights();

    // Intra_Filter_Taps turned round: for each mode, the 8 output positions' taps of each of the 7 inputs.
    private static readonly int[] FilterColumns = TurnFilterTaps();

    private static int[] WidenSmoothWeights()
    {
        int[] weights = new int[124];
        for (int log2 = 2; log2 <= 6; log2++)
        {
            ReadOnlySpan<byte> source = SmoothWeights(log2);
            for (int i = 0; i < 1 << log2; i++)
            {
                weights[(1 << log2) - 4 + i] = source[i];
            }
        }

        return weights;
    }

    private static int[] TurnFilterTaps()
    {
        ReadOnlySpan<sbyte> taps = T.IntraFilterTaps;
        int[] columns = new int[taps.Length];
        for (int mode = 0; mode < taps.Length / 56; mode++)
        {
            for (int n = 0; n < 8; n++)
            {
                for (int i = 0; i < 7; i++)
                {
                    columns[(mode * 56) + (i * 8) + n] = taps[(mode * 56) + (n * 7) + i];
                }
            }
        }

        return columns;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void PaethVector<TLanes, TPixel>(
        Span<TPixel> dst, int stride, ReadOnlySpan<int> above, ReadOnlySpan<int> left, int corner, int w, int h)
        where TLanes : struct, IAv1IntLanes<TLanes>
        where TPixel : unmanaged
    {
        ref int top = ref MemoryMarshal.GetReference(above[..w]);
        TLanes c = TLanes.Create(corner);
        for (int i = 0; i < h; i++)
        {
            ref TPixel row = ref MemoryMarshal.GetReference(dst.Slice(i * stride, w));
            TLanes l = TLanes.Create(left[i]);
            TLanes fromCorner = TLanes.Subtract(l, c);
            TLanes pTop = TLanes.Abs(fromCorner);
            for (int j = 0; j < w; j += TLanes.Count)
            {
                TLanes a = TLanes.Load(ref Unsafe.Add(ref top, j));
                TLanes across = TLanes.Subtract(a, c);
                TLanes pLeft = TLanes.Abs(across);
                TLanes pTopLeft = TLanes.Abs(TLanes.Add(across, fromCorner));
                TLanes other = TLanes.SelectLessOrEqual(pTop, pTopLeft, a, c);
                TLanes value = TLanes.SelectLessOrEqual(pLeft, TLanes.Min(pTop, pTopLeft), l, other);
                TLanes.Store(value, ref Unsafe.Add(ref row, j));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void SmoothVector<TLanes, TPixel>(
        Span<TPixel> dst, int stride, ReadOnlySpan<int> above, ReadOnlySpan<int> left, int mode, int w, int h)
        where TLanes : struct, IAv1IntLanes<TLanes>
        where TPixel : unmanaged
    {
        ref int top = ref MemoryMarshal.GetReference(above[..w]);
        ref int wx = ref MemoryMarshal.GetReference(WideSmoothWeights.AsSpan(w - 4, w));
        ReadOnlySpan<int> wy = WideSmoothWeights.AsSpan(h - 4, h);
        TLanes bottom = TLanes.Create(left[h - 1]);
        TLanes right = TLanes.Create(above[w - 1]);
        TLanes whole = TLanes.Create(256);
        bool vertical = mode != Av1Constants.SmoothHPred;
        bool horizontal = mode != Av1Constants.SmoothVPred;
        int shift = vertical && horizontal ? 9 : 8;
        TLanes round = TLanes.Create(1 << (shift - 1));
        for (int i = 0; i < h; i++)
        {
            ref TPixel row = ref MemoryMarshal.GetReference(dst.Slice(i * stride, w));
            TLanes weightY = TLanes.Create(wy[i]);
            TLanes fromBottom = TLanes.Multiply(TLanes.Create(256 - wy[i]), bottom);
            TLanes l = TLanes.Create(left[i]);
            for (int j = 0; j < w; j += TLanes.Count)
            {
                TLanes value = round;
                if (vertical)
                {
                    value = TLanes.Add(value, TLanes.Add(TLanes.Multiply(weightY, TLanes.Load(ref Unsafe.Add(ref top, j))), fromBottom));
                }

                if (horizontal)
                {
                    TLanes weightX = TLanes.Load(ref Unsafe.Add(ref wx, j));
                    value = TLanes.Add(
                        value, TLanes.Add(TLanes.Multiply(weightX, l), TLanes.Multiply(TLanes.Subtract(whole, weightX), right)));
                }

                TLanes.Store(TLanes.ShiftRight(value, shift), ref Unsafe.Add(ref row, j));
            }
        }
    }

    /// <summary>
    /// destination[ j ] = Round2( source[ j ] * ( 32 - shift ) + source[ j + 1 ] * shift, 5 ), the interpolation of the
    /// directional process along an edge that is not upsampled.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Interpolate<TLanes, TPixel>(ReadOnlySpan<int> source, int shift, Span<TPixel> destination)
        where TLanes : struct, IAv1IntLanes<TLanes>
        where TPixel : unmanaged
    {
        int count = destination.Length;
        source = source[..(count + 1)];
        if (count < TLanes.Count)
        {
            for (int j = 0; j < count; j++)
            {
                destination[j] = PostFilter.Sample.Store<TPixel>(((source[j] * (32 - shift)) + (source[j + 1] * shift) + 16) >> 5);
            }

            return;
        }

        ref int s = ref MemoryMarshal.GetReference(source);
        ref TPixel d = ref MemoryMarshal.GetReference(destination);
        TLanes near = TLanes.Create(32 - shift), far = TLanes.Create(shift), round = TLanes.Create(16);
        for (int j = 0; j < count; j += TLanes.Count)
        {
            // The last vector overlaps the one before it.
            int at = Math.Min(j, count - TLanes.Count);
            TLanes sum = TLanes.Add(
                TLanes.Multiply(TLanes.Load(ref Unsafe.Add(ref s, at)), near),
                TLanes.Multiply(TLanes.Load(ref Unsafe.Add(ref s, at + 1)), far));
            TLanes.Store(TLanes.ShiftRight(TLanes.Add(sum, round), 5), ref Unsafe.Add(ref d, at));
        }
    }

    // The angles below 90, which read the row above only.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DirectionalAbove<TLanes, TPixel>(Span<TPixel> dst, int stride, int[] aboveRow, int w, int h, int dx)
        where TLanes : struct, IAv1IntLanes<TLanes>
        where TPixel : unmanaged
    {
        int maxBase = w + h - 1;
        TPixel last = PostFilter.Sample.Store<TPixel>(aboveRow[Edge + maxBase]);
        for (int i = 0; i < h; i++)
        {
            int idx = (i + 1) * dx;
            int first = idx >> 6;
            int count = Math.Clamp(maxBase - first, 0, w);
            Span<TPixel> row = dst.Slice(i * stride, w);
            if (count > 0)
            {
                Interpolate<TLanes, TPixel>(aboveRow.AsSpan(Edge + first), (idx >> 1) & 0x1F, row[..count]);
            }

            row[count..].Fill(last);
        }
    }

    // The angles between 90 and 180: each row reads the column to the left up to some position and the row above from there.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DirectionalBoth<TLanes, TPixel>(
        Span<TPixel> dst, int stride, int[] aboveRow, int[] leftCol, int w, int h, int dx, int dy, int upsampleLeft)
        where TLanes : struct, IAv1IntLanes<TLanes>
        where TPixel : unmanaged
    {
        for (int i = 0; i < h; i++)
        {
            Span<TPixel> row = dst.Slice(i * stride, w);
            int start = -((i + 1) * dx);
            int offset = start >> 6;

            // The first column whose base in the row above, offset + j, is at least -1.
            int split = Math.Clamp(-1 - offset, 0, w);
            for (int j = 0; j < split; j++)
            {
                int idx = (i << 6) - ((j + 1) * dy);
                int b = idx >> (6 - upsampleLeft);
                int shift = ((idx << upsampleLeft) >> 1) & 0x1F;
                row[j] = PostFilter.Sample.Store<TPixel>(((leftCol[Edge + b] * (32 - shift)) + (leftCol[Edge + b + 1] * shift) + 16) >> 5);
            }

            if (split < w)
            {
                Interpolate<TLanes, TPixel>(aboveRow.AsSpan(Edge + offset + split), (start >> 1) & 0x1F, row[split..]);
            }
        }
    }

    // The angles above 180 read the left column only. Each column of the block is a run along it, so the block is predicted
    // turned on its side and then turned back.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DirectionalLeft<TLanes, TPixel>(Span<TPixel> dst, int stride, int[] leftCol, int w, int h, int dy)
        where TLanes : struct, IAv1IntLanes<TLanes>
        where TPixel : unmanaged
    {
        Span<ushort> buffer = stackalloc ushort[64 * 64];
        Span<TPixel> turned = MemoryMarshal.Cast<ushort, TPixel>(buffer)[..(w * h)];
        for (int j = 0; j < w; j++)
        {
            int idx = (j + 1) * dy;
            Interpolate<TLanes, TPixel>(leftCol.AsSpan(Edge + (idx >> 6)), (idx >> 1) & 0x1F, turned.Slice(j * h, h));
        }

        for (int i = 0; i < h; i++)
        {
            Span<TPixel> row = dst.Slice(i * stride, w);
            for (int j = 0; j < row.Length; j++)
            {
                row[j] = turned[(j * h) + i];
            }
        }
    }

    /// <summary>The 8 outputs of one 4x2 piece of recursive prediction, from its 7 neighbours.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FilterPiece<TLanes, TPixel>(Span<TPixel> top, Span<TPixel> bottom, ReadOnlySpan<int> p, int mode, int max)
        where TLanes : struct, IAv1IntLanes<TLanes>
        where TPixel : unmanaged
    {
        ref int columns = ref MemoryMarshal.GetReference(FilterColumns.AsSpan(mode * 56, 56));
        ref TPixel first = ref MemoryMarshal.GetReference(top[..4]);
        ref TPixel second = ref MemoryMarshal.GetReference(bottom[..4]);

        // With a negative sum the specification rounds the magnitude; either way the clip then gives 0.
        TLanes zero = TLanes.Create(0), high = TLanes.Create(max), eight = TLanes.Create(8);
        Span<TPixel> both = stackalloc TPixel[8];
        for (int at = 0; at < 8; at += TLanes.Count)
        {
            TLanes sum = eight;
            for (int i = 0; i < 7; i++)
            {
                sum = TLanes.Add(sum, TLanes.Multiply(TLanes.Load(ref Unsafe.Add(ref columns, (i * 8) + at)), TLanes.Create(p[i])));
            }

            TLanes value = TLanes.Min(TLanes.Max(TLanes.ShiftRight(sum, 4), zero), high);
            if (TLanes.Count == 4)
            {
                TLanes.Store(value, ref at == 0 ? ref first : ref second);
            }
            else
            {
                TLanes.Store(value, ref MemoryMarshal.GetReference(both));
                both[..4].CopyTo(top);
                both[4..].CopyTo(bottom);
            }
        }
    }
}
