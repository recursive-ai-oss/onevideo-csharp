using OneAudio.Devices;
using RecursiveAI.OneVideo.Playback;
using Event = RecursiveAI.OneVideo.Playback.MediaPlayerEvent;

namespace RecursiveAI.OneVideo.Tests.Playback.Media;

/// <summary>A player and a media source on a manual clock and device, decoding on the test's thread.</summary>
internal sealed class SourceRig : IDisposable
{
    public SourceRig(bool audio = true, long videoQuota = 64 << 20, int recordSeconds = 0)
    {
        var decoders = new VideoDecoderRegistry();
        decoders.Register(Decoder);
        Backend = new ManualBackend(recordFrames: 48_000 * recordSeconds);
        Player = new MediaPlayer(new MediaPlayerOptions
        {
            Decoders = decoders,
            Audio = audio,
            AudioBackend = Backend,
            Clock = Clock,
            DecodeOnCallerThread = true,
        });
        Player.Event += Events.Add;
        Source = new MediaSource(new MediaSourceOptions
        {
            Types = new MediaTypeSupport(decoders),
            VideoQuota = videoQuota,
            Parser = static (_, _) => new TestSegmentStream(),
            AudioDecoder = static (demuxer, _) => new TestAudioDecoder(demuxer),
        });
        Player.Open(Source);
        Player.Update();
    }

    public const string VideoType = "video/webm; codecs=\"vp9\"";

    public const string AudioType = "audio/webm; codecs=\"opus\"";

    public SequenceDecoderFactory Decoder { get; } = new();

    public ManualClock Clock { get; } = new();

    public ManualBackend Backend { get; }

    public MediaPlayer Player { get; }

    public MediaSource Source { get; }

    public List<Event> Events { get; } = [];

    /// <summary>The video buffer with its initialization segment and, if asked, media.</summary>
    public SourceBuffer AddVideo((int, int)? size = null, params byte[][] segments)
    {
        SourceBuffer buffer = Source.AddSourceBuffer(VideoType);
        Append(buffer, [TestStream.Init(video: size ?? (64, 48)), .. segments]);
        return buffer;
    }

    /// <summary>Both buffers, added before either has its initialization segment, then filled.</summary>
    public (SourceBuffer Video, SourceBuffer Audio) AddBoth(byte[] video, byte[] audio)
    {
        SourceBuffer picture = Source.AddSourceBuffer(VideoType);
        SourceBuffer sound = Source.AddSourceBuffer(AudioType);
        Append(picture, TestStream.Init(video: (64, 48)), video);
        Append(sound, TestStream.Init(audio: "opus"), audio);
        return (picture, sound);
    }

    /// <summary>Appends each piece and runs until the buffer is done with it.</summary>
    public void Append(SourceBuffer buffer, params byte[][] pieces)
    {
        foreach (byte[] piece in pieces)
        {
            buffer.AppendBuffer(piece);
            Settle(buffer);
        }
    }

    /// <summary>Appends in pieces of random size.</summary>
    public void AppendInPieces(SourceBuffer buffer, byte[] bytes, Random random)
    {
        for (int at = 0; at < bytes.Length;)
        {
            int length = Math.Min(bytes.Length - at, random.Next(1, random.Next(2) == 0 ? 40 : 4000));
            buffer.AppendBuffer(bytes.AsSpan(at, length));
            Settle(buffer);
            at += length;
        }
    }

    public void Settle(SourceBuffer buffer)
    {
        for (int i = 0; buffer.Updating && i < 10; i++)
        {
            Player.Update();
        }

        Assert.False(buffer.Updating);
        Player.Update();
    }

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

    /// <summary>The number drawn in the frame due now, or -1 without one.</summary>
    public int Frame()
    {
        if (!Player.TryGetFrame(out VideoFrame? frame))
        {
            return -1;
        }

        using (frame)
        {
            return (int)TestPatternDecoderFactory.ReadFrameNumber(frame);
        }
    }

    /// <summary>Runs, and returns the numbers of the pictures shown, each once per change.</summary>
    public List<int> Watch(int milliseconds)
    {
        var seen = new List<int>();
        Note();
        Run(milliseconds, Note);
        return seen;

        void Note()
        {
            int number = Frame();
            if (number >= 0 && (seen.Count == 0 || seen[^1] != number))
            {
                seen.Add(number);
            }
        }
    }

    public void Seek(double seconds)
    {
        Player.Seek(TimeSpan.FromSeconds(seconds));
        Player.Update();
        Player.Update();
    }

    /// <summary>The left channel of what the device played.</summary>
    public float[] Recording()
    {
        var samples = new float[(int)Backend.OpenCount * 48_000 * 60 * 2];
        int frames = Backend.CopyRecording(samples);
        var left = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            left[i] = samples[i * 2];
        }

        return left;
    }

    public static (double, double)[] Seconds(IReadOnlyList<MediaTimeRange> ranges) =>
        [.. ranges.Select(r => (Math.Round(r.Start.TotalSeconds, 3), Math.Round(r.End.TotalSeconds, 3)))];

    public void Dispose()
    {
        Player.Dispose();
        Source.Dispose();
    }
}
