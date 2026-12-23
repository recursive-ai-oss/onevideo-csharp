using RecursiveAI.OneVideo.Playback;
using RecursiveAI.OneVideo.Tests.Playback.Media;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>A change of speed keeps the pitch unless asked not to, and the clock is the media's either way.</summary>
public class PitchTests
{
    [Theory]
    [InlineData(0.5)]
    [InlineData(1.25)]
    [InlineData(2.0)]
    public void KeepsThePitchAndTheTime(double rate)
    {
        // A 440 Hz tone, louder from the second second on.
        using var rig = new Rig(recordSeconds: 12);
        rig.Player.Open(new FakeVideoFeed(120), new ToneFeed(4), TimeSpan.FromSeconds(4));
        rig.Player.Update();
        rig.Player.PlaybackRate = rate;
        _ = rig.Player.Play();
        rig.Run(1000);
        Assert.Equal(rate, rig.Player.CurrentTime.TotalSeconds, 0.04);
        Assert.InRange((rig.Frame() / 30.0) - rig.Player.CurrentTime.TotalSeconds, -0.07, 0.005);

        int end = (int)(4000 / rate);
        rig.Run(end - 1100);
        Assert.False(rig.Player.Ended);
        rig.Run(200);
        Assert.True(rig.Player.Ended, $"at {rig.Player.CurrentTime}");
        Assert.Equal(4, rig.Player.CurrentTime.TotalSeconds, 0.002);

        float[] left = Left(rig);
        int first = Array.FindIndex(left, s => s != 0);
        int louder = Array.FindIndex(left, s => Math.Abs(s) > 0.2f);
        // The stretcher places audio within half a window, up to about 40 ms around an attack.
        Assert.Equal(1 / rate, (louder - first) / 48_000.0, 0.05);
        Assert.Equal(4 / rate, (Array.FindLastIndex(left, s => s != 0) - first) / 48_000.0, 0.03);
        Assert.Equal(440, Pitch(left, first + 2400, (int)(3 / rate * 48_000)), 6.0);
    }

    [Fact]
    public void ChangesOfRateAndOfPreservesPitchWhilePlaying()
    {
        using var rig = new Rig(recordSeconds: 12);
        rig.Player.Open(new FakeVideoFeed(600), new ToneFeed(20), TimeSpan.FromSeconds(20));
        rig.Player.Update();
        Assert.True(rig.Player.PreservesPitch);
        _ = rig.Player.Play();
        double expected = 0;
        foreach ((double rate, bool preserve, double pitch) in ((double, bool, double)[])[(1, true, 440), (2, true, 440), (2, false, 880), (0.5, false, 220), (0.5, true, 440), (1, true, 440)])
        {
            rig.Player.PlaybackRate = rate;
            rig.Player.PreservesPitch = preserve;
            int before = Left(rig).Length;
            TimeSpan last = rig.Player.CurrentTime;
            rig.Run(1000, () =>
            {
                Assert.True(rig.Player.CurrentTime >= last);
                last = rig.Player.CurrentTime;
            });
            expected += rate;
            Assert.Equal(expected, rig.Player.CurrentTime.TotalSeconds, 0.15);
            Assert.Equal(pitch, Pitch(Left(rig), before + 9600, 33_600), pitch * 0.015);
        }
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(0.5)]
    public void SeeksAtAnotherRate(double rate)
    {
        using var rig = new Rig(recordSeconds: 8);
        rig.Player.Open(new FakeVideoFeed(600), new FakeAudioFeed(44_100, 20), TimeSpan.FromSeconds(20));
        rig.Player.Update();
        rig.Player.PlaybackRate = rate;
        rig.Seek(12);
        int before = Left(rig).Length;
        _ = rig.Player.Play();
        rig.Run(1000);
        Assert.Equal(12 + rate, rig.Player.CurrentTime.TotalSeconds, 0.04);

        // Every sample of this sound says when it belongs.
        float[] left = Left(rig);
        for (int at = before + 4800; at < left.Length; at += 480)
        {
            Assert.Equal(12 + (rate * (at - before) / 48_000.0), left[at] * 100.0, 0.05);
        }
    }

