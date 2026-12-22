using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// Block inter prediction (VP9 specification 8.5.2.4): an 8-tap horizontal then vertical filter over a reference plane, whose
/// samples outside the picture repeat its edges. Holds the scratch buffers, so one instance serves one thread.
/// </summary>
internal sealed class Vp9InterPrediction
{
    // A 64 wide block at a step of 80 sixteenths, plus the filter taps.
    private const int MaxFootprint = 324;

    private readonly int[] _intermediate = new int[64 * MaxFootprint];
    private readonly ushort[] _edge = new ushort[MaxFootprint * MaxFootprint];
    private readonly byte[] _pass = new byte[64 * 71];
    private ushort[]? _pass16;

    /// <summary>Use the scalar code only: what the vector kernels are checked against.</summary>
    internal bool Scalar { get; set; }

    /// <param name="source">The reference plane from sample (0, 0).</param>
    /// <param name="lastX">The last column of the reference picture.</param>
    /// <param name="startX">The position of the block's first sample in the reference, in sixteenths.</param>
    /// <param name="stepX">The distance between samples in the reference, in sixteenths; 16 when not scaling.</param>
    /// <param name="average">Average with what the destination holds: the second half of a compound prediction.</param>
    public void Predict<TPixel>(
        ReadOnlySpan<TPixel> source,
        int sourceStride,
        int lastX,
        int lastY,
        int startX,
        int startY,
        int stepX,
        int stepY,
        int width,
        int height,
        int filter,
        int bitDepth,
        Span<TPixel> destination,
        int destinationStride,
        bool average)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        bool vectors = (typeof(TPixel) == typeof(byte) || typeof(TPixel) == typeof(ushort)) && stepX == 16 && stepY == 16 && Vector128.IsHardwareAccelerated && !Scalar;

        // The samples read start this far before the block and run this far past it. The vector code leaves out the pass at a
        // whole sample position, so that a block at the picture's edge need not be padded for taps it does not use.
        int beforeX = vectors && (startX & 15) == 0 ? 0 : 3;
        int beforeY = vectors && (startY & 15) == 0 ? 0 : 3;
        int left = (startX >> 4) - beforeX;
        int top = (startY >> 4) - beforeY;
        int columns = (((startX & 15) + (stepX * (width - 1))) >> 4) + (beforeX == 0 ? 1 : 8);
        int rows = ((((height - 1) * stepY) + 15) >> 4) + (beforeY == 0 ? 1 : 8);
        ReadOnlySpan<TPixel> window;
        int stride;
        if (left >= 0 && top >= 0 && left + columns - 1 <= lastX && top + rows - 1 <= lastY)
        {
            window = source[((top * sourceStride) + left)..];
            stride = sourceStride;
        }
        else
        {
            Span<TPixel> edge = MemoryMarshal.Cast<ushort, TPixel>(_edge.AsSpan());
            for (int r = 0; r < rows; r++)
            {
                ReadOnlySpan<TPixel> from = source.Slice(Math.Clamp(top + r, 0, lastY) * sourceStride, lastX + 1);
                Span<TPixel> to = edge.Slice(r * columns, columns);
                int before = Math.Clamp(-left, 0, columns);
                int inside = Math.Clamp(lastX + 1 - left, 0, columns) - before;
                to[..before].Fill(from[0]);
                if (inside > 0)
                {
                    from.Slice(left + before, inside).CopyTo(to[before..]);
                }

                to[(before + Math.Max(inside, 0))..].Fill(from[lastX]);
            }

            window = edge;
            stride = columns;
        }

        if (vectors)
        {
            // Slicing checks that every sample the kernels touch exists.
            ReadOnlySpan<TPixel> from = window[..(((rows - 1) * stride) + columns)];
            Span<TPixel> into = destination[..(((height - 1) * destinationStride) + width)];
            if (typeof(TPixel) == typeof(byte))
            {
                PredictUnscaled(MemoryMarshal.AsBytes(from), stride, startX & 15, startY & 15, width, height, filter, MemoryMarshal.AsBytes(into), destinationStride, average);
            }
            else
            {
                PredictUnscaled16(
                    MemoryMarshal.Cast<TPixel, ushort>(from), stride, startX & 15, startY & 15, width, height, filter,
                    MemoryMarshal.Cast<TPixel, ushort>(into), destinationStride, average, (1 << bitDepth) - 1);
            }

            return;
        }

        // A whole sample position needs no filtering.
        if ((startX & 15) == 0 && (startY & 15) == 0 && stepX == 16 && stepY == 16)
        {
            for (int r = 0; r < height; r++)
            {
                ReadOnlySpan<TPixel> from = window.Slice(((r + 3) * stride) + 3, width);
                Span<TPixel> to = destination.Slice(r * destinationStride, width);
                if (!average)
                {
                    from.CopyTo(to);
                    continue;
                }

                for (int c = 0; c < width; c++)
                {
                    to[c] = TPixel.CreateTruncating((int.CreateTruncating(to[c]) + int.CreateTruncating(from[c]) + 1) >> 1);
                }
            }

            return;
        }

