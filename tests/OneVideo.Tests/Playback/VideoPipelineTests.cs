using System.Diagnostics.CodeAnalysis;
using RecursiveAI.OneVideo.Playback;
using RecursiveAI.OneVideo.Tests.Conformance;
using RecursiveAI.OneVideo.Tests.Vp9;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>An error found on receiving a frame belongs to an earlier packet: the one waiting to be sent is not lost.</summary>
public class VideoPipelineTests
{
    [Fact]
    public void APacketWaitingToBeSentSurvivesAnEarlierFramesError()
    {
        var decoder = new Recorder(new FailsOnReceive(TestPatternDecoder()));
        using var pipeline = new VideoPipeline(new FakeVideoFeed(90), decoder, 4);
        Run(pipeline);
        Assert.Equal(1, decoder.ReceiveErrors);
        Assert.Equal(Enumerable.Range(0, 90).Select(n => FakeVideoFeed.Time(n)), decoder.Taken);
        Assert.Equal(1, pipeline.Quality.Corrupt);
        Assert.Equal(90, pipeline.Quality.Decoded);
    }

    [Fact]
    public void NoPacketIsLostToTheErrorsOfADamagedVp9Stream()
    {
        List<TestPacket> packets = [.. Vp9TestStreams.Load("vp90-2-08-tile_1x4.webm")];
        // Damage that only the thread decoding the tiles finds, so it is reported with the frame.
        byte[] data = [.. packets[3].Data];
        data.AsSpan(32, 4).Fill(0xff);
        packets[3] = packets[3] with { Data = data };

        var decoder = new Recorder(Vp9TestStreams.CreateDecoder(new VideoDecoderOptions { ThreadCount = 8 }));
        using var pipeline = new VideoPipeline(new ListFeed(packets), decoder, 4);
        Run(pipeline);
        Assert.True(decoder.ReceiveErrors > 0, "no error arrived with a frame");
        Assert.Equal(packets.Count, decoder.Taken.Count);
        Assert.True(pipeline.Quality.Corrupt > 0);
    }

    private static IVideoDecoder TestPatternDecoder() =>
        new TestPatternDecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.TestPattern) { Width = 64, Height = 48 }, VideoDecoderOptions.Default);

    private static void Run(VideoPipeline pipeline)
    {
        for (int i = 0; i < 10_000 && !pipeline.Ended; i++)
        {
            pipeline.Step();
            pipeline.Advance(TimeSpan.MaxValue);
        }

        Assert.True(pipeline.Ended);
        Assert.Null(pipeline.Failure);
    }

    // Records the packets the decoder consumed, and counts the errors that came from receiving.
    private sealed class Recorder(IVideoDecoder decoder) : IVideoDecoder
    {
        public List<TimeSpan> Taken { get; } = [];

        public int ReceiveErrors { get; private set; }

        public bool TrySend(in VideoPacket packet)
        {
            TimeSpan time = packet.Timestamp;
            bool taken;
            try
            {
                taken = decoder.TrySend(packet);
            }
            catch (VideoDataException)
            {
                Taken.Add(time);
                throw;
            }

            if (taken)
            {
                Taken.Add(time);
            }

            return taken;
        }

        public bool TryReceive([NotNullWhen(true)] out VideoFrame? frame)
        {
            try
            {
                return decoder.TryReceive(out frame);
            }
            catch (VideoDataException)
            {
                ReceiveErrors++;
                throw;
            }
        }

        public void Drain() => decoder.Drain();

        public void Flush() => decoder.Flush();

        public void Dispose() => decoder.Dispose();
    }

    // As a full decoder does: refuses the eleventh packet once, then reports an earlier frame as damaged.
    private sealed class FailsOnReceive(IVideoDecoder pattern) : IVideoDecoder
    {
        private int _sent;
        private bool _fail;
        private bool _failed;

        public bool TrySend(in VideoPacket packet)
        {
            if (_sent == 10 && !_failed)
            {
                _fail = true;
                return false;
            }

            _sent++;
            return pattern.TrySend(packet);
        }

        public bool TryReceive([NotNullWhen(true)] out VideoFrame? frame)
        {
            if (_fail)
            {
                (_fail, _failed) = (false, true);
                throw new VideoDataException("An earlier frame is damaged.");
            }

            return pattern.TryReceive(out frame);
        }

        public void Drain() => pattern.Drain();

        public void Flush() => pattern.Flush();

        public void Dispose() => pattern.Dispose();
    }

    private sealed class ListFeed(List<TestPacket> packets) : IVideoFeed
    {
        private int _next;

        public VideoCodecConfiguration Configuration { get; } = new(VideoCodec.Vp9);

        public VideoPacket Current => new(packets[_next - 1].Data, FakeVideoFeed.Time(_next - 1), default, _next == 1);

        public bool IsHidden => false;

        public bool IsDisposable => false;

        public FeedStatus Next() => _next++ < packets.Count ? FeedStatus.Data : FeedStatus.Ended;

        public void Seek(TimeSpan time) => _next = 0;

        public void Dispose()
        {
        }
    }
}
