using System.Runtime.InteropServices;

namespace RecursiveAI.OneVideo.Av1.PostFilter;

/// <summary>The loop restoration process, AV1 section 7.17: the Wiener and self-guided filters.</summary>
/// <remarks>
/// <para>
/// Reads UpscaledCurrFrame (deblocked, not CDEF filtered) and UpscaledCdefFrame and writes a separate LrFrame. Without
/// super-resolution the two inputs are CurrFrame and CdefFrame themselves.
/// </para>
/// <para>
/// The frame is filtered in stripes of 64 luma rows, offset upwards by 8. A stripe takes its own rows from
/// UpscaledCdefFrame, and the two rows above and below it from UpscaledCurrFrame. Stripes are independent.
/// </para>
/// </remarks>
internal static partial class LoopRestoration
{
    private const int FilterBits = 7;
    private const int SgrProjPrjBits = 7;
    private const int SgrProjRstBits = 4;
    private const int SgrProjMtableBits = 20;
    private const int SgrProjRecipBits = 12;
    private const int SgrProjSgrBits = 8;
    private const int InterRound0 = 3; // 8 and 10 bit, section 7.11.3.2.
    private const int InterRound1 = 11;

    // The largest block filtered at once. Any split gives the same result within a restoration unit.
    private const int BlockSize = 64;
    private const int Pad = 3;
    private const int SourceStride = 80;
    private const int BoxStride = BlockSize + 2;

    // Sgr_Params[ 1 << SGRPROJ_PARAMS_BITS ][ 4 ]: radius and eps of each pass.
    private static readonly int[] SgrParams =
    [
        2, 12, 1, 4,
        2, 15, 1, 6,
        2, 18, 1, 8,
        2, 21, 1, 9,
        2, 24, 1, 10,
        2, 29, 1, 11,
        2, 36, 1, 12,
        2, 45, 1, 13,
        2, 56, 1, 14,
        2, 68, 1, 15,
        0, 0, 1, 5,
        0, 0, 1, 8,
        0, 0, 1, 11,
        0, 0, 1, 14,
        2, 30, 0, 0,
        2, 75, 0, 0,
    ];

    /// <summary>count_units_in_frame: units along one side of a plane of <paramref name="frameSize"/> samples.</summary>
    public static int CountUnitsInFrame(int unitSize, int frameSize) => Math.Max((frameSize + (unitSize >> 1)) / unitSize, 1);

    /// <summary>The number of stripes: the units <see cref="ApplyStripe"/> takes.</summary>
    public static int StripeCount(int frameHeight) => (frameHeight + 8 + 63) / 64;

    /// <summary>
    /// Writes the whole of LrFrame. When UsesLr is 0 there is nothing to call this for: UpscaledCdefFrame is the result.
    /// </summary>
    public static void Apply(in LoopRestorationParams parameters, VideoFrame upscaledCurrFrame, VideoFrame upscaledCdefFrame, VideoFrame lrFrame)
    {
        for (int stripe = 0; stripe < StripeCount(parameters.FrameHeight); stripe++)
        {
            ApplyStripe(parameters, upscaledCurrFrame, upscaledCdefFrame, lrFrame, stripe);
        }
    }

    /// <summary>
    /// Writes the rows of one stripe of LrFrame, all planes, copying where no filter applies. It reads that stripe of
    /// UpscaledCdefFrame and, of UpscaledCurrFrame, the two rows on each side of the stripe.
    /// </summary>
    public static void ApplyStripe(
        in LoopRestorationParams parameters,
        VideoFrame upscaledCurrFrame,
        VideoFrame upscaledCdefFrame,
        VideoFrame lrFrame,
        int stripeNum) =>
        ApplyStripe(parameters, upscaledCurrFrame, upscaledCdefFrame, lrFrame, stripeNum, Kernels.Av1InterKernels.VectorBits);

    /// <param name="bits">0 for the specification's steps one sample at a time.</param>
    public static void ApplyStripe(
        in LoopRestorationParams parameters,
        VideoFrame upscaledCurrFrame,
        VideoFrame upscaledCdefFrame,
        VideoFrame lrFrame,
        int stripeNum,
        int bits)
    {
        PostFilterFrames.Check(upscaledCurrFrame, lrFrame);
        PostFilterFrames.Check(upscaledCdefFrame, lrFrame);
        PostFilterFrames.CheckFrameSize(parameters.UpscaledWidth, parameters.FrameHeight);
        PostFilterFrames.CheckRange(stripeNum, 0, StripeCount(parameters.FrameHeight) - 1, nameof(stripeNum));
        for (int plane = 0; plane < PostFilterFrames.NumPlanes(lrFrame); plane++)
        {
            if (lrFrame.Format.BytesPerSample == 1)
            {
                FilterStripe<byte>(parameters, upscaledCurrFrame, upscaledCdefFrame, lrFrame, (VideoPlane)plane, stripeNum, bits);
            }
            else
            {
                FilterStripe<ushort>(parameters, upscaledCurrFrame, upscaledCdefFrame, lrFrame, (VideoPlane)plane, stripeNum, bits);
            }
        }
    }

