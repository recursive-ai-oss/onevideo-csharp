using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using OneAudio.Devices;
using RecursiveAI.OneVideo.H264;
using RecursiveAI.OneVideo.Playback;
using RecursiveAI.OneVideo.Vp9;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>30 frames a second of test-pattern packets; frame n is at n/30.</summary>
internal sealed class FakeVideoFeed(int frames, int keyInterval = 30) : IVideoFeed
{
    private readonly byte[] _packet = new byte[4];
    private int _next;
    private int _current;

    /// <summary>Frames the source has so far; the feed waits beyond them.</summary>
    public volatile int Available = int.MaxValue;

    public bool Disposed;

    /// <summary>Which packets are damaged.</summary>
    public Predicate<int> Damaged = static _ => false;

    public VideoCodecConfiguration Configuration { get; } = new(VideoCodec.TestPattern) { Width = 64, Height = 48 };

    public VideoPacket Current => new(_packet.AsSpan(0, Damaged(_current) ? 3 : 4), Time(_current), Time(_current + 1) - Time(_current), _current % keyInterval == 0);

    public bool IsHidden => false;

    public bool IsDisposable => false;

    public static TimeSpan Time(long frame) => new(frame * TimeSpan.TicksPerSecond / 30);

    public FeedStatus Next()
    {
        if (_next >= frames)
        {
            return FeedStatus.Ended;
        }

        if (_next >= Available)
        {
            return FeedStatus.Waiting;
        }

        _current = _next++;
        BinaryPrimitives.WriteInt32LittleEndian(_packet, _current);
        return FeedStatus.Data;
    }

    public void Seek(TimeSpan time)
    {
        int frame = 0;
        while (frame + 1 < frames && Time(frame + 1) <= time)
        {
            frame++;
        }

        _next = frame / keyInterval * keyInterval;
    }

    public void Dispose() => Disposed = true;
}

/// <summary>PCM whose every sample says when it belongs: the value is the media time in seconds divided by 100.</summary>
internal sealed class FakeAudioFeed(int rate, double seconds, int channels = 2) : IAudioFeed
{
    private readonly long _length = (long)(seconds * rate);
    private long _next;

    public volatile int AvailableMilliseconds = int.MaxValue;

    public bool Disposed;

    public int SampleRate => rate;

    public int Channels => channels;

    public FeedStatus Read(Span<float> destination, out int frames)
    {
        long available = Math.Min(_length, (long)AvailableMilliseconds * rate / 1000);
        frames = (int)Math.Clamp(available - _next, 0, destination.Length / channels);
        for (int i = 0; i < frames; i++)
        {
            destination.Slice(i * channels, channels).Fill((float)((_next + i) / (double)rate / 100));
        }

        _next += frames;
        return frames > 0 ? FeedStatus.Data : _next >= _length ? FeedStatus.Ended : FeedStatus.Waiting;
    }

    public void Seek(TimeSpan time) => _next = Math.Min(_length, (long)Math.Round(time.TotalSeconds * rate));

    public void Dispose() => Disposed = true;
}

/// <summary>
/// Stands in for a real codec: draws a test pattern numbered by the packet's time (30 frames a second) and, as a decoder with
/// B-frames would, returns frames in presentation order.
/// </summary>
internal sealed class FakeCodecFactory(VideoCodec codec) : IVideoDecoderFactory
{
    public string Name => "fake " + codec.Name;

    public bool Supports(in VideoFormatQuery query) => query.Codec == codec;

