using static RecursiveAI.OneVideo.Tests.Color.ColorFrames;

namespace RecursiveAI.OneVideo.Tests.Color;

/// <summary>Known colours, derived here from the standards' formulas rather than from the converter's.</summary>
public class ColorValueTests
{
    private const MatrixCoefficients Bt709 = MatrixCoefficients.Bt709;
    private const MatrixCoefficients Bt601 = MatrixCoefficients.Smpte170M;
    private const MatrixCoefficients Bt2020 = MatrixCoefficients.Bt2020NonConstant;

    // 100 % colour bar codes of BT.601, BT.709 and BT.2020 in 8- and 10-bit narrow range.
    [Theory]
    [InlineData(Bt709, 8, 235, 128, 128, 255, 255, 255)]
    [InlineData(Bt709, 8, 16, 128, 128, 0, 0, 0)]
    [InlineData(Bt709, 8, 63, 102, 240, 255, 0, 0)]
    [InlineData(Bt709, 8, 173, 42, 26, 0, 255, 0)]
    [InlineData(Bt709, 8, 32, 240, 118, 0, 0, 255)]
    [InlineData(Bt601, 8, 81, 90, 240, 255, 0, 0)]
    [InlineData(Bt601, 8, 145, 54, 34, 0, 255, 0)]
    [InlineData(Bt601, 8, 41, 240, 110, 0, 0, 255)]
    [InlineData(Bt709, 10, 940, 512, 512, 255, 255, 255)]
    [InlineData(Bt709, 10, 250, 409, 960, 255, 0, 0)]
    [InlineData(Bt2020, 10, 294, 387, 960, 255, 0, 0)]
    [InlineData(Bt2020, 12, 3760, 2048, 2048, 255, 255, 255)]
    public void ColourBars(MatrixCoefficients matrix, int depth, int y, int u, int v, int r, int g, int b)
    {
        // Primaries are left at BT.709 so that the BT.2020 case tests the matrix alone.
        (int red, int green, int blue) = Rgb(Describe(matrix, primaries: ColorPrimaries.Bt709), y, u, v, depth);

        // The codes are rounded, which moves the result by up to about 1.
        Assert.InRange(red, r - 1, r + 1);
        Assert.InRange(green, g - 1, g + 1);
        Assert.InRange(blue, b - 1, b + 1);
    }

    [Theory]
    [InlineData(MatrixCoefficients.Bt709, 0.2126, 0.0722)]
    [InlineData(MatrixCoefficients.Fcc, 0.30, 0.11)]
    [InlineData(MatrixCoefficients.Bt470Bg, 0.299, 0.114)]
    [InlineData(MatrixCoefficients.Smpte170M, 0.299, 0.114)]
    [InlineData(MatrixCoefficients.Smpte240M, 0.212, 0.087)]
    [InlineData(MatrixCoefficients.Bt2020NonConstant, 0.2627, 0.0593)]
    public void MatchesTheH273EquationsWithinOneStep(MatrixCoefficients matrix, double kr, double kb)
    {
        Random random = new(1);
        foreach (int depth in new[] { 8, 10, 12 })
        {
            foreach (bool full in new[] { false, true })
            {
                for (int i = 0; i < 60; i++)
                {
                    int max = (1 << depth) - 1;
                    int y = random.Next(max + 1), u = random.Next(max + 1), v = random.Next(max + 1);
                    double unit = 1 << (depth - 8);
                    double luma = full ? y / (double)max : (y - (16 * unit)) / (219 * unit);
                    double pb = (u - (128 * unit)) / (full ? max : 224 * unit);
                    double pr = (v - (128 * unit)) / (full ? max : 224 * unit);
                    double r = luma + (2 * (1 - kr) * pr);
                    double b = luma + (2 * (1 - kb) * pb);
                    double g = (luma - (kr * r) - (kb * b)) / (1 - kr - kb);

                    var actual = Rgb(Describe(matrix, full, primaries: ColorPrimaries.Bt709), y, u, v, depth);

                    AssertNear(r, actual.R);
                    AssertNear(g, actual.G);
                    AssertNear(b, actual.B);
                }
            }
        }
    }

    [Fact]
    public void IdentityAndYCgCo()
    {
        // Identity: the planes are G, B, R.
        Assert.Equal((30, 10, 20), Rgb(Describe(MatrixCoefficients.Identity, true), 10, 20, 30));
        Assert.Equal((255, 0, 0), Rgb(Describe(MatrixCoefficients.Identity), 16, 16, 235));

        // YCgCo of pure red at full range: Y = R/4, Cg = -R/4, Co = R/2.
        (int r, int g, int b) = Rgb(Describe(MatrixCoefficients.YCgCo, true), 64, 64, 255);
        Assert.InRange(r, 254, 255);
        Assert.InRange(g, 0, 1);
        Assert.InRange(b, 0, 1);
    }

