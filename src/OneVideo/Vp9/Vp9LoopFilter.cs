using System.Numerics;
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
                for (int pass = 0; pass < 2; pass++)
                {
                    if (job.Header.BitDepth == 8)
                    {
                        FilterSuperblock<byte>(job, plane, pass, superblockRow * 8, column * 8);
                    }
                    else
                    {
                        FilterSuperblock<ushort>(job, plane, pass, superblockRow * 8, column * 8);
                    }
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

    // The superblock loop filter process (8.8.2 to 8.8.4), an 8x8 block of the plane at a time: along each of its two edges
    // in one direction the eight lines share a filter size and strength. Lines of one direction do not depend on each other,
    // so this order gives the same result as going edge by edge.
    private static void FilterSuperblock<TPixel>(Vp9FrameJob job, int plane, int pass, int row, int column)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        Vp9FrameHeader header = job.Header;
        int sub = plane > 0 ? 1 : 0;
        int cells = 8 >> sub;
        int miRows = job.MiRows;
        int miColumns = job.MiColumns;
        ref readonly Vp9Plane target = ref job.Planes[plane];
        Span<TPixel> samples = target.Samples<TPixel>();
        int stride = target.Stride;
        int across = pass == 0 ? 1 : stride;
        int sharpness = header.LoopFilterSharpness;
        int sharpnessShift = sharpness > 4 ? 2 : sharpness > 0 ? 1 : 0;

        for (int cellRow = 0; cellRow < cells; cellRow++)
        {
            int miRow = row + (cellRow << sub);
            if (miRow >= miRows)
            {
                break;
            }

            for (int cellColumn = 0; cellColumn < cells; cellColumn++)
            {
                int miColumn = column + (cellColumn << sub);
                if (miColumn >= miColumns)
                {
                    break;
                }

                ref readonly Vp9ModeInfo block = ref job.Info[(miRow * miColumns) + miColumn];
                if (block.Blank)
                {
                    continue;
                }

                // The adaptive filter strength process (8.8.4).
                int modeType = block.YMode is NearestMv or NearMv or NewMv ? 1 : 0;
                int level = job.FilterLevels[(block.SegmentId * EntriesPerSegment) + (Math.Max((int)block.Ref0, IntraFrame) * 2) + modeType];
                if (level == 0)
                {
                    continue;
                }

                int size = block.Size;
                int txSize = plane > 0 ? Vp9TileDecoder.UvTxSize(size, block.TxSize) : block.TxSize;
                int skipSize = sub == 0 ? size : Math.Max(Block16x16, size);
                bool insideTransforms = block.Ref0 <= IntraFrame || !block.Skip;
                int limit = sharpness > 0 ? Math.Clamp(level >> sharpnessShift, 1, 9 - sharpness) : Math.Max(1, level >> sharpnessShift);
                int blimit = (2 * (level + 2)) + limit;
                int origin = ((miRow * 8) >> sub) * stride + ((miColumn * 8) >> sub);

                // The edge at the block's start, then the one four samples in.
                for (int half = 0; half < 2; half++)
                {
                    int edge = (2 * (pass == 0 ? cellColumn : cellRow)) + half;
                    int miX = miColumn + (pass == 0 ? half * sub : 0);
                    int miY = miRow + (pass == 1 ? half * sub : 0);
                    if (miX >= miColumns || miY >= miRows || (half == 0 && (pass == 0 ? miColumn : miRow) == 0))
                    {
                        continue;
                    }

                    bool blockEdge = half == 0
                        && (pass == 0 ? miColumn % Vp9Tables.Num8x8Wide[skipSize] : miRow % Vp9Tables.Num8x8High[skipSize]) == 0;

                    // The horizontal boundary of a chroma block that crosses the right edge of the picture is left alone.
                    bool transformEdge = !(pass == 1 && sub == 1 && (miColumns & 1) != 0 && half != 0 && miColumn == miColumns - 1)
                        && (edge & ((1 << txSize) - 1)) == 0;
                    if (!blockEdge && !(transformEdge && insideTransforms))
                    {
                        continue;
                    }

                    // The filter size process (8.8.3).
                    int filterSize = txSize == Tx4x4 && (edge & 7) == 0 ? Tx8x8 : Math.Min(Tx16x16, txSize);
                    if (filterSize == Tx16x16 && sub == 1 && (pass == 0 ? miX == miColumns - 1 : miY == miRows - 1))
                    {
                        filterSize = Tx8x8;
                    }

                    // A chroma block's last four lines can be outside the picture.
                    int lines = sub == 1 && (pass == 0 ? miRow + 1 >= miRows : miColumn + 1 >= miColumns) ? 4 : 8;
                    Vp9LoopFilterKernels.FilterEdge(
                        samples, origin + (half * 4 * across), stride, pass == 0, lines, limit, blimit, level >> 4, filterSize, header.BitDepth);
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