    private static void FilterStripe<T>(
        in LoopRestorationParams p,
        VideoFrame upscaledCurrFrame,
        VideoFrame upscaledCdefFrame,
        VideoFrame lrFrame,
        VideoPlane plane,
        int stripeNum,
        int bits)
        where T : unmanaged
    {
        int subX = plane == VideoPlane.Y ? 0 : lrFrame.Format.ChromaShiftX;
        int subY = plane == VideoPlane.Y ? 0 : lrFrame.Format.ChromaShiftY;
        int planeWidth = PostFilterFrames.Subsampled(p.UpscaledWidth, subX);
        int planeHeight = PostFilterFrames.Subsampled(p.FrameHeight, subY);
        int stripeStartY = (-8 + (stripeNum * 64)) >> subY;
        int stripeEndY = stripeStartY + (64 >> subY) - 1;
        int top = Math.Max(0, stripeStartY);
        int bottom = Math.Min(planeHeight, stripeEndY + 1);
        if (top >= bottom)
        {
            return;
        }

        PlaneView<T> curr = new(upscaledCurrFrame, plane, planeWidth, planeHeight);
        PlaneView<T> cdef = new(upscaledCdefFrame, plane, planeWidth, planeHeight);
        PlaneView<T> output = new(lrFrame, plane, planeWidth, planeHeight);

        LoopRestorationPlane settings = p[plane];
        if (settings.FrameRestorationType == LoopRestorationType.None)
        {
            for (int y = top; y < bottom; y++)
            {
                cdef.Row(y).CopyTo(output.Row(y));
            }

            return;
        }

        int unitSize = settings.LoopRestorationSize;
        if (unitSize is not (32 or 64 or 128 or 256) || unitSize < (64 >> subY))
        {
            throw new ArgumentException("LoopRestorationSize is not a size the bitstream can carry.", nameof(p));
        }

        int unitRows = CountUnitsInFrame(unitSize, planeHeight);
        int unitCols = CountUnitsInFrame(unitSize, planeWidth);
        if (settings.UnitStride < unitCols
            || settings.Units.Length < ((long)(unitRows - 1) * settings.UnitStride) + unitCols)
        {
            throw new ArgumentException("Too few restoration units for the frame size.", nameof(p));
        }

        // Stripes are offset by 8 luma rows like the unit rows are, so a stripe lies in one row of units.
        int unitRow = Math.Min(unitRows - 1, stripeNum * (64 >> subY) / unitSize);
        ReadOnlySpan<LoopRestorationUnit> units = settings.Units.Span.Slice(unitRow * settings.UnitStride, unitCols);
        int bitDepth = lrFrame.Format.BitDepth;

        Span<ushort> source = stackalloc ushort[SourceStride * (BlockSize + (2 * Pad))];
        Span<int> scratch = stackalloc int[2 * ((BoxStride * BoxStride) + (BlockSize * BlockSize))];
        int h = bottom - top;
        int w;
        for (int x = 0; x < planeWidth; x += w)
        {
            int unitCol = Math.Min(unitCols - 1, x / unitSize);
            int unitEnd = unitCol == unitCols - 1 ? planeWidth : (unitCol + 1) * unitSize;
            w = Math.Min(BlockSize, unitEnd - x);
            LoopRestorationUnit unit = units[unitCol];
            switch (unit.Type)
            {
                case LoopRestorationType.None:
                    for (int y = top; y < bottom; y++)
                    {
                        cdef.Row(y).Slice(x, w).CopyTo(output.Row(y).Slice(x, w));
                    }

                    break;
                case LoopRestorationType.Wiener:
                    LoadSource(curr, cdef, source, x, top, w, h, stripeStartY, stripeEndY);
                    if (bits != 0)
                    {
                        WienerVector(unit, source, output, x, top, w, h, bitDepth, bits);
                    }
                    else
                    {
                        Wiener(unit, source, output, x, top, w, h, bitDepth);
                    }

                    break;
                case LoopRestorationType.SelfGuided:
                    LoadSource(curr, cdef, source, x, top, w, h, stripeStartY, stripeEndY);
                    if (bits != 0)
                    {
                        SelfGuidedVector(unit, source, output, x, top, w, h, bitDepth);
                    }
                    else
                    {
                        SelfGuided(unit, source, scratch, output, x, top, w, h, bitDepth);
                    }

                    break;
                default:
                    throw new ArgumentException("A restoration unit has no such type.", nameof(p));
            }
        }
    }

