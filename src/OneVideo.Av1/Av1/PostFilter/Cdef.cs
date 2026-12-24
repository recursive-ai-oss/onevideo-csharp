using System.Numerics;

namespace RecursiveAI.OneVideo.Av1.PostFilter;

/// <summary>Inputs of the CDEF process (AV1 section 7.15).</summary>
internal readonly record struct CdefParams
{
    public required int FrameWidth { get; init; }

    public required int FrameHeight { get; init; }

    /// <summary>3 to 6.</summary>
    public required int CdefDamping { get; init; }

    /// <summary>cdef_y_pri_strength, 0 to 15, indexed by cdef_idx.</summary>
    public required ReadOnlyMemory<int> CdefYPriStrength { get; init; }

    /// <summary>cdef_y_sec_strength as section 5.9.19 leaves it: 0, 1, 2 or 4.</summary>
    public required ReadOnlyMemory<int> CdefYSecStrength { get; init; }

    /// <summary>Unused for monochrome.</summary>
    public ReadOnlyMemory<int> CdefUvPriStrength { get; init; }

    /// <summary>Unused for monochrome.</summary>
    public ReadOnlyMemory<int> CdefUvSecStrength { get; init; }

    /// <summary>cdef_idx with one entry per 64x64 luma block, -1 where no filtering applies.</summary>
    public required ReadOnlyMemory<sbyte> CdefIdx { get; init; }

    /// <summary>Entries from one row of <see cref="CdefIdx"/> to the next.</summary>
    public required int CdefIdxStride { get; init; }

    /// <summary>Skips[ row ][ col ], one entry per 4x4 luma block of the MiRows by MiCols grid.</summary>
    public required ReadOnlyMemory<bool> Skips { get; init; }

    /// <summary>Entries from one row of <see cref="Skips"/> to the next.</summary>
    public required int SkipsStride { get; init; }

    public int MiCols => 2 * ((FrameWidth + 7) >> 3);

    public int MiRows => 2 * ((FrameHeight + 7) >> 3);
}

/// <summary>The constrained directional enhancement filter, AV1 section 7.15.</summary>
/// <remarks>
/// Reads the deblocked frame and writes a separate frame. Both need planes that reach MiCols * 4 by MiRows * 4 luma samples
/// (the frame size rounded up to a multiple of 8), borders included, and the input must hold the decoded samples there: the
/// filter reads them, and so does the upscaling that follows.
/// </remarks>
internal static partial class Cdef
{
    [ThreadStatic]
    private static CdefScratch? _scratch;

    private const int Border = 2;
    private const int BlockStride = 8 + (2 * Border);

    // Marks a sample for which CdefAvailable is 0; no 8 or 10 bit sample has this value.
    private const int Unavailable = int.MaxValue;

    private static readonly int[] DivTable = [0, 840, 420, 280, 210, 168, 140, 120, 105];

    // Cdef_Pri_Taps[ 2 ][ 2 ] and Cdef_Sec_Taps[ 2 ][ 2 ].
    private static readonly int[] CdefPriTaps = [4, 2, 3, 3];

    private static readonly int[] CdefSecTaps = [2, 1, 2, 1];

    // Cdef_Directions[ 8 ][ 2 ][ 2 ]: (row, column) for k = 0 and 1.
    private static ReadOnlySpan<sbyte> CdefDirections =>
    [
        -1, 1, -2, 2,
        0, 1, -1, 2,
        0, 1, 0, 2,
        0, 1, 1, 2,
        1, 1, 2, 2,
        1, 0, 2, 1,
        1, 0, 2, 0,
        1, 0, 2, -1,
    ];

    /// <summary>The number of rows of 64x64 blocks: the units <see cref="ApplyRow"/> takes.</summary>
    public static int RowCount(int frameHeight) => (frameHeight + 63) >> 6;

    public static void Apply(in CdefParams parameters, VideoFrame currFrame, VideoFrame cdefFrame)
    {
        for (int row = 0; row < RowCount(parameters.FrameHeight); row++)
        {
            ApplyRow(parameters, currFrame, cdefFrame, row);
        }
    }

    /// <summary>
    /// Writes one row of 64x64 blocks of CdefFrame. Rows are independent: each reads only CurrFrame, which must be fully
    /// deblocked for this row and the two sample lines above and below it.
    /// </summary>
    public static void ApplyRow(in CdefParams parameters, VideoFrame currFrame, VideoFrame cdefFrame, int row) =>
        ApplyRow(parameters, currFrame, cdefFrame, row, _scratch ??= new CdefScratch(), Kernels.Av1InterKernels.VectorBits);

