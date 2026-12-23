using RecursiveAI.OneVideo.Playback;
using RecursiveAI.OneVideo.Tests.Playback.Media;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>
/// Whole event sequences against the HTML and Media Source Extensions steps, with the state each handler reads. An entry is the
/// event name and the ready state, then p for paused, s for seeking and e for ended.
/// </summary>
public class MediaEventTests
{
    private readonly List<string> _log = [];

    private void Listen(MediaPlayer player) => player.Event += e =>
        _log.Add($"{e.ToString().ToLowerInvariant()} {(int)player.ReadyState}{(player.Paused ? "p" : "")}{(player.Seeking ? "s" : "")}{(player.Ended ? "e" : "")}");

    private Task Note(Task promise)
    {
        promise.ContinueWith(
            t => _log.Add(t.IsCanceled ? "promise aborted" : t.IsFaulted ? "promise not supported" : "promise resolved"),
            TaskContinuationOptions.ExecuteSynchronously);
        return promise;
    }

    // What happened since the last call, without the periodic timeupdate of steady playback.
    private void Expect(params string[] expected)
    {
        string[] actual = [.. _log.Where(e => e is not ("timeupdate 3" or "timeupdate 4"))];
        Assert.True(expected.SequenceEqual(actual), string.Join(" | ", actual));
        _log.Clear();
    }

    private Rig Player(int frames = 600, double? seconds = 20, bool open = true)
    {
        var rig = new Rig(audio: false, recordEvents: false);
        Listen(rig.Player);
        if (open)
        {
            rig.Open(new FakeVideoFeed(frames), seconds: seconds);
            _log.Clear();
        }

        return rig;
    }

    [Fact]
    public void Loading()
    {
        using Rig rig = Player(open: false);
        var states = new List<MediaNetworkState>();
        rig.Player.Event += _ => states.Add(rig.Player.NetworkState);
        Assert.Equal(MediaNetworkState.Empty, rig.Player.NetworkState);
        rig.Open(new FakeVideoFeed(600), seconds: 20);

        // Nothing has been decoded yet when loadedmetadata's handler runs.
        Expect("loadstart 1p", "durationchange 1p", "resize 1p", "loadedmetadata 1p", "progress 1p", "suspend 1p", "loadeddata 4p", "canplay 4p", "canplaythrough 4p");
        Assert.Equal(
            [MediaNetworkState.Loading, MediaNetworkState.Loading, MediaNetworkState.Loading, MediaNetworkState.Loading, MediaNetworkState.Loading, MediaNetworkState.Idle],
            states.Take(6));
    }

    [Fact]
    public void ALoadThatFails()
    {
        using Rig rig = Player(open: false);
        rig.Player.Open(new MemoryStream(new byte[100]));
        Task promise = Note(rig.Player.Play());
        rig.Player.Update();
        Expect("promise not supported", "loadstart 0p", "error 0p");
        Assert.True(promise.IsFaulted);
        Assert.Equal(MediaNetworkState.NoSource, rig.Player.NetworkState);

        rig.Player.Close();
        rig.Player.Update();
        Expect("emptied 0p");
    }

    [Fact]
    public void APlayWaitingWhenTheLoadFailsIsNotSupported()
    {
        using Rig rig = Player(open: false);
        Note(rig.Player.Play());
        rig.Player.Open(new MemoryStream(new byte[100]));
        rig.Player.Update();
        Expect("loadstart 0", "error 0", "promise not supported");
    }

    [Fact]
    public void PlayBeforeThereIsASource()
    {
        using Rig rig = Player(open: false);
        Task promise = Note(rig.Player.Play());
        rig.Player.Update();
        Expect("play 0", "waiting 0");
        Assert.False(promise.IsCompleted);

        rig.Open(new FakeVideoFeed(600), seconds: 20);
        Expect(
            "loadstart 1", "durationchange 1", "resize 1", "loadedmetadata 1", "progress 1", "suspend 1",
            "loadeddata 4", "canplay 4", "playing 4", "promise resolved", "canplaythrough 4");
    }

