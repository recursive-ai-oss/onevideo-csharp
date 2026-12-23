using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.Av1.PostFilter;

/// <summary>Inputs of the upscaling process (AV1 section 7.16), for a frame with use_superres equal to 1.</summary>
/// <param name="FrameWidth">The coded, downscaled luma width.</param>
/// <param name="UpscaledWidth">The luma width after upscaling.</param>
/// <param name="FrameHeight">The luma height.</param>
internal readonly record struct SuperresParams(int FrameWidth, int UpscaledWidth, int FrameHeight);

/// <summary>The horizontal super-resolution upscaling process, AV1 section 7.16.</summary>
/// <remarks>
/// The input planes must reach the frame width rounded up to a multiple of 8 luma samples, borders included, and hold the
/// decoded samples there: the filter reads them. Decoding upscales two frames this way, CdefFrame and CurrFrame.
/// </remarks>
internal static partial class SuperresUpscaler
{
    private const int FilterBits = 7;
    private const int FilterTaps = 8;
    private const int FilterOffset = 3;
    private const int ScaleBits = 14;
    private const int ScaleMask = (1 << ScaleBits) - 1;
    private const int ExtraBits = 8;

    // Upscale_Filter[ SUPERRES_FILTER_SHIFTS ][ SUPERRES_FILTER_TAPS ].
    private static readonly short[] UpscaleFilter =
    [
        0, 0, 0, 128, 0, 0, 0, 0,
        0, 0, -1, 128, 2, -1, 0, 0,
        0, 1, -3, 127, 4, -2, 1, 0,
        0, 1, -4, 127, 6, -3, 1, 0,
        0, 2, -6, 126, 8, -3, 1, 0,
        0, 2, -7, 125, 11, -4, 1, 0,
        -1, 2, -8, 125, 13, -5, 2, 0,
        -1, 3, -9, 124, 15, -6, 2, 0,
        -1, 3, -10, 123, 18, -6, 2, -1,
        -1, 3, -11, 122, 20, -7, 3, -1,
        -1, 4, -12, 121, 22, -8, 3, -1,
        -1, 4, -13, 120, 25, -9, 3, -1,
        -1, 4, -14, 118, 28, -9, 3, -1,
        -1, 4, -15, 117, 30, -10, 4, -1,
        -1, 5, -16, 116, 32, -11, 4, -1,
        -1, 5, -16, 114, 35, -12, 4, -1,
        -1, 5, -17, 112, 38, -12, 4, -1,
        -1, 5, -18, 111, 40, -13, 5, -1,
        -1, 5, -18, 109, 43, -14, 5, -1,
        -1, 6, -19, 107, 45, -14, 5, -1,
        -1, 6, -19, 105, 48, -15, 5, -1,
        -1, 6, -19, 103, 51, -16, 5, -1,
        -1, 6, -20, 101, 53, -16, 6, -1,
        -1, 6, -20, 99, 56, -17, 6, -1,
        -1, 6, -20, 97, 58, -17, 6, -1,
        -1, 6, -20, 95, 61, -18, 6, -1,
        -2, 7, -20, 93, 64, -18, 6, -2,
        -2, 7, -20, 91, 66, -19, 6, -1,
        -2, 7, -20, 88, 69, -19, 6, -1,
        -2, 7, -20, 86, 71, -19, 6, -1,
        -2, 7, -20, 84, 74, -20, 7, -2,
        -2, 7, -20, 81, 76, -20, 7, -1,
        -2, 7, -20, 79, 79, -20, 7, -2,
        -1, 7, -20, 76, 81, -20, 7, -2,
        -2, 7, -20, 74, 84, -20, 7, -2,
        -1, 6, -19, 71, 86, -20, 7, -2,
        -1, 6, -19, 69, 88, -20, 7, -2,
        -1, 6, -19, 66, 91, -20, 7, -2,
        -2, 6, -18, 64, 93, -20, 7, -2,
        -1, 6, -18, 61, 95, -20, 6, -1,
        -1, 6, -17, 58, 97, -20, 6, -1,
        -1, 6, -17, 56, 99, -20, 6, -1,
        -1, 6, -16, 53, 101, -20, 6, -1,
        -1, 5, -16, 51, 103, -19, 6, -1,
        -1, 5, -15, 48, 105, -19, 6, -1,
        -1, 5, -14, 45, 107, -19, 6, -1,
        -1, 5, -14, 43, 109, -18, 5, -1,
        -1, 5, -13, 40, 111, -18, 5, -1,
        -1, 4, -12, 38, 112, -17, 5, -1,
        -1, 4, -12, 35, 114, -16, 5, -1,
        -1, 4, -11, 32, 116, -16, 5, -1,
        -1, 4, -10, 30, 117, -15, 4, -1,
        -1, 3, -9, 28, 118, -14, 4, -1,
        -1, 3, -9, 25, 120, -13, 4, -1,
        -1, 3, -8, 22, 121, -12, 4, -1,
        -1, 3, -7, 20, 122, -11, 3, -1,
        -1, 2, -6, 18, 123, -10, 3, -1,
        0, 2, -6, 15, 124, -9, 3, -1,
        0, 2, -5, 13, 125, -8, 2, -1,
        0, 1, -4, 11, 125, -7, 2, 0,
        0, 1, -3, 8, 126, -6, 2, 0,
        0, 1, -3, 6, 127, -4, 1, 0,
        0, 1, -2, 4, 127, -3, 1, 0,
        0, 0, -1, 2, 128, -1, 0, 0,
    ];

