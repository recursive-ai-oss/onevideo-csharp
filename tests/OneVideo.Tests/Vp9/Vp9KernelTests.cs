using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using RecursiveAI.OneVideo.Vp9;

namespace RecursiveAI.OneVideo.Tests.Vp9;

/// <summary>Each vector kernel against the scalar code, on random, extreme and smooth samples.</summary>
public sealed class Vp9KernelTests
{
    private const int Stride = 96;

    // 0 is the dispatcher of the 16-bit kernels.
    private static readonly int[] Kernels = [0, 128, 256, 512];
    private static readonly int[] Lanes = [4, 8, 16];

    [Fact]
    public void UsesTheExpectedVectorWidth()
    {
        // Set ONEVIDEO_EXPECT_VECTOR_BITS when runtime settings are meant to select a path (DOTNET_EnableAVX=0 and the like).
        string? expected = Environment.GetEnvironmentVariable("ONEVIDEO_EXPECT_VECTOR_BITS");
        TestContext.Current.TestOutputHelper?.WriteLine($"vector kernels: {Vp9InterKernels.VectorBits} bits");
        if (expected is not null)
        {
            Assert.Equal(int.Parse(expected), Vp9InterKernels.VectorBits);
        }
    }

    [Fact]
    public void SubpelFilterKernelsMatchTheFormula()
    {
        Random random = new(1);
        byte[] source = new byte[Stride * 80];
        byte[] actual = new byte[Stride * 80];
        byte[] expected = new byte[Stride * 80];
        for (int iteration = 0; iteration < 6000; iteration++)
        {
            int filter = random.Next(4);
            int fraction = iteration % 16;
            short[] taps = Vp9Tables.SubpelFilters.Slice(((filter * 16) + fraction) * 8, 8).ToArray();
            int width = 4 << random.Next(5);
            int height = random.Next(1, 65);
            bool horizontal = random.Next(2) == 0;
            int step = horizontal ? 1 : Stride;
            bool average = random.Next(2) == 0;
            Fill(source, random, iteration);
            if (iteration % 7 == 0)
            {
                // The extremes of the sum: 255 under the taps of one sign, 0 under the others.
                for (int i = 0; i < source.Length; i++)
                {
                    int tap = horizontal ? i % Stride % 8 : i / Stride % 8;
                    source[i] = (byte)((taps[tap] > 0) == (iteration % 2 == 0) ? 255 : 0);
                }
            }

            random.NextBytes(actual);
            actual.CopyTo(expected, 0);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int sum = 0;
                    for (int t = 0; t < 8; t++)
                    {
                        sum += taps[t] * source[(y * Stride) + x + (t * step)];
                    }

                    int value = Math.Clamp((sum + 64) >> 7, 0, 255);
                    ref byte to = ref expected[(y * Stride) + x];
                    to = (byte)(average ? (to + value + 1) >> 1 : value);
                }
            }

