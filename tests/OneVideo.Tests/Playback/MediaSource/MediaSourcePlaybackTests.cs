using RecursiveAI.OneVideo.Playback;
using static RecursiveAI.OneVideo.Tests.Playback.Media.SourceRig;
using Event = RecursiveAI.OneVideo.Playback.MediaPlayerEvent;

namespace RecursiveAI.OneVideo.Tests.Playback.Media;

public sealed class MediaSourcePlaybackTests
{
    private static IEnumerable<int> Numbers(int from, int to) => Enumerable.Range(from, to - from);

    [Fact]
    public void LoadsWhenEveryBufferHasItsInitializationSegmentAndPlaysEveryFrame()
    {
        using var rig = new SourceRig(recordSeconds: 10);
        var events = new List<MediaSourceEvent>();
        rig.Source.Event += events.Add;
        rig.Player.Update();
        Assert.Equal(MediaSourceReadyState.Open, rig.Source.ReadyState);
        SourceBuffer video = rig.Source.AddSourceBuffer(VideoType);
        SourceBuffer audio = rig.Source.AddSourceBuffer(AudioType);
        rig.Append(video, TestStream.Init(video: (64, 48), seconds: 3));
        Assert.Equal(MediaReadyState.HaveNothing, rig.Player.ReadyState);
        rig.Append(audio, TestStream.Init(audio: "opus"));
        Assert.Equal(MediaReadyState.HaveMetadata, rig.Player.ReadyState);
        Assert.Equal(TimeSpan.FromSeconds(3), rig.Player.Duration);
        Assert.Equal(64, rig.Player.VideoWidth);
        Assert.Single(video.VideoTracks);
        Assert.Single(audio.AudioTracks);
        Assert.Equal([video, audio], rig.Source.ActiveSourceBuffers);

        rig.Player.Play();
        var random = new Random(1);
        rig.AppendInPieces(video, TestStream.Video(0, 90), random);
        rig.AppendInPieces(audio, TestStream.Audio(0, 150), random);
        rig.Source.EndOfStream();
        Assert.Equal(MediaSourceReadyState.Ended, rig.Source.ReadyState);
        Assert.Equal([(0, 3)], Seconds(rig.Player.Buffered));

        Assert.Equal(Numbers(0, 90), rig.Watch(3500));
        Assert.True(rig.Player.Ended);
        Assert.Contains(Event.Playing, rig.Events);
        Assert.Equal([MediaSourceEvent.SourceEnded], events);
        float[] heard = rig.Recording();
        int start = Array.FindIndex(heard, s => s != 0);
        for (int i = start; i < start + 140_000; i += 997)
        {
            Assert.Equal((i - start + 1) / 48_000.0, heard[i] * 100, 0.002);
        }

        rig.Player.Close();
        rig.Player.Update();
        Assert.Equal(MediaSourceReadyState.Closed, rig.Source.ReadyState);
        Assert.Empty(rig.Source.SourceBuffers);
        Assert.True(double.IsNaN(rig.Source.Duration));
        Assert.Equal(MediaSourceEvent.SourceClose, events[^1]);
    }

    [Fact]
    public void PlayBeforeTheMetadataStartsTheSound()
    {
        using var rig = new SourceRig(recordSeconds: 5);
        rig.Player.Play();
        rig.AddBoth(TestStream.Video(0, 60), TestStream.Audio(0, 100));
        rig.Source.EndOfStream();
        rig.Run(2500);
        Assert.True(rig.Player.Ended);
        Assert.InRange(rig.Recording().Count(s => s != 0), 90_000, 96_100);
    }

