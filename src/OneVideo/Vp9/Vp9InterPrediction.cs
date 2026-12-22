using System.Numerics;
using System.Runtime.InteropServices;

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
        int left = (startX >> 4) - 3;
        int top = (startY >> 4) - 3;
        int columns = (((startX & 15) + (stepX * (width - 1))) >> 4) + 8;
        int rows = ((((height - 1) * stepY) + 15) >> 4) + 8;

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
}
