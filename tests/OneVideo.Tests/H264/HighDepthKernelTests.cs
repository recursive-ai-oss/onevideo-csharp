using RecursiveAI.OneVideo.H264;

namespace RecursiveAI.OneVideo.Tests.H264;

/// <summary>The vector kernels for 9 and 10 bit samples against the scalar forms, on random and extreme input.</summary>
public sealed unsafe class HighDepthKernelTests
{
    // In samples.
    private const int Stride = 64;
    private const int Size = Stride * 64;
    private const int Origin = (Stride * 16) + 16;

    private static void Fill(ushort[] data, Random random, int pattern, int max)
    {
        for (int i = 0; i < data.Length; i++)
        {
            int x = i % Stride;
            int y = i / Stride;
            data[i] = (ushort)((pattern % 8) switch
            {
                0 => random.Next(2) * max,
                1 => max,
                2 => ((x + y) & 1) * max,
                3 => (x % 6 is 2 or 3) == (y % 6 is 2 or 3) ? max : 0,
                4 => (x % 6 is 0 or 2 or 3 or 5) == (y % 6 is 0 or 2 or 3 or 5) ? max : 0,
                5 => (max / 2) + random.Next(-8, 9),
                _ => random.Next(max + 1),
            });
        }
    }

    private delegate void Kernel(ushort* source, ushort* destination);

    private static void Compare(ushort[] source, ushort[] destination, Kernel scalar, Kernel vector, string what)
    {
        ushort[] expected = [.. destination];
        ushort[] actual = [.. destination];
        fixed (ushort* s = source)
        fixed (ushort* e = expected)
        fixed (ushort* a = actual)
        {
            scalar(s + Origin, e + Origin);
            vector(s + Origin, a + Origin);
        }

        Assert.True(expected.AsSpan().SequenceEqual(actual), what);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(10)]
    public void InterpolationMatchesScalar(int depth)
    {
        int max = (1 << depth) - 1;
        Random random = new(11);
        ushort[] source = new ushort[Size];
        ushort[] destination = new ushort[Size];
        for (int round = 0; round < 24; round++)
        {
            Fill(source, random, round, max);
            Fill(destination, random, 7, max);
            foreach (int width in (int[])[4, 8, 16])
            {
                foreach (int height in (int[])[4, 8, 16])
                {
                    for (int phase = 1; phase < 16; phase++)
                    {
                        (int fx, int fy) = (phase & 3, phase >> 2);
                        Compare(
                            source,
                            destination,
                            (s, d) => InterHigh.LumaScalar(s, Stride, d, Stride, width, height, fx, fy, max),
                            (s, d) => InterHigh.Luma(s, Stride, d, Stride, width, height, fx, fy, max),
                            $"luma {width}x{height} at {fx},{fy}, round {round}");
                    }
                }
            }

            foreach (int width in (int[])[2, 4, 8])
            {
                for (int phase = 0; phase < 64; phase++)
                {
                    (int fx, int fy) = (phase & 7, phase >> 3);
                    Compare(
                        source,
                        destination,
                        (s, d) => InterHigh.ChromaScalar(s, Stride, d, Stride, width, 8, fx, fy),
                        (s, d) => InterHigh.Chroma(s, Stride, d, Stride, width, 8, fx, fy),
                        $"chroma {width} at {fx},{fy}, round {round}");
                }
            }
        }
    }

    [Theory]
    [InlineData(9)]
    [InlineData(10)]
    public void AveragingAndWeightingMatchScalar(int depth)
    {
        int max = (1 << depth) - 1;
        int scale = 1 << (depth - 8);
        Random random = new(12);
        ushort[] source = new ushort[Size];
        ushort[] destination = new ushort[Size];
        for (int round = 0; round < 800; round++)
        {
            Fill(source, random, round, max);
            Fill(destination, random, round / 8, max);
            int width = 2 << random.Next(4);
            int height = 2 << random.Next(4);
            int log = random.Next(8);
            int weight0 = random.Next(-128, 129);
            int weight1 = random.Next(-128, 129);
            int offset = random.Next(-128, 128) * scale;
            string what = $"{width}x{height}, {weight0} {weight1} {offset} >> {log}, round {round}";
            Compare(source, destination, (s, d) => InterHigh.AverageScalar(d, Stride, s, Stride, width, height), (s, d) => InterHigh.Average(d, Stride, s, Stride, width, height), what);
            Compare(source, destination, (s, d) => InterHigh.WeightScalar(d, Stride, width, height, log, weight0, offset, max), (s, d) => InterHigh.Weight(d, Stride, width, height, log, weight0, offset, max), what);
            Compare(source, destination, (s, d) => InterHigh.WeightBothScalar(d, Stride, s, Stride, width, height, log, weight0, weight1, offset, max), (s, d) => InterHigh.WeightBoth(d, Stride, s, Stride, width, height, log, weight0, weight1, offset, max), what);
        }
    }