    [Fact]
    public void WaitsAtTheEndOfTheDataAndAtAGapAndCarriesOnWhenItArrives()
    {
        using var rig = new SourceRig(recordSeconds: 20);
        (SourceBuffer video, SourceBuffer audio) = rig.AddBoth(TestStream.Video(0, 60), TestStream.Audio(0, 100));
        rig.Player.Play();
        List<int> seen = rig.Watch(3000);
        Assert.Equal(Numbers(0, seen.Count), seen);
        Assert.InRange(seen.Count, 56, 60);
        Assert.False(rig.Player.Ended);
        Assert.Equal(MediaReadyState.HaveCurrentData, rig.Player.ReadyState);
        Assert.InRange(rig.Player.CurrentTime.TotalSeconds, 1.8, 2.001);
        Assert.Equal(Event.Waiting, rig.Events.Last(e => e is Event.Waiting or Event.Playing));

        // A segment past a gap does not let playback jump it.
        rig.Append(video, TestStream.Video(120, 150));
        rig.Append(audio, TestStream.Audio(200, 250));
        Assert.Equal([(0, 2), (4, 5)], Seconds(rig.Player.Buffered));
        rig.Run(500);
        Assert.InRange(rig.Player.CurrentTime.TotalSeconds, 1.8, 2.001);

        rig.Append(video, TestStream.Video(60, 120));
        rig.Append(audio, TestStream.Audio(100, 200));
        Assert.Equal([(0, 5)], Seconds(rig.Player.Buffered));
        List<int> rest = rig.Watch(4000);
        Assert.Equal(Numbers(rest[0], 147), rest.Take(147 - rest[0]));
        Assert.InRange(rest[0], seen[^1], seen[^1] + 1);

        // The sound went quiet while waiting and resumed where it had stopped, nothing lost or repeated.
        float[] heard = [.. rig.Recording().Where(s => s != 0)];
        for (int i = 1; i < heard.Length; i++)
        {
            Assert.InRange((heard[i] - heard[i - 1]) * 100, 0.000015, 0.000027);
        }

        Assert.InRange(heard[^1] * 100, 4.8, 5.001);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SwitchesQualityAtASegmentBoundary(bool newSize)
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.AddVideo(segments: TestStream.Video(0, 60));
        rig.Append(video, TestStream.Init(video: newSize ? (128, 96) : (64, 48)), TestStream.Video(60, 120));
        rig.Source.EndOfStream();
        rig.Player.Play();
        var widths = new List<int>();
        var seen = new List<int>();
        rig.Run(4200, () =>
        {
            seen.Add(rig.Frame());
            widths.Add(rig.Player.VideoWidth);
        });
        Assert.Equal(Numbers(0, 120), seen.Distinct());
        Assert.Equal(newSize ? [64, 128] : [64], widths.Distinct());
        Assert.Equal(newSize ? 2 : 1, rig.Decoder.Created);
        Assert.Equal(newSize ? 1 : 0, rig.Events.Count(e => e == Event.Resize) - 1);
        Assert.DoesNotContain(Event.Waiting, rig.Events.SkipWhile(e => e != Event.Playing).TakeWhile(e => e != Event.Ended));
    }

    [Theory]
    [InlineData(2.0)]
    [InlineData(1.0)]
    [InlineData(0.0)]
    public void AnOverlappingAppendReplacesWhatIsAheadWhilePlaying(double from)
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.AddVideo(segments: TestStream.Video(0, 150));
        rig.Player.Play();
        var seen = new List<int>(rig.Watch(1200));