    [Fact]
    public void AtRateOneTheSoundIsUntouched()
    {
        using var rig = new Rig(recordSeconds: 4);
        rig.Player.Open(new FakeVideoFeed(60), new FakeAudioFeed(48_000, 2), TimeSpan.FromSeconds(2));
        rig.Player.Update();
        _ = rig.Player.Play();
        rig.Run(1000);
        float[] left = Left(rig);
        for (int i = 0; i < left.Length; i++)
        {
            Assert.Equal((float)(i / 48_000.0 / 100), left[i]);
        }
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(2.0)]
    [InlineData(4.0)]
    public void AMediaSourceWithLittleBufferedPlaysToTheEndOfIt(double rate)
    {
        using var rig = new Session();
        SourceBuffer buffer = rig.Source.AddSourceBuffer(Session.Aac);
        rig.Append(buffer, [.. Session.Data("aac-hi-init"), .. Session.Data("aac-hi-1")]);
        TimeSpan buffered = buffer.Buffered[^1].End;
        rig.Player.PlaybackRate = rate;
        _ = rig.Player.Play();
        rig.Run((int)(buffered.TotalMilliseconds / rate) + 300);

        // Nothing is held back: the position reaches the end of the data, and every bit of its sound has been played.
        Assert.Equal(buffered.TotalSeconds, rig.Player.CurrentTime.TotalSeconds, 0.003);
        Assert.Equal(buffered.TotalSeconds / rate, Played(rig.Backend) / 48_000.0, 0.03);

        rig.Append(buffer, Session.Data("aac-hi-2"));
        rig.Source.EndOfStream();
        TimeSpan end = buffer.Buffered[^1].End;
        rig.Run((int)((end - buffered).TotalMilliseconds / rate) + 300);
        Assert.True(rig.Player.Ended, $"at {rig.Player.CurrentTime} of {end}, {rig.Player.ReadyState}");
        Assert.Equal(end.TotalSeconds / rate, Played(rig.Backend) / 48_000.0, 0.06);
    }

    // How many frames of sound, silence aside, the device has played.
    private static int Played(OneAudio.Devices.ManualBackend backend)
    {
        var samples = new float[48_000 * 30 * 2];
        int frames = backend.CopyRecording(samples) / 2;
        int sounding = 0;
        for (int i = 0; i < frames; i++)
        {
            sounding += samples[i * 2] != 0 ? 1 : 0;
        }

        return sounding;
    }

    private static float[] Left(Rig rig)
    {
        var samples = new float[48_000 * 12 * 2];
        int frames = rig.Backend.CopyRecording(samples) / 2;
        var left = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            left[i] = samples[i * 2];
        }

        return left;
    }

    // Cycles a second, from the upward crossings of zero.
    private static double Pitch(float[] left, int from, int count)
    {
        int crossings = 0;
        for (int i = from + 1; i < from + count; i++)
        {
            crossings += left[i - 1] < 0 && left[i] >= 0 ? 1 : 0;
        }

        return crossings * 48_000.0 / count;
    }

    private sealed class ToneFeed(double seconds) : IAudioFeed
    {
        private long _next;

        public int SampleRate => 48_000;

        public int Channels => 2;

        public FeedStatus Read(Span<float> destination, out int frames)
        {
            frames = (int)Math.Clamp((long)(seconds * 48_000) - _next, 0, destination.Length / 2);
            for (int i = 0; i < frames; i++, _next++)
            {
                double level = _next < 48_000 ? 0.1 : 0.4;
                destination.Slice(i * 2, 2).Fill((float)(level * Math.Sin(2 * Math.PI * 440 * (_next + 0.5) / 48_000)));
            }

            return frames > 0 ? FeedStatus.Data : FeedStatus.Ended;
        }

        public void Seek(TimeSpan time) => _next = (long)Math.Round(time.TotalSeconds * 48_000);

        public void Dispose()
        {
        }
    }
}
