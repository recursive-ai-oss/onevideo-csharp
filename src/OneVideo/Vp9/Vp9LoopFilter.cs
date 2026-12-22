using System.Numerics;
using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>The deblocking filter over a whole decoded frame (VP9 specification 8.8), in the order the specification gives.</summary>
internal static class Vp9LoopFilter
{
    private const int EntriesPerSegment = 4 * 2;

    public static void Apply(Vp9FrameState frame)
    {
        Vp9FrameHeader header = frame.Header;
        Span<byte> levels = stackalloc byte[MaxSegments * EntriesPerSegment];
        BuildLevels(header, levels);
        for (int row = 0; row < frame.MiRows; row += 8)
        {
            for (int column = 0; column < frame.MiColumns; column += 8)
            {
                for (int plane = 0; plane < 3; plane++)
                {
                    for (int pass = 0; pass < 2; pass++)
                    {
                        FilterSuperblock(frame, levels, frame.Planes[plane].Samples<byte>(), frame.Planes[plane].Stride, plane, pass, row, column);
                    }
                }
            }
        }
    }

    // The loop filter frame init process (8.8.1): levels[segment][reference][mode type].
    private static void BuildLevels(Vp9FrameHeader header, Span<byte> levels)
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

    // The superblock loop filter process (8.8.2). The conditions are constant over runs of four samples along an edge.
    private static void FilterSuperblock<TPixel>(
        Vp9FrameState frame,
        ReadOnlySpan<byte> levels,
        Span<TPixel> samples,
        int stride,
        int plane,
        int pass,
        int row,
        int column)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        Vp9FrameHeader header = frame.Header;
        int subX = plane > 0 ? 1 : 0;
        int subY = subX;
        int sub = subX;
        int edgeLength = pass == 0 ? 64 >> subY : 64 >> subX;
        int across = pass == 0 ? 1 : stride;
        int along = pass == 0 ? stride : 1;
        int sharpness = header.LoopFilterSharpness;
        int sharpnessShift = sharpness > 4 ? 2 : sharpness > 0 ? 1 : 0;

        for (int edge = 0; edge < 16 >> sub; edge++)
        {
            for (int i = 0; i < edgeLength; i += 4)
            {
                int x = pass == 0 ? (column * 8) + (edge * (4 << subX)) : (column * 8) + (i << subX);
                int y = pass == 0 ? (row * 8) + (i << subY) : (row * 8) + (edge * (4 << subY));
                if (x >= 8 * frame.MiColumns || y >= 8 * frame.MiRows || (pass == 0 ? x == 0 : y == 0))
                {
                    continue;
                }

                int loopColumn = ((x >> 3) >> subX) << subX;
                int loopRow = ((y >> 3) >> subY) << subY;
                ref readonly Vp9ModeInfo block = ref frame.Info[(loopRow * frame.MiColumns) + loopColumn];
                int size = block.Size;
                int txSize = plane > 0 ? Vp9TileDecoder.UvTxSize(size, block.TxSize) : block.TxSize;
                int skipSize = sub == 0 ? size : Math.Max(Block16x16, size);
                bool intra = block.Ref0 <= IntraFrame;

                bool blockEdge = pass == 0
                    ? x % (8 * Vp9Tables.Num8x8Wide[skipSize]) == 0
                    : y % (8 * Vp9Tables.Num8x8High[skipSize]) == 0;

                // The horizontal boundary of a chroma block that crosses the right edge of the picture is left alone.
                bool transformEdge = !(pass == 1 && subX == 1 && (frame.MiColumns & 1) != 0 && (edge & 1) != 0 && x + 8 >= frame.MiColumns * 8)
                    && (edge & ((1 << txSize) - 1)) == 0;
                if (!blockEdge && !(transformEdge && (intra || !block.Skip)))
                {
                    continue;
                }

                // The filter size process (8.8.3).
                bool is32Edge = (edge & 7) == 0;
                int filterSize = txSize == Tx4x4 && is32Edge ? Tx8x8 : Math.Min(Tx16x16, txSize);
                if (filterSize == Tx16x16
                    && ((pass == 0 && subX == 1 && (x >> 3) == frame.MiColumns - 1) || (pass == 1 && subY == 1 && (y >> 3) == frame.MiRows - 1)))
                {
                    filterSize = Tx8x8;
                }

                // The adaptive filter strength process (8.8.4).
                int modeType = block.YMode is NearestMv or NearMv or NewMv ? 1 : 0;
                int level = levels[(block.SegmentId * EntriesPerSegment) + (Math.Max((int)block.Ref0, IntraFrame) * 2) + modeType];
                if (level == 0)
                {
                    continue;
                }

                int limit = sharpness > 0 ? Math.Clamp(level >> sharpnessShift, 1, 9 - sharpness) : Math.Max(1, level >> sharpnessShift);
                int position = ((y >> subY) * stride) + (x >> subX);
                for (int line = 0; line < 4; line++)
                {
                    FilterLine(samples, position + (line * along), across, limit, (2 * (level + 2)) + limit, level >> 4, filterSize, Vp9FrameState.BitDepth);
                }
            }
        }
    }

    // The sample filtering process (8.8.5) for one line across an edge; position is that of q0.
    private static void FilterLine<TPixel>(Span<TPixel> samples, int position, int across, int limit, int blimit, int thresh, int filterSize, int bitDepth)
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
