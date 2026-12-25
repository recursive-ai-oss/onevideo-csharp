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
        // The mode info rows and columns that hold samples of the frame.
        int rows = (header.FrameHeight + 3) >> 2;
        int cols = (header.FrameWidth + 3) >> 2;
        endRow = Math.Min(endRow, rows);
        Span<byte> levels = stackalloc byte[Levels.Size];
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
                levels.Clear();
                Plane edges = new(header, sequence, blocks, plane, pass, levels);
                if (bits == 0)
                {
                    for (int row = firstRow; row < endRow; row += rowStep)
                    {
                        for (int col = 0; col < cols; col += colStep)
                        {
                            Edge(header, in edges, samples, stride, row, col, sequence.BitDepth);
                        }
                    }
                }
                else if (pass == 0)
                {
                    // Vertical edges: two pieces one below the other, columns left to right from the first inside the frame. A
                    // column inside the transform block of both has no edge, so each step goes to where the narrower one ends.
                    for (int row = firstRow; row < endRow; row += 2 * rowStep)
                    {
                        for (int col = colStep; col < cols;)
                        {
                            Piece first = edges.Describe(row, col, out int size);
                            Piece second = default;
                            if (row + rowStep < rows)
                            {
                                second = edges.Describe(row + rowStep, col, out int other);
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
                    for (int col = 0; col < cols; col += 2 * colStep)
                    {
                        for (int row = Math.Max(firstRow, rowStep); row < endRow;)
                        {
                            Piece first = edges.Describe(row, col, out int size);
                            Piece second = default;
                            if (col + colStep < cols)
                            {
                                second = edges.Describe(row, col + colStep, out int other);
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

    // The filter levels of one plane and direction by segment, reference and kind of mode, for blocks without a delta of their
    // own: each entry is the level and one, or 0 until it is asked for.
    private static class Levels
    {
        public const int Size = 8 * 9 * 2;
    }

    // What describing the edges of one plane in one direction needs.
    private readonly ref struct Plane
    {
        private readonly FrameHeader _header;
        private readonly ReadOnlySpan<byte> _txSizes;
        private readonly ReadOnlySpan<int> _grid;
        private readonly ReadOnlySpan<BlockInfo> _blocks;
        private readonly ReadOnlySpan<byte> _lengths;
        private readonly Span<byte> _levels;
        private readonly int _stride;
        private readonly int _subX;
        private readonly int _subY;
        private readonly int _plane;
        private readonly int _pass;
        private readonly int _index;
        private readonly int _widest;

        public Plane(FrameHeader header, SequenceHeader sequence, FrameBlocks blocks, int plane, int pass, Span<byte> levels)
        {
            _header = header;
            _txSizes = blocks.LoopfilterTxSizes[plane];
            _grid = blocks.Grid;
            _blocks = blocks.Blocks;
            _lengths = pass == 0 ? Av1Tables.TxWidth : Av1Tables.TxHeight;
            _levels = levels;
            _stride = blocks.Stride;
            _subX = plane > 0 ? sequence.SubsamplingX : 0;
            _subY = plane > 0 ? sequence.SubsamplingY : 0;
            _plane = plane;
            _pass = pass;
            _index = plane == 0 ? pass : plane + 1;
            _widest = plane == 0 ? 16 : 8;
        }

        public int Index => _plane;

        public int Pass => _pass;

        // The piece at a mode info position inside the frame, with no edge before the frame's first column or row. `size` is
        // the transform block's length across the edges, in 4x4 blocks of the plane.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Piece Describe(int row, int col, out int size)
        {
            int xP = (col * 4) >> _subX;
            int yP = (row * 4) >> _subY;
            row |= _subY;
            col |= _subX;
            int at = ((row >> _subY) * _stride) + (col >> _subX);
            int txSz = _txSizes[at];
            int length = _lengths[txSz];
            size = length >> 2;
            int across = _pass == 0 ? xP : yP;

            // Transform blocks are a power of two long.
            if ((across & (length - 1)) != 0 || across == 0)
            {
                return default;
            }

            int position = _grid[(row * _stride) + col];
            ref readonly BlockInfo block = ref _blocks[position];
            if (block.Skip && block.Ref0 > Av1Constants.IntraFrame)
            {
                int planeSize = _plane == 0 ? block.MiSize : Av1Tables.SubsampledSize[(block.MiSize * 4) + (_subX * 2) + _subY];
                int blockLength = 4 * (_pass == 0 ? Av1Tables.Num4x4Wide[planeSize] : Av1Tables.Num4x4High[planeSize]);
                if ((across & (blockLength - 1)) != 0)
                {
                    return default;
                }
            }

            int previousLength = _lengths[_txSizes[at - (_pass == 0 ? 1 : _stride)]];
            int filterSize = Math.Min(_widest, Math.Min(previousLength, length));
            int level = BlockLevel(in block);
            if (level == 0)
            {
                int previousRow = row - (_pass == 1 ? 1 << _subY : 0);
                int previousCol = col - (_pass == 0 ? 1 << _subX : 0);
                level = BlockLevel(in _blocks[_grid[(previousRow * _stride) + previousCol]]);
                if (level == 0)
                {
                    return default;
                }
            }

            return new Piece((yP << 16) | xP, filterSize, level);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int BlockLevel(in BlockInfo block)
        {
            if (block.DeltaLf[_header.DeltaLfMulti ? _index : 0] != 0)
            {
                return Level(_header, in block, _plane, _pass);
            }

            int modeType = block.YMode >= Av1Constants.NearestMv && block.YMode != Av1Constants.GlobalMv && block.YMode != Av1Constants.GlobalGlobalMv ? 1 : 0;
            ref byte held = ref _levels[(((block.SegmentId * 9) + block.Ref0 + 1) * 2) + modeType];
            if (held == 0)
            {
                held = (byte)(Level(_header, in block, _plane, _pass) + 1);
            }

            return held - 1;
        }
    }

    private static void Edge<TPixel>(
        FrameHeader header, in Plane edges, Span<TPixel> samples, int stride, int row, int col, int bitDepth)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        Piece piece = edges.Describe(row, col, out _);
        if (piece.FilterSize == 0)
        {
            return;
        }

        int plane = edges.Index;
        int pass = edges.Pass;
        Limits(header, piece.Level, out int limit, out int blimit, out int thresh);
        int step = pass == 0 ? 1 : stride;
        int along = pass == 0 ? stride : 1;
        int start = ((piece.Start >> 16) * stride) + (piece.Start & 0xFFFF);
        for (int i = 0; i < 4; i++)
        {
            Filter(samples, start + (i * along), step, plane, limit, blimit, thresh, piece.FilterSize, bitDepth);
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

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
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

    private static int Level(FrameHeader header, in BlockInfo block, int plane, int pass)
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