        // The better quality numbers its frames from 1000 higher.
        int first = (int)(from * 30);
        rig.Append(video, TestStream.Init(video: (128, 96)), TestStream.Video(first, 150, numberOffset: 1000));
        rig.Source.EndOfStream();
        Assert.Equal([(0, 5)], Seconds(video.Buffered));
        seen.AddRange(rig.Watch(5000));
        List<int> times = [.. seen.Select(n => n % 1000).Distinct()];
        Assert.Equal(Numbers(0, 150), times);
        Assert.Equal(1149, seen[^1]);
        Assert.Equal(seen.Select(n => n % 1000).Order(), seen.Select(n => n % 1000));
        if (from == 2.0)
        {
            Assert.Equal(1060, seen.First(n => n >= 1000));
        }
    }

    [Fact]
    public void RemovingWhatIsPlayingStallsUntilItIsAppendedAgain()
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.AddVideo(segments: TestStream.Video(0, 150));
        rig.Player.Play();
        rig.Run(1500);
        var events = new List<SourceBufferEvent>();
        video.Event += events.Add;
        video.Remove(1, 3);
        Assert.True(video.Updating);
        rig.Settle(video);
        Assert.Equal([SourceBufferEvent.UpdateStart, SourceBufferEvent.Update, SourceBufferEvent.UpdateEnd], events);
        Assert.Equal([(0, 1), (3, 5)], Seconds(video.Buffered));
        Assert.Equal(MediaReadyState.HaveMetadata, rig.Player.ReadyState);
        double at = rig.Player.CurrentTime.TotalSeconds;
        rig.Run(1000);
        Assert.Equal(at, rig.Player.CurrentTime.TotalSeconds);

        rig.Append(video, TestStream.Video(30, 90, numberOffset: 1000));
        rig.Source.EndOfStream();
        List<int> seen = rig.Watch(5000);
        Assert.Equal(1000 + (int)(at * 30), seen.First(n => n >= 1000));
        Assert.Equal(149, seen[^1]);
        Assert.True(rig.Player.Ended);
    }

    [Fact]
    public void SeeksWithinAndBeyondTheBufferedData()
    {
        using var rig = new SourceRig();
        (SourceBuffer video, SourceBuffer audio) = rig.AddBoth(TestStream.Video(0, 90), TestStream.Audio(0, 150));
        rig.Source.Duration = 60;
        rig.Seek(2.5);
        Assert.Equal(75, rig.Frame());
        Assert.False(rig.Player.Seeking);

        rig.Events.Clear();
        rig.Seek(20.5);
        Assert.True(rig.Player.Seeking);
        Assert.Equal(MediaReadyState.HaveMetadata, rig.Player.ReadyState);
        rig.Run(200);
        Assert.True(rig.Player.Seeking);
        Assert.Equal(75, rig.Frame());

        rig.Append(video, TestStream.Video(600, 660));
        Assert.True(rig.Player.Seeking);
        rig.Append(audio, TestStream.Audio(1000, 1100));
        Assert.False(rig.Player.Seeking);
        Assert.Equal(615, rig.Frame());
        Assert.Contains(Event.Seeked, rig.Events);
        rig.Player.Play();
        Assert.Equal(Numbers(615, 640), rig.Watch(1000).Take(25));

        rig.Seek(0.5);
        Assert.Equal(15, rig.Frame());
    }

    [Fact]
    public void ASeekSetBeforeTheMetadataAppliesWhenItArrives()
    {
        using var rig = new SourceRig(audio: false);
        rig.Player.CurrentTime = TimeSpan.FromSeconds(1000);
        SourceBuffer video = rig.AddVideo(segments: TestStream.Video(30000, 30060));
        Assert.False(rig.Player.Seeking);
        Assert.Equal(30000, rig.Frame());
    }

    [Fact]
    public void EndOfStreamTrimsTheDurationAndMoreDataReopens()
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.AddVideo(segments: TestStream.Video(0, 30));
        rig.Source.Duration = 10;
        rig.Player.Update();
        rig.Source.EndOfStream();
        rig.Player.Update();
        Assert.Equal(1, rig.Source.Duration);
        Assert.Equal(TimeSpan.FromSeconds(1), rig.Player.Duration);
        rig.Player.Play();
        Assert.Equal(Numbers(0, 30), rig.Watch(1500));
        Assert.True(rig.Player.Ended);

        rig.Append(video, TestStream.Video(30, 60));
        Assert.Equal(MediaSourceReadyState.Open, rig.Source.ReadyState);
        Assert.Equal(2, rig.Source.Duration);
        Assert.False(rig.Player.Ended);
        rig.Player.Play();
        rig.Source.EndOfStream();
        Assert.Equal(59, rig.Watch(1500)[^1]);
        Assert.True(rig.Player.Ended);
    }

    [Theory]
    [InlineData(EndOfStreamError.Network, MediaErrorCode.Network)]
    [InlineData(EndOfStreamError.Decode, MediaErrorCode.Decode)]
    public void EndOfStreamWithAnErrorFailsThePlayer(EndOfStreamError error, MediaErrorCode code)
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.AddVideo(segments: TestStream.Video(0, 30));
        rig.Source.EndOfStream(error);
        rig.Player.Update();
        Assert.Equal(code, rig.Player.Error!.Code);
        Assert.Contains(Event.Error, rig.Events);
        Assert.Throws<MediaSourceException>(() => video.AppendBuffer([1]));
    }

    [Fact]
    public void WorkerThreadsPlayTheSameSource()
    {
        var decoders = new VideoDecoderRegistry();
        decoders.Register(new SequenceDecoderFactory());
        using var player = new MediaPlayer(new MediaPlayerOptions { Decoders = decoders, Audio = false, Clock = TimeProvider.System });
        using var source = new MediaSource(new MediaSourceOptions { Types = new MediaTypeSupport(decoders), Parser = static (_, _) => new TestSegmentStream() });
        player.Open(source);
        player.Update();
        SourceBuffer video = source.AddSourceBuffer(VideoType);
        byte[][] pieces = [TestStream.Init(video: (64, 48)), .. Enumerable.Range(0, 20).Select(i => TestStream.Video(i * 15, (i + 1) * 15, group: 15))];
        int next = 0;
        player.PlaybackRate = 8;
        player.Play();
        var random = new Random(3);
        int last = 0;
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (!player.Ended && deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (!video.Updating && next < pieces.Length)
            {
                video.AppendBuffer(pieces[next++]);
            }
            else if (!video.Updating && source.ReadyState == MediaSourceReadyState.Open && next == pieces.Length)
            {
                source.EndOfStream();
            }

            if (player.ReadyState >= MediaReadyState.HaveMetadata && random.Next(400) == 0)
            {
                player.Seek(TimeSpan.FromSeconds(random.NextDouble() * player.Duration!.Value.TotalSeconds));
                last = 0;
            }

            player.Update();
            if (!player.Seeking && player.TryGetFrame(out VideoFrame? frame))
            {
                using (frame)
                {
                    int number = (int)TestPatternDecoderFactory.ReadFrameNumber(frame);
                    Assert.True(number >= last, $"{number} after {last}");
                    last = number;
                }
            }

            Thread.Sleep(1);
        }

        Assert.Null(player.Error);
        Assert.True(player.Ended);
    }
}
