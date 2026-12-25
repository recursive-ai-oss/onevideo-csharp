using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// The deblocking filter (VP9 specification 8.8). Superblocks are filtered in raster order; so that several can be filtered at
/// once, a row is cut into chunks, and a chunk waits for the chunk to its left and the one above and to the right.
/// </summary>
internal static class Vp9LoopFilter
{
    public const int ChunkSuperblocks = 4;
    private const int EntriesPerSegment = 4 * 2;
    public const int LevelsLength = MaxSegments * EntriesPerSegment;

    /// <summary>Filters one chunk of a superblock row, all three planes.</summary>
    public static void FilterChunk(Vp9FrameJob job, int superblockRow, int chunk)
    {
        int end = Math.Min(job.SuperblockColumns, (chunk + 1) * ChunkSuperblocks);
        for (int column = chunk * ChunkSuperblocks; column < end; column++)
        {
            for (int plane = 0; plane < 3; plane++)
            {
                if (job.Header.BitDepth == 8)
                {
                    FilterSuperblock<byte>(job, plane, superblockRow * 8, column * 8);
                }
                else
                {
                    FilterSuperblock<ushort>(job, plane, superblockRow * 8, column * 8);
                }
            }
        }
    }

    // The loop filter frame init process (8.8.1): levels[segment][reference][mode type].
    public static void BuildLevels(Vp9FrameHeader header, Span<byte> levels)
    {
        int shift = header.LoopFilterLevel >> 5;
        for (int segment = 0; segment < MaxSegments; segment++)
        {
            int level = header.LoopFilterLevel;
            if (header.SegmentFeatureActive(segment, SegLevelAltLoopFilter))
            {
                int data = header.SegmentFeature(segment, SegLevelAltLoopFilter);
                level = Math.Clamp(header.SegmentationAbsoluteValues ? data : level + data, 0, MaxLoopFilter);
            }

            Span<byte> of = levels.Slice(segment * EntriesPerSegment, EntriesPerSegment);
            if (!header.LoopFilterDeltaEnabled)
            {
                of.Fill((byte)level);
                continue;
            }

            of[0] = of[1] = (byte)Math.Clamp(level + (header.RefDeltas[IntraFrame] << shift), 0, MaxLoopFilter);
            for (int reference = LastFrame; reference <= AltRefFrame; reference++)
            {
                for (int mode = 0; mode < 2; mode++)
                {
                    int value = level + (header.RefDeltas[reference] << shift) + (header.ModeDeltas[mode] << shift);
                    of[(reference * 2) + mode] = (byte)Math.Clamp(value, 0, MaxLoopFilter);
                }
            }
        }
    }

    // What the filtering of an 8x8 block's edges takes from the block. A level of zero: its edges are not filtered.
    private struct EdgeBlock
    {
        public byte Level;
        public byte TxSize;
        public byte SkipSize;
        public bool InsideTransforms;
    }

    [InlineArray(64)]
    private struct EdgeBlocks
    {
        private EdgeBlock _first;
    }

    // The superblock loop filter process (8.8.2 to 8.8.4), an 8x8 block of the plane at a time: along each of its two edges
    // in one direction the eight lines share a filter size and strength. All vertical edges come before all horizontal ones,
    // and lines that are apart along an edge do not depend on each other. So the edges at one distance across the superblock
    // are taken together, and two blocks that follow one another along them can be filtered in one go.
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FilterSuperblock<TPixel>(Vp9FrameJob job, int plane, int row, int column)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        Vp9FrameHeader header = job.Header;
        int sub = plane > 0 ? 1 : 0;
        int miRows = job.MiRows;
        int miColumns = job.MiColumns;

        // The blocks of the plane that are inside the picture.
        int cellRows = Math.Min(8 >> sub, (miRows - row + sub) >> sub);
        int cellColumns = Math.Min(8 >> sub, (miColumns - column + sub) >> sub);
        Unsafe.SkipInit(out EdgeBlocks blocks);
        for (int cellRow = 0; cellRow < cellRows; cellRow++)
        {
            for (int cellColumn = 0; cellColumn < cellColumns; cellColumn++)
            {
                ref readonly Vp9ModeInfo block = ref job.Info[((row + (cellRow << sub)) * miColumns) + column + (cellColumn << sub)];
                ref EdgeBlock edges = ref blocks[(cellRow * 8) + cellColumn];
                if (block.Blank)
                {
                    edges.Level = 0;
                    continue;
                }

                // The adaptive filter strength process (8.8.4).
                int modeType = block.YMode is NearestMv or NearMv or NewMv ? 1 : 0;
                int size = block.Size;
                edges.Level = job.FilterLevels[(block.SegmentId * EntriesPerSegment) + (Math.Max((int)block.Ref0, IntraFrame) * 2) + modeType];
                edges.TxSize = (byte)(plane > 0 ? Vp9TileDecoder.UvTxSize(size, block.TxSize) : block.TxSize);
                edges.SkipSize = (byte)(sub == 0 ? size : Math.Max(Block16x16, size));
                edges.InsideTransforms = block.Ref0 <= IntraFrame || !block.Skip;
            }
        }