    /// <summary>The get source sample process, section 7.17.6, for a block and three samples around it.</summary>
    private static void LoadSource<T>(
        PlaneView<T> curr,
        PlaneView<T> cdef,
        Span<ushort> source,
        int x0,
        int y0,
        int w,
        int h,
        int stripeStartY,
        int stripeEndY)
        where T : unmanaged
    {
        int planeEndX = cdef.Width - 1;
        int planeEndY = cdef.Height - 1;

        // The columns of the block and around it that the plane holds; the rest repeat its edges.
        int left = Math.Max(0, x0 - Pad);
        int before = left - (x0 - Pad);
        int count = Math.Min(planeEndX + 1, x0 + w + Pad) - left;
        for (int i = -Pad; i < h + Pad; i++)
        {
            int y = Math.Max(0, Math.Min(planeEndY, y0 + i));
            Span<T> samples;
            if (y < stripeStartY)
            {
                samples = curr.Row(Math.Max(stripeStartY - 2, y));
            }
            else if (y > stripeEndY)
            {
                samples = curr.Row(Math.Min(stripeEndY + 2, y));
            }
            else
            {
                samples = cdef.Row(y);
            }

            Span<ushort> line = source.Slice((i + Pad) * SourceStride, w + (2 * Pad));
            line[..before].Fill((ushort)Sample.Load(samples[0]));
            Cdef.Widen(samples.Slice(left, count), MemoryMarshal.Cast<ushort, short>(line.Slice(before, count)));
            line[(before + count)..].Fill((ushort)Sample.Load(samples[planeEndX]));
        }
    }

    /// <summary>The Wiener filter process, sections 7.17.4 and 7.17.5.</summary>
    private static void Wiener<T>(
        in LoopRestorationUnit unit,
        ReadOnlySpan<ushort> source,
        PlaneView<T> output,
        int x0,
        int y0,
        int w,
        int h,
        int bitDepth)
        where T : unmanaged
    {
        Span<int> vfilter = stackalloc int[7];
        Span<int> hfilter = stackalloc int[7];
        Coefficients(unit.Vertical, vfilter);
        Coefficients(unit.Horizontal, hfilter);

        int offset = 1 << (bitDepth + FilterBits - InterRound0 - 1);
        int limit = (1 << (bitDepth + 1 + FilterBits - InterRound0)) - 1;
        Span<int> intermediate = stackalloc int[(BlockSize + 6) * BlockSize];
        for (int r = 0; r < h + 6; r++)
        {
            for (int c = 0; c < w; c++)
            {
                int s = 0;
                for (int t = 0; t < 7; t++)
                {
                    s += hfilter[t] * source[(r * SourceStride) + c + t];
                }

                intermediate[(r * BlockSize) + c] = Math.Clamp(Round2(s, InterRound0), -offset, limit - offset);
            }
        }

        int maxSample = (1 << bitDepth) - 1;
        for (int r = 0; r < h; r++)
        {
            Span<T> line = output.Row(y0 + r).Slice(x0, w);
            for (int c = 0; c < w; c++)
            {
                int s = 0;
                for (int t = 0; t < 7; t++)
                {
                    s += vfilter[t] * intermediate[((r + t) * BlockSize) + c];
                }

                line[c] = Sample.Store<T>(Math.Clamp(Round2(s, InterRound1), 0, maxSample));
            }
        }
    }

    private static void Coefficients((sbyte C0, sbyte C1, sbyte C2) coeff, Span<int> filter)
    {
        filter[0] = filter[6] = coeff.C0;
        filter[1] = filter[5] = coeff.C1;
        filter[2] = filter[4] = coeff.C2;
        filter[3] = 128 - (2 * (coeff.C0 + coeff.C1 + coeff.C2));
    }