    [Fact]
    public void UnspecifiedMatrixFollowsThePictureSize()
    {
        VideoColorDescription unspecified = VideoColorDescription.Unspecified;
        Assert.Equal(Rgb(Describe(Bt601), 63, 102, 240), Rgb(unspecified, 63, 102, 240, width: 720));
        Assert.Equal(Rgb(Describe(Bt709), 63, 102, 240), Rgb(unspecified, 63, 102, 240, width: 1280));
        Assert.NotEqual(Rgb(Describe(Bt601), 63, 102, 240), Rgb(Describe(Bt709), 63, 102, 240));
    }

    [Theory]
    [InlineData(MatrixCoefficients.Bt2020Constant)]
    [InlineData((MatrixCoefficients)14)]
    public void RefusesMatricesItCannotConvert(MatrixCoefficients matrix)
        => Assert.Throws<UnsupportedVideoException>(() => Rgb(Describe(matrix), 100, 100, 100));

    [Fact]
    public void Bgra()
    {
        using VideoFramePool pool = new();
        using VideoFrame frame = Flat(pool, Describe(Bt709), 63, 102, 240);
        byte[] rgba = Convert(new VideoColorConverter(), frame);
        byte[] bgra = Convert(new VideoColorConverter(new() { PixelOrder = VideoPixelOrder.Bgra }), frame);
        Assert.Equal((rgba[0], rgba[1], rgba[2], rgba[3]), (bgra[2], bgra[1], bgra[0], bgra[3]));
        Assert.True(rgba[0] > 250);
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(10, false)]
    [InlineData(10, true)]
    public void AlphaStraightOrPremultiplied(int depth, bool premultiply)
    {
        using VideoFramePool pool = new();
        using VideoFrame frame = pool.Rent(new VideoFrameFormat(256, 2, BitDepth: depth, HasAlpha: true));
        int unit = 1 << (depth - 8);
        int max = (1 << depth) - 1;
        Fill(frame, VideoPlane.Y, (_, _) => 180 * unit);
        Fill(frame, VideoPlane.Alpha, (x, _) => x * max / 255);
        frame.Color = Describe(Bt709);
        byte[] output = Convert(new VideoColorConverter(new() { PremultiplyAlpha = premultiply }), frame);

        double grey = (180 - 16) / 219.0;
        for (int x = 0; x < 256; x++)
        {
            Assert.Equal(x, output[(x * 4) + 3]);
            AssertNear(premultiply ? grey * x / 255 : grey, output[x * 4]);
            AssertNear(premultiply ? grey * x / 255 : grey, output[(x * 4) + 2]);
        }
    }

    [Theory]
    [InlineData(ChromaLocation.Left, 0.0, 0.5)]
    [InlineData(ChromaLocation.Center, 0.5, 0.5)]
    [InlineData(ChromaLocation.TopLeft, 0.0, 0.0)]
    public void ChromaIsInterpolatedAtItsSignalledPosition(ChromaLocation location, double offsetX, double offsetY)
    {
        // With constant luma, R depends on Cr alone, so a ramp in Cr reads back where each pixel sampled it.
        VideoColorDescription color = Describe(Bt709, true, primaries: ColorPrimaries.Bt709, location: location);
        using VideoFramePool pool = new();
        using VideoFrame frame = pool.Rent(new VideoFrameFormat(64, 48));
        Fill(frame, VideoPlane.Y, (_, _) => 128);
        foreach (bool horizontal in new[] { true, false })
        {
            Fill(frame, VideoPlane.V, (x, y) => 80 + (4 * (horizontal ? x : y)));
            foreach (VideoRect visible in new[] { new VideoRect(0, 0, 40, 30), new VideoRect(3, 5, 37, 29) })
            {
                frame.SetVisible(visible);
                frame.Color = color;
                byte[] output = Convert(new VideoColorConverter(), frame);

                // Interior pixels: at the edges of the visible area the outer sample repeats.
                for (int row = 2; row < visible.Height - 2; row++)
                {
                    for (int column = 2; column < visible.Width - 2; column++)
                    {
                        // Luma position p lies at chroma coordinate (p - offset) / 2.
                        double position = horizontal ? (visible.X + column - offsetX) / 2 : (visible.Y + row - offsetY) / 2;
                        double cr = 80 + (4 * position) - 128;
                        double expected = (128 + (1.5748 * cr)) / 255;
                        AssertNear(expected, output[((row * visible.Width) + column) * 4]);
                    }
                }
            }
        }
    }

    private static void AssertNear(double expected, int actual)
    {
        double code = Math.Clamp(expected, 0, 1) * 255;
        Assert.InRange(actual, code - 1, code + 1);
    }
}
