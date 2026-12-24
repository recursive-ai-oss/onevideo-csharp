using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using RecursiveAI.OneVideo.Av1;
using RecursiveAI.OneVideo.Av1.Kernels;
using RecursiveAI.OneVideo.Av1.PostFilter;
using RecursiveAI.OneVideo.Tests.Av1.PostFilter;

namespace RecursiveAI.OneVideo.Tests.Av1;

/// <summary>
/// Each vector kernel against the scalar code, on random, extreme and edge-sized input, at every vector width this
/// machine has. Run again with DOTNET_EnableAVX512=0 or DOTNET_EnableAVX=0 for the paths a narrower machine takes.
/// </summary>
public sealed class Av1KernelTests
{
    private static readonly int[] AllWidths = [128, 256, 512];

    private static int[] Widths => [.. AllWidths.Where(bits => bits <= Av1InterKernels.VectorBits)];

    [Fact]
    public void UsesTheExpectedVectorWidth()
    {
        // Set ONEVIDEO_EXPECT_VECTOR_BITS when runtime settings are meant to select a path.
        string? expected = Environment.GetEnvironmentVariable("ONEVIDEO_EXPECT_VECTOR_BITS");
        TestContext.Current.TestOutputHelper?.WriteLine($"vector kernels: {Av1InterKernels.VectorBits} bits");
        Assert.Equal(Vector128.IsHardwareAccelerated, Widths.Length > 0);
        if (expected is not null)
        {
            Assert.Equal(int.Parse(expected), Av1InterKernels.VectorBits);
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    public void BlockPredictionMatchesTheScalarCode(int bitDepth)
    {
        if (bitDepth == 8)
        {
            BlockPrediction<byte>(bitDepth);
        }
        else
        {
            BlockPrediction<ushort>(bitDepth);
        }
    }

    private static void BlockPrediction<TPixel>(int bitDepth)
        where TPixel : unmanaged, System.Numerics.IBinaryInteger<TPixel>
    {
        Random random = new(1);
        InterScratch scratch = new();
        short[] expected = new short[128 * 128];
        short[] actual = new short[128 * 128];
        const int Stride = 160;
        TPixel[] plane = new TPixel[Stride * 160];
        int[] sizes = [2, 4, 8, 16, 32, 64, 128];
        for (int iteration = 0; iteration < 1500; iteration++)
        {
            Samples<TPixel>(plane, random, bitDepth, iteration);
            int w = sizes[random.Next(sizes.Length)];
            int h = sizes[random.Next(sizes.Length)];
            int lastX = random.Next(3) == 0 ? random.Next(8) : random.Next(8, Stride);
            int lastY = random.Next(3) == 0 ? random.Next(8) : random.Next(8, 160);
            int x = random.Next(-200 << 10, 300 << 10) & ~63;
            int y = random.Next(-200 << 10, 300 << 10) & ~63;
            if (iteration % 3 == 0)
            {
                // Whole-sample positions in one direction or both.
                x &= iteration % 2 == 0 ? ~1023 : ~0;
                y &= iteration % 6 == 0 ? ~1023 : ~0;
            }

            int filterX = random.Next(4);
            int filterY = random.Next(4);
            int round1 = random.Next(2) == 0 ? 7 : 11;
            InterPrediction.Block<TPixel>(
                plane, Stride, lastX, lastY, x, y, 1024, 1024, w, h, filterX, filterY, round1, scratch.Intermediate, expected);
            foreach (int bits in Widths)
            {
                actual.AsSpan().Fill(-1);
                InterPrediction.Predict<TPixel>(
                    plane, Stride, lastX, lastY, x, y, 1024, 1024, w, h, filterX, filterY, round1, scratch, actual, bits);
                int stride = Av1InterKernels.PredictionStride(w);
                for (int row = 0; row < h; row++)
                {
                    Assert.True(
                        expected.AsSpan(row * stride, w).SequenceEqual(actual.AsSpan(row * stride, w)),
                        $"{bits} bits, iteration {iteration}: {w}x{h} filters {filterX},{filterY} row {row}");
                }
            }
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    public void WarpMatchesTheScalarCode(int bitDepth)
    {
        if (bitDepth == 8)
        {
            Warp<byte>(bitDepth);
        }
        else
        {
            Warp<ushort>(bitDepth);
        }
    }

    private static void Warp<TPixel>(int bitDepth)
        where TPixel : unmanaged, System.Numerics.IBinaryInteger<TPixel>
    {
        Random random = new(2);
        InterScratch scratch = new();
        short[] expected = new short[64 * 64];
        short[] actual = new short[64 * 64];
        const int Stride = 96;
        TPixel[] plane = new TPixel[Stride * 96];
        int[] model = new int[6];
        int[] widths = [128, 256];
        int checkedModels = 0;
        for (int iteration = 0; iteration < 40000; iteration++)
        {
            if (iteration % 10 == 0)
            {
                Samples<TPixel>(plane, random, bitDepth, iteration / 10);
            }

            // The whole range a valid model has, and models with some of the four shears nothing.
            int range = iteration % 3 == 0 ? 16000 : iteration % 3 == 1 ? 8000 : 200;
            model[0] = random.Next(-(200 << 16), 200 << 16);
            model[1] = random.Next(-(200 << 16), 200 << 16);
            model[2] = (1 << 16) + ((iteration & 4) == 0 ? random.Next(-range, range + 1) : 0);
            model[3] = (iteration & 8) == 0 ? random.Next(-range, range + 1) : 0;
            model[4] = (iteration & 16) == 0 ? random.Next(-range, range + 1) : 0;
            model[5] = (1 << 16) + ((iteration & 32) == 0 ? random.Next(-range, range + 1) : 0);
            if (!WarpMotion.SetupShear(model, out _, out _, out _, out _))
            {
                continue;
            }

            checkedModels++;
            int round1 = random.Next(2) == 0 ? 7 : 11;
            int lastX = random.Next(Stride);
            int lastY = random.Next(96);
            int x = random.Next(0, 64) & ~7;
            int y = random.Next(0, 64) & ~7;
            WarpMotion.Predict<TPixel>(plane, Stride, lastX, lastY, model, 0, 0, x, y, 16, 16, round1, scratch, expected, 0);
            foreach (int bits in widths)
            {
                actual.AsSpan().Clear();
                WarpMotion.Predict<TPixel>(plane, Stride, lastX, lastY, model, 0, 0, x, y, 16, 16, round1, scratch, actual, bits);
                Assert.True(expected.AsSpan(0, 256).SequenceEqual(actual.AsSpan(0, 256)), $"{bits} bits, iteration {iteration}");
            }
        }

        Assert.True(checkedModels > 10000);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    public void PredictionWritingAndBlendingMatchTheScalarCode(int bitDepth)
    {
        if (bitDepth == 8)
        {
            Blends<byte>(bitDepth);
        }
        else
        {
            Blends<ushort>(bitDepth);
        }
    }

    private static void Blends<TPixel>(int bitDepth)
        where TPixel : unmanaged, System.Numerics.IBinaryInteger<TPixel>
    {
        Random random = new(3);
        short[] p0 = new short[128 * 128];
        short[] p1 = new short[128 * 128];
        byte[] mask = new byte[128 * 128];
        byte[] expectedMask = new byte[128 * 128];
        byte[] actualMask = new byte[128 * 128];
        const int Stride = 144;
        TPixel[] held = new TPixel[Stride * 129];
        TPixel[] expected = new TPixel[Stride * 129];
        TPixel[] actual = new TPixel[Stride * 129];
        int max = (1 << bitDepth) - 1;
        int[] sizes = [2, 4, 8, 16, 32, 64, 128];
        for (int iteration = 0; iteration < 1200; iteration++)
        {
            int w = sizes[random.Next(sizes.Length)];
            int h = sizes[random.Next(sizes.Length)];
            bool extreme = iteration % 4 == 0;
            for (int i = 0; i < p0.Length; i++)
            {
                p0[i] = (short)(extreme ? random.Next(2) * 50000 - 25000 : random.Next(-25000, 25001));
                p1[i] = (short)(extreme ? random.Next(2) * 50000 - 25000 : random.Next(-25000, 25001));
                mask[i] = (byte)(extreme ? random.Next(2) * 64 : random.Next(65));
            }

            Samples<TPixel>(held, random, bitDepth, iteration);
            int maskStride = Av1InterKernels.PredictionStride(w);
            foreach (int bits in Widths)
            {
                void Compare(Action<TPixel[], int> run, string what)
                {
                    held.CopyTo(expected, 0);
                    held.CopyTo(actual, 0);
                    run(expected, 0);
                    run(actual, bits);

                    // Every sample, so that a write outside the block shows.
                    Assert.True(expected.AsSpan().SequenceEqual(actual), $"{what}, {bits} bits, {w}x{h}, iteration {iteration}");
                }

                Compare((to, b) => Av1InterKernels.Store(ref p0[0], ref to[0], Stride, w, h, max, b), "store");
                int distance = random.Next(1, 16);
                Compare(
                    (to, b) => Av1InterKernels.Compound(
                        ref p0[0], ref p1[0], ref Unsafe.NullRef<byte>(), 0, distance, 16 - distance, 8, ref to[0], Stride, w, h, max, b),
                    "distance");
                if (w >= 8)
                {
                    Compare(
                        (to, b) => Av1InterKernels.Compound(
                            ref p0[0], ref p1[0], ref Unsafe.NullRef<byte>(), 0, 1, 1, 5, ref to[0], Stride, w, h, max, b),
                        "average");
                }

                Compare(
                    (to, b) => Av1InterKernels.Compound(
                        ref p0[0], ref p1[0], ref mask[0], maskStride, 0, 0, 10, ref to[0], Stride, w, h, max, b),
                    "masked");
                foreach (int post in (int[])[0, 4])
                {
                    Compare(
                        (to, b) => Av1InterKernels.BlendOver(
                            ref p0[0], maskStride, post, ref mask[0], maskStride, ref to[0], Stride, w, h, max, b),
                        "blend over");
                }

                if (w >= 8)
                {
                    bool inverse = random.Next(2) == 0;
                    Av1InterKernels.DifferenceMask(ref p0[0], ref p1[0], ref expectedMask[0], w, h, inverse, bitDepth - 4, 0);
                    Av1InterKernels.DifferenceMask(ref p0[0], ref p1[0], ref actualMask[0], w, h, inverse, bitDepth - 4, bits);
                    Assert.Equal(expectedMask.AsSpan(0, w * h), actualMask.AsSpan(0, w * h));
                }
            }
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    public void InverseTransformsMatchTheScalarCode(int bitDepth)
    {
        if (bitDepth == 8)
        {
            Transforms<byte>(bitDepth);
        }
        else
        {
            Transforms<ushort>(bitDepth);
        }
    }

    private static void Transforms<TPixel>(int bitDepth)
        where TPixel : unmanaged, System.Numerics.IBinaryInteger<TPixel>
    {
        Random random = new(4);
        int[] dequant = new int[64 * 64];
        int[] residual = new int[64 * 64];
        int[] scratch = new int[128];
        int[] work = new int[InverseTransform.WorkSize];
        const int Stride = 80;
        TPixel[] held = new TPixel[Stride * 65];
        TPixel[] expected = new TPixel[Stride * 65];
        TPixel[] actual = new TPixel[Stride * 65];
        int max = (1 << bitDepth) - 1;
        int limit = 1 << (bitDepth + 7);
        for (int log2W = 2; log2W <= 6; log2W++)
        {
            for (int log2H = 2; log2H <= 6; log2H++)
            {
                if (Math.Abs(log2W - log2H) > 2)
                {
                    continue;
                }

                int w = 1 << log2W;
                int h = 1 << log2H;
                for (int type = 0; type < 16; type++)
                {
                    int row = InverseTransform.RowKind[type];
                    int column = InverseTransform.ColumnKind[type];
                    if (!Exists(row, log2W) || !Exists(column, log2H))
                    {
                        continue;
                    }

                    for (int iteration = 0; iteration < 6; iteration++)
                    {
                        int rows = iteration == 0 ? Math.Min(h, 32) : random.Next(1, Math.Min(h, 32) + 1);
                        bool dcOnly = iteration == 1;
                        Array.Clear(dequant);
                        int range = iteration < 3 ? limit : 512;
                        for (int i = 0; i < (dcOnly ? 1 : rows); i++)
                        {
                            for (int j = 0; j < (dcOnly ? 1 : Math.Min(w, 32)); j++)
                            {
                                dequant[(i * 64) + j] = iteration == 0
                                    ? (random.Next(2) == 0 ? -limit : limit - 1)
                                    : random.Next(-range, range);
                            }
                        }

                        Samples<TPixel>(held, random, bitDepth, iteration);
                        held.CopyTo(expected, 0);
                        int rowShift = Av1Tables.TransformRowShift[TransformSize(w, h)];
                        InverseTransform.Transform(dequant, residual, scratch, log2W, log2H, rowShift, type, false, bitDepth);
                        bool flipUd = type is Av1Constants.FlipAdstDct or Av1Constants.FlipAdstAdst or Av1Constants.VFlipAdst or Av1Constants.FlipAdstFlipAdst;
                        bool flipLr = type is Av1Constants.DctFlipAdst or Av1Constants.AdstFlipAdst or Av1Constants.HFlipAdst or Av1Constants.FlipAdstFlipAdst;
                        for (int i = 0; i < h; i++)
                        {
                            for (int j = 0; j < w; j++)
                            {
                                ref TPixel sample = ref expected[((flipUd ? h - 1 - i : i) * Stride) + (flipLr ? w - 1 - j : j)];
                                sample = TPixel.CreateTruncating(Math.Clamp(int.CreateTruncating(sample) + residual[(i * w) + j], 0, max));
                            }
                        }

                        foreach (int bits in Widths)
                        {
                            held.CopyTo(actual, 0);
                            InverseTransform.AddVector<TPixel>(
                                dequant, dcOnly ? 1 : rows, dcOnly, work, log2W, log2H, rowShift, type, actual, Stride, bitDepth, bits);
                            Assert.True(
                                expected.AsSpan().SequenceEqual(actual),
                                $"{w}x{h} type {type}, {bits} bits, {rows} rows, iteration {iteration}");
                        }
                    }
                }
            }
        }

        static bool Exists(int kind, int log2) => kind == 0 || (kind == 1 ? log2 <= 4 : log2 <= 5);

        static int TransformSize(int w, int h)
        {
            for (int size = 0; ; size++)
            {
                if (Av1Tables.TxWidth[size] == w && Av1Tables.TxHeight[size] == h)
                {
                    return size;
                }
            }
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    public void LoopFilterMatchesTheScalarCode(int bitDepth)
    {
        if (bitDepth == 8)
        {
            LoopFilters<byte>(bitDepth);
        }
        else
        {
            LoopFilters<ushort>(bitDepth);
        }
    }

    private static void LoopFilters<TPixel>(int bitDepth)
        where TPixel : unmanaged, System.Numerics.IBinaryInteger<TPixel>
    {
        Random random = new(5);
        const int Stride = 48;
        TPixel[] held = new TPixel[Stride * 48];
        TPixel[] expected = new TPixel[Stride * 48];
        TPixel[] actual = new TPixel[Stride * 48];
        int max = (1 << bitDepth) - 1;
        for (int iteration = 0; iteration < 40000; iteration++)
        {
            // Two flat sides with a step and a little noise, so that every filter gets chosen; sometimes anything.
            int left = random.Next(max + 1);
            int right = Math.Clamp(left + random.Next(-12, 13), 0, max);
            int noise = random.Next(4) == 0 ? max : random.Next(1, 4) << random.Next(bitDepth - 7);
            bool vertical = random.Next(2) == 0;
            for (int i = 0; i < held.Length; i++)
            {
                int side = (vertical ? i % Stride : i / Stride) < 24 ? left : right;
                int spread = random.Next(3) == 0 ? noise : 0;
                held[i] = TPixel.CreateTruncating(Math.Clamp(side + random.Next(-spread, spread + 1), 0, max));
            }

            int plane = random.Next(2);
            int filterSize = plane == 0 ? 4 << random.Next(3) : 4 << random.Next(2);
            int units = 1 + random.Next(2);
            (int Limit, int Blimit, int Thresh) Pick() => (random.Next(1, 64), random.Next(1, 200), random.Next(4));
            var first = Pick();
            var second = units == 2 ? Pick() : first;
            int at = (24 * Stride) + 24;
            int step = vertical ? 1 : Stride;
            int along = vertical ? Stride : 1;
            held.CopyTo(expected, 0);
            held.CopyTo(actual, 0);
            for (int i = 0; i < units * 4; i++)
            {
                var (limit, blimit, thresh) = i < 4 ? first : second;
                LoopFilter.Filter<TPixel>(expected, at + (i * along), step, plane, limit, blimit, thresh, filterSize, bitDepth);
            }

            static Vector128<short> Lanes(int low, int high) =>
                Vector128.Create(Vector64.Create((short)low), Vector64.Create((short)high));
            Vector128<short> limits = Lanes(first.Limit, second.Limit);
            Vector128<short> blimits = Lanes(first.Blimit, second.Blimit);
            Vector128<short> thresholds = Lanes(first.Thresh, second.Thresh);
            if (vertical)
            {
                Av1LoopFilterKernel.Vertical(ref actual[at], Stride, units, plane, filterSize, limits, blimits, thresholds, bitDepth);
            }
            else
            {
                Av1LoopFilterKernel.Horizontal(ref actual[at], Stride, units, plane, filterSize, limits, blimits, thresholds, bitDepth);
            }

            Assert.True(
                expected.AsSpan().SequenceEqual(actual),
                $"iteration {iteration}: size {filterSize}, plane {plane}, {units} units, {(vertical ? "vertical" : "horizontal")}");
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    public void CdefMatchesTheScalarCode(int depth)
    {
        using TestFrames frames = new();
        Random random = new(6);
        CdefScratch scratch = new();
        foreach ((int width, int height) in ((int, int)[])[(1, 1), (8, 8), (17, 9), (66, 70), (130, 64), (200, 136)])
        {
            for (int iteration = 0; iteration < 10; iteration++)
            {
                bool mono = iteration == 9;
                ChromaSubsampling chroma = TestFrames.Chroma(iteration);
                VideoFrame input = frames.Rent(width, height, depth, mono, chroma: chroma);
                TestFrames.Randomize(input, random);
                CdefParams parameters = TestFrames.Cdef(width, height, random);
                VideoFrame expected = frames.Rent(width, height, depth, mono, chroma: chroma);
                for (int row = 0; row < Cdef.RowCount(height); row++)
                {
                    Cdef.ApplyRow(parameters, input, expected, row, scratch, 0);
                }

                foreach (int bits in Widths)
                {
                    VideoFrame actual = frames.Rent(width, height, depth, mono, chroma: chroma);
                    for (int row = 0; row < Cdef.RowCount(height); row++)
                    {
                        Cdef.ApplyRow(parameters, input, actual, row, scratch, bits);
                    }

                    TestFrames.AssertSame(expected, actual, parameters.MiCols * 4, parameters.MiRows * 4);
                }
            }
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    public void LoopRestorationMatchesTheScalarCode(int depth)
    {
        using TestFrames frames = new();
        Random random = new(7);
        foreach ((int width, int height) in ((int, int)[])[(1, 1), (7, 5), (64, 64), (65, 57), (131, 130), (320, 72)])
        {
            for (int iteration = 0; iteration < 12; iteration++)
            {
                VideoFrame current = frames.Rent(width, height, depth);
                VideoFrame cdef = frames.Rent(width, height, depth);
                TestFrames.Randomize(current, random);
                TestFrames.Randomize(cdef, random);
                LoopRestorationParams parameters = TestFrames.Restoration(width, height, random);
                VideoFrame expected = frames.Rent(width, height, depth);
                for (int stripe = 0; stripe < LoopRestoration.StripeCount(height); stripe++)
                {
                    LoopRestoration.ApplyStripe(parameters, current, cdef, expected, stripe, 0);
                }

                foreach (int bits in Widths)
                {
                    VideoFrame actual = frames.Rent(width, height, depth);
                    for (int stripe = 0; stripe < LoopRestoration.StripeCount(height); stripe++)
                    {
                        LoopRestoration.ApplyStripe(parameters, current, cdef, actual, stripe, bits);
                    }

                    TestFrames.AssertSame(expected, actual, width, height);
                }
            }
        }
    }

    [Fact]
    public void AdaptationMatchesTheFormula()
    {
        Random random = new(8);
        byte[] data = new byte[64];
        for (int iteration = 0; iteration < 4000; iteration++)
        {
            int n = 2 + (iteration % 15);
            ushort[] cdf = new ushort[n + 1];
            for (int i = 0; i < n - 1; i++)
            {
                cdf[i] = (ushort)random.Next(1, 32768);
            }

            Array.Sort(cdf, 0, n - 1);
            cdf[n - 1] = 32768;
            cdf[n] = (ushort)random.Next(33);
            ushort[] before = [.. cdf];
            random.NextBytes(data);
            SymbolDecoder decoder = default;
            decoder.Init(data, 0, data.Length, false);
            int symbol = decoder.ReadSymbol(cdf);
            int rate = 3 + (before[n] > 15 ? 1 : 0) + (before[n] > 31 ? 1 : 0) + Math.Min(int.Log2(n), 2);
            for (int i = 0; i < n - 1; i++)
            {
                int c = before[i];
                Assert.Equal(i < symbol ? c - (c >> rate) : c + ((32768 - c) >> rate), cdf[i]);
            }

            Assert.Equal(32768, cdf[n - 1]);
            Assert.Equal(Math.Min(before[n] + 1, 32), cdf[n]);
        }
    }

    // Random samples of the bit depth, or only its two ends.
    private static void Samples<TPixel>(TPixel[] samples, Random random, int bitDepth, int iteration)
        where TPixel : unmanaged, System.Numerics.IBinaryInteger<TPixel>
    {
        int max = (1 << bitDepth) - 1;
        bool extremes = iteration % 3 == 0;
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = TPixel.CreateTruncating(extremes ? random.Next(2) * max : random.Next(max + 1));
        }
    }
}
