using OneAudio.Devices;
using RecursiveAI.OneVideo.Playback;
using Event = RecursiveAI.OneVideo.Playback.MediaPlayerEvent;

namespace RecursiveAI.OneVideo.Tests.Playback;

public class MediaPlayerTests
{
    [Fact]
    public void ManualClockGivesTheExactFrameAtATime()
    {
        for (int round = 0; round < 2; round++)
        {
            using var rig = new Rig(audio: false);
            rig.Open(new FakeVideoFeed(600), seconds: 20);
            Assert.Equal([Event.LoadStart, Event.DurationChange, Event.Resize, Event.LoadedMetadata, Event.Progress, Event.Suspend, Event.LoadedData, Event.CanPlay, Event.CanPlayThrough], rig.Events);
            Assert.Equal(0, rig.Frame());
            rig.Seek(12.5);
            Assert.False(rig.Player.Seeking);
            Assert.Equal(375, rig.Frame());
            Assert.Equal(TimeSpan.FromSeconds(12.5), rig.Player.CurrentTime);
            rig.Seek(12.5333);
            Assert.Equal(375, rig.Frame());
            rig.Seek(12.5334);
            Assert.Equal(376, rig.Frame());
        }
    }

    [Fact]
    public void PlaysAtTheClockRateAndPauses()
    {
        using var rig = new Rig(audio: false);
        rig.Open(new FakeVideoFeed(600), seconds: 20);
        rig.Events.Clear();
        rig.Player.Play();
        rig.Run(1000);
        Assert.Equal(30, rig.Frame());
        Assert.Equal([Event.Play, Event.Playing], rig.Events.Take(2));
        Assert.InRange(rig.Events.Count(e => e == Event.TimeUpdate), 3, 5);

        rig.Player.Pause();
        rig.Run(1000);
        Assert.Equal(TimeSpan.FromSeconds(1), rig.Player.CurrentTime);

        rig.Player.PlaybackRate = 2;
        rig.Player.Play();
        rig.Run(1000);
        Assert.Equal(90, rig.Frame());
        rig.Player.PlaybackRate = 0.5;
        rig.Run(1000);
        Assert.Equal(105, rig.Frame());
        rig.Player.PlaybackRate = 0;
        rig.Run(1000);
        Assert.Equal(105, rig.Frame());
        Assert.False(rig.Player.Paused);
        Assert.Throws<NotSupportedException>(() => rig.Player.PlaybackRate = -1);
    }

