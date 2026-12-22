using RecursiveAI.OneVideo.Av1.PostFilter;

namespace RecursiveAI.OneVideo.Tests.Av1.PostFilter;

public class LoopRestorationTests
{
    [Theory]
    [InlineData(1, 1, 8)]
    [InlineData(131, 59, 10)]
    public void WienerWithoutTapsAndUnfilteredUnitsReturnTheCdefFrame(int width, int height, int depth)
    {
        using TestFrames frames = new();
        Random random = new(3);
        VideoFrame curr = frames.Rent(width, height, depth);
        VideoFrame cdef = frames.Rent(width, height, depth);
        TestFrames.Randomize(curr, random);

        // Mid-range noise: at the extremes the clipping of the horizontal pass is not reached by an identity.
        TestFrames.Fill(cdef, (_, _, _) => random.Next(1 << depth));
        foreach (LoopRestorationType type in new[] { LoopRestorationType.None, LoopRestorationType.Wiener })
        {
            VideoFrame output = frames.Rent(width, height, depth);
            LoopRestorationParams parameters = TestFrames.Restoration(width, height, random, _ => new LoopRestorationUnit { Type = type });

            // Away from stripe edges every sample the filter reads is from the CDEF frame, and the centre tap is all there is.
            LoopRestoration.Apply(parameters, curr, cdef, output);
            TestFrames.AssertSame(cdef, output, width, height);
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    public void FlatFramesStayFlat(int depth)
    {
        using TestFrames frames = new();
        Random random = new(4);
        foreach (int level in new[] { 0, 1 << (depth - 1), (1 << depth) - 1 })
        {
            VideoFrame flat = frames.Rent(97, 75, depth);
            TestFrames.Fill(flat, (_, _, _) => level);
            VideoFrame output = frames.Rent(97, 75, depth);
            foreach (LoopRestorationType type in new[] { LoopRestorationType.Wiener, LoopRestorationType.SelfGuided })
            {
                for (int set = 0; set < 16; set++)
                {
                    LoopRestorationParams parameters = TestFrames.Restoration(
                        97, 75, random, plane => TestFrames.RandomUnit(random, plane) with { Type = type, SgrSet = (byte)set });
                    LoopRestoration.Apply(parameters, flat, flat, output);

                    // The self-guided box means are rounded, so a flat block may move by the rounding of its weights.
                    int slack = type == LoopRestorationType.Wiener ? 0 : (1 << (depth - 8)) * 2;
                    for (int y = 0; y < 75; y++)
                    {
                        for (int x = 0; x < 97; x++)
                        {
                            Assert.InRange(TestFrames.Get(output, 0, x, y), level - slack, level + slack);
                        }
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyTwoDeblockedRowsEitherSideOfAStripeAreRead(bool selfGuided)
    {
        using TestFrames frames = new();
        Random random = new(5);
        LoopRestorationType type = selfGuided ? LoopRestorationType.SelfGuided : LoopRestorationType.Wiener;
        const int Width = 90;
        const int Height = 200;
        VideoFrame cdef = frames.Rent(Width, Height);
        VideoFrame curr = frames.Rent(Width, Height);
        VideoFrame other = frames.Rent(Width, Height);
        // Low contrast: the self-guided filter leaves high contrast as it is.
        TestFrames.Fill(cdef, (_, _, _) => 128 + random.Next(6));
        TestFrames.Fill(curr, (_, _, _) => 128 + random.Next(6));

        // The stripes of a plane start at 64n - 8 luma rows.
        static bool Read(int plane, int y)
        {
            int stripe = plane == 0 ? 64 : 32;
            int fromBoundary = (((y + (plane == 0 ? 8 : 4)) % stripe) + stripe) % stripe;
            bool nearFrameTop = y < stripe / 2;
            return !nearFrameTop && (fromBoundary < 2 || fromBoundary >= stripe - 2);
        }

        TestFrames.Fill(other, (plane, x, y) => Read(plane, y) ? TestFrames.Get(curr, plane, x, y) : 100 + random.Next(56));
        LoopRestorationUnit unit = new()
        {
            Type = type,
            Vertical = (5, -10, 30),
            Horizontal = (5, -10, 30),
            SgrSet = 4,
            SgrXqd0 = -32,
            SgrXqd1 = 31,
        };
        LoopRestorationParams parameters = TestFrames.Restoration(Width, Height, random, _ => unit);
        VideoFrame first = frames.Rent(Width, Height);
        VideoFrame second = frames.Rent(Width, Height);
        LoopRestoration.Apply(parameters, curr, cdef, first);
        LoopRestoration.Apply(parameters, other, cdef, second);
        TestFrames.AssertSame(first, second, Width, Height);

        // And those rows do matter.
        TestFrames.Fill(other, (plane, x, y) => TestFrames.Get(curr, plane, x, y) + (Read(plane, y) ? 8 : 0));
        LoopRestoration.Apply(parameters, other, cdef, second);
        Assert.Contains(Enumerable.Range(0, Width), x => TestFrames.Get(first, 0, x, 56) != TestFrames.Get(second, 0, x, 56));
    }

    [Fact]
    public void UnitSizeDoesNotMatterWhenAllUnitsAgreeAndStripesCanRunInAnyOrder()
    {
        using TestFrames frames = new();
        Random random = new(6);
        for (int trial = 0; trial < 30; trial++)
        {
            int width = 1 + random.Next(400);
            int height = 1 + random.Next(200);
            int depth = trial % 2 == 0 ? 8 : 10;
            VideoFrame curr = frames.Rent(width, height, depth, border: 0);
            VideoFrame cdef = frames.Rent(width, height, depth, border: 0);
            TestFrames.Randomize(curr, random);
            TestFrames.Randomize(cdef, random);
            LoopRestorationUnit[] units = [.. Enumerable.Range(0, 3).Select(p => TestFrames.RandomUnit(random, p))];
            VideoFrame small = frames.Rent(width, height, depth, border: 0);
            VideoFrame large = frames.Rent(width, height, depth, border: 0);
            LoopRestoration.Apply(TestFrames.Restoration(width, height, random, p => units[p], 64), curr, cdef, small);
            LoopRestorationParams parameters = TestFrames.Restoration(width, height, random, p => units[p], 256);
            for (int stripe = LoopRestoration.StripeCount(height) - 1; stripe >= 0; stripe--)
            {
                LoopRestoration.ApplyStripe(parameters, curr, cdef, large, stripe);
            }

            TestFrames.AssertSame(small, large, width, height);

            // Units that differ, of every size.
            LoopRestoration.Apply(TestFrames.Restoration(width, height, random), curr, cdef, large);
        }
    }
}
