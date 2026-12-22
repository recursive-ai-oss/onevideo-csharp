using RecursiveAI.OneVideo.Playback;
using static RecursiveAI.OneVideo.Tests.Playback.Media.SourceRig;

namespace RecursiveAI.OneVideo.Tests.Playback.Media;

public sealed class SourceBufferTests
{
    private static void Throws(string name, Action action) => Assert.Equal(name, Assert.Throws<MediaSourceException>(action).Name);

    [Fact]
    public void TheMethodsThrowWhatTheSpecificationSays()
    {
        using var rig = new SourceRig(audio: false);
        MediaSource source = rig.Source;
        Throws("TypeError", () => source.AddSourceBuffer(""));
        Throws("NotSupportedError", () => source.AddSourceBuffer("video/mp4; codecs=\"hvc1.1.6.L93.B0\""));
        Throws("TypeError", () => source.Duration = double.NaN);
        SourceBuffer video = source.AddSourceBuffer(VideoType);
        Throws("TypeError", () => video.Remove(0, 1)); // no duration yet
        Throws("TypeError", () => video.AppendWindowEnd = 0);
        Throws("TypeError", () => video.AppendWindowStart = -1);
        video.AppendBuffer(TestStream.Init(video: (64, 48)));
        Throws("InvalidStateError", () => video.AppendBuffer([0]));
        Throws("InvalidStateError", () => video.TimestampOffset = 1);
        Throws("InvalidStateError", () => video.Mode = AppendMode.Sequence);
        Throws("InvalidStateError", () => source.EndOfStream());
        Throws("InvalidStateError", () => source.Duration = 4);
        Throws("InvalidStateError", () => video.ChangeType(VideoType));
        rig.Settle(video);

        // Partway through a media segment the placement may not change.
        byte[] segment = TestStream.Video(0, 10);
        rig.Append(video, segment[..100]);
        Throws("InvalidStateError", () => video.TimestampOffset = 1);
        Throws("InvalidStateError", () => video.Mode = AppendMode.Sequence);
        rig.Append(video, segment[100..]);
        video.TimestampOffset = 1;
        Throws("TypeError", () => source.SetLiveSeekableRange(2, 1));
        Throws("InvalidStateError", () => source.Duration = 0.1); // would cut buffered media

        source.RemoveSourceBuffer(video);
        Throws("InvalidStateError", () => _ = video.Buffered);
        Throws("InvalidStateError", () => video.AppendBuffer([0]));
        Throws("NotFoundError", () => source.RemoveSourceBuffer(video));
        source.EndOfStream();
        Throws("InvalidStateError", () => source.AddSourceBuffer(VideoType));
        Throws("InvalidStateError", () => source.EndOfStream());
        rig.Player.Close();
        Throws("InvalidStateError", () => source.AddSourceBuffer(VideoType));
    }

    [Fact]
    public void TimestampOffsetPlacesSegmentsAndSequenceModeJoinsThem()
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.AddVideo(segments: TestStream.Video(0, 30));
        video.TimestampOffset = 10;
        rig.Append(video, TestStream.Video(0, 30));
        Assert.Equal([(0, 1), (10, 11)], Seconds(video.Buffered));