    /// <param name="bits">0 for the specification's steps one sample at a time.</param>
    public static void ApplyRow(
        in CdefParams parameters, VideoFrame currFrame, VideoFrame cdefFrame, int row, CdefScratch scratch, int bits)
    {
        PostFilterFrames.Check(currFrame, cdefFrame);
        Validate(parameters, currFrame);
        PostFilterFrames.CheckRange(row, 0, RowCount(parameters.FrameHeight) - 1, nameof(row));
        if (bits != 0)
        {
            if (currFrame.Format.BytesPerSample == 1)
            {
                FilterRowVector<byte>(parameters, currFrame, cdefFrame, row, scratch, bits);
            }
            else
            {
                FilterRowVector<ushort>(parameters, currFrame, cdefFrame, row, scratch, bits);
            }
        }
        else if (currFrame.Format.BytesPerSample == 1)
        {
            FilterRow<byte>(parameters, currFrame, cdefFrame, row);
        }
        else
        {
            FilterRow<ushort>(parameters, currFrame, cdefFrame, row);
        }
    }

    private static void Validate(in CdefParams p, VideoFrame frame)
    {
        PostFilterFrames.CheckFrameSize(p.FrameWidth, p.FrameHeight);
        PostFilterFrames.CheckRange(p.CdefDamping, 3, 6, nameof(p.CdefDamping));
        int cols64 = (p.FrameWidth + 63) >> 6;
        int rows64 = (p.FrameHeight + 63) >> 6;
        PostFilterFrames.CheckRange(p.CdefIdxStride, cols64, int.MaxValue, nameof(p.CdefIdxStride));
        PostFilterFrames.CheckRange(p.SkipsStride, p.MiCols, int.MaxValue, nameof(p.SkipsStride));
        if (p.CdefIdx.Length < ((long)(rows64 - 1) * p.CdefIdxStride) + cols64
            || p.Skips.Length < ((long)(p.MiRows - 1) * p.SkipsStride) + p.MiCols)
        {
            throw new ArgumentException("CdefIdx or Skips is too short for the frame size.", nameof(p));
        }

        CheckStrengths(p.CdefYPriStrength.Span, p.CdefYSecStrength.Span);
        if (PostFilterFrames.NumPlanes(frame) > 1)
        {
            CheckStrengths(p.CdefUvPriStrength.Span, p.CdefUvSecStrength.Span);
            if (p.CdefUvPriStrength.Length < p.CdefYPriStrength.Length)
            {
                throw new ArgumentException("The chroma strengths are fewer than the luma strengths.", nameof(p));
            }
        }
    }

    private static void CheckStrengths(ReadOnlySpan<int> primary, ReadOnlySpan<int> secondary)
    {
        if (primary.Length != secondary.Length || primary.IsEmpty)
        {
            throw new ArgumentException("CDEF strengths are missing or of unequal number.");
        }

        for (int i = 0; i < primary.Length; i++)
        {
            if ((uint)primary[i] > 15 || (uint)secondary[i] > 4)
            {
                throw new ArgumentOutOfRangeException(nameof(primary), "A CDEF strength is out of range.");
            }
        }
    }