    [Fact]
    public void PlayingAndPausing()
    {
        using Rig rig = Player();
        Task first = Note(rig.Player.Play());
        Assert.False(first.IsCompleted);
        rig.Player.Update();
        Expect("play 4", "playing 4", "promise resolved");

        // Already playing: resolved without an event.
        Note(rig.Player.Play());
        rig.Player.Update();
        Expect("promise resolved");

        rig.Player.Pause();
        rig.Player.Update();
        Expect("timeupdate 4p", "pause 4p");

        // Paused again before the events went out: the first promise still resolves, as playing was queued first.
        Note(rig.Player.Play());
        rig.Player.Pause();
        rig.Player.Update();
        Expect("play 4p", "playing 4p", "promise resolved", "timeupdate 4p", "pause 4p");
    }

    [Fact]
    public void WaitingStallingAndRecovering()
    {
        using Rig rig = Player(open: false);
        var video = new FakeVideoFeed(600) { Available = 30 };
        rig.Open(video, seconds: 20);
        _log.Clear();
        Note(rig.Player.Play());
        rig.Run(5000);
        Expect("play 4", "playing 4", "promise resolved", "timeupdate 2", "waiting 2", "stalled 2");

        // A play() now is pending until there is data.
        Note(rig.Player.Play());
        video.Available = 600;
        rig.Run(100);
        Expect("canplay 4", "playing 4", "promise resolved", "canplaythrough 4");
    }

    [Fact]
    public void APauseWhileWaitingAbortsThePlay()
    {
        using Rig rig = Player(open: false);
        rig.Open(new FakeVideoFeed(600) { Available = 0 }, seconds: 20);
        _log.Clear();
        Note(rig.Player.Play());
        rig.Player.Update();
        rig.Player.Pause();
        rig.Player.Update();
        Expect("play 1", "waiting 1", "timeupdate 1p", "pause 1p", "promise aborted");
    }

    [Fact]
    public void SeekingWhilePaused()
    {
        using Rig rig = Player();
        rig.Seek(5);
        Expect("seeking 1ps", "timeupdate 4p", "seeked 4p", "canplay 4p", "canplaythrough 4p");
    }

    [Fact]
    public void SeekingWhilePlaying()
    {
        using Rig rig = Player();
        Note(rig.Player.Play());
        rig.Run(100);
        _log.Clear();
        rig.Seek(5);
        Assert.Equal(
            ["seeking 1s", "timeupdate 1s", "waiting 1s", "timeupdate 4", "seeked 4", "canplay 4", "playing 4", "canplaythrough 4"], _log);
    }

    [Fact]
    public void ASeekThatHasToWaitForData()
    {
        using Rig rig = Player(open: false);
        var video = new FakeVideoFeed(600) { Available = 90 };
        rig.Open(video, seconds: 20);
        _log.Clear();
        rig.Seek(10);
        rig.Run(200);
        Expect("seeking 1ps");

        // A second seek replaces the first: one seeked.
        rig.Seek(11);
        video.Available = 600;
        rig.Run(100);
        Expect("seeking 1ps", "timeupdate 4p", "seeked 4p", "canplay 4p", "canplaythrough 4p");
    }

    [Fact]
    public void RateAndVolume()
    {
        using Rig rig = Player();
        MediaPlayer player = rig.Player;
        player.PlaybackRate = 2;
        player.DefaultPlaybackRate = 1.5;
        player.DefaultPlaybackRate = 1.5;
        player.Volume = 0.5;
        player.Muted = true;
        player.Update();
        Expect("ratechange 4p", "ratechange 4p", "volumechange 4p", "volumechange 4p");

        // Loading gives the default rate back.
        player.Close();
        player.Update();
        Assert.Equal(1.5, player.PlaybackRate);
        Assert.Equal(["abort 0p", "emptied 0p", "ratechange 0p"], _log);
    }

    [Fact]
    public void ReachingTheEndAndStartingOver()
    {
        using Rig rig = Player(frames: 30, seconds: 1);
        Note(rig.Player.Play());
        rig.Run(1500);
        Expect("play 4", "playing 4", "promise resolved", "timeupdate 2pe", "pause 2pe", "ended 2pe");
        Assert.Equal(MediaReadyState.HaveCurrentData, rig.Player.ReadyState);

        Note(rig.Player.Play());
        rig.Player.Update();
        Expect("seeking 1s", "play 1s", "waiting 1s", "seeked 4", "canplay 4", "playing 4", "promise resolved", "canplaythrough 4");
    }

