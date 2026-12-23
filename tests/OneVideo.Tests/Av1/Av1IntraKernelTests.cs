using RecursiveAI.OneVideo.Av1;

namespace RecursiveAI.OneVideo.Tests.Av1;

public class Av1IntraKernelTests
{
    private const int Stride = 80;
    private static readonly int[] ModeAngles = [90, 180, 45, 135, 113, 157, 203, 67];

    [Theory]
    [InlineData(128)]
    [InlineData(256)]
    [InlineData(512)]
    public void VectorPredictorsMatchTheScalarCode(int bits)
    {
        Random random = new(bits);
        for (int log2W = 2; log2W <= 6; log2W++)
        {
            for (int log2H = Math.Max(2, log2W - 2); log2H <= Math.Min(6, log2W + 2); log2H++)
            {
                for (int trial = 0; trial < 12; trial++)
                {
                    Run<byte>(random, log2W, log2H, 8, trial, bits);
                    Run<ushort>(random, log2W, log2H, 10, trial, bits);
                }
            }
        }
    }

    private static void Run<TPixel>(Random random, int log2W, int log2H, int depth, int trial, int bits)
        where TPixel : unmanaged, System.Numerics.IBinaryInteger<TPixel>
    {
        int w = 1 << log2W;
        int h = 1 << log2H;
        int max = (1 << depth) - 1;

        // Random edges, then flat extremes and the two extremes mixed.
        int Sample() => trial switch { 0 => 0, 1 => max, 2 or 3 => random.Next(2) * max, _ => random.Next(max + 1) };
        int[] above = [.. Enumerable.Range(0, 600).Select(_ => Sample())];
        int[] left = [.. Enumerable.Range(0, 600).Select(_ => Sample())];
        int corner = above[15];
        left[15] = corner;

        void Compare(string what, Action<TPixel[], int[], int[], int> predict)
        {
            TPixel[] expected = new TPixel[Stride * 66];
            TPixel[] actual = new TPixel[Stride * 66];
            predict(expected, [.. above], [.. left], 0);
            predict(actual, [.. above], [.. left], bits);
            Assert.True(expected.AsSpan().SequenceEqual(actual), $"{what} {w}x{h} depth {depth} trial {trial}");
        }

        Compare("paeth", (d, a, l, v) => IntraPrediction.Paeth<TPixel>(d, Stride, a.AsSpan(16), l.AsSpan(16), corner, w, h, v));
        foreach (int mode in (int[])[Av1Constants.SmoothPred, Av1Constants.SmoothVPred, Av1Constants.SmoothHPred])
        {
            Compare($"smooth {mode}", (d, a, l, v) => IntraPrediction.Smooth<TPixel>(d, Stride, a.AsSpan(16), l.AsSpan(16), mode, log2W, log2H, v));
        }

        if (w <= 32 && h <= 32)
        {
            for (int mode = 0; mode < 5; mode++)
            {
                Compare($"filter {mode}", (d, a, l, v) => IntraPrediction.Recursive<TPixel>(d, Stride, a, l, w, h, mode, depth, v));
            }
        }

        foreach (int baseAngle in ModeAngles)
        {
            for (int delta = -3; delta <= 3; delta++)
            {
                int angle = baseAngle + (delta * 3);
                bool haveLeft = random.Next(4) != 0;
                bool haveAbove = random.Next(4) != 0;
                bool edgeFilter = random.Next(2) == 0;
                int filterType = random.Next(2);
                int columns = 1 + random.Next(128);
                int rows = 1 + random.Next(128);
                Compare(
                    $"angle {angle} {edgeFilter}",
                    (d, a, l, v) => IntraPrediction.Directional<TPixel>(
                        d, Stride, a, l, w, h, angle, haveLeft, haveAbove, edgeFilter, filterType, columns, rows, depth, v));
            }
        }
    }
}