    private static void FilterRow<T>(in CdefParams p, VideoFrame currFrame, VideoFrame cdefFrame, int row64)
        where T : unmanaged
    {
        int miRows = p.MiRows;
        int miCols = p.MiCols;
        ReadOnlySpan<sbyte> cdefIdx = p.CdefIdx.Span;
        ReadOnlySpan<bool> skips = p.Skips.Span;
        int coeffShift = currFrame.Format.BitDepth - 8;
        int numPlanes = PostFilterFrames.NumPlanes(currFrame);

        PlaneView<T> currY = new(currFrame, VideoPlane.Y, miCols * 4, miRows * 4);
        PlaneView<T> cdefY = new(cdefFrame, VideoPlane.Y, miCols * 4, miRows * 4);
        PlaneView<T> currU = default, cdefU = default, currV = default, cdefV = default;
        if (numPlanes > 1)
        {
            currU = new(currFrame, VideoPlane.U, miCols * (4 >> currFrame.Format.ChromaShiftX), miRows * (4 >> currFrame.Format.ChromaShiftY));
            cdefU = new(cdefFrame, VideoPlane.U, miCols * (4 >> cdefFrame.Format.ChromaShiftX), miRows * (4 >> cdefFrame.Format.ChromaShiftY));
            currV = new(currFrame, VideoPlane.V, miCols * (4 >> currFrame.Format.ChromaShiftX), miRows * (4 >> currFrame.Format.ChromaShiftY));
            cdefV = new(cdefFrame, VideoPlane.V, miCols * (4 >> cdefFrame.Format.ChromaShiftX), miRows * (4 >> cdefFrame.Format.ChromaShiftY));
        }

        // Samples of a chroma plane under one 4x4 luma block, and the size of an 8x8 block there.
        int subX = numPlanes > 1 ? currFrame.Format.ChromaShiftX : 0;
        int subY = numPlanes > 1 ? currFrame.Format.ChromaShiftY : 0;
        int unitX = 4 >> subX, unitY = 4 >> subY;
        int width = 2 * unitX, height = 2 * unitY;
        Span<int> block = stackalloc int[BlockStride * BlockStride];
        int rowEnd = Math.Min(miRows, (row64 + 1) * 16);
        for (int r = row64 * 16; r < rowEnd; r += 2)
        {
            for (int c = 0; c < miCols; c += 2)
            {
                int idx = cdefIdx[((r >> 4) * p.CdefIdxStride) + (c >> 4)];

                CopyBlock(currY, cdefY, c * 4, r * 4, 8, 8);
                if (numPlanes > 1)
                {
                    CopyBlock(currU, cdefU, c * unitX, r * unitY, width, height);
                    CopyBlock(currV, cdefV, c * unitX, r * unitY, width, height);
                }

                if (idx == -1)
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

                int yDir = Direction(currY, c * 4, r * 4, coeffShift, out int variance);

                int priStr = p.CdefYPriStrength.Span[idx] << coeffShift;
                int secStr = p.CdefYSecStrength.Span[idx] << coeffShift;
                int dir = priStr == 0 ? 0 : yDir;
                int varStr = (variance >> 6) != 0 ? Math.Min(BitOperations.Log2((uint)(variance >> 6)), 12) : 0;
                priStr = variance != 0 ? ((priStr * (4 + varStr)) + 8) >> 4 : 0;
                LoadBlock(currY, block, c * 4, r * 4, 8, 8);
                FilterBlock(block, cdefY, c * 4, r * 4, 8, 8, priStr, secStr, p.CdefDamping + coeffShift, dir, coeffShift);

                if (numPlanes == 1)
                {
                    continue;
                }

                priStr = p.CdefUvPriStrength.Span[idx] << coeffShift;
                secStr = p.CdefUvSecStrength.Span[idx] << coeffShift;
                dir = priStr == 0 ? 0 : ChromaDirection(yDir, subX, subY);
                int damping = p.CdefDamping + coeffShift - 1;
                LoadBlock(currU, block, c * unitX, r * unitY, width, height);
                FilterBlock(block, cdefU, c * unitX, r * unitY, width, height, priStr, secStr, damping, dir, coeffShift);
                LoadBlock(currV, block, c * unitX, r * unitY, width, height);
                FilterBlock(block, cdefV, c * unitX, r * unitY, width, height, priStr, secStr, damping, dir, coeffShift);
            }
        }
    }

    // Cdef_Uv_Dir (section 7.15): chroma subsampled one way only is stretched, which turns the direction.
    internal static int ChromaDirection(int yDir, int subX, int subY) => subX == subY ? yDir
        : subX != 0 ? HalfWidthDirections[yDir]
        : HalfHeightDirections[yDir];

    private static ReadOnlySpan<byte> HalfWidthDirections => [7, 0, 2, 4, 5, 6, 6, 6];

    private static ReadOnlySpan<byte> HalfHeightDirections => [1, 2, 2, 2, 3, 4, 6, 0];

    private static void CopyBlock<T>(PlaneView<T> source, PlaneView<T> destination, int x0, int y0, int width, int height)
        where T : unmanaged
    {
        for (int y = y0; y < y0 + height; y++)
        {
            source.Row(y).Slice(x0, width).CopyTo(destination.Row(y).Slice(x0, width));
        }
    }

    /// <summary>
    /// The block and two samples around it. The view covers the filter region of is_inside_filter_region, so a sample
    /// outside it is one that is not available.
    /// </summary>
    private static void LoadBlock<T>(PlaneView<T> source, Span<int> block, int x0, int y0, int width, int height)
        where T : unmanaged
    {
        for (int i = -Border; i < height + Border; i++)
        {
            Span<int> line = block.Slice((i + Border) * BlockStride, width + (2 * Border));
            int y = y0 + i;
            if ((uint)y >= (uint)source.Height)
            {
                line.Fill(Unavailable);
                continue;
            }

            Span<T> samples = source.Row(y);
            for (int j = -Border; j < width + Border; j++)
            {
                int x = x0 + j;
                line[j + Border] = (uint)x < (uint)source.Width ? Sample.Load(samples[x]) : Unavailable;
            }
        }
    }