            // The kernel this machine uses for this width, and the portable one.
            if (Vector128.IsHardwareAccelerated)
            {
                byte[] output = [.. actual];
                Vp9InterKernels.Filter(ref source[0], Stride, step, ref output[0], Stride, width, height, taps, average);
                Assert.True(expected.AsSpan().SequenceEqual(output), $"{width}x{height}, filter {filter}/{fraction}, step {step}, average {average}");
                output = [.. actual];
                Vp9InterKernels.FilterPortable(ref source[0], Stride, step, ref output[0], Stride, width, height, taps, average);
                Assert.True(expected.AsSpan().SequenceEqual(output), $"portable, {width}x{height}, filter {filter}/{fraction}, step {step}, average {average}");
            }
        }
    }

    [Fact]
    public void NoPairOfTapsCanSaturateAByteMultiplyAdd()
    {
        // What the x86 kernels rely on: 255 under the taps of one sign of a pair stays within 16 bits.
        for (int filter = 0; filter < 4; filter++)
        {
            for (int fraction = 1; fraction < 16; fraction++)
            {
                ReadOnlySpan<short> taps = Vp9Tables.SubpelFilters.Slice(((filter * 16) + fraction) * 8, 8);
                for (int t = 0; t < 8; t += 2)
                {
                    int first = taps[t], second = taps[t + 1];
                    Assert.InRange(first, -128, 127);
                    Assert.InRange(second, -128, 127);
                    Assert.True(255 * (Math.Max(first, 0) + Math.Max(second, 0)) <= short.MaxValue);
                    Assert.True(255 * (Math.Min(first, 0) + Math.Min(second, 0)) >= short.MinValue);
                }
            }
        }
    }

    [Fact]
    public void PredictionMatchesScalarAtPictureEdges()
    {
        Random random = new(2);
        Vp9InterPrediction vector = new();
        Vp9InterPrediction scalar = new() { Scalar = true };
        byte[] reference = new byte[Stride * 80];
        for (int iteration = 0; iteration < 3000; iteration++)
        {
            Fill(reference, random, iteration);
            int lastX = random.Next(Stride);
            int lastY = random.Next(80);
            int width = 4 << random.Next(5);
            int height = 4 << random.Next(5);
            int startX = random.Next(-80 * 16, 180 * 16);
            int startY = random.Next(-80 * 16, 180 * 16);
            if (iteration % 3 == 0)
            {
                startX &= ~15;
            }

            if (iteration % 5 == 0)
            {
                startY &= ~15;
            }

            int filter = random.Next(4);
            bool average = iteration % 2 == 0;
            byte[] actual = new byte[64 * 64];
            random.NextBytes(actual);
            byte[] expected = [.. actual];
            vector.Predict<byte>(reference, Stride, lastX, lastY, startX, startY, 16, 16, width, height, filter, 8, actual, 64, average);
            scalar.Predict<byte>(reference, Stride, lastX, lastY, startX, startY, 16, 16, width, height, filter, 8, expected, 64, average);
            Assert.Equal(expected, actual);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void InverseTransformsMatchScalar(int log2)
    {
        Random random = new(log2);
        Vp9InverseTransform transform = new();
        int size = 1 << log2;
        int[] widths = [.. Lanes.Where(lanes => lanes == 4 || (lanes == 8 && Vector256.IsHardwareAccelerated) || (lanes == 16 && Vector512.IsHardwareAccelerated))];
        int[] block = new int[size * size];
        byte[] start = new byte[Stride * size];
        for (int iteration = 0; iteration < 600; iteration++)
        {
            int type = log2 == 5 ? 0 : iteration % 4;
            int rows = iteration % 3 == 0 ? size : random.Next(1, size + 1);
            bool dcOnly = iteration % 8 == 7;
            if (dcOnly)
            {
                rows = 1;
            }

            int[] coefficients = new int[size * size];
            for (int i = 0; i < (dcOnly ? 1 : rows * size); i++)
            {
                coefficients[i] = (iteration % 5) switch
                {
                    0 => random.Next(-32768, 32768),
                    1 => random.Next(4) == 0 ? random.Next(-2000, 2000) : 0,
                    2 => random.Next(2) == 0 ? short.MaxValue : short.MinValue,
                    3 => random.Next(int.MinValue, int.MaxValue), // No valid stream: the wrapping has to agree too.
                    _ => random.Next(-64, 64),
                };
            }

            Fill(start, random, iteration);
            byte[] expected = [.. start];
            coefficients.CopyTo(block, 0);
            transform.ReconstructScalar<byte>(block, rows, log2, type, false, expected, Stride, 8);
            Assert.All(block, value => Assert.Equal(0, value));

            foreach (int lanes in widths)
            {
                if (!Vector128.IsHardwareAccelerated)
                {
                    break;
                }

                byte[] actual = [.. start];
                coefficients.CopyTo(block, 0);
                transform.ReconstructVector(block, rows, log2, type, actual.AsSpan(0, ((size - 1) * Stride) + size), Stride, lanes);
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"{lanes} lanes, type {type}, {rows} rows, iteration {iteration}");
                Assert.All(block, value => Assert.Equal(0, value));
            }

            // The path the decoder takes, with its short cut for a lone first coefficient.
            byte[] decoded = [.. start];
            coefficients.CopyTo(block, 0);
            transform.Reconstruct<byte>(block, rows, dcOnly, log2, type, false, decoded, Stride, 8);
            Assert.True(expected.AsSpan().SequenceEqual(decoded), $"decoder path, type {type}, DC only {dcOnly}, iteration {iteration}");
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(12)]
    public void DeepSubpelFilterKernelsMatchTheFormula(int depth)
    {
        Random random = new(depth);
        int max = (1 << depth) - 1;
        ushort[] source = new ushort[Stride * 80];
        ushort[] actual = new ushort[Stride * 80];
        ushort[] expected = new ushort[Stride * 80];
        for (int iteration = 0; iteration < 3000; iteration++)
        {
            int filter = random.Next(4);
            int fraction = iteration % 16;
            short[] taps = Vp9Tables.SubpelFilters.Slice(((filter * 16) + fraction) * 8, 8).ToArray();
            int width = 4 << random.Next(5);
            int height = random.Next(1, 65);
            bool horizontal = random.Next(2) == 0;
            int step = horizontal ? 1 : Stride;
            bool average = random.Next(2) == 0;
            for (int i = 0; i < source.Length; i++)
            {
                // Noise, extremes, and the extremes of the sum: the largest under the taps of one sign, 0 under the others.
                int tap = horizontal ? i % Stride % 8 : i / Stride % 8;
                source[i] = (ushort)((iteration % 3) switch
                {
                    0 => random.Next(max + 1),
                    1 => random.Next(2) * max,
                    _ => (taps[tap] > 0) == (iteration % 2 == 0) ? max : 0,
                });
                actual[i] = (ushort)random.Next(max + 1);
            }

            actual.CopyTo(expected, 0);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int sum = 0;
                    for (int t = 0; t < 8; t++)
                    {
                        sum += taps[t] * source[(y * Stride) + x + (t * step)];
                    }

                    int value = Math.Clamp((sum + 64) >> 7, 0, max);
                    ref ushort to = ref expected[(y * Stride) + x];
                    to = (ushort)(average ? (to + value + 1) >> 1 : value);
                }
            }

            foreach (int kernel in Kernels)
            {
                ushort[] output = [.. actual];
                switch (kernel)
                {
                    case 0 when Vector128.IsHardwareAccelerated:
                        Vp9InterKernels16.Filter(ref source[0], Stride, step, ref output[0], Stride, width, height, taps, average, max);
                        break;
                    case 128 when Vector128.IsHardwareAccelerated:
                        Vp9InterKernels16.Filter128(ref source[0], Stride, step, ref output[0], Stride, width, height, taps, average, max);
                        break;
                    case 256 when width >= 16 && Avx2.IsSupported:
                        Vp9InterKernels16.Filter256(ref source[0], Stride, step, ref output[0], Stride, width, height, taps, average, max);
                        break;
                    case 512 when width >= 32 && Avx512BW.IsSupported:
                        Vp9InterKernels16.Filter512(ref source[0], Stride, step, ref output[0], Stride, width, height, taps, average, max);
                        break;
                    default:
                        continue;
                }

                Assert.True(expected.AsSpan().SequenceEqual(output), $"kernel {kernel}, {width}x{height}, filter {filter}/{fraction}, step {step}, average {average}");
            }
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(12)]
    public void DeepPredictionMatchesScalarAtPictureEdges(int depth)
    {
        Random random = new(depth);
        int max = (1 << depth) - 1;
        Vp9InterPrediction vector = new();
        Vp9InterPrediction scalar = new() { Scalar = true };
        ushort[] reference = new ushort[Stride * 80];
        for (int iteration = 0; iteration < 1500; iteration++)
        {
            for (int i = 0; i < reference.Length; i++)
            {
                reference[i] = (ushort)(iteration % 2 == 0 ? random.Next(max + 1) : random.Next(2) * max);
            }

            int lastX = random.Next(Stride);
            int lastY = random.Next(80);
            int width = 4 << random.Next(5);
            int height = 4 << random.Next(5);
            int startX = random.Next(-80 * 16, 180 * 16);
            int startY = random.Next(-80 * 16, 180 * 16);
            if (iteration % 3 == 0)
            {
                startX &= ~15;
            }

            if (iteration % 5 == 0)
            {
                startY &= ~15;
            }

            int filter = random.Next(4);
            bool average = iteration % 2 == 0;
            ushort[] actual = new ushort[64 * 64];
            for (int i = 0; i < actual.Length; i++)
            {
                actual[i] = (ushort)random.Next(max + 1);
            }

            ushort[] expected = [.. actual];
            vector.Predict<ushort>(reference, Stride, lastX, lastY, startX, startY, 16, 16, width, height, filter, depth, actual, 64, average);
            scalar.Predict<ushort>(reference, Stride, lastX, lastY, startX, startY, 16, 16, width, height, filter, depth, expected, 64, average);
            Assert.Equal(expected, actual);
        }
    }

    // Coefficients as large as a conforming 10 bit stream can ask for and beyond: the vector and scalar code wrap alike.
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void DeepInverseTransformsMatchScalar(int log2)
    {
        Assert.SkipUnless(Vector128.IsHardwareAccelerated, "No vector kernel.");
        Random random = new(10 + log2);
        Vp9InverseTransform transform = new();
        int size = 1 << log2;
        int[] widths = [.. Lanes.Where(lanes => lanes == 4 || (lanes == 8 && Vector256.IsHardwareAccelerated) || (lanes == 16 && Vector512.IsHardwareAccelerated))];
        int[] block = new int[size * size];
        ushort[] start = new ushort[Stride * size];
        for (int iteration = 0; iteration < 600; iteration++)
        {
            int type = log2 == 5 ? 0 : iteration % 4;
            bool dcOnly = iteration % 8 == 7;
            int rows = dcOnly ? 1 : iteration % 3 == 0 ? size : random.Next(1, size + 1);
            int[] coefficients = new int[size * size];
            for (int i = 0; i < (dcOnly ? 1 : rows * size); i++)
            {
                coefficients[i] = (iteration % 4) switch
                {
                    0 => random.Next(-(1 << 17), 1 << 17),
                    1 => random.Next(4) == 0 ? random.Next(-8000, 8000) : 0,
                    2 => random.Next(int.MinValue, int.MaxValue),
                    _ => random.Next(-64, 64),
                };
            }

            for (int i = 0; i < start.Length; i++)
            {
                start[i] = (ushort)(iteration % 2 == 0 ? random.Next(1024) : random.Next(2) * 1023);
            }

            ushort[] expected = [.. start];
            coefficients.CopyTo(block, 0);
            transform.ReconstructScalar<ushort>(block, rows, log2, type, false, expected, Stride, 10);

            foreach (int lanes in widths)
            {
                ushort[] actual = [.. start];
                coefficients.CopyTo(block, 0);
                Span<byte> bytes = MemoryMarshal.AsBytes(actual.AsSpan(0, ((size - 1) * Stride) + size));
                transform.ReconstructVector(block, rows, log2, type, bytes, Stride, lanes, 10);
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"{lanes} lanes, type {type}, {rows} rows, iteration {iteration}");
            }

            ushort[] decoded = [.. start];
            coefficients.CopyTo(block, 0);
            transform.Reconstruct<ushort>(block, rows, dcOnly, log2, type, false, decoded, Stride, 10);
            Assert.True(expected.AsSpan().SequenceEqual(decoded), $"decoder path, type {type}, DC only {dcOnly}, iteration {iteration}");
        }
    }

    [Theory]
    [InlineData(false, 10)]
    [InlineData(true, 10)]
    [InlineData(false, 12)]
    [InlineData(true, 12)]
    public void DeepLoopFilterKernelMatchesScalar(bool vertical, int depth)
    {
        Assert.SkipUnless(Vector128.IsHardwareAccelerated, "No vector kernel.");
        Random random = new(depth);
        int max = (1 << depth) - 1;
        int scale = 1 << (depth - 8);
        ushort[] start = new ushort[Stride * 32];
        int changedFar = 0;
        for (int iteration = 0; iteration < 30000; iteration++)
        {
            int kind = iteration % 4;
            int level = iteration % 16 < 4 ? max : random.Next(max + 1);
            int jump = random.Next(-12 * scale, (12 * scale) + 1);
            for (int i = 0; i < start.Length; i++)
            {
                int side = (vertical ? i % Stride : i / Stride) < 16 ? 0 : jump;
                start[i] = (ushort)(kind switch
                {
                    0 => random.Next(max + 1),
                    1 => random.Next(2) * max,
                    _ => Math.Clamp(level + side + (random.Next(kind == 2 ? 2 : 40) == 0 ? random.Next(-3 * scale, (3 * scale) + 1) : 0), 0, max),
                });
            }

            int filterSize = random.Next(3);
            int lines = random.Next(2) == 0 ? 4 : 8;
            int limit = random.Next(1, 64);
            int blimit = random.Next(5, 194);
            int thresh = random.Next(16);
            int position = (16 * Stride) + 16;
            ushort[] expected = [.. start];
            ushort[] actual = [.. start];
            Vp9LoopFilterKernels.FilterScalar<ushort>(expected, position, Stride, vertical, lines, limit, blimit, thresh, filterSize, depth);
            Vp9LoopFilterKernels.FilterEdge<ushort>(actual, position, Stride, vertical, lines, limit, blimit, thresh, filterSize, depth);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"iteration {iteration}, size {filterSize}, {lines} lines");
            int far = position + (6 * (vertical ? 1 : Stride));
            changedFar += expected[far] != start[far] ? 1 : 0;
        }

        Assert.True(changedFar > 100, $"{changedFar}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoopFilterKernelMatchesScalar(bool vertical)
    {
        Assert.SkipUnless(Vector128.IsHardwareAccelerated, "No vector kernel.");
        Random random = new(3);
        byte[] start = new byte[Stride * 32];
        int changedFar = 0;
        for (int iteration = 0; iteration < 40000; iteration++)
        {
            // Noise, extremes, and flat stretches with small steps, which the wide filters need.
            int kind = iteration % 4;
            int level = random.Next(256);
            int jump = random.Next(-12, 13);
            for (int i = 0; i < start.Length; i++)
            {
                int side = (vertical ? i % Stride : i / Stride) < 16 ? 0 : jump;
                start[i] = kind switch
                {
                    0 => (byte)random.Next(256),
                    1 => (byte)(random.Next(2) * 255),
                    _ => (byte)Math.Clamp(level + side + (random.Next(kind == 2 ? 2 : 40) == 0 ? random.Next(-3, 4) : 0), 0, 255),
                };
            }

            int filterSize = random.Next(3);
            int lines = random.Next(2) == 0 ? 4 : 8;
            int limit = random.Next(1, 64);
            int blimit = random.Next(5, 194);
            int thresh = random.Next(16);
            int position = (16 * Stride) + 16;
            if (!vertical && iteration % 2 == 0)
            {
                position = (8 * Stride) + 5;
            }

            byte[] expected = [.. start];
            byte[] actual = [.. start];
            Vp9LoopFilterKernels.FilterScalar<byte>(expected, position, Stride, vertical, lines, limit, blimit, thresh, filterSize, 8);
            Vp9LoopFilterKernels.FilterEdge<byte>(actual, position, Stride, vertical, lines, limit, blimit, thresh, filterSize, 8);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"iteration {iteration}, size {filterSize}, {lines} lines");
            if (expected[position + (6 * (vertical ? 1 : Stride))] != start[position + (6 * (vertical ? 1 : Stride))])
            {
                changedFar++;
            }
        }

        // The widest filter ran.
        Assert.True(changedFar > 100, $"{changedFar}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoopFilterPairMatchesScalar(bool vertical)
    {
        Assert.SkipUnless(Vp9LoopFilterKernels.CanPair, "No 256-bit vectors.");
        Random random = new(5);
        byte[] start = new byte[Stride * 48];
        int changedFar = 0;
        for (int iteration = 0; iteration < 40000; iteration++)
        {
            int kind = iteration % 4;
            int level = random.Next(256);
            int jump = random.Next(-12, 13);
            for (int i = 0; i < start.Length; i++)
            {
                int side = (vertical ? i % Stride : i / Stride) < 16 ? 0 : jump;
                start[i] = kind switch
                {
                    0 => (byte)random.Next(256),
                    1 => (byte)(random.Next(2) * 255),
                    _ => (byte)Math.Clamp(level + side + (random.Next(kind == 2 ? 2 : 40) == 0 ? random.Next(-3, 4) : 0), 0, 255),
                };
            }

            int filterSize = random.Next(3);
            Vp9EdgeStrength first = new(random.Next(1, 64), random.Next(5, 194), random.Next(16));
            Vp9EdgeStrength second = new(random.Next(1, 64), random.Next(5, 194), random.Next(16));
            int position = (16 * Stride) + 16;
            byte[] expected = [.. start];
            byte[] actual = [.. start];
            int next = 8 * (vertical ? Stride : 1);
            Vp9LoopFilterKernels.FilterScalar<byte>(expected, position, Stride, vertical, 8, first.Limit, first.Blimit, first.Thresh, filterSize, 8);
            Vp9LoopFilterKernels.FilterScalar<byte>(expected, position + next, Stride, vertical, 8, second.Limit, second.Blimit, second.Thresh, filterSize, 8);
            Vp9LoopFilterKernels.FilterPair(actual, position, Stride, vertical, first, second, filterSize);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"iteration {iteration}, size {filterSize}");
            int far = position + next + (6 * (vertical ? 1 : Stride));
            changedFar += expected[far] != start[far] ? 1 : 0;
        }

        // The widest filter ran, in the second edge too.
        Assert.True(changedFar > 100, $"{changedFar}");
    }

    private static void Fill(byte[] samples, Random random, int iteration)
    {
        switch (iteration % 3)
        {
            case 0:
                random.NextBytes(samples);
                break;
            case 1:
                for (int i = 0; i < samples.Length; i++)
                {
                    samples[i] = (byte)(random.Next(2) * 255);
                }

                break;
            default:
                samples.AsSpan().Fill((byte)(random.Next(2) * 255));
                break;
        }
    }
}