    /// <summary>The number of rows of a plane: what <see cref="ApplyRows"/> counts in.</summary>
    public static int PlaneHeight(in SuperresParams parameters, VideoFrame frame, VideoPlane plane) =>
        PostFilterFrames.Subsampled(parameters.FrameHeight, plane == VideoPlane.Y ? 0 : frame.Format.ChromaShiftY);

    public static void Apply(in SuperresParams parameters, VideoFrame inputFrame, VideoFrame outputFrame, int vectorBits = 512)
    {
        ArgumentNullException.ThrowIfNull(inputFrame);
        for (int plane = 0; plane < PostFilterFrames.NumPlanes(inputFrame); plane++)
        {
            int height = PlaneHeight(parameters, inputFrame, (VideoPlane)plane);
            ApplyRows(parameters, inputFrame, outputFrame, (VideoPlane)plane, 0, height, vectorBits);
        }
    }

    /// <summary>Upscales some rows of one plane. Every row is independent of every other.</summary>
    /// <remarks><c>vectorBits</c> is the widest vector form to use, or 0 for the scalar code that follows the specification.</remarks>
    public static void ApplyRows(
        in SuperresParams parameters,
        VideoFrame inputFrame,
        VideoFrame outputFrame,
        VideoPlane plane,
        int firstRow,
        int rowCount,
        int vectorBits = 512)
    {
        PostFilterFrames.Check(inputFrame, outputFrame);
        PostFilterFrames.CheckFrameSize(parameters.UpscaledWidth, parameters.FrameHeight);
        PostFilterFrames.CheckRange(parameters.FrameWidth, 1, parameters.UpscaledWidth, nameof(parameters));
        PostFilterFrames.CheckRange((int)plane, 0, PostFilterFrames.NumPlanes(inputFrame) - 1, nameof(plane));
        int height = PlaneHeight(parameters, inputFrame, plane);
        PostFilterFrames.CheckRange(firstRow, 0, height, nameof(firstRow));
        PostFilterFrames.CheckRange(rowCount, 0, height - firstRow, nameof(rowCount));
        if (inputFrame.Format.BytesPerSample == 1)
        {
            Upscale<byte>(parameters, inputFrame, outputFrame, plane, firstRow, rowCount, vectorBits);
        }
        else
        {
            Upscale<ushort>(parameters, inputFrame, outputFrame, plane, firstRow, rowCount, vectorBits);
        }
    }

