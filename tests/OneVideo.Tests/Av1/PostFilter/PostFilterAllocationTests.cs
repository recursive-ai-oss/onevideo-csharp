using RecursiveAI.OneVideo.Av1.PostFilter;

namespace RecursiveAI.OneVideo.Tests.Av1.PostFilter;

public class PostFilterAllocationTests
{
    [Fact]
    public void NoStageAllocatesOnceWarm()
    {
        using TestFrames frames = new();
        Random random = new(9);
        VideoFrame a = frames.Rent(160, 96, 10);
        VideoFrame b = frames.Rent(160, 96, 10);
        VideoFrame c = frames.Rent(240, 96, 10);
        VideoFrame d = frames.Rent(240, 96, 10);
        TestFrames.Randomize(a, random);
        CdefParams cdef = TestFrames.Cdef(160, 96, random);
        SuperresParams superres = new(160, 240, 96);
        LoopRestorationParams restoration = TestFrames.Restoration(240, 96, random);
        FilmGrainParams grainParameters = TestFrames.Grain(240, 96, random);
        FilmGrain grain = new();

        void Frame()
        {
            Cdef.Apply(cdef, a, b);
            SuperresUpscaler.Apply(superres, b, c);
            LoopRestoration.Apply(restoration, c, c, d);
            grain.Apply(grainParameters, d, c);
        }

        Frame();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Frame();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
