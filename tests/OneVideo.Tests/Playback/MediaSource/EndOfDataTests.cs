using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback.Media;

/// <summary>What is buffered is shown and can be sought to before the stream is ended, though H.264 holds pictures back to reorder them.</summary>
public sealed class EndOfDataTests
{
    // Every frame of the first three seconds, decoded with the stream ended.
    private static Dictionary<int, ulong> Reference()
    {
        using var session = new Session();
        SourceBuffer video = session.Source.AddSourceBuffer(Session.H264);
        session.Append(video, [.. Session.Data("h264-lo-init"), .. Session.Segments("h264-lo", 1, 3)]);
        session.Source.EndOfStream();
        var frames = new Dictionary<int, ulong>();
        session.Player.Play();
        session.Run(3300, () => Note(session, frames));
        Assert.Equal(Enumerable.Range(0, 90), frames.Keys.Order());
        return frames;
    }

    private static void Note(Session session, Dictionary<int, ulong> frames)
    {
        if (session.Frame() is var (number, hash))
        {
            frames[number] = hash;
        }
    }

    [Fact]
    public void EveryBufferedFrameIsShownAndPlaybackCarriesOnWhenMoreArrives()
    {
        Dictionary<int, ulong> expected = Reference();
        using var session = new Session();
        SourceBuffer video = session.Source.AddSourceBuffer(Session.H264);
        session.Player.Play();
        var seen = new Dictionary<int, ulong>();
        session.Append(video, [.. Session.Data("h264-lo-init"), .. Session.Segments("h264-lo", 1, 2)], () => session.Run(10, () => Note(session, seen)));
        session.Run(2500, () => Note(session, seen));
        Assert.Equal(Enumerable.Range(0, 60), seen.Keys.Order());
        Assert.False(session.Player.Ended);
        Assert.Equal(MediaReadyState.HaveCurrentData, session.Player.ReadyState);

        session.Append(video, Session.Data("h264-lo-3"), () => session.Run(10, () => Note(session, seen)));
        session.Run(1500, () => Note(session, seen));
        Assert.Equal(expected.OrderBy(f => f.Key), seen.OrderBy(f => f.Key));
    }

    [Theory]
    [InlineData(1.999, 59)]
    [InlineData(1.95, 58)]
    [InlineData(1.5, 45)]
    [InlineData(0.0, 0)]
    public void ASeekIntoTheLastBufferedFramesFinishes(double time, int number)
    {
        Dictionary<int, ulong> expected = Reference();
        using var session = new Session();
        SourceBuffer video = session.Source.AddSourceBuffer(Session.H264);
        session.Append(video, [.. Session.Data("h264-lo-init"), .. Session.Segments("h264-lo", 1, 2)]);
        session.Seek(time);
        Assert.False(session.Player.Seeking);
        Assert.True(session.Player.ReadyState >= MediaReadyState.HaveCurrentData);
        Assert.Equal((number, expected[number]), session.Frame());

        // And on from there into what is appended later.
        session.Player.Play();
        var seen = new Dictionary<int, ulong>();
        session.Run(100, () => Note(session, seen));
        session.Append(video, Session.Data("h264-lo-3"));
        session.Run(3200, () => Note(session, seen));
        Assert.All(seen, f => Assert.Equal(expected[f.Key], f.Value));
        Assert.Equal(Enumerable.Range(number, 90 - number), seen.Keys.Order().SkipWhile(k => k < number));
    }

    // The VP9 decoder works on several frames at once, and holds them until more arrive.
    [Fact]
    public void EveryBufferedVp9FrameIsShownAndASeekToTheLastFinishes()
    {
        using var session = new Session();
        SourceBuffer video = session.Source.AddSourceBuffer(Session.Vp9);
        session.Append(video, [.. Session.Data("vp9-lo-init"), .. Session.Segments("vp9-lo", 1, 2)]);
        session.Player.Play();
        var seen = new Dictionary<int, ulong>();
        session.Run(2500, () => Note(session, seen));
        Assert.Equal(Enumerable.Range(0, 60), seen.Keys.Order());
        session.Player.Pause();
        foreach (int number in (int[])[0, 59])
        {
            session.Seek((number / 30.0) + 0.01);
            Assert.False(session.Player.Seeking);
            Assert.Equal((number, seen[number]), session.Frame());
        }
    }

    [Theory]
    [InlineData(0.2)]
    [InlineData(0.5)]
    [InlineData(0.8)]
    public void AStallInsideAGroupOfPicturesDecodesItAgain(double part)
    {
        Dictionary<int, ulong> expected = Reference();
        using var session = new Session();
        SourceBuffer video = session.Source.AddSourceBuffer(Session.H264);
        session.Player.Play();
        byte[] second = Session.Data("h264-lo-2");
        int split = (int)(second.Length * part);
        var seen = new Dictionary<int, ulong>();
        session.Append(video, [.. Session.Data("h264-lo-init"), .. Session.Data("h264-lo-1"), .. second[..split]]);
        session.Run(2500, () => Note(session, seen));
        int stalledAt = seen.Keys.Max();
        Assert.InRange(stalledAt, 29, 59);
        session.Append(video, second[split..]);
        session.Source.EndOfStream();
        session.Run(2000, () => Note(session, seen));
        Assert.True(session.Player.Ended);
        Assert.All(seen, f => Assert.Equal(expected[f.Key], f.Value));

        // Pictures that were appended after ones due later had been shown are late; no others are missed.
        Assert.Subset(seen.Keys.ToHashSet(), Enumerable.Range(0, 60).Where(k => k > stalledAt + 4 || k < stalledAt - 3).ToHashSet());
    }

    [Theory]
    [InlineData(Session.Aac, "aac-lo")]
    [InlineData(Session.Opus, "opus-lo")]
    public void ASeekIntoTheLastBufferedSoundFinishes(string type, string stream)
    {
        using var session = new Session();
        SourceBuffer audio = session.Source.AddSourceBuffer(type);
        session.Append(audio, [.. Session.Data($"{stream}-init"), .. Session.Segments(stream, 1, 2)]);
        double end = audio.Buffered[^1].End.TotalSeconds;
        session.Seek(end - 0.012);
        Assert.False(session.Player.Seeking);
        session.Player.Play();
        session.Run(300);
        // The resampler keeps its few milliseconds of history until more sound or the end of the stream.
        Assert.InRange(session.Player.CurrentTime.TotalSeconds, end - 0.01, end);
    }
}