    /// <summary>The self guided filter process, section 7.17.2.</summary>
    private static void SelfGuided<T>(
        in LoopRestorationUnit unit,
        ReadOnlySpan<ushort> source,
        Span<int> scratch,
        PlaneView<T> output,
        int x0,
        int y0,
        int w,
        int h,
        int bitDepth)
        where T : unmanaged
    {
        int set = unit.SgrSet;
        if (set >= 16)
        {
            throw new ArgumentException("LrSgrSet is out of range.", nameof(unit));
        }

        Span<int> a = scratch[..(BoxStride * BoxStride)];
        Span<int> b = scratch.Slice(BoxStride * BoxStride, BoxStride * BoxStride);
        Span<int> flt0 = scratch.Slice(2 * BoxStride * BoxStride, BlockSize * BlockSize);
        Span<int> flt1 = scratch.Slice((2 * BoxStride * BoxStride) + (BlockSize * BlockSize), BlockSize * BlockSize);
        BoxFilter(source, a, b, flt0, w, h, set, 0, bitDepth);
        BoxFilter(source, a, b, flt1, w, h, set, 1, bitDepth);

        int w0 = unit.SgrXqd0;
        int w1 = unit.SgrXqd1;
        int w2 = (1 << SgrProjPrjBits) - w0 - w1;
        int r0 = SgrParams[(set * 4) + 0];
        int r1 = SgrParams[(set * 4) + 2];
        int maxSample = (1 << bitDepth) - 1;
        for (int i = 0; i < h; i++)
        {
            Span<T> line = output.Row(y0 + i).Slice(x0, w);
            for (int j = 0; j < w; j++)
            {
                // The block's own samples are UpscaledCdefFrame: they are inside the stripe.
                int u = source[((i + Pad) * SourceStride) + j + Pad] << SgrProjRstBits;
                int v = w1 * u;
                v += w0 * (r0 != 0 ? flt0[(i * BlockSize) + j] : u);
                v += w2 * (r1 != 0 ? flt1[(i * BlockSize) + j] : u);
                line[j] = Sample.Store<T>(Math.Clamp(Round2(v, SgrProjRstBits + SgrProjPrjBits), 0, maxSample));
            }
        }
    }

    /// <summary>The box filter process, section 7.17.3. Entry (i, j) of A and B is at (i + 1, j + 1).</summary>
    private static void BoxFilter(
        ReadOnlySpan<ushort> source,
        Span<int> arrayA,
        Span<int> arrayB,
        Span<int> filtered,
        int w,
        int h,
        int set,
        int pass,
        int bitDepth)
    {
        int r = SgrParams[(set * 4) + (pass * 2)];
        if (r == 0)
        {
            return;
        }

        int eps = SgrParams[(set * 4) + (pass * 2) + 1];
        int n = ((2 * r) + 1) * ((2 * r) + 1);
        int n2e = n * n * eps;
        int s = ((1 << SgrProjMtableBits) + (n2e / 2)) / n2e;
        int oneOverN = ((1 << SgrProjRecipBits) + (n / 2)) / n;
        for (int i = -1; i < h + 1; i++)
        {
            for (int j = -1; j < w + 1; j++)
            {
                int a = 0;
                int b = 0;
                for (int dy = -r; dy <= r; dy++)
                {
                    for (int dx = -r; dx <= r; dx++)
                    {
                        int c = source[((i + dy + Pad) * SourceStride) + j + dx + Pad];
                        a += c * c;
                        b += c;
                    }
                }

                a = Round2(a, 2 * (bitDepth - 8));
                int d = Round2(b, bitDepth - 8);
                long p = Math.Max(0, ((long)a * n) - ((long)d * d));
                long z = ((p * s) + (1L << (SgrProjMtableBits - 1))) >> SgrProjMtableBits;
                int a2;
                if (z >= 255)
                {
                    a2 = 256;
                }
                else if (z == 0)
                {
                    a2 = 1;
                }
                else
                {
                    a2 = (((int)z << SgrProjSgrBits) + ((int)z / 2)) / ((int)z + 1);
                }

                long b2 = (long)((1 << SgrProjSgrBits) - a2) * b * oneOverN;
                int at = ((i + 1) * BoxStride) + j + 1;
                arrayA[at] = a2;
                arrayB[at] = (int)((b2 + (1L << (SgrProjRecipBits - 1))) >> SgrProjRecipBits);
            }
        }

        for (int i = 0; i < h; i++)
        {
            int shift = pass == 0 && (i & 1) != 0 ? 4 : 5;
            for (int j = 0; j < w; j++)
            {
                int a = 0;
                int b = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int weight;
                        if (pass == 0)
                        {
                            weight = ((i + dy) & 1) != 0 ? (dx == 0 ? 6 : 5) : 0;
                        }
                        else
                        {
                            weight = dx == 0 || dy == 0 ? 4 : 3;
                        }

                        int at = ((i + dy + 1) * BoxStride) + j + dx + 1;
                        a += weight * arrayA[at];
                        b += weight * arrayB[at];
                    }
                }

                int v = (a * source[((i + Pad) * SourceStride) + j + Pad]) + b;
                filtered[(i * BlockSize) + j] = Round2(v, SgrProjSgrBits + shift - SgrProjRstBits);
            }
        }
    }

    private static int Round2(int value, int shift) => shift == 0 ? value : (value + (1 << (shift - 1))) >> shift;
}
