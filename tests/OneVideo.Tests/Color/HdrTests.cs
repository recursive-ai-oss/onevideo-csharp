using static RecursiveAI.OneVideo.Tests.Color.ColorFrames;

namespace RecursiveAI.OneVideo.Tests.Color;

public class HdrTests
{
    private static readonly VideoColorDescription Pq = Describe(
        MatrixCoefficients.Bt2020NonConstant, true, TransferCharacteristics.Pq, ColorPrimaries.Bt2020);

    private static readonly VideoColorDescription Hlg = Pq with { Transfer = TransferCharacteristics.Hlg };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(20)]
    [InlineData(80)]
    [InlineData(203)]
    [InlineData(400)]
    [InlineData(1000)]
    [InlineData(4000)]
    public void PqGreyFollowsTheToneCurve(double nits)
    {
        (int r, int g, int b) = Grey(Pq, PqSignal(nits));

        double expected = 255 * Srgb(ToneMapped(nits, 1000));
        Assert.InRange(r, expected - 1.5, expected + 1.5);
        Assert.Equal(r, g);
        Assert.Equal(r, b);
    }

    [Fact]
    public void ReferenceWhiteStaysBrightAndThePeakIsWhite()
    {
        // BT.2408: diffuse white is 203 cd/m², which HLG puts at 75 % and PQ at 58 %.
        Assert.InRange(Grey(Pq, 0.58).R, 225, 235);
        Assert.InRange(Grey(Hlg, 0.75).R, Grey(Pq, 0.58).R - 1, Grey(Pq, 0.58).R + 1);
        Assert.Equal(255, Grey(Hlg, 1).R);
        Assert.Equal(255, Grey(Pq, PqSignal(1000)).R);
        Assert.Equal(0, Grey(Pq, 0).R);

        // Highlights keep their order up to the peak, and a higher stated peak keeps more of them.
        Assert.True(Grey(Pq, PqSignal(600)).R < Grey(Pq, PqSignal(900)).R);
        VideoColorConverterOptions bright = new() { HdrPeakNits = 4000 };
        Assert.True(Grey(Pq, PqSignal(1000), bright).R < 255);
        Assert.Equal(255, Grey(Pq, PqSignal(4000), bright).R);
    }

    [Theory]
    [InlineData(150, 60, 20)]
    [InlineData(1000, 500, 100)]
    [InlineData(4000, 1000, 2000)]
    [InlineData(100, 400, 900)]
    public void ToneMappingKeepsTheRatiosOfLinearLight(double r, double g, double b)
    {
        // An in-gamut BT.709 colour, expressed in BT.2020 (the matrix of BT.2087).
        double r2020 = (0.6274 * r) + (0.3293 * g) + (0.0433 * b);
        double g2020 = (0.0691 * r) + (0.9195 * g) + (0.0114 * b);
        double b2020 = (0.0164 * r) + (0.0880 * g) + (0.8956 * b);
        const int Depth = 12;
        double er = PqSignal(r2020), eg = PqSignal(g2020), eb = PqSignal(b2020);
        double y = (0.2627 * er) + (0.6780 * eg) + (0.0593 * eb);
        var actual = Rgb(Pq, Code(y), Code(((eb - y) / 1.8814) + 0.5), Code(((er - y) / 1.4746) + 0.5), Depth);

        double highest = Math.Max(r, Math.Max(g, b));
        double mapped = ToneMapped(highest, 1000);
        double[] expected = [r / highest * mapped, g / highest * mapped, b / highest * mapped];
        int[] channels = [actual.R, actual.G, actual.B];
        for (int i = 0; i < 3; i++)
        {
            Assert.InRange(channels[i], (255 * Srgb(expected[i])) - 2, (255 * Srgb(expected[i])) + 2);
        }

        static int Code(double value) => (int)Math.Round(value * ((1 << Depth) - 1));
    }

    [Fact]
    public void ColoursOutsideBt709KeepTheirLuminance()
    {
        // Pure BT.2020 green at 100 cd/m²: Y'CbCr of R' = B' = 0, below the knee.
        double e = PqSignal(100);
        double y = 0.6780 * e;
        var actual = Rgb(Pq, (int)Math.Round(y * 1023), (int)Math.Round(((-y / 1.8814) + 0.5) * 1023),
            (int)Math.Round(((-y / 1.4746) + 0.5) * 1023), 10);

        double luminance = (0.2126 * Linear(actual.R)) + (0.7152 * Linear(actual.G)) + (0.0722 * Linear(actual.B));
        Assert.InRange(luminance * 203, 66, 70); // 0.678 * 100
        Assert.True(actual.G > actual.R && actual.G > actual.B);
    }

    [Fact]
    public void WideGamutSdrKeepsGreysAndSaturatesColours()
    {
        VideoColorDescription wide = Describe(MatrixCoefficients.Bt2020NonConstant, primaries: ColorPrimaries.Bt2020);
        VideoColorDescription narrow = wide with { Primaries = ColorPrimaries.Bt709 };
        foreach (int y in new[] { 16, 17, 30, 126, 200, 235 })
        {
            int expected = Rgb(narrow, y, 128, 128).R;
            Assert.InRange(Rgb(wide, y, 128, 128).G, expected - 1, expected + 1);
        }

        // A muted red is more saturated once its BT.2020 primaries are honoured.
        var converted = Rgb(wide, 90, 115, 170);
        var relabelled = Rgb(narrow, 90, 115, 170);
        Assert.True(converted.R > relabelled.R && converted.G < relabelled.G);
    }

    private static (int R, int G, int B) Grey(VideoColorDescription color, double signal, VideoColorConverterOptions? options = null)
        => Rgb(color, (int)Math.Round(signal * 4095), 2048, 2048, 12, options: options);

    private static double PqSignal(double nits)
    {
        double y = Math.Pow(nits / 10000, 2610.0 / 16384);
        return Math.Pow(((3424.0 / 4096) + (2413.0 / 128 * y)) / (1 + (2392.0 / 128 * y)), 2523.0 / 32);
    }

    private static double PqNits(double signal)
    {
        double p = Math.Pow(signal, 32.0 / 2523);
        return 10000 * Math.Pow(Math.Max(p - (3424.0 / 4096), 0) / ((2413.0 / 128) - (2392.0 / 128 * p)), 16384.0 / 2610);
    }

    // BT.2408 Annex 5 from a given mastering peak to a 203 cd/m² display, as a fraction of that display's white.
    private static double ToneMapped(double nits, double peak)
    {
        double e1 = Math.Min(PqSignal(nits) / PqSignal(peak), 1);
        double maxLum = PqSignal(203) / PqSignal(peak);
        double ks = (1.5 * maxLum) - 0.5;
        if (e1 >= ks)
        {
            double t = (e1 - ks) / (1 - ks);
            e1 = (((2 * t * t * t) - (3 * t * t) + 1) * ks) + (((t * t * t) - (2 * t * t) + t) * (1 - ks))
                + (((-2 * t * t * t) + (3 * t * t)) * maxLum);
        }

        return Math.Min(PqNits(e1 * PqSignal(peak)) / 203, 1);
    }

    private static double Srgb(double linear)
        => linear <= 0.0031308 ? 12.92 * linear : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;

    private static double Linear(int code)
    {
        double v = code / 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }
}