    private static void Upscale<T>(
        in SuperresParams p,
        VideoFrame inputFrame,
        VideoFrame outputFrame,
        VideoPlane plane,
        int firstRow,
        int rowCount,
        int vectorBits)
        where T : unmanaged
    {
        int subX = plane == VideoPlane.Y ? 0 : inputFrame.Format.ChromaShiftX;
        int downscaledPlaneW = PostFilterFrames.Subsampled(p.FrameWidth, subX);
        int upscaledPlaneW = PostFilterFrames.Subsampled(p.UpscaledWidth, subX);
        int stepX = ((downscaledPlaneW << ScaleBits) + (upscaledPlaneW / 2)) / upscaledPlaneW;
        int err = (upscaledPlaneW * stepX) - (downscaledPlaneW << ScaleBits);
        int initialSubpelX =
            ((-((upscaledPlaneW - downscaledPlaneW) << (ScaleBits - 1)) + (upscaledPlaneW / 2)) / upscaledPlaneW)
            + (1 << (ExtraBits - 1)) - (err / 2);
        initialSubpelX &= ScaleMask;
        int miW = (2 * ((p.FrameWidth + 7) >> 3)) >> subX;
        int maxX = (miW * 4) - 1;
        int maxSample = (1 << inputFrame.Format.BitDepth) - 1;
        int height = PlaneHeight(p, inputFrame, plane);

        PlaneView<T> input = new(inputFrame, plane, maxX + 1, height);
        PlaneView<T> output = new(outputFrame, plane, upscaledPlaneW, height);
        for (int y = firstRow; y < firstRow + rowCount; y++)
        {
            Span<T> source = input.Row(y);
            Span<T> destination = output.Row(y);
            // The vector forms take the outputs whose taps all lie inside the row; the scalar code takes those at its ends.
            int done = 0, doneTo = 0;
            if (vectorBits != 0 && Vector128.IsHardwareAccelerated)
            {
                // The first output whose leftmost tap is at column 0 or beyond.
                int start = (-1 << ScaleBits) + initialSubpelX;
                done = Math.Min(upscaledPlaneW, (((FilterOffset << ScaleBits) - start) + stepX - 1) / stepX);

                // Past the last one whose rightmost tap is at column maxX or before.
                int limit = ((maxX - (FilterTaps - 1 - FilterOffset) + 1) << ScaleBits) - start;
                int end = limit <= 0 ? 0 : Math.Min(upscaledPlaneW, ((limit - 1) / stepX) + 1);
                doneTo = vectorBits >= 256 && Vector256.IsHardwareAccelerated
                    ? Upscale256(source, destination, done, end, start, stepX, maxSample)
                    : Upscale128(source, destination, done, end, start, stepX, maxSample);
            }

            for (int x = 0; x < upscaledPlaneW; x++)
            {
                if (x == done && doneTo > done)
                {
                    x = doneTo - 1;
                    continue;
                }

                int srcX = (-1 << ScaleBits) + initialSubpelX + (x * stepX);
                int srcXPx = srcX >> ScaleBits;
                int srcXSubpel = (srcX & ScaleMask) >> ExtraBits;
                ReadOnlySpan<short> filter = UpscaleFilter.AsSpan(srcXSubpel * FilterTaps, FilterTaps);
                int sum = 0;
                for (int k = 0; k < FilterTaps; k++)
                {
                    int sampleX = Math.Clamp(srcXPx + (k - FilterOffset), 0, maxX);
                    sum += Sample.Load(source[sampleX]) * filter[k];
                }

                destination[x] = Sample.Store<T>(Math.Clamp((sum + (1 << (FilterBits - 1))) >> FilterBits, 0, maxSample));
            }
        }
    }
}