        ref readonly Vp9Plane target = ref job.Planes[plane];
        Span<TPixel> samples = target.Samples<TPixel>();
        int stride = target.Stride;
        int sharpness = header.LoopFilterSharpness;
        int sharpnessShift = sharpness > 4 ? 2 : sharpness > 0 ? 1 : 0;
        bool pairs = typeof(TPixel) == typeof(byte) && Vp9LoopFilterKernels.CanPair;

        for (int pass = 0; pass < 2; pass++)
        {
            int across = pass == 0 ? 1 : stride;
            int along = pass == 0 ? stride : 1;
            int distances = pass == 0 ? cellColumns : cellRows;
            int length = pass == 0 ? cellRows : cellColumns;
            for (int distance = 0; distance < distances; distance++)
            {
                // The edge at the blocks' start (half 0), then the one four samples in.
                for (int half = 0; half < 2; half++)
                {
                    int miAcross = (pass == 0 ? column : row) + (distance << sub);
                    if (miAcross + (half * sub) >= (pass == 0 ? miColumns : miRows) || (half == 0 && miAcross == 0))
                    {
                        continue;
                    }

                    int edge = (2 * distance) + half;

                    // An edge of eight lines still waiting for the one after it.
                    Vp9EdgeStrength held = default;
                    int heldAt = -1;
                    int heldSize = 0;
                    for (int step = 0; step < length; step++)
                    {
                        int cellRow = pass == 0 ? step : distance;
                        int cellColumn = pass == 0 ? distance : step;
                        EdgeBlock block = blocks[(cellRow * 8) + cellColumn];
                        if (block.Level == 0)
                        {
                            continue;
                        }

                        int miRow = row + (cellRow << sub);
                        int miColumn = column + (cellColumn << sub);
                        int txSize = block.TxSize;
                        bool blockEdge = half == 0
                            && (pass == 0 ? miColumn % Vp9Tables.Num8x8Wide[block.SkipSize] : miRow % Vp9Tables.Num8x8High[block.SkipSize]) == 0;

                        // The horizontal boundary of a chroma block that crosses the right edge of the picture is left alone.
                        bool transformEdge = !(pass == 1 && sub == 1 && (miColumns & 1) != 0 && half != 0 && miColumn == miColumns - 1)
                            && (edge & ((1 << txSize) - 1)) == 0;
                        if (!blockEdge && !(transformEdge && block.InsideTransforms))
                        {
                            continue;
                        }

                        // The filter size process (8.8.3).
                        int filterSize = txSize == Tx4x4 && (edge & 7) == 0 ? Tx8x8 : Math.Min(Tx16x16, txSize);
                        if (filterSize == Tx16x16 && sub == 1 && miAcross + (half * sub) == (pass == 0 ? miColumns : miRows) - 1)
                        {
                            filterSize = Tx8x8;
                        }

                        // A chroma block's last four lines can be outside the picture.
                        int lines = sub == 1 && (pass == 0 ? miRow + 1 >= miRows : miColumn + 1 >= miColumns) ? 4 : 8;
                        int level = block.Level;
                        int limit = sharpness > 0 ? Math.Clamp(level >> sharpnessShift, 1, 9 - sharpness) : Math.Max(1, level >> sharpnessShift);
                        Vp9EdgeStrength strength = new(limit, (2 * (level + 2)) + limit, level >> 4);
                        int position = ((miRow * 8) >> sub) * stride + ((miColumn * 8) >> sub) + (half * 4 * across);
                        if (heldAt >= 0)
                        {
                            if (lines == 8 && filterSize == heldSize && position == heldAt + (8 * along))
                            {
                                Vp9LoopFilterKernels.FilterPair(
                                    MemoryMarshal.AsBytes(samples), heldAt, stride, pass == 0, held, strength, filterSize);
                                heldAt = -1;
                                continue;
                            }

                            Vp9LoopFilterKernels.FilterEdge(
                                samples, heldAt, stride, pass == 0, 8, held.Limit, held.Blimit, held.Thresh, heldSize, header.BitDepth);
                            heldAt = -1;
                        }

                        if (pairs && lines == 8)
                        {
                            (held, heldAt, heldSize) = (strength, position, filterSize);
                            continue;
                        }

                        Vp9LoopFilterKernels.FilterEdge(
                            samples, position, stride, pass == 0, lines, strength.Limit, strength.Blimit, strength.Thresh, filterSize, header.BitDepth);
                    }

                    if (heldAt >= 0)
                    {
                        Vp9LoopFilterKernels.FilterEdge(
                            samples, heldAt, stride, pass == 0, 8, held.Limit, held.Blimit, held.Thresh, heldSize, header.BitDepth);
                    }
                }
            }
        }
    }

    // The sample filtering process (8.8.5) for one line across an edge; position is that of q0.
    public static void FilterLine<TPixel>(Span<TPixel> samples, int position, int across, int limit, int blimit, int thresh, int filterSize, int bitDepth)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        // s[8 + i] is q_i and s[7 - i] is p_i.
        Span<int> s = stackalloc int[16];
        int reach = filterSize == Tx16x16 ? 8 : 4;
        for (int i = -reach; i < reach; i++)
        {
            s[8 + i] = int.CreateTruncating(samples[position + (i * across)]);
        }

        int q0 = s[8], q1 = s[9], q2 = s[10], q3 = s[11];
        int p0 = s[7], p1 = s[6], p2 = s[5], p3 = s[4];
        int shift = bitDepth - 8;

        int limitBd = limit << shift;
        bool filter = Math.Abs(p3 - p2) <= limitBd && Math.Abs(p2 - p1) <= limitBd && Math.Abs(p1 - p0) <= limitBd
            && Math.Abs(q1 - q0) <= limitBd && Math.Abs(q2 - q1) <= limitBd && Math.Abs(q3 - q2) <= limitBd
            && (Math.Abs(p0 - q0) * 2) + (Math.Abs(p1 - q1) / 2) <= blimit << shift;
        if (!filter)
        {
            return;
        }

        int one = 1 << shift;
        bool flat = filterSize >= Tx8x8
            && Math.Abs(p1 - p0) <= one && Math.Abs(q1 - q0) <= one && Math.Abs(p2 - p0) <= one
            && Math.Abs(q2 - q0) <= one && Math.Abs(p3 - p0) <= one && Math.Abs(q3 - q0) <= one;

        if (!flat)
        {
            Narrow(samples, position, across, p1, p0, q0, q1, thresh << shift, bitDepth);
            return;
        }

        bool flat2 = filterSize == Tx16x16;
        for (int i = 4; flat2 && i < 8; i++)
        {
            flat2 = Math.Abs(s[7 - i] - p0) <= one && Math.Abs(s[8 + i] - q0) <= one;
        }

        // The wide filter: a low pass over n + 1 samples on each side.
        int log2 = flat2 ? 4 : 3;
        int n = (1 << (log2 - 1)) - 1;
        for (int i = -n; i < n; i++)
        {
            int sum = s[8 + i];
            for (int j = -n; j <= n; j++)
            {
                sum += s[8 + Math.Clamp(i + j, -(n + 1), n)];
            }

            samples[position + (i * across)] = TPixel.CreateTruncating((sum + (1 << (log2 - 1))) >> log2);
        }
    }

    private static void Narrow<TPixel>(Span<TPixel> samples, int position, int across, int p1, int p0, int q0, int q1, int thresh, int bitDepth)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        bool highVariance = Math.Abs(p1 - p0) > thresh || Math.Abs(q1 - q0) > thresh;
        int offset = 0x80 << (bitDepth - 8);
        int low = -(1 << (bitDepth - 1));
        int high = (1 << (bitDepth - 1)) - 1;
        int ps1 = p1 - offset;
        int ps0 = p0 - offset;
        int qs0 = q0 - offset;
        int qs1 = q1 - offset;

        int filter = highVariance ? Math.Clamp(ps1 - qs1, low, high) : 0;
        filter = Math.Clamp(filter + (3 * (qs0 - ps0)), low, high);
        int filter1 = Math.Clamp(filter + 4, low, high) >> 3;
        int filter2 = Math.Clamp(filter + 3, low, high) >> 3;
        samples[position] = TPixel.CreateTruncating(Math.Clamp(qs0 - filter1, low, high) + offset);
        samples[position - across] = TPixel.CreateTruncating(Math.Clamp(ps0 + filter2, low, high) + offset);
        if (!highVariance)
        {
            filter = (filter1 + 1) >> 1;
            samples[position + across] = TPixel.CreateTruncating(Math.Clamp(qs1 - filter, low, high) + offset);
            samples[position - (2 * across)] = TPixel.CreateTruncating(Math.Clamp(ps1 + filter, low, high) + offset);
        }
    }

}