        video.Mode = AppendMode.Sequence;
        video.TimestampOffset = 20;
        rig.Append(video, TestStream.Video(900, 930), TestStream.Video(0, 30));
        Assert.Equal([(0, 1), (10, 11), (20, 22)], Seconds(video.Buffered));
        Assert.Equal(21, video.TimestampOffset, 3);
        rig.Source.EndOfStream();
        Assert.Equal(22, rig.Source.Duration, 3);
    }

    [Fact]
    public void TheAppendWindowFiltersAndNeedsAKeyframeAfterwards()
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.Source.AddSourceBuffer(VideoType);
        video.AppendWindowStart = 0.5;
        video.AppendWindowEnd = 2.5;
        rig.Append(video, TestStream.Init(video: (64, 48)), TestStream.Video(0, 120));
        Assert.Equal([(1, 2.5)], Seconds(video.Buffered));
    }

    [Fact]
    public void ADecodeTimeJumpStartsANewGroupWhichWaitsForAKeyframe()
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.AddVideo(segments: TestStream.Video(0, 30));
        rig.Append(video, TestStream.Video(75, 120));
        Assert.Equal([(0, 1), (3, 4)], Seconds(video.Buffered));
    }

    [Fact]
    public void RemovalRunsOnToTheNextKeyframe()
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.AddVideo(segments: TestStream.Video(0, 120));
        video.Remove(0.5, 1.2);
        rig.Settle(video);
        Assert.Equal([(0, 0.5), (2, 4)], Seconds(video.Buffered));
        video.Remove(3.5, double.PositiveInfinity);
        rig.Settle(video);
        Assert.Equal([(0, 0.5), (2, 3.5)], Seconds(video.Buffered));
    }

    [Fact]
    public void BufferedIsTheIntersectionOfTheTracksAndReachesTheHighestEndWhenEnded()
    {
        using var rig = new SourceRig();
        (SourceBuffer video, SourceBuffer audio) = rig.AddBoth(TestStream.Video(0, 90), TestStream.Audio(0, 140));
        Assert.Equal([(0, 2.8)], Seconds(rig.Player.Buffered));
        rig.Source.EndOfStream();
        rig.Player.Update();
        Assert.Equal([(0, 3)], Seconds(rig.Player.Buffered));
        Assert.Equal([(0, 3)], Seconds(audio.Buffered.Count == 1 ? rig.Player.Seekable : []));
        Assert.Equal([(0, 3)], Seconds(video.Buffered));
    }

    [Fact]
    public void AbortPartwayThroughASegmentKeepsTheCompleteFrames()
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.AddVideo();
        var events = new List<SourceBufferEvent>();
        video.Event += events.Add;
        byte[] segment = TestStream.Video(0, 60);
        rig.Append(video, segment[..(segment.Length / 2)]);
        video.AppendBuffer(segment.AsSpan(segment.Length / 2, 10));
        video.AppendWindowEndIsNotSettable();
        video.Abort();
        Assert.False(video.Updating);
        rig.Player.Update();
        Assert.Equal(
            [SourceBufferEvent.UpdateStart, SourceBufferEvent.Update, SourceBufferEvent.UpdateEnd,
                SourceBufferEvent.UpdateStart, SourceBufferEvent.Abort, SourceBufferEvent.UpdateEnd],
            events);
        (double start, double end) = Assert.Single(Seconds(video.Buffered));
        Assert.Equal(0, start);
        Assert.InRange(end, 0.8, 1.2);

        // The parser starts afresh with the same initialization segment in force.
        rig.Append(video, TestStream.Video(60, 90));
        Assert.Equal(2, video.Buffered.Count);
        Assert.Equal(2, video.Buffered[1].Start.TotalSeconds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void AMalformedAppendIsAnAppendError(int kind)
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.Source.AddSourceBuffer(VideoType);
        var events = new List<SourceBufferEvent>();
        var sourceEvents = new List<MediaSourceEvent>();
        video.Event += events.Add;
        rig.Source.Event += sourceEvents.Add;
        byte[] bad = kind switch
        {
            0 => [255, 255, 255, 255, 9, 0, 0],
            1 => TestStream.Video(0, 5), // media before any initialization segment
            _ => TestStream.Init(video: (64, 48), videoCodec: "wmv"),
        };
        video.AppendBuffer(bad);
        rig.Run(50);
        Assert.False(video.Updating);
        Assert.Equal([SourceBufferEvent.UpdateStart, SourceBufferEvent.Error, SourceBufferEvent.UpdateEnd], events);
        Assert.Equal(MediaSourceReadyState.Ended, rig.Source.ReadyState);
        Assert.Contains(MediaSourceEvent.SourceEnded, sourceEvents);
        Assert.Equal(MediaErrorCode.SourceNotSupported, rig.Player.Error!.Code);
    }

    [Fact]
    public void ChangeTypeWantsANewInitializationSegment()
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.AddVideo(segments: TestStream.Video(0, 30));
        Throws("NotSupportedError", () => video.ChangeType("video/ogg"));
        video.ChangeType("video/mp4; codecs=\"vp09.00.10.08\"");
        rig.Append(video, TestStream.Init(video: (128, 96)), TestStream.Video(30, 60));
        Assert.Equal([(0, 2)], Seconds(video.Buffered));
        video.ChangeType(VideoType);
        rig.Append(video, TestStream.Video(60, 90));
        Assert.Equal(MediaSourceReadyState.Ended, rig.Source.ReadyState);
    }

    [Fact]
    public void AFrameWithNoDurationEndsWhereTheNextStarts()
    {
        using var rig = new SourceRig(audio: false);
        SourceBuffer video = rig.AddVideo();
        byte[] segment = TestStream.Video(0, 60, durations: false);
        rig.AppendInPieces(video, segment, new Random(5));
        Assert.Equal([(0, 2)], Seconds(video.Buffered));

        // The last frame of a segment that has not ended waits for endOfStream().
        byte[] open = TestStream.Video(60, 90, durations: false)[..^5];
        rig.Append(video, open);
        Assert.Equal([(0, 2.967)], Seconds(video.Buffered));
        rig.Source.EndOfStream();
        Assert.Equal([(0, 3)], Seconds(video.Buffered));
    }

    [Fact]
    public void EvictionKeepsWithinTheQuota()
    {
        // Each second of video is about 30 kB.
        const long Quota = 200_000;
        using var rig = new SourceRig(audio: false, videoQuota: Quota);
        SourceBuffer video = rig.AddVideo();
        rig.Player.Play();
        for (int second = 0; second < 40; second++)
        {
            rig.Append(video, TestStream.Video(second * 30, (second + 1) * 30, padding: 1000));
            rig.Run(1000);
            Assert.InRange(video.Buffered.Sum(r => (r.End - r.Start).TotalSeconds), 0.9, Quota / 30_000.0);
        }

        Assert.InRange(video.Buffered[0].Start.TotalSeconds, 30, 39);
        Assert.InRange(rig.Player.CurrentTime.TotalSeconds, 39, 40);

        // With nothing behind the playback position to give up, an append that does not fit is refused.
        rig.Player.Pause();
        Throws("QuotaExceededError", () =>
        {
            for (int second = 40; second < 60; second++)
            {
                rig.Append(video, TestStream.Video(second * 30, (second + 1) * 30, padding: 1000));
            }
        });
        Throws("QuotaExceededError", () => video.AppendBuffer(new byte[Quota + 1]));
        video.Remove(0, double.PositiveInfinity);
        rig.Settle(video);
        rig.Append(video, TestStream.Video(1200, 1230, padding: 1000));
    }
}

internal static class SourceBufferTestExtensions
{
    // While an append is pending the window may not be changed.
    public static void AppendWindowEndIsNotSettable(this SourceBuffer buffer) =>
        Assert.Equal("InvalidStateError", Assert.Throws<MediaSourceException>(() => buffer.AppendWindowEnd = 5).Name);
}