    [Fact]
    public void SeeksBothWaysAndRepeatedly()
    {
        using var rig = new Rig(audio: false);
        rig.Open(new FakeVideoFeed(600), seconds: 20);
        rig.Player.Play();
        foreach (double at in new[] { 10.0, 2.0, 19.0, 0.0, 7.51 })
        {
            rig.Seek(at);
            Assert.Equal((int)(at * 30), rig.Frame());
        }

        rig.Events.Clear();
        for (int i = 0; i < 100; i++)
        {
            rig.Player.Seek(TimeSpan.FromSeconds(i % 17));
        }

        rig.Player.Seek(TimeSpan.FromSeconds(3.2));
        rig.Player.Update();
        Assert.Equal(96, rig.Frame());
        Assert.Equal(101, rig.Events.Count(e => e == Event.Seeking));
        Assert.Equal(1, rig.Events.Count(e => e == Event.Seeked));
        rig.Run(500);
        Assert.Equal(111, rig.Frame());

        rig.Player.Pause();
        rig.Seek(5.9, SeekPrecision.Keyframe);
        Assert.Equal(150, rig.Frame());
        Assert.Equal(TimeSpan.FromSeconds(5), rig.Player.CurrentTime);
        rig.Seek(-4);
        Assert.Equal(0, rig.Frame());
        rig.Seek(400);
        Assert.Equal(599, rig.Frame());
        Assert.True(rig.Player.Ended);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EndsThenPlaysAgainOrLoops(bool audio)
    {
        using var rig = new Rig(audio);
        rig.Open(new FakeVideoFeed(30), audio ? new FakeAudioFeed(48_000, 1) : null, seconds: 1);
        rig.Player.Play();
        rig.Run(1500);
        Assert.True(rig.Player.Ended);
        Assert.True(rig.Player.Paused);
        Assert.Equal(TimeSpan.FromSeconds(1), rig.Player.CurrentTime);
        Assert.Equal(29, rig.Frame());
        Assert.Equal([Event.TimeUpdate, Event.Pause, Event.Ended], rig.Events.TakeLast(3));

        rig.Player.Loop = true;
        rig.Events.Clear();
        rig.Player.Play();
        var seen = new List<int>();
        rig.Run(2500, () => seen.Add(rig.Frame()));
        Assert.False(rig.Player.Ended);
        Assert.DoesNotContain(Event.Ended, rig.Events);
        Assert.True(rig.Events.Count(e => e == Event.Seeked) >= 2);
        Assert.True(seen.Zip(seen.Skip(1)).Count(p => p.Second < p.First) >= 2);
    }

    [Fact]
    public void AnEndShorterOrLongerThanStatedChangesTheDuration()
    {
        using var rig = new Rig(audio: false);
        rig.Open(new FakeVideoFeed(45), seconds: 1);
        rig.Player.Play();
        rig.Run(2000);

        // The stated duration holds the position until decoding finds more.
        Assert.True(rig.Player.Ended);
        Assert.Equal(TimeSpan.FromSeconds(1.5), rig.Player.Duration);
    }

    [Fact]
    public void LateFramesAreDropped()
    {
        using var rig = new Rig(audio: false);
        rig.Open(new FakeVideoFeed(600), seconds: 20);
        rig.Player.Play();
        rig.Run(100);
        Assert.Equal(3, rig.Frame());
        long before = rig.Player.Quality.Dropped;
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        rig.Player.Update();
        Assert.Equal(63, rig.Frame());
        Assert.Equal(59, rig.Player.Quality.Dropped - before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStalledSourceWaitsAndRecovers(bool audio)
    {
        using var rig = new Rig(audio);
        var video = new FakeVideoFeed(600) { Available = 30 };
        var sound = new FakeAudioFeed(48_000, 20) { AvailableMilliseconds = 1100 };
        rig.Open(video, audio ? sound : null, seconds: 20);
        rig.Player.Play();
        rig.Events.Clear();
        rig.Run(5000);
        Assert.InRange(rig.Player.CurrentTime.TotalSeconds, 0.9, 1.11);
        Assert.True(rig.Player.ReadyState < MediaReadyState.HaveFutureData);
        Assert.False(rig.Player.Paused);
        Assert.Equal(1, rig.Events.Count(e => e == Event.Waiting));
        Assert.Equal(1, rig.Events.Count(e => e == Event.Stalled));

        video.Available = 600;
        sound.AvailableMilliseconds = int.MaxValue;
        rig.Run(1000);
        Assert.Contains(Event.Playing, rig.Events);
        Assert.InRange(rig.Player.CurrentTime.TotalSeconds, 1.8, 2.11);
        Assert.InRange(rig.Frame() / 30.0 - rig.Player.CurrentTime.TotalSeconds, -0.04, 0);
    }

    [Theory]
    [InlineData(48_000, 2, 0)]
    [InlineData(48_000, 2, 960)]
    [InlineData(44_100, 1, 960)]
    [InlineData(22_050, 6, 480)]
    public void PictureStaysWithTheSoundThroughPauseAndSeek(int rate, int channels, int lag)
    {
        using var rig = new Rig(lagFrames: lag, recordSeconds: 30);
        rig.Open(new FakeVideoFeed(600), new FakeAudioFeed(rate, 20, channels), seconds: 20);
        float[] recording = new float[48_000 * 30 * 2];
        int checks = 0;
        double worst = 0;
        void Check()
        {
            long played = rig.Player.AudioOutput!.Counters.FramesPlayed;
            if (played == 0)
            {
                return;
            }

            rig.Backend.CopyRecording(recording);
            float sample = recording[(played - 1) * 2];
            if (sample == 0)
            {
                return; // silence: paused, seeking, or the very start
            }

            Assert.True(rig.Player.TryGetFrame(out VideoFrame? frame));
            using (frame)
            {
                // Multichannel sources are folded down with a gain; the fake puts the same value everywhere.
                double heard = sample * 100 / (channels == 6 ? 2.41421356 : 1);
                double offset = heard - frame.Timestamp.TotalSeconds;
                worst = Math.Max(worst, Math.Abs(offset));
                checks++;
            }
        }

        rig.Player.Play();
        rig.Run(3000, Check);
        rig.Player.Pause();
        TimeSpan held = rig.Player.CurrentTime;
        rig.Run(500, Check);
        Assert.Equal(held, rig.Player.CurrentTime);
        rig.Player.Play();
        rig.Run(1000, Check);
        rig.Seek(10);
        rig.Run(40); // what the device had queued before the seek still plays
        rig.Run(2000, Check);
        Assert.InRange(rig.Player.CurrentTime.TotalSeconds, 11.9, 12.05);
        rig.Seek(1);
        rig.Run(40);
        rig.Run(1000, Check);

        Assert.True(checks > 500, $"only {checks} checks");
        Assert.True(worst <= 0.040, $"worst offset {worst * 1000:F1} ms");
    }

    [Theory]
    [InlineData(1440)]
    [InlineData(7200)]
    public void TheFrameOfASeekWaitsForTheSoundFromBeforeToPlayOut(int lag)
    {
        using var rig = new Rig(lagFrames: lag, recordSeconds: 10);
        rig.Backend.CanDiscard = false;
        rig.Open(new FakeVideoFeed(600), new FakeAudioFeed(48_000, 20), seconds: 20);
        rig.Player.Play();
        rig.Run(1000);
        float[] recording = new float[48_000 * 10 * 2];
        float Sounding() // what the device plays next
        {
            rig.Backend.CopyRecording(recording);
            return recording[rig.Player.AudioOutput!.Counters.FramesPlayed * 2] * 100;
        }

        rig.Events.Clear();
        rig.Seek(10);
        int waited = 0;
        for (; rig.Frame() < 300 && waited < 1000; waited += 10)
        {
            Assert.DoesNotContain(Event.Seeked, rig.Events);
            rig.Run(10);
        }

        // Silence, or the sound of the new place: never that of the old one.
        float sounding = Sounding();
        Assert.True(sounding == 0 || sounding >= 10, $"the new frame came up against the sound at {sounding:F3} s");
        Assert.InRange(waited, 10, (lag / 48) + 40);
        rig.Player.Update();
        Assert.Contains(Event.Seeked, rig.Events);
    }

    [Fact]
    public void APausedSeekDoesNotWaitOnceTheSoundHasPlayedOut()
    {
        using var rig = new Rig(lagFrames: 7200);
        rig.Open(new FakeVideoFeed(600), new FakeAudioFeed(48_000, 20), seconds: 20);
        rig.Player.Play();
        rig.Run(1000);
        rig.Player.Pause();
        rig.Run(200);
        rig.Seek(10);
        Assert.False(rig.Player.Seeking);
        Assert.Equal(300, rig.Frame());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASeekThrowsAwayTheQueuedSoundAndShowsItsFrameAtOnce(bool playing)
    {
        using var rig = new Rig(lagFrames: 7200);
        rig.Open(new FakeVideoFeed(600), new FakeAudioFeed(48_000, 20), seconds: 20);
        rig.Player.Play();
        rig.Run(1000);
        if (!playing)
        {
            rig.Player.Pause();
        }

        rig.Events.Clear();
        rig.Seek(10);
        var device = rig.Player.AudioOutput!.Counters;
        Assert.True(device.DiscardedFrames >= 7200);
        Assert.Equal(device.FramesWritten, device.FramesPlayed); // nothing from before is left to be heard
        Assert.False(rig.Player.Seeking);
        Assert.Contains(Event.Seeked, rig.Events);
        Assert.Equal(300, rig.Frame());
    }

    [Fact]
    public void ASeekDoesNotWaitForEverOnADeviceThatStopsPlaying()
    {
        using var rig = new Rig(lagFrames: 4800);
        rig.Backend.CanDiscard = false;
        rig.Open(new FakeVideoFeed(600), new FakeAudioFeed(48_000, 20), seconds: 20);
        rig.Player.Play();
        rig.Run(1000);
        rig.Seek(10);
        Assert.True(rig.Player.Seeking);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(200));
        rig.Player.Update();
        rig.Player.Update();
        Assert.False(rig.Player.Seeking);
        Assert.Equal(300, rig.Frame());
    }

    [Fact]
    public void RateChangeKeepsThePictureWithTheSound()
    {
        using var rig = new Rig();
        rig.Open(new FakeVideoFeed(900), new FakeAudioFeed(48_000, 30), seconds: 30);
        rig.Player.Play();
        rig.Run(1000);
        foreach (double speed in new[] { 2.0, 0.5, 8.0, 1.0 })
        {
            double from = rig.Player.CurrentTime.TotalSeconds;
            rig.Player.PlaybackRate = speed;
            rig.Run(1000);
            double moved = rig.Player.CurrentTime.TotalSeconds - from;
            Assert.InRange(moved, speed * 0.93, speed * 1.02);
            Assert.InRange(rig.Player.CurrentTime.TotalSeconds - (rig.Frame() / 30.0), 0, 0.04);
        }
    }

    [Fact]
    public void DamagedPacketsAreSkippedAndHopelessDamageEndsInAnError()
    {
        using (var rig = new Rig(audio: false))
        {
            rig.Open(new FakeVideoFeed(90) { Damaged = n => n is 40 or 41 }, seconds: 3);
            rig.Player.Play();
            rig.Run(4000);
            Assert.Null(rig.Player.Error);
            Assert.True(rig.Player.Ended);
            Assert.Equal(2, rig.Player.Quality.Corrupt);
            rig.Seek(40 / 30.0);
            Assert.Equal(39, rig.Frame());
        }

        using (var rig = new Rig(audio: false))
        {
            rig.Open(new FakeVideoFeed(90) { Damaged = n => n >= 30 }, seconds: 3);
            rig.Player.Play();
            rig.Run(4000);
            Assert.Equal(MediaErrorCode.Decode, rig.Player.Error!.Code);
            Assert.Contains(Event.Error, rig.Events);
        }

        // No keyframe anywhere: a keyframe seek still completes.
        using (var rig = new Rig())
        {
            rig.Player.Open(new FakeVideoFeed(30, keyInterval: int.MaxValue) { Available = 0 }, new FakeAudioFeed(48_000, 1), TimeSpan.FromSeconds(1));
            rig.Player.Update();
            rig.Seek(0.5, SeekPrecision.Keyframe);
            Assert.True(rig.Player.Seeking);
        }
    }

    [Fact]
    public void LoadAndLoopEventsFollowHtml()
    {
        using var rig = new Rig(audio: false);
        rig.Open(new FakeVideoFeed(30), seconds: 1);
        rig.Player.PlaybackRate = 2;
        rig.Seek(0.5);
        rig.Events.Clear();

        // A looping element seeks back from its end even while paused.
        rig.Player.Loop = true;
        rig.Seek(1);
        rig.Player.Update();
        Assert.Equal(0, rig.Frame());
        Assert.DoesNotContain(Event.Ended, rig.Events);

        rig.Seek(0.5);
        rig.Events.Clear();
        rig.Player.Close();
        rig.Player.Update();
        Assert.Equal([Event.Abort, Event.Emptied, Event.TimeUpdate, Event.RateChange], rig.Events);
        Assert.Equal(1, rig.Player.PlaybackRate);
    }

    [Fact]
    public void AudioOnlyPlaysToItsEnd()
    {
        using var rig = new Rig();
        rig.Open(null, new FakeAudioFeed(44_100, 1.5), seconds: 1.5);
        rig.Player.Play();
        rig.Run(2000);
        Assert.True(rig.Player.Ended);
        Assert.False(rig.Player.TryGetFrame(out _));
        Assert.Equal(1.5, rig.Player.CurrentTime.TotalSeconds, 0.001);
    }

    [Fact]
    public void PlaysOnTheClockWithoutADevice()
    {
        var backend = new ManualBackend();
        backend.FailOpens(int.MaxValue);
        using var rig = new Rig(backend: backend);
        rig.Open(new FakeVideoFeed(60), new FakeAudioFeed(48_000, 2), seconds: 2);
        rig.Player.Play();
        for (int i = 0; i < 100; i++)
        {
            rig.Clock.Advance(TimeSpan.FromMilliseconds(10));
            rig.Player.Update();
        }

        Assert.Equal(30, rig.Frame());
        rig.Clock.Advance(TimeSpan.FromSeconds(2));
        rig.Player.Update();
        Assert.True(rig.Player.Ended);
    }

    [Fact]
    public void SurvivesLosingTheDeviceAndGettingItBack()
    {
        using var rig = new Rig();
        rig.Open(new FakeVideoFeed(600), new FakeAudioFeed(48_000, 20), seconds: 20);
        rig.Player.Play();
        rig.Run(1000);
        rig.Backend.FailOpens(int.MaxValue);
        rig.Backend.SimulateLoss();
        rig.Run(1000);
        Assert.Equal(DeviceState.NoDevice, rig.Player.AudioOutput!.State);
        Assert.InRange(rig.Player.CurrentTime.TotalSeconds, 1.9, 2.05);
        rig.Backend.FailOpens(0);
        Thread.Sleep(600); // the engine retries a missing device twice a second of real time
        rig.Run(1000);
        Assert.Equal(DeviceState.Running, rig.Player.AudioOutput.State);
        Assert.InRange(rig.Player.CurrentTime.TotalSeconds, 2.85, 3.1);
        Assert.InRange(rig.Player.CurrentTime.TotalSeconds - (rig.Frame() / 30.0), 0, 0.04);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LostDevicesDoNotSetTheClockBack(bool gap)
    {
        const int Lag = 960;
        using var rig = new Rig(lagFrames: Lag);
        float last = 0;
        rig.Backend.Sink = block => last = block[^1];
        rig.Open(new FakeVideoFeed(900), new FakeAudioFeed(48_000, 30), seconds: 30);
        rig.Player.Play();
        rig.Run(1000);
        for (int loss = 1; loss <= 3; loss++)
        {
            rig.Backend.FailOpens(gap ? int.MaxValue : 0);
            rig.Backend.SimulateLoss();
            if (gap)
            {
                rig.Run(100);
                rig.Backend.FailOpens(0);
            }

            var waiting = System.Diagnostics.Stopwatch.StartNew();
            while (rig.Player.AudioOutput!.Counters.Reopens < loss && waiting.Elapsed < TimeSpan.FromSeconds(10))
            {
                Thread.Sleep(10);
            }

            rig.Run(1000);

            // The feed's samples say what time they are from; the device plays them Lag frames after taking them.
            double heard = (last * 100.0) - (Lag / 48_000.0);
            Assert.InRange(rig.Player.CurrentTime.TotalSeconds - heard, -0.008, 0.008);
        }
    }

    [Fact]
    public void VolumeAndMuteScaleTheSound()
    {
        using var rig = new Rig(recordSeconds: 4);
        rig.Open(new FakeVideoFeed(300), new FakeAudioFeed(48_000, 10), seconds: 10);
        rig.Player.Seek(TimeSpan.FromSeconds(5));
        rig.Player.Volume = 0.5;
        rig.Player.Play();
        rig.Run(500);
        float[] recording = new float[48_000 * 4 * 2];
        rig.Backend.CopyRecording(recording);
        long played = rig.Player.AudioOutput!.Counters.FramesPlayed;
        Assert.InRange(recording[(played - 1) * 2], 0.027f, 0.028f);
        rig.Player.Muted = true;
        rig.Run(500);
        rig.Backend.CopyRecording(recording);
        Assert.Equal(0, recording[(rig.Player.AudioOutput.Counters.FramesPlayed - 1) * 2]);
        Assert.InRange(rig.Player.CurrentTime.TotalSeconds, 5.95, 6.01);
        Assert.Contains(Event.VolumeChange, rig.Events);
    }

    [Fact]
    public async Task DisposalAtAnyMomentWithWorkerThreadsDoesNotHang()
    {
        var decoders = new VideoDecoderRegistry();
        decoders.Register(new TestPatternDecoderFactory());
        var random = new Random(1);
        var done = Task.Run(() =>
        {
            for (int round = 0; round < 60; round++)
            {
                var video = new FakeVideoFeed(300) { Available = random.Next(0, 400) };
                var sound = new FakeAudioFeed(44_100, 10) { AvailableMilliseconds = random.Next(0, 12_000) };
                var player = new MediaPlayer(new MediaPlayerOptions { Decoders = decoders, AudioBackend = new ManualBackend() });
                player.Open(video, round % 3 == 0 ? null : sound, TimeSpan.FromSeconds(10));
                for (int op = random.Next(20); op > 0; op--)
                {
                    switch (random.Next(6))
                    {
                        case 0: player.Play(); break;
                        case 1: player.Pause(); break;
                        case 2: player.Seek(TimeSpan.FromSeconds(random.NextDouble() * 10), (SeekPrecision)random.Next(2)); break;
                        case 3: player.PlaybackRate = random.Next(1, 4) / 2.0; break;
                        case 4: Thread.Sleep(random.Next(3)); break;
                        default: player.AudioOutput?.Advance(480); break;
                    }

                    player.Update();
                    if (player.TryGetFrame(out VideoFrame? frame))
                    {
                        frame.Dispose();
                    }
                }

                Assert.Null(player.Error);
                player.Dispose();
                Assert.True(video.Disposed);
            }
        });
        await done.WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public void WorkerThreadsReachTheExactFrame()
    {
        var decoders = new VideoDecoderRegistry();
        decoders.Register(new TestPatternDecoderFactory());
        using var player = new MediaPlayer(new MediaPlayerOptions { Decoders = decoders, Audio = false });
        player.Open(new FakeVideoFeed(600), null, TimeSpan.FromSeconds(20));
        var random = new Random(2);
        for (int i = 0; i < 30; i++)
        {
            int target = random.Next(600);
            player.Seek(FakeVideoFeed.Time(target));
            Assert.True(SpinWait.SpinUntil(() => { player.Update(); return !player.Seeking; }, 5000));
            Assert.True(player.TryGetFrame(out VideoFrame? frame));
            using (frame)
            {
                Assert.Equal((uint)target, TestPatternDecoderFactory.ReadFrameNumber(frame));
            }
        }
    }
}
