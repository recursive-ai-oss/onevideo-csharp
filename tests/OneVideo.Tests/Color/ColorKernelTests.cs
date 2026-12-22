using System.Runtime.Intrinsics;
using static RecursiveAI.OneVideo.Tests.Color.ColorFrames;

namespace RecursiveAI.OneVideo.Tests.Color;

/// <summary>Every vector width against the scalar reference, and the behaviour of the converter as an object.</summary>
public class ColorKernelTests
{
    private const TransferCharacteristics Sdr = TransferCharacteristics.Bt709;
    private const TransferCharacteristics Pq = TransferCharacteristics.Pq;
    private const TransferCharacteristics Hlg = TransferCharacteristics.Hlg;

    [Theory]
    [InlineData(ColorSimdPath.Vector128, 4)]
    [InlineData(ColorSimdPath.Vector256, 8)]
    [InlineData(ColorSimdPath.Vector512, 16)]
    public void VectorKernelsMatchScalar(object path, int lanes)
    {
        var simd = (ColorSimdPath)path;
        Random random = new(lanes);
        using VideoFramePool pool = new();
        int[] sizes = [1, 2, 3, 5, 15, 16, 17, 31, 33, 34, 35, 63, 66, 131];
        VideoColorDescription[] colors =
        [
            Describe(MatrixCoefficients.Bt709),
            Describe(MatrixCoefficients.Smpte170M, true),
            Describe(MatrixCoefficients.Bt2020NonConstant, primaries: ColorPrimaries.Bt709),
            Describe(MatrixCoefficients.Identity, true),
            Describe(MatrixCoefficients.YCgCo),
            Describe(MatrixCoefficients.Bt2020NonConstant, transfer: Sdr),
            Describe(MatrixCoefficients.Bt2020NonConstant, transfer: Pq),
            Describe(MatrixCoefficients.Bt2020NonConstant, true, Pq, ColorPrimaries.Smpte432),
            Describe(MatrixCoefficients.Bt2020NonConstant, transfer: Hlg),
        ];
        long converted = 0;

        for (int i = 0; i < 900; i++)
        {
            var subsampling = (ChromaSubsampling)(i % 4);
            int depth = (i / 4 % 3) switch { 0 => 8, 1 => 10, _ => 12 };
            int width = sizes[random.Next(sizes.Length)];
            int height = 1 + random.Next(9);
            VideoRect visible = new(random.Next(5), random.Next(5), width, height);
            using VideoFrame frame = pool.Rent(new VideoFrameFormat(
                visible.X + width + random.Next(3), visible.Y + height + random.Next(3), subsampling, depth, HasAlpha: i % 7 == 0));
            Randomize(frame, random, extremes: i % 3 == 0);
            frame.SetVisible(visible);
            frame.Color = colors[random.Next(colors.Length)] with { ChromaLocation = (ChromaLocation)random.Next(4) };

            VideoColorConverterOptions options = new()
            {
                PixelOrder = (VideoPixelOrder)(i & 1),
                PremultiplyAlpha = (i & 2) != 0,
            };
            VideoColorConverter vector = new(options) { Path = simd };
            VideoColorConverter scalar = new(options) { Path = ColorSimdPath.Scalar };

            byte[] expected = Convert(scalar, frame);
            byte[] actual = Convert(vector, frame);

            Assert.True(expected.AsSpan().SequenceEqual(actual), $"case {i}: {frame.Format} {visible} {frame.Color}");
            Assert.Equal(0, scalar.VectorPixels);
            Assert.Equal((long)(width - (width % lanes)) * height, vector.VectorPixels);
            converted += vector.VectorPixels;
        }

        Assert.True(converted > 0);
    }

    [Fact]
    public void TheWidestAcceleratedKernelIsChosen()
    {
        ColorSimdPath expected = Vector512.IsHardwareAccelerated ? ColorSimdPath.Vector512
            : Vector256.IsHardwareAccelerated ? ColorSimdPath.Vector256
            : Vector128.IsHardwareAccelerated ? ColorSimdPath.Vector128
            : ColorSimdPath.Scalar;
        Assert.Equal(expected, new VideoColorConverter().Path);
    }

    [Fact]
    public void RowsCanBeSplitAcrossThreadsAndPaddingIsUntouched()
    {
        using VideoFramePool pool = new();
        using VideoFrame frame = pool.Rent(new VideoFrameFormat(322, 182));
        Randomize(frame, new Random(3), extremes: false);
        frame.SetVisible(new VideoRect(1, 1, 319, 179));
        const int Stride = (319 * 4) + 12;
        VideoColorConverter converter = new();

        byte[] whole = new byte[(Stride * 178) + (319 * 4)];
        whole.AsSpan().Fill(7);
        byte[] split = (byte[])whole.Clone();
        converter.Convert(frame, whole, Stride);
        Parallel.For(0, 179, row => converter.Convert(frame, split, Stride, row, 1));

        Assert.Equal(whole, split);
        for (int row = 0; row < 178; row++)
        {
            Assert.Equal(-1, whole.AsSpan((row * Stride) + (319 * 4), 12).IndexOfAnyExcept((byte)7));
        }
    }

    [Theory]
    [InlineData(TransferCharacteristics.Bt709, 8)]
    [InlineData(TransferCharacteristics.Pq, 10)]
    public void ConvertingAllocatesNothingAfterTheFirstFrame(TransferCharacteristics transfer, int depth)
    {
        using VideoFramePool pool = new();
        using VideoFrame frame = pool.Rent(new VideoFrameFormat(320, 180, BitDepth: depth));
        frame.Color = Describe(transfer: transfer);
        byte[] output = new byte[320 * 180 * 4];
        VideoColorConverter converter = new();
        // The runtime itself allocates now and then while it re-jits, so look for one batch without any allocation.
        long least = long.MaxValue;
        for (int batch = 0; batch < 5 && least != 0; batch++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 20; i++)
            {
                converter.Convert(frame, output, 320 * 4);
            }

            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, least);
    }

    [Fact]
    public void RejectsBadArguments()
    {
        using VideoFramePool pool = new();
        using VideoFrame frame = pool.Rent(new VideoFrameFormat(16, 8));
        VideoColorConverter converter = new();
        byte[] output = new byte[16 * 8 * 4];

        Assert.Throws<ArgumentOutOfRangeException>(() => converter.Convert(frame, output, 63));
        Assert.Throws<ArgumentException>(() => converter.Convert(frame, output.AsSpan(1), 64));
        Assert.Throws<ArgumentException>(() => converter.Convert(frame, output, 65));
        Assert.Throws<ArgumentOutOfRangeException>(() => converter.Convert(frame, output, 64, 4, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => converter.Convert(frame, output, 64, -1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VideoColorConverter(new() { HdrPeakNits = double.NaN }));
        using VideoFrame deep = pool.Rent(new VideoFrameFormat(16, 8, BitDepth: 16));
        Assert.Throws<UnsupportedVideoException>(() => converter.Convert(deep, output, 64));
    }

    // Samples outside the bit depth are included: they must not make the kernels disagree.
    private static void Randomize(VideoFrame frame, Random random, bool extremes)
    {
        int max = (1 << frame.Format.BitDepth) - 1;
        for (VideoPlane plane = VideoPlane.Y; plane <= VideoPlane.Alpha; plane++)
        {
            if (frame.Format.HasPlane(plane))
            {
                Fill(frame, plane, (_, _) => extremes
                    ? random.Next(3) switch { 0 => 0, 1 => max, _ => 65535 }
                    : random.Next(max + 1));
            }
        }
    }
}