    [Theory]
    [InlineData(9)]
    [InlineData(10)]
    public void TransformsMatchScalar(int depth)
    {
        int max = (1 << depth) - 1;
        Random random = new(13);
        ushort[] destination = new ushort[Size];
        for (int round = 0; round < 4000; round++)
        {
            Fill(destination, random, round, max);
            int qp = random.Next(52 + (6 * (depth - 8)));
            int range = round % 3 == 0 ? 1 << 17 : round % 3 == 1 ? 64 : 4;
            int[] levels = new int[64];
            int[] scale = new int[64];
            for (int i = 0; i < 64; i++)
            {
                levels[i] = round % 7 == 0 && i > 0 ? 0 : random.Next(-range, range + 1);
                scale[i] = random.Next(1, 256 * 25);
            }

            bool hasDc = (round & 1) == 0;
            Compare(
                destination,
                destination,
                (_, d) => Transforms.Add4x4Scalar((byte*)d, Stride * 2, [.. levels], scale, qp, hasDc, max),
                (_, d) => Transforms.Add4x4((byte*)d, Stride * 2, [.. levels], scale, qp, hasDc, max),
                $"4x4, round {round}");
            Compare(
                destination,
                destination,
                (_, d) => Transforms.Add8x8Scalar((byte*)d, Stride * 2, [.. levels], scale, qp, max),
                (_, d) => Transforms.Add8x8((byte*)d, Stride * 2, [.. levels], scale, qp, max),
                $"8x8, round {round}");
        }
    }

    [Theory]
    [InlineData(9)]
    [InlineData(10)]
    public void DeblockingMatchesScalar(int depth)
    {
        Random random = new(14);
        ushort[] picture = new ushort[Size];
        SliceParameters slice = new(0, 0, 0);
        int filtered = 0;
        int max = (1 << depth) - 1;
        int range = 6 * (depth - 8);
        Span<byte> strength = stackalloc byte[4];
        for (int round = 0; round < 20000; round++)
        {
            // Gentle steps, so that the thresholds let filtering happen.
            int level = random.Next(max + 1);
            int spread = 1 << random.Next(depth);
            for (int i = 0; i < picture.Length; i++)
            {
                picture[i] = (ushort)Math.Clamp(level + random.Next(-spread, spread + 1), 0, max);
            }

            bool vertical = (round & 1) == 0;
            bool chroma = (round & 2) != 0;
            bool intra = (round & 4) != 0;
            for (int i = 0; i < 4; i++)
            {
                strength[i] = (byte)(intra ? 4 : random.Next(4));
            }

            int qp = random.Next(-range, 52);
            int indexA = Math.Clamp(qp, 0, 51);
            int alpha = Tables.Alpha[indexA] << (depth - 8);
            int beta = Tables.Beta[indexA] << (depth - 8);
            int across = vertical ? 2 : Stride * 2;
            ushort[] expected = [.. picture];
            ushort[] actual = [.. picture];
            fixed (ushort* e = expected)
            fixed (ushort* a = actual)
            {
                if (alpha != 0 && beta != 0)
                {
                    Deblocker.FilterEdgeScalar((byte*)(e + Origin), across, vertical ? Stride * 2 : 2, strength, alpha, beta, indexA, chroma, depth);
                }

                Deblocker.FilterEdge((byte*)(a + Origin), across, Stride * 2, strength, qp, slice, chroma, depth);
            }

            Assert.True(expected.AsSpan().SequenceEqual(actual), $"round {round}, vertical {vertical}, qp {qp}, bS {string.Join(' ', strength.ToArray())}");
            filtered += picture.AsSpan().SequenceEqual(expected) ? 0 : 1;
        }

        Assert.True(filtered > 1000, $"Only {filtered} edges changed any sample.");
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public void IntraPredictionMatchesScalar(int size)
    {
        Random random = new(15);
        ushort[] destination = new ushort[Size];
        for (int round = 0; round < 64; round++)
        {
            Fill(destination, random, round, 1023);
            for (int mode = 0; mode < 9; mode++)
            {
                for (int available = 0; available < 16; available++)
                {
                    IntraPrediction.Neighbors neighbors = (IntraPrediction.Neighbors)available;
                    Compare(
                        destination,
                        destination,
                        (_, d) => IntraPrediction.PredictNxNScalar(d, Stride, size, mode, neighbors, 10),
                        (_, d) => IntraPrediction.PredictNxN(d, Stride, size, mode, neighbors, 10),
                        $"mode {mode}, neighbours {neighbors}, round {round}");
                }
            }
        }
    }
}
