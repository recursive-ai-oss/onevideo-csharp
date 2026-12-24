using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using RecursiveAI.OneVideo.Av1.Kernels;

namespace RecursiveAI.OneVideo.Av1;

/// <summary>The loop filter process of section 7.14.</summary>
internal static class LoopFilter
{
    /// <summary>
    /// Filters the edges in a band of mode info rows, both multiples of 16 or the frame's end. Bands of a frame must be
    /// filtered from the top down: the horizontal edge at a band's top changes rows of the band above.
    /// </summary>
    /// <param name="bits">0 for the specification's steps one sample at a time.</param>
    public static void ApplyRows<TPixel>(
        FrameHeader header, SequenceHeader sequence, FrameBlocks blocks, VideoFrame frame, int bits, int firstRow, int endRow)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        for (int plane = 0; plane < sequence.NumPlanes; plane++)
        {
            if (plane != 0 && header.LoopFilterLevel[1 + plane] == 0)
            {
                continue;
            }

            int stride = frame.GetLayout((VideoPlane)plane).Stride;
            Span<TPixel> samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, TPixel>(frame.PlaneBytes((VideoPlane)plane));
            int rowStep = plane == 0 ? 1 : 1 << sequence.SubsamplingY;
            int colStep = plane == 0 ? 1 : 1 << sequence.SubsamplingX;
            for (int pass = 0; pass < 2; pass++)
            {
                if (bits == 0)
                {
                    for (int row = firstRow; row < endRow; row += rowStep)
                    {
                        for (int col = 0; col < header.MiCols; col += colStep)
                        {
                            Edge(header, sequence, blocks, samples, stride, plane, pass, row, col);
                        }
                    }
                }
                else if (pass == 0)
                {
                    // Vertical edges: two pieces one below the other, columns left to right. A column inside the transform block
                    // of both has no edge, so each step goes to where the narrower one ends.
                    for (int row = firstRow; row < endRow; row += 2 * rowStep)
                    {
                        LevelCache cache = new();
                        for (int col = 0; col < header.MiCols;)
                        {
                            Piece first = Describe(header, sequence, blocks, plane, pass, row, col, ref cache, out int size);
                            Piece second = default;
                            if (row + rowStep < header.MiRows)
                            {
                                second = Describe(header, sequence, blocks, plane, pass, row + rowStep, col, ref cache, out int other);
                                size = Math.Min(size, other);
                            }

                            Pair(header, first, second, samples, stride, plane, pass, sequence.BitDepth);
                            col = Next(col, size, colStep);
                        }
                    }
                }
                else
                {
                    // Horizontal edges: two pieces side by side, rows top to bottom. Columns do not touch each other.
                    for (int col = 0; col < header.MiCols; col += 2 * colStep)
                    {
                        LevelCache cache = new();
                        for (int row = firstRow; row < endRow;)
                        {
                            Piece first = Describe(header, sequence, blocks, plane, pass, row, col, ref cache, out int size);
                            Piece second = default;
                            if (col + colStep < header.MiCols)
                            {
                                second = Describe(header, sequence, blocks, plane, pass, row, col + colStep, ref cache, out int other);
                                size = Math.Min(size, other);
                            }

                            Pair(header, first, second, samples, stride, plane, pass, sequence.BitDepth);
                            row = Next(row, size, rowStep);
                        }
                    }
                }
            }
        }
    }

    // The mode info position where the transform block at `position`, `size` 4x4 blocks of its plane long, ends. `step` is
    // the mode info positions to one 4x4 block of the plane, 1 or 2; transform blocks are aligned to their size.
    private static int Next(int position, int size, int step)
    {
        int shift = step >> 1;
        return (((position >> shift) | (size - 1)) + 1) << shift;
    }

    // One 4-sample piece of an edge: the first sample after it, and how it is filtered. A filter size of 0 is none.
    private readonly record struct Piece(int Start, int FilterSize, int Level);

    // The level of the last block seen: neighbouring pieces mostly share their block.
    private struct LevelCache
    {
        private int _position;
        private int _level;
        private bool _held;

        public int Level(FrameHeader header, FrameBlocks blocks, int position, int plane, int pass)
        {
            if (!_held || position != _position)
            {
                _held = true;
                _position = position;
                _level = LoopFilter.Level(header, ref blocks.Blocks[position], plane, pass);
            }

            return _level;
        }
    }

    private static Piece Describe(
        FrameHeader header, SequenceHeader sequence, FrameBlocks blocks, int plane, int pass, int row, int col, ref LevelCache cache, out int size)
    {
        // In 4x4 blocks of the plane, along the direction the edges are crossed.
        size = 1;
        int subX = plane > 0 ? sequence.SubsamplingX : 0;
        int subY = plane > 0 ? sequence.SubsamplingY : 0;
        int dx = pass == 0 ? 1 : 0;
        int dy = pass == 1 ? 1 : 0;
        int x = col * 4;
        int y = row * 4;
        row |= subY;
        col |= subX;
        if (x >= header.FrameWidth || y >= header.FrameHeight || (pass == 0 && x == 0) || (pass == 1 && y == 0))
        {
            return default;
        }

        int xP = x >> subX;
        int yP = y >> subY;
        int prevRow = row - (dy << subY);
        int prevCol = col - (dx << subX);
        int txSz = blocks.LoopfilterTxSizes[plane][((row >> subY) * blocks.Stride) + (col >> subX)];
        int length = pass == 0 ? Av1Tables.TxWidth[txSz] : Av1Tables.TxHeight[txSz];
        size = length >> 2;
        if ((pass == 0 ? xP : yP) % length != 0)
        {
            return default;
        }

        int position = blocks.Grid[(row * blocks.Stride) + col];
        ref BlockInfo block = ref blocks.Blocks[position];
        ref BlockInfo previous = ref blocks.At(prevRow, prevCol);
        int planeSize = plane == 0 ? block.MiSize : Av1Tables.SubsampledSize[(block.MiSize * 4) + (subX * 2) + subY];
        bool isBlockEdge = pass == 0 ? xP % (4 * Av1Tables.Num4x4Wide[planeSize]) == 0 : yP % (4 * Av1Tables.Num4x4High[planeSize]) == 0;
        if (!isBlockEdge && block.Skip && block.Ref0 > Av1Constants.IntraFrame)
        {
            return default;
        }

        int prevTxSz = blocks.LoopfilterTxSizes[plane][((prevRow >> subY) * blocks.Stride) + (prevCol >> subX)];
        int baseSize = pass == 0
            ? Math.Min((int)Av1Tables.TxWidth[prevTxSz], Av1Tables.TxWidth[txSz])
            : Math.Min((int)Av1Tables.TxHeight[prevTxSz], Av1Tables.TxHeight[txSz]);
        int filterSize = Math.Min(plane == 0 ? 16 : 8, baseSize);
        int level = cache.Level(header, blocks, position, plane, pass);
        if (level == 0)
        {
            level = Level(header, ref previous, plane, pass);
        }

        if (level == 0)
        {
            return default;
        }

        return new Piece((yP << 16) | xP, filterSize, level);
    }

    private static void Edge<TPixel>(
        FrameHeader header, SequenceHeader sequence, FrameBlocks blocks, Span<TPixel> samples, int stride, int plane, int pass, int row, int col)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        LevelCache cache = new();
        Piece piece = Describe(header, sequence, blocks, plane, pass, row, col, ref cache, out _);
        if (piece.FilterSize == 0)
        {
            return;
        }

        Limits(header, piece.Level, out int limit, out int blimit, out int thresh);
        int step = pass == 0 ? 1 : stride;
        int along = pass == 0 ? stride : 1;
        int start = ((piece.Start >> 16) * stride) + (piece.Start & 0xFFFF);
        for (int i = 0; i < 4; i++)
        {
            Filter(samples, start + (i * along), step, plane, limit, blimit, thresh, piece.FilterSize, sequence.BitDepth);
        }
    }

    private static void Limits(FrameHeader header, int level, out int limit, out int blimit, out int thresh)
    {
        int sharpness = header.LoopFilterSharpness;
        int shift = sharpness > 4 ? 2 : sharpness > 0 ? 1 : 0;
        limit = sharpness > 0 ? Math.Clamp(level >> shift, 1, 9 - sharpness) : Math.Max(1, level >> shift);
        blimit = (2 * (level + 2)) + limit;
        thresh = level >> 4;
    }

    // Filters two neighbouring pieces, together when they take the same filter.
    private static void Pair<TPixel>(
        FrameHeader header, Piece first, Piece second, Span<TPixel> samples, int stride, int plane, int pass, int bitDepth)
        where TPixel : unmanaged
    {
        if (first.FilterSize != 0 && first.FilterSize == second.FilterSize)
        {
            Run(header, first, second, 2, samples, stride, plane, pass, bitDepth);
            return;
        }

        if (first.FilterSize != 0)
        {
            Run(header, first, first, 1, samples, stride, plane, pass, bitDepth);
        }

        if (second.FilterSize != 0)
        {
            Run(header, second, second, 1, samples, stride, plane, pass, bitDepth);
        }
    }

    private static void Run<TPixel>(
        FrameHeader header, Piece first, Piece second, int units, Span<TPixel> samples, int stride, int plane, int pass, int bitDepth)
        where TPixel : unmanaged
    {
        Limits(header, first.Level, out int limit, out int blimit, out int thresh);
        Vector128<short> limits = Vector128.Create((short)limit);
        Vector128<short> blimits = Vector128.Create((short)blimit);
        Vector128<short> threshes = Vector128.Create((short)thresh);
        if (second.Level != first.Level)
        {
            Limits(header, second.Level, out limit, out blimit, out thresh);
            limits = Vector128.Create(limits.GetLower(), Vector64.Create((short)limit));
            blimits = Vector128.Create(blimits.GetLower(), Vector64.Create((short)blimit));
            threshes = Vector128.Create(threshes.GetLower(), Vector64.Create((short)thresh));
        }

        // The kernels check nothing: take the piece's whole neighbourhood from the plane first.
        int x = first.Start & 0xFFFF;
        int y = first.Start >> 16;
        int reach = first.FilterSize == 16 ? 8 : 4;
        int across = pass == 0 ? 1 : stride;
        int along = pass == 0 ? stride : 1;
        int start = (y * stride) + x;
        int low = start - (Math.Min(reach, pass == 0 ? x : y) * across);
        int last = start + (((units * 4) - 1) * along) + (((pass == 0 ? reach : first.FilterSize == 4 ? 2 : reach) - 1) * across);
        ref TPixel q0 = ref Unsafe.Add(ref MemoryMarshal.GetReference(samples[low..(last + 1)]), start - low);
        if (pass == 0)
        {
            Av1LoopFilterKernel.Vertical(ref q0, stride, units, plane, first.FilterSize, limits, blimits, threshes, bitDepth);
        }
        else
        {
            Av1LoopFilterKernel.Horizontal(ref q0, stride, units, plane, first.FilterSize, limits, blimits, threshes, bitDepth);
        }
    }

    private static int Level(FrameHeader header, ref BlockInfo block, int plane, int pass)
    {
        int index = plane == 0 ? pass : plane + 1;
        int deltaLf = block.DeltaLf[header.DeltaLfMulti ? index : 0];
        int level = Math.Clamp(deltaLf + header.LoopFilterLevel[index], 0, 63);
        int feature = 1 + index;
        if (header.SegFeatureActive(block.SegmentId, feature))
        {
            level = Math.Clamp(level + header.FeatureData[(block.SegmentId * 8) + feature], 0, 63);
        }

        if (header.LoopFilterDeltaEnabled)
        {
            int shift = level >> 5;
            int reference = block.Ref0;
            if (reference == Av1Constants.IntraFrame)
            {
                level += header.LoopFilterRefDeltas[Av1Constants.IntraFrame] << shift;
            }
            else if (reference > Av1Constants.IntraFrame)
            {
                int mode = block.YMode;
                int modeType = mode >= Av1Constants.NearestMv && mode != Av1Constants.GlobalMv && mode != Av1Constants.GlobalGlobalMv ? 1 : 0;
                level += (header.LoopFilterRefDeltas[reference] << shift) + (header.LoopFilterModeDeltas[modeType] << shift);
            }

            level = Math.Clamp(level, 0, 63);
        }

        return level;
    }

    // The sample filtering process for one position: q0 is at `at`, `step` crosses the edge.
    internal static void Filter<TPixel>(Span<TPixel> s, int at, int step, int plane, int limit, int blimit, int thresh, int filterSize, int bitDepth)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int q0 = int.CreateTruncating(s[at]);
        int q1 = int.CreateTruncating(s[at + step]);
        int p0 = int.CreateTruncating(s[at - step]);
        int p1 = int.CreateTruncating(s[at - (2 * step)]);
        int scale = bitDepth - 8;
        int filterLen = filterSize == 4 ? 4 : plane != 0 ? 6 : filterSize == 8 ? 8 : 16;
        int limitBd = limit << scale;
        if (Math.Abs(p1 - p0) > limitBd || Math.Abs(q1 - q0) > limitBd
            || (Math.Abs(p0 - q0) * 2) + (Math.Abs(p1 - q1) / 2) > blimit << scale)
        {
            return;
        }

        int p2 = 0;
        int q2 = 0;
        int p3 = 0;
        int q3 = 0;
        if (filterLen >= 6)
        {
            p2 = int.CreateTruncating(s[at - (3 * step)]);
            q2 = int.CreateTruncating(s[at + (2 * step)]);
            if (Math.Abs(p2 - p1) > limitBd || Math.Abs(q2 - q1) > limitBd)
            {
                return;
            }
        }

        if (filterLen >= 8)
        {
            p3 = int.CreateTruncating(s[at - (4 * step)]);
            q3 = int.CreateTruncating(s[at + (3 * step)]);
            if (Math.Abs(p3 - p2) > limitBd || Math.Abs(q3 - q2) > limitBd)
            {
                return;
            }
        }

        int flat = 1 << scale;
        bool flatMask = false;
        if (filterSize >= 8)
        {
            flatMask = Math.Abs(p1 - p0) <= flat && Math.Abs(q1 - q0) <= flat && Math.Abs(p2 - p0) <= flat && Math.Abs(q2 - q0) <= flat
                && (filterLen < 8 || (Math.Abs(p3 - p0) <= flat && Math.Abs(q3 - q0) <= flat));
        }

        if (!flatMask)
        {
            bool hev = Math.Abs(p1 - p0) > thresh << scale || Math.Abs(q1 - q0) > thresh << scale;
            Narrow(s, at, step, hev, bitDepth);
            return;
        }

        bool flat2 = false;
        if (filterSize >= 16)
        {
            flat2 = true;
            for (int i = 4; i <= 6; i++)
            {
                if (Math.Abs(int.CreateTruncating(s[at - ((i + 1) * step)]) - p0) > flat
                    || Math.Abs(int.CreateTruncating(s[at + (i * step)]) - q0) > flat)
                {
                    flat2 = false;
                }
            }
        }

        Wide(s, at, step, plane, filterSize == 8 || !flat2 ? 3 : 4);
    }

    private static void Narrow<TPixel>(Span<TPixel> s, int at, int step, bool hev, int bitDepth)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int offset = 0x80 << (bitDepth - 8);
        int low = -(1 << (bitDepth - 1));
        int high = (1 << (bitDepth - 1)) - 1;
        int qs0 = int.CreateTruncating(s[at]) - offset;
        int qs1 = int.CreateTruncating(s[at + step]) - offset;
        int ps0 = int.CreateTruncating(s[at - step]) - offset;
        int ps1 = int.CreateTruncating(s[at - (2 * step)]) - offset;
        int filter = hev ? Math.Clamp(ps1 - qs1, low, high) : 0;
        filter = Math.Clamp(filter + (3 * (qs0 - ps0)), low, high);
        int filter1 = Math.Clamp(filter + 4, low, high) >> 3;
        int filter2 = Math.Clamp(filter + 3, low, high) >> 3;
        s[at] = TPixel.CreateTruncating(Math.Clamp(qs0 - filter1, low, high) + offset);
        s[at - step] = TPixel.CreateTruncating(Math.Clamp(ps0 + filter2, low, high) + offset);
        if (!hev)
        {
            filter = (filter1 + 1) >> 1;
            s[at + step] = TPixel.CreateTruncating(Math.Clamp(qs1 - filter, low, high) + offset);
            s[at - (2 * step)] = TPixel.CreateTruncating(Math.Clamp(ps1 + filter, low, high) + offset);
        }
    }

    private static void Wide<TPixel>(Span<TPixel> s, int at, int step, int plane, int log2Size)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int n = log2Size == 4 ? 6 : plane == 0 ? 3 : 2;
        int n2 = log2Size == 3 && plane == 0 ? 0 : 1;
        Span<int> source = stackalloc int[16];
        for (int i = -(n + 1); i <= n; i++)
        {
            source[i + 7] = int.CreateTruncating(s[at + (i * step)]);
        }

        for (int i = -n; i < n; i++)
        {
            int t = 0;
            for (int j = -n; j <= n; j++)
            {
                int p = Math.Clamp(i + j, -(n + 1), n);
                t += source[p + 7] * (Math.Abs(j) <= n2 ? 2 : 1);
            }

            s[at + (i * step)] = TPixel.CreateTruncating((t + (1 << (log2Size - 1))) >> log2Size);
        }
    }
}
