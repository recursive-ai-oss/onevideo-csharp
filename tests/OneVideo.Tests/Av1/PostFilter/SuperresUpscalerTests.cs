using RecursiveAI.OneVideo.Av1.PostFilter;

namespace RecursiveAI.OneVideo.Tests.Av1.PostFilter;

public class SuperresUpscalerTests
{
    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    public void EveryDenominatorKeepsFlatFramesFlatAtAnySize(int depth)
    {
        using TestFrames frames = new();
        int level = (1 << depth) - 3;
        for (int upscaled = 1; upscaled <= 80; upscaled++)
        {
            for (int denominator = 9; denominator <= 16; denominator++)
            {
                int width = Math.Max(1, ((upscaled * 8) + (denominator / 2)) / denominator);
                VideoFrame input = frames.Rent((width + 7) & ~7, 6, depth, border: 0);
                TestFrames.Fill(input, (_, _, _) => level);
                VideoFrame output = frames.Rent(upscaled, 6, depth, border: 0);
                SuperresUpscaler.Apply(new SuperresParams(width, upscaled, 5), input, output);
                for (int plane = 0; plane < 3; plane++)
                {
                    for (int x = 0; x < (plane == 0 ? upscaled : (upscaled + 1) / 2); x++)
                    {
                        Assert.Equal(level, TestFrames.Get(output, plane, x, 2));
                    }
                }

                input.Dispose();
                output.Dispose();
            }
        }
    }

    [Fact]
    public void RampStaysARampAtTheNewScale()
    {
        using TestFrames frames = new();
        VideoFrame input = frames.Rent(120, 8, mono: true);
        TestFrames.Fill(input, (_, x, _) => Math.Clamp(2 * x, 0, 255));
        VideoFrame output = frames.Rent(192, 8, mono: true);
        SuperresUpscaler.Apply(new SuperresParams(120, 192, 8), input, output);

        // Sample centres map as (x + 1/2) * 120 / 192 - 1/2.
        for (int x = 8; x < 184; x++)
        {
            double expected = 2 * (((x + 0.5) * 120 / 192) - 0.5);
            Assert.InRange(TestFrames.Get(output, 0, x, 3), expected - 1.5, expected + 1.5);
        }
    }

    [Theory]
    [InlineData(128)]
    [InlineData(256)]
    public void VectorFormsMatchTheScalarCode(int bits)
    {
        using TestFrames frames = new();
        Random random = new(bits);
        for (int trial = 0; trial < 300; trial++)
        {
            // Narrow frames are all ends; wide ones are mostly vectors.
            int width = trial < 150 ? 1 + trial : 16 + random.Next(1000);
            int upscaled = width + (width * random.Next(1, 9) / 8);
            int depth = trial % 2 == 0 ? 8 : 10;
            VideoFrame input = frames.Rent(upscaled, 6, depth);
            TestFrames.Randomize(input, random);
            if (trial % 3 == 0)
            {
                TestFrames.Fill(input, (_, _, _) => random.Next(2) * ((1 << depth) - 1));
            }

            VideoFrame expected = frames.Rent(upscaled, 6, depth);
            VideoFrame actual = frames.Rent(upscaled, 6, depth);
            SuperresParams parameters = new(width, upscaled, 6);
            SuperresUpscaler.Apply(parameters, input, expected, 0);
            SuperresUpscaler.Apply(parameters, input, actual, bits);
            TestFrames.AssertSame(expected, actual, upscaled, 6);
        }
    }
}