    public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options) =>
        new Decoder(new TestPatternDecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.TestPattern) { Width = configuration.Width, Height = configuration.Height }, options));

    private sealed class Decoder(IVideoDecoder pattern) : IVideoDecoder
    {
        private const int Delay = 3;
        private readonly List<VideoFrame> _held = [];
        private bool _draining;

        public bool TrySend(in VideoPacket packet)
        {
            if (_held.Count > Delay)
            {
                return false;
            }

            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(number, (int)Math.Round(packet.Timestamp.TotalSeconds * 30));
            pattern.TrySend(new VideoPacket(number, packet.Timestamp, packet.Duration, packet.IsKeyframe));
            pattern.TryReceive(out VideoFrame? frame);
            int at = 0;
            while (at < _held.Count && _held[at].Timestamp < frame!.Timestamp)
            {
                at++;
            }

            _held.Insert(at, frame!);
            return true;
        }

        public bool TryReceive([NotNullWhen(true)] out VideoFrame? frame)
        {
            frame = null;
            if (_held.Count == 0 || (_held.Count <= Delay && !_draining))
            {
                return false;
            }

            frame = _held[0];
            _held.RemoveAt(0);
            return true;
        }

        public void Drain() => _draining = true;

        public void Flush()
        {
            foreach (VideoFrame frame in _held)
            {
                frame.Dispose();
            }

            _held.Clear();
            _draining = false;
        }

        public void Dispose()
        {
            Flush();
            pattern.Dispose();
        }
    }
}

/// <summary>A player on a manual clock and a simulated audio device, decoding on the test's thread unless asked not to.</summary>
internal sealed class Rig : IDisposable
{
    public Rig(bool audio = true, int lagFrames = 0, int recordSeconds = 0, ManualBackend? backend = null, bool recordEvents = true, bool realCodecs = false, bool threads = false)
    {
        Backend = backend ?? new ManualBackend(recordFrames: 48_000 * recordSeconds) { LagFrames = lagFrames };
        var decoders = new VideoDecoderRegistry();
        decoders.Register(new TestPatternDecoderFactory());
        decoders.Register(new FakeCodecFactory(VideoCodec.Vp9));
        decoders.Register(new FakeCodecFactory(VideoCodec.H264));
        decoders.Register(new Vp8DecoderFactory());
        decoders.Register(new RecursiveAI.OneVideo.Av1.Av1DecoderFactory());
        if (realCodecs)
        {
            // The newest registration wins over the stand-ins.
            decoders.Register(new Vp9DecoderFactory());
            decoders.Register(new H264DecoderFactory());
        }

        Player = new MediaPlayer(new MediaPlayerOptions
        {
            Decoders = decoders,
            Audio = audio,
            AudioBackend = Backend,
            Clock = Clock,
            DecodeOnCallerThread = !threads,
        });
        if (recordEvents)
        {
            Player.Event += Events.Add;
        }
    }

    public ManualClock Clock { get; } = new();

    public ManualBackend Backend { get; }

    public MediaPlayer Player { get; }

    public List<MediaPlayerEvent> Events { get; } = [];

    public void Open(FakeVideoFeed? video, FakeAudioFeed? audio = null, double? seconds = null)
    {
        Player.Open(video, audio, seconds is { } s ? TimeSpan.FromSeconds(s) : null);
        Player.Update();
        Assert.Null(Player.Error);
    }

    /// <summary>Lets time pass in steps of ten milliseconds, on the clock and on the device.</summary>
    public void Run(int milliseconds, Action? each = null)
    {
        for (int t = 0; t < milliseconds; t += 10)
        {
            Player.AudioOutput?.Advance(480);
            Clock.Advance(TimeSpan.FromMilliseconds(10));
            Player.Update();
            each?.Invoke();
        }
    }

    /// <summary>The number drawn in the frame due now.</summary>
    public int Frame()
    {
        Assert.True(Player.TryGetFrame(out VideoFrame? frame));
        using (frame)
        {
            return (int)TestPatternDecoderFactory.ReadFrameNumber(frame);
        }
    }

    public void Seek(double seconds, SeekPrecision precision = SeekPrecision.Exact)
    {
        Player.Seek(TimeSpan.FromSeconds(seconds), precision);
        Player.Update();
    }

    public void Dispose() => Player.Dispose();
}
