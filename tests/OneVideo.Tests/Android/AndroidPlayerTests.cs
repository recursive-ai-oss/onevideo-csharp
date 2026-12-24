using System.Diagnostics;
using RecursiveAI.OneVideo.Android;
using RecursiveAI.OneVideo.Playback;
using RecursiveAI.OneVideo.Tests.Playback;
using RecursiveAI.OneVideo.Vp9;

namespace RecursiveAI.OneVideo.Tests.Android;

// The player on the Android decoder with a stand-in codec that dies, and a managed decoder slow enough to fall behind.
public sealed class AndroidPlayerTests
{
    private const int PerSecond = 25;

    private sealed class Feed(List<byte[]> packets) : IVideoFeed
    {
        private int _next;

        public VideoCodecConfiguration Configuration { get; } = new(VideoCodec.Vp9);

        public VideoPacket Current =>
            new(packets[_next - 1], TimeSpan.FromSeconds((_next - 1.0) / PerSecond), TimeSpan.FromSeconds(1.0 / PerSecond), _next == 1);

        public bool IsDisposable => false;

        public bool IsHidden => false;

        public FeedStatus Next() => _next < packets.Count && ++_next > 0 ? FeedStatus.Data : FeedStatus.Ended;

        public void Seek(TimeSpan time) => _next = 0;

        public void Dispose()
        {
        }
    }

    private sealed class SlowVp9(int milliseconds) : IVideoDecoderFactory
    {
        public string Name => "slow VP9";

        public bool Supports(in VideoFormatQuery query) => query.Codec == VideoCodec.Vp9;

        public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options) =>
            new Decoder(new Vp9DecoderFactory().Create(configuration, options), milliseconds);

        private sealed class Decoder(IVideoDecoder inner, int milliseconds) : IVideoDecoder
        {
            public bool TrySend(in VideoPacket packet)
            {
                bool taken = inner.TrySend(packet);
                if (taken)
                {
                    Thread.Sleep(milliseconds);
                }

                return taken;
            }

            public bool TryReceive([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out VideoFrame? frame) => inner.TryReceive(out frame);

            public void Drain() => inner.Drain();

            public void Flush() => inner.Flush();

            public void Dispose() => inner.Dispose();
        }
    }

    [Fact]
    public void SoundGoesOnWhileCatchingUpAndASeekDoesNotWaitForIt()
    {
        List<byte[]> packets = AndroidDecoderTests.Packets("vp9");
        int count = packets.Count;
        FakeCodec.Faults faults = new() { FailAtInput = count / 2 };
        VideoDecoderRegistry decoders = new();
        decoders.Register(new AndroidVideoDecoderFactory(
            _ => new FakeCodec(new Vp9DecoderFactory(), VideoCodec.Vp9, faults), new SlowVp9(100)));
        using Rig rig = new(audio: true, threads: true);
        using MediaPlayer player = new(new MediaPlayerOptions { Decoders = decoders, AudioBackend = rig.Backend, Clock = rig.Clock });
        double seconds = (double)count / PerSecond;
        player.Open(new Feed(packets), new FakeAudioFeed(48_000, seconds), TimeSpan.FromSeconds(seconds));
        Until(() => player.ReadyState == MediaReadyState.HaveEnoughData);
        player.Play();

        // Play, in real time, until the codec has died and the picture stands while the position runs on.
        TimeSpan shown = default;
        Until(() =>
        {
            player.AudioOutput?.Advance(480);
            rig.Clock.Advance(TimeSpan.FromMilliseconds(10));
            Thread.Sleep(10);
            if (player.TryGetFrame(out VideoFrame? frame))
            {
                using (frame)
                {
                    shown = frame.Timestamp;
                }
            }

            return faults.Inputs > faults.FailAtInput && player.CurrentTime - shown > TimeSpan.FromSeconds(0.4);
        });
        Assert.Null(player.Error);

        // The replay of all the packets takes seconds; a seek is taken up between its slices.
        Stopwatch clock = Stopwatch.StartNew();
        player.Seek(TimeSpan.Zero);
        Until(() => !player.Seeking);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"the seek took {clock.Elapsed}");
        Assert.Null(player.Error);

        void Until(Func<bool> done)
        {
            Stopwatch clock = Stopwatch.StartNew();
            while (true)
            {
                player.Update();
                if (done())
                {
                    return;
                }

                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"at {player.CurrentTime}, {faults.Inputs} packets");
                Thread.Sleep(1);
            }
        }
    }
}
