using OneAudio.Devices;
using RecursiveAI.OneVideo.Playback;
using Event = RecursiveAI.OneVideo.Playback.MediaPlayerEvent;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>Tests that run with no other test beside them.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RunAlone
{
    public const string Name = "alone";
}

/// <summary>
/// Playback allocates nothing once under way. The runtime's per-thread count is only exact while no garbage collection runs: one
/// started by another thread can add what is left of this thread's allocation context to it (up to 8 KB) though nothing was
/// allocated. So these run alone.
/// </summary>
[Collection(RunAlone.Name)]
public sealed class PlaybackAllocationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SteadyPlaybackAllocatesNothing(bool audio)
    {
        // A handler that does nothing: the list the other tests record events in would grow.
        using var rig = new Rig(audio, recordEvents: false);
        rig.Player.Event += static _ => { };
        rig.Open(new FakeVideoFeed(3000), audio ? new FakeAudioFeed(44_100, 100) : null, seconds: 100);
        rig.Player.Play();
        void Step()
        {
            rig.Player.AudioOutput?.Advance(480);
            rig.Clock.Advance(TimeSpan.FromMilliseconds(10));
            rig.Player.Update();
            if (rig.Player.TryGetFrame(out VideoFrame? frame))
            {
                frame.Dispose();
            }
        }

        for (int i = 0; i < 500; i++)
        {
            Step();
        }

        // At most 85 of the feed's 100 seconds.
        long allocated = Allocations.Fewest(
            () =>
            {
                for (int i = 0; i < 2000; i++)
                {
                    Step();
                }
            },
            runs: 4);
        Assert.True(rig.Player.CurrentTime > TimeSpan.FromSeconds(20));

        // The stand-in decoder is the test pattern, which pools its frames.
        Assert.Equal(0, allocated);
    }

    [Theory]
    [InlineData("av.webm")]
    [InlineData("av.mp4")]
    public void SteadyFilePlaybackAllocatesNothingOfOurs(string name)
    {
        // A collection on another thread can spoil one measurement; an allocation of ours is there every time.
        long allocated = AllocatedByFilePlayback(name);
        for (int again = 0; again < 2 && allocated != 0; again++)
        {
            allocated = AllocatedByFilePlayback(name);
        }

        Assert.Equal(0, allocated);
    }

    private static long AllocatedByFilePlayback(string name)
    {
        using var rig = new Rig(recordEvents: false);
        rig.Player.Loop = false;
        rig.Player.Open(Path.Combine(AppContext.BaseDirectory, "Playback", "Data", name));
        rig.Player.Update();
        rig.Player.Play();
        void Step()
        {
            rig.Player.AudioOutput!.Advance(480);
            rig.Clock.Advance(TimeSpan.FromMilliseconds(10));
            rig.Player.Update();
            if (rig.Player.TryGetFrame(out VideoFrame? frame))
            {
                frame.Dispose();
            }
        }

        for (int i = 0; i < 80; i++)
        {
            Step();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 80; i++)
        {
            Step();
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"{name}: {allocated} B over 80 steps");
        return allocated;
    }
}