    [Fact]
    public void LoopingSwitchedOnAfterTheEnd()
    {
        using Rig rig = Player(frames: 30, seconds: 1);
        rig.Player.Play();
        rig.Run(1500);
        Assert.True(rig.Player.Ended);
        rig.Player.Loop = true;
        Assert.False(rig.Player.Ended);
        rig.Player.Loop = false;
        Assert.True(rig.Player.Ended);
        rig.Player.Loop = true;
        rig.Player.Play();
        rig.Run(200);
        Assert.InRange(rig.Player.CurrentTime.TotalSeconds, 0.1, 0.3);
    }

    [Fact]
    public void SeekingToTheEnd()
    {
        using Rig rig = Player(frames: 30, seconds: 1);
        rig.Seek(1);
        rig.Player.Update();
        Expect("seeking 1ps", "timeupdate 2pe", "seeked 2pe", "timeupdate 2pe", "ended 2pe");
    }

    [Fact]
    public void Looping()
    {
        using Rig rig = Player(frames: 30, seconds: 1);
        rig.Player.Loop = true;
        Note(rig.Player.Play());
        rig.Run(1200);
        Assert.Equal(
            ["seeking 1s", "timeupdate 1s", "waiting 1s", "timeupdate 4", "seeked 4", "canplay 4", "playing 4", "canplaythrough 4"],
            _log.SkipWhile(e => e != "seeking 1s").Take(8));
        Assert.DoesNotContain("ended 4", _log);
    }

    [Fact]
    public void ADecodingError()
    {
        using Rig rig = Player(open: false);
        rig.Open(new FakeVideoFeed(600) { Damaged = static n => n >= 30 }, seconds: 20);
        _log.Clear();
        Note(rig.Player.Play());
        rig.Run(3000);
        Assert.Equal("error 4", _log[^1]);
        Assert.Equal(MediaErrorCode.Decode, rig.Player.Error!.Code);
        Assert.Equal(MediaNetworkState.Idle, rig.Player.NetworkState);
    }

    [Fact]
    public void ClosingAndDisposing()
    {
        using Rig rig = Player(open: false);
        rig.Open(new FakeVideoFeed(600) { Available = 0 }, seconds: 20);
        _log.Clear();
        Note(rig.Player.Play());
        rig.Player.Update();
        _log.Clear();

        // As load(): the pending promise is rejected first, without a pause event.
        rig.Player.Close();
        rig.Player.Update();
        Expect("promise aborted", "abort 0p", "emptied 0p");

        Task pending = rig.Player.Play();
        rig.Player.Dispose();
        Assert.True(pending.IsCanceled);
    }

    [Fact]
    public void TheStretchesPlayed()
    {
        using Rig rig = Player();
        Assert.Empty(rig.Player.Played);
        rig.Player.Play();
        rig.Run(1000);
        rig.Player.Seek(TimeSpan.FromSeconds(10));
        rig.Player.Update();
        rig.Run(500);
        rig.Player.Seek(TimeSpan.FromSeconds(0.5));
        rig.Player.Update();
        rig.Run(2000);
        Assert.Equal([(0, 2.5), (10, 10.5)], SourceRig.Seconds(rig.Player.Played));
        rig.Player.Close();
        Assert.Empty(rig.Player.Played);
    }

    private void Listen(SourceRig rig)
    {
        Listen(rig.Player);
        rig.Source.Event += e => _log.Add("source " + e.ToString().ToLowerInvariant());
        rig.Source.SourceBuffers.Event += e => _log.Add("buffers " + e.ToString().ToLowerInvariant());
        rig.Source.ActiveSourceBuffers.Event += e => _log.Add("active " + e.ToString().ToLowerInvariant());
    }

    private void Listen(SourceBuffer buffer) => buffer.Event += e => _log.Add("buffer " + e.ToString().ToLowerInvariant());

