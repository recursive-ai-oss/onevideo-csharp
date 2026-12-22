using System.Numerics;

namespace RecursiveAI.OneVideo.Av1;

/// <summary>The loop filter process of section 7.14.</summary>
internal static class LoopFilter
{
    public static void Apply<TPixel>(FrameHeader header, SequenceHeader sequence, FrameBlocks blocks, VideoFrame frame)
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
                for (int row = 0; row < header.MiRows; row += rowStep)
                {
                    for (int col = 0; col < header.MiCols; col += colStep)
                    {
                        Edge(header, sequence, blocks, samples, stride, plane, pass, row, col);
                    }
                }
            }
        }
    }

    private static void Edge<TPixel>(
        FrameHeader header, SequenceHeader sequence, FrameBlocks blocks, Span<TPixel> samples, int stride, int plane, int pass, int row, int col)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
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
            return;
        }

        int xP = x >> subX;
        int yP = y >> subY;
        int prevRow = row - (dy << subY);
        int prevCol = col - (dx << subX);
        int txSz = blocks.LoopfilterTxSizes[plane][((row >> subY) * blocks.Stride) + (col >> subX)];
        if (pass == 0 ? xP % Av1Tables.TxWidth[txSz] != 0 : yP % Av1Tables.TxHeight[txSz] != 0)
        {
            return;
        }

        ref BlockInfo block = ref blocks.At(row, col);
        ref BlockInfo previous = ref blocks.At(prevRow, prevCol);
        int planeSize = plane == 0 ? block.MiSize : Av1Tables.SubsampledSize[(block.MiSize * 4) + (subX * 2) + subY];
        bool isBlockEdge = pass == 0 ? xP % (4 * Av1Tables.Num4x4Wide[planeSize]) == 0 : yP % (4 * Av1Tables.Num4x4High[planeSize]) == 0;
        if (!isBlockEdge && block.Skip && block.Ref0 > Av1Constants.IntraFrame)
        {
            return;
        }

        int prevTxSz = blocks.LoopfilterTxSizes[plane][((prevRow >> subY) * blocks.Stride) + (prevCol >> subX)];
        int baseSize = pass == 0
            ? Math.Min((int)Av1Tables.TxWidth[prevTxSz], Av1Tables.TxWidth[txSz])
            : Math.Min((int)Av1Tables.TxHeight[prevTxSz], Av1Tables.TxHeight[txSz]);
        int filterSize = Math.Min(plane == 0 ? 16 : 8, baseSize);
        int level = Level(header, ref block, plane, pass);
        if (level == 0)
        {
            level = Level(header, ref previous, plane, pass);
        }

        if (level == 0)
        {
            return;
        }

        int sharpness = header.LoopFilterSharpness;
        int shift = sharpness > 4 ? 2 : sharpness > 0 ? 1 : 0;
        int limit = sharpness > 0 ? Math.Clamp(level >> shift, 1, 9 - sharpness) : Math.Max(1, level >> shift);
        int blimit = (2 * (level + 2)) + limit;
        int thresh = level >> 4;
        int step = dx != 0 ? 1 : stride;
        int along = dx != 0 ? stride : 1;
        int start = (yP * stride) + xP;
        for (int i = 0; i < 4; i++)
        {
            Filter(samples, start + (i * along), step, plane, limit, blimit, thresh, filterSize, sequence.BitDepth);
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
    private static void Filter<TPixel>(Span<TPixel> s, int at, int step, int plane, int limit, int blimit, int thresh, int filterSize, int bitDepth)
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
