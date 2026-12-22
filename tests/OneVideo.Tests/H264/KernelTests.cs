using System.Runtime.Intrinsics;
using RecursiveAI.OneVideo.H264;

namespace RecursiveAI.OneVideo.Tests.H264;

/// <summary>Every vector kernel against the scalar form of the same step, on random, extreme and edge-sized input.</summary>
public sealed unsafe class KernelTests
{
    private const int Stride = 64;
    private const int Size = Stride * 64;
    private const int Origin = (Stride * 16) + 16;

    /// <summary>
    /// The process takes the vector path its environment allows. Set ONEVIDEO_EXPECT_SIMD to 0, 128, 256 or 512 beside the
    /// runtime's switches (DOTNET_EnableHWIntrinsic, DOTNET_EnableAVX2, DOTNET_EnableAVX512) to prove which one ran.
    /// </summary>
    [Fact]
    public void TakesTheExpectedPath()
    {
        int width = Vector512.IsHardwareAccelerated ? 512 : Vector256.IsHardwareAccelerated ? 256 : Vector128.IsHardwareAccelerated ? 128 : 0;
        TestContext.Current.TestOutputHelper?.WriteLine($"vector width {width}");
        string? expected = Environment.GetEnvironmentVariable("ONEVIDEO_EXPECT_SIMD");
        Assert.SkipWhen(expected is null, $"ONEVIDEO_EXPECT_SIMD is not set; this process runs at {width}.");
        Assert.Equal(expected, width.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Random, then each of the patterns that push the filters furthest.</summary>
    private static void Fill(byte[] data, Random random, int pattern)
    {
        for (int i = 0; i < data.Length; i++)
        {
            int x = i % Stride;
            int y = i / Stride;
            data[i] = (pattern % 8) switch
            {
                0 => (byte)(random.Next(2) * 255),
                1 => 255,
                2 => (byte)(((x + y) & 1) * 255),
                3 => (byte)((x % 6 is 2 or 3) == (y % 6 is 2 or 3) ? 255 : 0),
                4 => (byte)((x % 6 is 0 or 2 or 3 or 5) == (y % 6 is 0 or 2 or 3 or 5) ? 255 : 0),
                _ => (byte)random.Next(256),
            };
        }
    }

    private delegate void Kernel(byte* source, byte* destination);

    private static void Compare(byte[] source, byte[] destination, Kernel scalar, Kernel vector, string what)
    {
        byte[] expected = [.. destination];
        byte[] actual = [.. destination];
        fixed (byte* s = source)
        fixed (byte* e = expected)
        fixed (byte* a = actual)
        {
            scalar(s + Origin, e + Origin);
            vector(s + Origin, a + Origin);
        }

        Assert.True(expected.AsSpan().SequenceEqual(actual), what);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    public void LumaInterpolationMatchesScalar(int width)
    {
        Random random = new(1);
        byte[] source = new byte[Size];
        byte[] destination = new byte[Size];
        for (int round = 0; round < 24; round++)
        {
            Fill(source, random, round);
            Fill(destination, random, 7);
            foreach (int height in (int[])[4, 8, 16])
            {
                for (int phase = 1; phase < 16; phase++)
                {
                    (int fx, int fy) = (phase & 3, phase >> 2);
                    Kernel scalar = (s, d) => InterPrediction.LumaScalar(s, Stride, d, Stride, width, height, fx, fy);
                    string what = $"{width}x{height} at {fx},{fy}, round {round}";
                    Compare(source, destination, scalar, (s, d) => InterPrediction.Luma(s, Stride, d, Stride, width, height, fx, fy), what);
                    if (width == 4)
                    {
                        Compare(source, destination, scalar, (s, d) => InterKernels.Luma<Shorts128<Four>>(s, Stride, d, Stride, width, height, fx, fy), what);
                        continue;
                    }

                    Compare(source, destination, scalar, (s, d) => InterKernels.Luma<Shorts128<Eight>>(s, Stride, d, Stride, width, height, fx, fy), what);
                    if (width == 16)
                    {
                        Compare(source, destination, scalar, (s, d) => InterKernels.Luma<Shorts16>(s, Stride, d, Stride, width, height, fx, fy), what);
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public void ChromaInterpolationMatchesScalar(int width)
    {
        Random random = new(2);
        byte[] source = new byte[Size];
        byte[] destination = new byte[Size];
        for (int round = 0; round < 16; round++)
        {
            Fill(source, random, round);
            Fill(destination, random, 7);
            foreach (int height in (int[])[2, 4, 8])
            {
                for (int phase = 0; phase < 64; phase++)
                {
                    (int fx, int fy) = (phase & 7, phase >> 3);
                    Compare(
                        source,
                        destination,
                        (s, d) => InterPrediction.ChromaScalar(s, Stride, d, Stride, width, height, fx, fy),
                        (s, d) => InterPrediction.Chroma(s, Stride, d, Stride, width, height, fx, fy),
                        $"{width}x{height} at {fx},{fy}, round {round}");
                }
            }
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    public void AveragingAndWeightingMatchScalar(int width)
    {
        Random random = new(3);
        byte[] source = new byte[Size];
        byte[] destination = new byte[Size];
        int[] weights = [-128, -64, -1, 0, 1, 32, 64, 127, 128];
        for (int round = 0; round < 400; round++)
        {
            Fill(source, random, round);
            Fill(destination, random, round / 8);
            int height = 2 << random.Next(4);
            int log = random.Next(8);
            int weight0 = (round & 1) == 0 ? weights[random.Next(weights.Length)] : random.Next(-128, 129);
            int weight1 = (round & 2) == 0 ? weights[random.Next(weights.Length)] : random.Next(-128, 129);
            int offset = (round & 4) == 0 ? random.Next(2) == 0 ? -128 : 127 : random.Next(-128, 128);
            string what = $"{width}x{height}, {weight0} {weight1} {offset} >> {log}, round {round}";
            Compare(
                source,
                destination,
                (s, d) => InterPrediction.AverageScalar(d, Stride, s, Stride, width, height),
                (s, d) => InterPrediction.Average(d, Stride, s, Stride, width, height),
                what);
            Compare(
                source,
                destination,
                (s, d) => InterPrediction.WeightScalar(d, Stride, width, height, log, weight0, offset),
                (s, d) => InterPrediction.Weight(d, Stride, width, height, log, weight0, offset),
                what);
            Compare(
                source,
                destination,
                (s, d) => InterPrediction.WeightBothScalar(d, Stride, s, Stride, width, height, log, weight0, weight1, offset),
                (s, d) => InterPrediction.WeightBoth(d, Stride, s, Stride, width, height, log, weight0, weight1, offset),
                what);
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public void TransformsMatchScalar(int size)
    {
        Random random = new(4);
        byte[] destination = new byte[Size];
        int count = size * size;
        int[] levels = new int[count];
        int[] scale = new int[count];
        for (int round = 0; round < 4000; round++)
        {
            Fill(destination, random, round);
            Array.Clear(levels);

            // Sparse, dense, lone DC and levels no valid stream has.
            int magnitude = (round % 3) switch { 0 => 4, 1 => 2048, _ => 1 << 24 };
            int nonZero = (round % 5) switch { 0 => 1, 1 => 3, _ => count };
            for (int i = 0; i < nonZero; i++)
            {
                levels[nonZero == 1 ? 0 : random.Next(count)] = random.Next(-magnitude, magnitude + 1);
            }

            for (int i = 0; i < count; i++)
            {
                scale[i] = random.Next(1, 6000);
            }

            int qp = random.Next(52);
            bool hasDc = size == 4 && (round & 1) == 0;
            int[] first = [.. levels];
            int[] second = [.. levels];
            Compare(
                destination,
                destination,
                (_, d) =>
                {
                    if (size == 4)
                    {
                        Transforms.Add4x4Scalar(d, Stride, first, scale, qp, hasDc);
                    }
                    else
                    {
                        Transforms.Add8x8Scalar(d, Stride, first, scale, qp);
                    }
                },
                (_, d) =>
                {
                    if (size == 4)
                    {
                        TransformKernels.Add4x4(d, Stride, second, scale, qp, hasDc);
                    }
                    else
                    {
                        TransformKernels.Add8x8(d, Stride, second, scale, qp);
                    }
                },
                $"round {round}, qp {qp}");
            Assert.All(second, value => Assert.Equal(0, value));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeblockingMatchesScalar(bool chroma)
    {
        Random random = new(5);
        byte[] picture = new byte[Size];
        byte[] strength = new byte[4];
        short* tc0 = stackalloc short[16];
        int filtered = 0;
        for (int round = 0; round < 6000; round++)
        {
            // Steps small enough for the thresholds to pass, on ramps that reach both ends of the range.
            int noise = 1 << random.Next(6);
            int low = random.Next(3) switch { 0 => 0, 1 => 255, _ => random.Next(256) };
            int stepColumn = random.Next(-40, 41);
            int stepRow = random.Next(-40, 41);
            for (int i = 0; i < picture.Length; i++)
            {
                int value = low + (i % Stride >= 16 ? stepColumn : 0) + (i / Stride >= 16 ? stepRow : 0) + random.Next(-noise, noise + 1);
                picture[i] = (byte)Math.Clamp(value, 0, 255);
            }

            int qp = 16 + random.Next(36);
            SliceParameters slice = new(0, random.Next(-12, 13) & ~1, random.Next(-12, 13) & ~1);
            bool intra = random.Next(3) == 0;
            for (int i = 0; i < 4; i++)
            {
                strength[i] = (byte)(intra ? 4 : random.Next(4));
            }

            foreach (bool vertical in (bool[])[false, true])
            {
                byte[] expected = [.. picture];
                byte[] actual = [.. picture];
                int indexA = Math.Clamp(qp + slice.AlphaOffset, 0, 51);
                int alpha = Tables.Alpha[indexA];
                int beta = Tables.Beta[Math.Clamp(qp + slice.BetaOffset, 0, 51)];
                int across = vertical ? 1 : Stride;
                fixed (byte* e = expected)
                fixed (byte* a = actual)
                {
                    if (alpha != 0 && beta != 0)
                    {
                        Deblocker.FilterEdgeScalar(e + Origin, across, vertical ? Stride : 1, strength, alpha, beta, indexA, chroma);
                    }

                    Deblocker.FilterEdge(a + Origin, across, Stride, strength, qp, slice, chroma);
                }

                Assert.True(expected.AsSpan().SequenceEqual(actual), $"round {round}, vertical {vertical}, qp {qp}, bS {string.Join(' ', strength)}");
                filtered += picture.AsSpan().SequenceEqual(expected) ? 0 : 1;

                if (!vertical && alpha != 0 && beta != 0)
                {
                    // The 128-bit form of the luma edge, whatever the machine chose above.
                    byte[] narrow = [.. picture];
                    for (int i = 0; i < 16; i++)
                    {
                        int bs = strength[chroma ? (i & 7) >> 1 : i >> 2];
                        tc0[i] = (short)(bs is 0 or 4 ? -1 : Tables.Tc0[((bs - 1) * 52) + indexA]);
                    }

                    fixed (byte* n = narrow)
                    {
                        for (int part = 0; part < (chroma ? 1 : 2); part++)
                        {
                            DeblockKernels.Segment<Shorts128<Eight>, byte>(n + Origin + (8 * part), Stride, tc0 + (8 * part), intra, alpha, beta, chroma, 255);
                        }
                    }

                    Assert.True(expected.AsSpan().SequenceEqual(narrow), $"128-bit, round {round}");
                }
            }
        }

        Assert.True(filtered > 1000, $"Only {filtered} edges changed any sample.");
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public void DirectionalIntraPredictionMatchesScalar(int size)
    {
        Random random = new(6);
        byte[] destination = new byte[Size];
        for (int round = 0; round < 64; round++)
        {
            Fill(destination, random, round);
            for (int mode = 0; mode < 9; mode++)
            {
                for (int available = 0; available < 16; available++)
                {
                    IntraPrediction.Neighbors neighbors = (IntraPrediction.Neighbors)available;
                    Compare(
                        destination,
                        destination,
                        (_, d) => IntraPrediction.PredictNxNScalar(d, Stride, size, mode, neighbors),
                        (_, d) => IntraPrediction.PredictNxN(d, Stride, size, mode, neighbors),
                        $"mode {mode}, neighbours {neighbors}, round {round}");
                }
            }
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public void PlanePredictionMatchesScalar(int size)
    {
        Random random = new(7);
        byte[] destination = new byte[Size];

        // The largest gradients that 8-bit neighbours give, and everything between.
        int slope = size == 16 ? 717 : 1355;
        for (int round = 0; round < 2000; round++)
        {
            int a = round % 4 == 0 ? 0 : round % 4 == 1 ? 8160 : random.Next(8161);
            int b = round % 3 == 0 ? slope : round % 3 == 1 ? -slope : random.Next(-slope, slope + 1);
            int c = round % 5 == 0 ? slope : round % 5 == 1 ? -slope : random.Next(-slope, slope + 1);
            Compare(
                destination,
                destination,
                (_, d) => IntraPrediction.PlaneScalar(d, Stride, size, a, b, c),
                (_, d) => IntraPrediction.PlaneVector(d, Stride, size, a, b, c),
                $"{a} {b} {c}");
        }
    }

    [Fact]
    public void EdgeExtensionRepeatsTheNearestSample()
    {
        const int Width = 24;
        const int Height = 20;
        byte[] plane = new byte[Width * Height];
        new Random(8).NextBytes(plane);
        byte[] block = new byte[21 * 21];
        int[] positions = [-1000, -30, -21, -20, -3, -1, 0, 1, 3, 4, 17, 19, 22, 23, 24, 25, 1000];
        fixed (byte* p = plane)
        fixed (byte* b = block)
        {
            foreach (int left in positions)
            {
                foreach (int top in positions)
                {
                    foreach (int columns in (int[])[3, 9, 21])
                    {
                        SliceDecoder.Extend(p, Width, Width, Height, left, top, columns, columns, b, 21);
                        for (int y = 0; y < columns; y++)
                        {
                            for (int x = 0; x < columns; x++)
                            {
                                byte expected = plane[(Math.Clamp(top + y, 0, Height - 1) * Width) + Math.Clamp(left + x, 0, Width - 1)];
                                Assert.True(expected == block[(y * 21) + x], $"{columns} at {left},{top}: sample {x},{y}");
                            }
                        }
                    }
                }
            }
        }
    }
}