    [Fact]
    public void AMediaSourceLoading()
    {
        using var rig = new SourceRig(audio: false);
        rig.Player.Close();
        rig.Player.Update();
        Listen(rig);
        rig.Player.Open(rig.Source);
        rig.Player.Update();
        Expect("loadstart 0p", "source sourceopen");
        Assert.Equal(MediaNetworkState.Loading, rig.Player.NetworkState);

        SourceBuffer video = rig.Source.AddSourceBuffer(SourceRig.VideoType);
        Listen(video);
        rig.Player.Update();
        Expect("buffers addsourcebuffer");

        rig.Append(video, TestStream.Init(video: (64, 48)));
        Expect(
            "buffer updatestart", "durationchange 1p", "active addsourcebuffer", "resize 1p", "loadedmetadata 1p", "progress 1p",
            "buffer update", "buffer updateend");

        rig.Append(video, TestStream.Video(0, 120));
        Assert.Equal(MediaNetworkState.Loading, rig.Player.NetworkState);
        Assert.Equal(["buffer updatestart", "loadeddata 4p", "canplay 4p", "canplaythrough 4p", "buffer update", "buffer updateend"], _log);
    }

    [Fact]
    public void AMediaSourceRunningDryEndingAndReopening()
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.AddVideo(segments: TestStream.Video(0, 30));
        Listen(rig);
        Listen(video);
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        Note(rig.Player.Play());
        rig.Run(1500);
        Expect("play 3", "playing 3", "promise resolved", "progress 3", "timeupdate 2", "waiting 2");

        rig.Append(video, TestStream.Video(30, 60));
        Expect("buffer updatestart", "progress 3", "canplay 3", "playing 3", "buffer update", "buffer updateend");

        rig.Source.EndOfStream();
        rig.Player.Update();
        Expect("source sourceended", "durationchange 4", "canplaythrough 4");
        rig.Run(1500);
        Expect("timeupdate 2pe", "pause 2pe", "ended 2pe");

        rig.Append(video, TestStream.Video(60, 90));
        Assert.Equal("source sourceopen", _log.First(e => e.StartsWith("source ", StringComparison.Ordinal)));
        Assert.False(rig.Player.Ended);
    }

    [Fact]
    public void AMediaSourceSeekOutsideWhatIsBuffered()
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.AddVideo(segments: TestStream.Video(0, 30));
        rig.Source.Duration = 20;
        Note(rig.Player.Play());
        rig.Run(100);
        Listen(rig.Player);
        _log.Clear();
        rig.Seek(10);
        Expect("seeking 1s", "timeupdate 1s", "waiting 1s");

        rig.Append(video, TestStream.Video(300, 420));
        Assert.Equal(["timeupdate 4", "seeked 4", "canplay 4", "playing 4", "canplaythrough 4"], _log.Where(e => e != "progress 4"));
    }

    [Fact]
    public void AMediaSourceErrors()
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.AddVideo(segments: TestStream.Video(0, 30));
        Listen(rig);
        Listen(video);
        video.AppendBuffer(TestStream.Init(audio: "opus"));
        rig.Player.Update();
        rig.Player.Update();
        rig.Player.Update();
        Expect("buffer updatestart", "buffer error", "buffer updateend", "source sourceended", "error 3p");
        Assert.Equal(MediaErrorCode.Decode, rig.Player.Error!.Code);
    }

    [Fact]
    public void AMediaSourceErrorBeforeTheMetadata()
    {
        using var rig = new SourceRig(audio: false);
        Listen(rig);
        Note(rig.Player.Play());
        rig.Source.EndOfStream(EndOfStreamError.Network);
        rig.Player.Update();
        rig.Player.Update();
        Expect("play 0", "waiting 0", "source sourceended", "error 0", "promise not supported");
    }

    [Fact]
    public void AMediaSourceClosing()
    {
        using var rig = new SourceRig(audio: false);
        rig.AddVideo(segments: TestStream.Video(0, 60));
        Listen(rig);
        rig.Seek(1);
        _log.Clear();
        rig.Player.Close();
        rig.Player.Update();
        Expect("abort 0p", "emptied 0p", "active removesourcebuffer", "buffers removesourcebuffer", "source sourceclose", "timeupdate 0p");
    }
}
