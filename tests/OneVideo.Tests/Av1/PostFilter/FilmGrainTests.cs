using System.IO.Compression;
using System.Security.Cryptography;
using RecursiveAI.OneVideo.Av1.Kernels;
using RecursiveAI.OneVideo.Av1.PostFilter;

namespace RecursiveAI.OneVideo.Tests.Av1.PostFilter;

public class FilmGrainTests
{
    [Theory]
    [InlineData(1, 1, 8, false)]
    [InlineData(35, 33, 10, false)]
    [InlineData(200, 70, 8, true)]
    public void NoScalingPointsLeaveThePictureAsItWas(int width, int height, int depth, bool mono)
    {
        using TestFrames frames = new();
        VideoFrame input = frames.Rent(width, height, depth, mono);
        TestFrames.Randomize(input, new Random(7));
        VideoFrame output = frames.Rent(width, height, depth, mono);
        new FilmGrain().Apply(new FilmGrainParams { Width = width, Height = height, GrainSeed = 1234, OverlapFlag = true }, input, output);
        TestFrames.AssertSame(input, output, width, height);
    }

    [Fact]
    public void RestrictedRangeClipsOnlyPlanesThatGetNoise()
    {
        using TestFrames frames = new();
        VideoFrame input = frames.Rent(64, 64);
        TestFrames.Fill(input, (_, x, _) => x % 2 == 0 ? 0 : 255);
        VideoFrame output = frames.Rent(64, 64);
        FilmGrainParams parameters = new()
        {
            Width = 64,
            Height = 64,
            GrainSeed = 99,
            NumYPoints = 1,
            PointYValue = new byte[] { 0 },
            PointYScaling = new byte[] { 255 },
            ClipToRestrictedRange = true,
            MatrixCoefficients = 1,
        };
        new FilmGrain().Apply(parameters, input, output);
        for (int y = 0; y < 64; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                Assert.InRange(TestFrames.Get(output, 0, x, y), 16, 235);
                Assert.Equal(TestFrames.Get(input, 1, x / 2, y / 2), TestFrames.Get(output, 1, x / 2, y / 2));
            }
        }
    }

    [Fact]
    public void AnyParametersAndSizesStayInRangeAndSplitIntoStripes()
    {
        using TestFrames frames = new();
        Random random = new(8);
        FilmGrain grain = new();
        for (int trial = 0; trial < 150; trial++)
        {
            int width = 1 + random.Next(trial < 75 ? 40 : 300);
            int height = 1 + random.Next(trial < 75 ? 40 : 140);
            int depth = trial % 2 == 0 ? 8 : 10;
            bool mono = trial % 7 == 0;
            ChromaSubsampling chroma = TestFrames.Chroma(trial);
            VideoFrame input = frames.Rent(width, height, depth, mono, border: 0, chroma: chroma);
            TestFrames.Randomize(input, random);
            VideoFrame whole = frames.Rent(width, height, depth, mono, border: 0, chroma: chroma);
            VideoFrame split = frames.Rent(width, height, depth, mono, border: 0, chroma: chroma);
            FilmGrainParams parameters = TestFrames.Grain(width, height, random);
            if (trial % 11 == 0)
            {
                // Points out of order are not conforming; they must not be a way out of the tables.
                byte[] unordered = new byte[15];
                random.NextBytes(unordered);
                parameters = parameters with { NumYPoints = 15, PointYValue = unordered, PointYScaling = unordered };
            }

            grain.Apply(parameters, input, whole);
            grain.Prepare(parameters, depth, mono ? ChromaSubsampling.Monochrome : chroma);
            int stripes = FilmGrain.StripeCount(height);
            int middle = random.Next(stripes + 1);
            grain.ApplyStripes(input, split, middle, stripes - middle, new FilmGrainScratch());
            grain.ApplyStripes(input, split, 0, middle, new FilmGrainScratch());
            TestFrames.AssertSame(whole, split, width, height);
            Assert.All(
                Enumerable.Range(0, width * height),
                i => Assert.InRange(TestFrames.Get(whole, 0, i % width, i / width), 0, (1 << depth) - 1));
        }
    }

    [Theory]
    [InlineData(128)]
    [InlineData(256)]
    [InlineData(512)]
    public void VectorKernelsMatchTheScalarCode(int bits)
    {
        Assert.SkipWhen(bits > Av1InterKernels.VectorBits, $"This processor has no {bits}-bit vectors.");
        using TestFrames frames = new();
        Random random = new(bits);
        FilmGrain scalar = new() { VectorBits = 0 };
        FilmGrain vector = new() { VectorBits = bits };
        for (int trial = 0; trial < 400; trial++)
        {
            // Widths around every lane count, odd and even, and some wide ones.
            int width = trial < 300 ? 1 + (trial % 150) : 1 + random.Next(700);
            int height = 1 + random.Next(100);
            int depth = trial % 2 == 0 ? 8 : 10;
            bool mono = trial % 13 == 0;
            ChromaSubsampling chroma = TestFrames.Chroma(trial);
            VideoFrame input = frames.Rent(width, height, depth, mono, border: 0, chroma: chroma);
            TestFrames.Randomize(input, random);
            if (trial % 5 == 0)
            {
                TestFrames.Fill(input, (_, x, y) => ((x + y) & 1) == 0 ? 0 : (1 << depth) - 1);
            }

            FilmGrainParams parameters = TestFrames.Grain(width, height, random);
            if (trial % 3 == 0)
            {
                // The strongest scaling at the smallest shift.
                byte[] high = new byte[15];
                Array.Fill(high, (byte)255);
                byte[] points = [0, 255];
                parameters = parameters with
                {
                    NumYPoints = 2,
                    PointYValue = points,
                    PointYScaling = high,
                    NumCbPoints = 2,
                    PointCbValue = points,
                    PointCbScaling = high,
                    GrainScalingMinus8 = 0,
                    GrainScaleShift = 0,
                    CbMult = trial % 2 == 0 ? 0 : 255,
                    CbLumaMult = 255,
                };
            }

            VideoFrame expected = frames.Rent(width, height, depth, mono, border: 0, chroma: chroma);
            VideoFrame actual = frames.Rent(width, height, depth, mono, border: 0, chroma: chroma);
            scalar.Apply(parameters, input, expected);
            vector.Apply(parameters, input, actual);
            TestFrames.AssertSame(expected, actual, width, height);
        }
    }

    [Fact]
    public void MatchesOtherDecodersOutput()
    {
        foreach ((string json, string input, string sha256) in FilmGrainCases.All)
        {
            using GZipStream unzip = new(new MemoryStream(Convert.FromBase64String(input)), CompressionMode.Decompress);
            using MemoryStream pictures = new();
            unzip.CopyTo(pictures);
            byte[] result = FilmGrainOracle.Apply(json, pictures.ToArray());
            Assert.Equal(sha256, Convert.ToHexString(SHA256.HashData(result)));
        }
    }
}