        int max = (1 << bitDepth) - 1;
        ReadOnlySpan<short> filters = Vp9Tables.SubpelFilters.Slice(filter * 16 * 8, 16 * 8);
        Span<int> intermediate = _intermediate;
        for (int r = 0; r < rows; r++)
        {
            ReadOnlySpan<TPixel> row = window.Slice(r * stride, columns);
            int position = startX & 15;
            for (int c = 0; c < width; c++, position += stepX)
            {
                ReadOnlySpan<TPixel> samples = row.Slice(position >> 4, 8);
                ReadOnlySpan<short> taps = filters.Slice((position & 15) * 8, 8);
                int sum = 0;
                for (int t = 0; t < 8; t++)
                {
                    sum += taps[t] * int.CreateTruncating(samples[t]);
                }

                intermediate[(r * width) + c] = Math.Clamp((sum + 64) >> 7, 0, max);
            }
        }

        for (int r = 0; r < height; r++)
        {
            int position = (startY & 15) + (stepY * r);
            int from = (position >> 4) * width;
            ReadOnlySpan<short> taps = filters.Slice((position & 15) * 8, 8);
            Span<TPixel> to = destination.Slice(r * destinationStride, width);
            for (int c = 0; c < width; c++)
            {
                int sum = 0;
                for (int t = 0; t < 8; t++)
                {
                    sum += taps[t] * intermediate[from + (t * width) + c];
                }

                int value = Math.Clamp((sum + 64) >> 7, 0, max);
                to[c] = TPixel.CreateTruncating(average ? (int.CreateTruncating(to[c]) + value + 1) >> 1 : value);
            }
        }
    }

    // Without scaling each pass has one filter, and a pass at a whole sample position copies, so it is left out.
    private void PredictUnscaled(
        ReadOnlySpan<byte> window, int stride, int fractionX, int fractionY, int width, int height, int filter, Span<byte> destination, int destinationStride, bool average)
    {
        ReadOnlySpan<short> filters = Vp9Tables.SubpelFilters.Slice(filter * 16 * 8, 16 * 8);
        ref byte source = ref MemoryMarshal.GetReference(window);
        ref byte target = ref MemoryMarshal.GetReference(destination);

        // The window starts at the first sample a pass needs: three before the block in each direction that is filtered.
        if (fractionX == 0 && fractionY == 0)
        {
            ref byte at = ref source;
            if (average)
            {
                Vp9InterKernels.Average(ref at, stride, ref target, destinationStride, width, height);
                return;
            }

            for (int r = 0; r < height; r++)
            {
                Unsafe.CopyBlockUnaligned(ref Unsafe.Add(ref target, r * destinationStride), ref Unsafe.Add(ref at, r * stride), (uint)width);
            }
        }
        else if (fractionY == 0)
        {
            Vp9InterKernels.Filter(
                ref source, stride, 1, ref target, destinationStride, width, height, filters.Slice(fractionX * 8, 8), average);
        }
        else if (fractionX == 0)
        {
            Vp9InterKernels.Filter(
                ref source, stride, stride, ref target, destinationStride, width, height, filters.Slice(fractionY * 8, 8), average);
        }
        else
        {
            ref byte pass = ref MemoryMarshal.GetArrayDataReference(_pass);
            Vp9InterKernels.Filter(ref source, stride, 1, ref pass, 64, width, height + 7, filters.Slice(fractionX * 8, 8), false);
            Vp9InterKernels.Filter(ref pass, 64, 64, ref target, destinationStride, width, height, filters.Slice(fractionY * 8, 8), average);
        }
    }

    private void PredictUnscaled16(
        ReadOnlySpan<ushort> window, int stride, int fractionX, int fractionY, int width, int height, int filter, Span<ushort> destination, int destinationStride, bool average, int max)
    {
        ReadOnlySpan<short> filters = Vp9Tables.SubpelFilters.Slice(filter * 16 * 8, 16 * 8);
        ref ushort source = ref MemoryMarshal.GetReference(window);
        ref ushort target = ref MemoryMarshal.GetReference(destination);

        // The window starts at the first sample a pass needs: three before the block in each direction that is filtered.
        if (fractionX == 0 && fractionY == 0)
        {
            ref ushort at = ref source;
            if (average)
            {
                Vp9InterKernels16.Average(ref at, stride, ref target, destinationStride, width, height);
                return;
            }

            for (int r = 0; r < height; r++)
            {
                Unsafe.CopyBlockUnaligned(
                    ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref target, r * destinationStride)),
                    ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref at, r * stride)),
                    (uint)width * 2);
            }
        }
        else if (fractionY == 0)
        {
            Vp9InterKernels16.Filter(
                ref source, stride, 1, ref target, destinationStride, width, height, filters.Slice(fractionX * 8, 8), average, max);
        }
        else if (fractionX == 0)
        {
            Vp9InterKernels16.Filter(
                ref source, stride, stride, ref target, destinationStride, width, height, filters.Slice(fractionY * 8, 8), average, max);
        }
        else
        {
            ref ushort pass = ref MemoryMarshal.GetArrayDataReference(_pass16 ??= new ushort[64 * 71]);
            Vp9InterKernels16.Filter(ref source, stride, 1, ref pass, 64, width, height + 7, filters.Slice(fractionX * 8, 8), false, max);
            Vp9InterKernels16.Filter(ref pass, 64, 64, ref target, destinationStride, width, height, filters.Slice(fractionY * 8, 8), average, max);
        }
    }
}