    /// <summary>The CDEF direction process, section 7.15.2.</summary>
    private static int Direction<T>(PlaneView<T> luma, int x0, int y0, int coeffShift, out int variance)
        where T : unmanaged
    {
        Span<int> cost = stackalloc int[8];
        Span<int> partial = stackalloc int[8 * 15];
        cost.Clear();
        partial.Clear();
        for (int i = 0; i < 8; i++)
        {
            Span<T> samples = luma.Row(y0 + i).Slice(x0, 8);
            for (int j = 0; j < 8; j++)
            {
                int x = (Sample.Load(samples[j]) >> coeffShift) - 128;
                partial[(0 * 15) + i + j] += x;
                partial[(1 * 15) + i + (j / 2)] += x;
                partial[(2 * 15) + i] += x;
                partial[(3 * 15) + 3 + i - (j / 2)] += x;
                partial[(4 * 15) + 7 + i - j] += x;
                partial[(5 * 15) + 3 - (i / 2) + j] += x;
                partial[(6 * 15) + j] += x;
                partial[(7 * 15) + (i / 2) + j] += x;
            }
        }

        for (int i = 0; i < 8; i++)
        {
            cost[2] += partial[(2 * 15) + i] * partial[(2 * 15) + i];
            cost[6] += partial[(6 * 15) + i] * partial[(6 * 15) + i];
        }

        cost[2] *= DivTable[8];
        cost[6] *= DivTable[8];
        for (int i = 0; i < 7; i++)
        {
            cost[0] += ((partial[i] * partial[i]) + (partial[14 - i] * partial[14 - i])) * DivTable[i + 1];
            cost[4] += ((partial[(4 * 15) + i] * partial[(4 * 15) + i])
                + (partial[(4 * 15) + 14 - i] * partial[(4 * 15) + 14 - i])) * DivTable[i + 1];
        }

        cost[0] += partial[7] * partial[7] * DivTable[8];
        cost[4] += partial[(4 * 15) + 7] * partial[(4 * 15) + 7] * DivTable[8];
        for (int i = 1; i < 8; i += 2)
        {
            Span<int> line = partial.Slice(i * 15, 15);
            for (int j = 0; j < 4 + 1; j++)
            {
                cost[i] += line[3 + j] * line[3 + j];
            }

            cost[i] *= DivTable[8];
            for (int j = 0; j < 4 - 1; j++)
            {
                cost[i] += ((line[j] * line[j]) + (line[10 - j] * line[10 - j])) * DivTable[(2 * j) + 2];
            }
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

    /// <summary>The CDEF filter process, section 7.15.3, for one block.</summary>
    private static void FilterBlock<T>(
        ReadOnlySpan<int> block,
        PlaneView<T> destination,
        int x0,
        int y0,
        int width,
        int height,
        int priStr,
        int secStr,
        int damping,
        int dir,
        int coeffShift)
        where T : unmanaged
    {
        int taps = ((priStr >> coeffShift) & 1) * 2;
        for (int i = 0; i < height; i++)
        {
            Span<T> output = destination.Row(y0 + i).Slice(x0, width);
            for (int j = 0; j < width; j++)
            {
                int at = ((i + Border) * BlockStride) + j + Border;
                int sum = 0;
                int x = block[at];
                int max = x;
                int min = x;
                for (int k = 0; k < 2; k++)
                {
                    for (int sign = -1; sign <= 1; sign += 2)
                    {
                        int p = block[at + (sign * Offset(dir, k))];
                        if (p != Unavailable)
                        {
                            sum += CdefPriTaps[taps + k] * Constrain(p - x, priStr, damping);
                            max = Math.Max(p, max);
                            min = Math.Min(p, min);
                        }

                        for (int dirOff = -2; dirOff <= 2; dirOff += 4)
                        {
                            int s = block[at + (sign * Offset((dir + dirOff) & 7, k))];
                            if (s != Unavailable)
                            {
                                sum += CdefSecTaps[taps + k] * Constrain(s - x, secStr, damping);
                                max = Math.Max(s, max);
                                min = Math.Min(s, min);
                            }
                        }
                    }
                }

                output[j] = Sample.Store<T>(Math.Clamp(x + ((8 + sum - (sum < 0 ? 1 : 0)) >> 4), min, max));
            }
        }
    }

    private static int Offset(int dir, int k)
    {
        int at = ((dir * 2) + k) * 2;
        return (CdefDirections[at] * BlockStride) + CdefDirections[at + 1];
    }

    private static int Constrain(int diff, int threshold, int damping)
    {
        if (threshold == 0)
        {
            return 0;
        }

        int dampingAdj = Math.Max(0, damping - BitOperations.Log2((uint)threshold));
        int magnitude = Math.Abs(diff);
        int limited = Math.Clamp(threshold - (magnitude >> dampingAdj), 0, magnitude);
        return diff < 0 ? -limited : limited;
    }
}
