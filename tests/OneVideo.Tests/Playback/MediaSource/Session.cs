using OneAudio.Devices;
using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback.Media;

/// <summary>A player and a media source with the real parsers and decoders, on a manual clock and device.</summary>
internal sealed class Session : IDisposable
{
    public const string H264 = "video/mp4; codecs=\"avc1.4d400c\"";
    public const string Vp9 = "video/webm; codecs=\"vp9\"";
    public const string Aac = "audio/mp4; codecs=\"mp4a.40.2\"";
    public const string Opus = "audio/webm; codecs=\"opus\"";

    public Session()
    {
        var decoders = new VideoDecoderRegistry();
        decoders.Register(new RecursiveAI.OneVideo.H264.H264DecoderFactory());
        decoders.Register(new RecursiveAI.OneVideo.Vp9.Vp9DecoderFactory());
        Player = new MediaPlayer(new MediaPlayerOptions { Decoders = decoders, AudioBackend = Backend, Clock = Clock, DecodeOnCallerThread = true });
        Source = new MediaSource(new MediaSourceOptions { Types = new MediaTypeSupport(decoders) });
        Player.Open(Source);
        Player.Update();
    }

    public ManualClock Clock { get; } = new();

    public ManualBackend Backend { get; } = new(recordFrames: 48_000 * 30);

    public MediaPlayer Player { get; }

    public MediaSource Source { get; }

    public Random Random { get; } = new(5);

    public static byte[] Data(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Playback", "MediaSource", "Data", name));

    public static byte[] Segments(string stream, int from, int to) =>
        [.. Enumerable.Range(from, to - from + 1).SelectMany(i => Data($"{stream}-{i}"))];

    /// <summary>Appends in pieces of random size, playing on between them when asked to.</summary>
    public void Append(SourceBuffer buffer, byte[] bytes, Action? between = null)
    {
        for (int at = 0; at < bytes.Length;)
        {
            int length = Math.Min(bytes.Length - at, Random.Next(1, Random.Next(4) == 0 ? 40 : 5000));
            buffer.AppendBuffer(bytes.AsSpan(at, length));
            for (int i = 0; buffer.Updating && i < 10; i++)
            {
                Player.Update();
            }

            Assert.False(buffer.Updating);
            between?.Invoke();
            at += length;
        }

        Player.Update();
        Assert.Null(Player.Error);
    }

    public void Run(int milliseconds, Action? each = null)
    {
        for (int t = 0; t < milliseconds; t += 10)
        {
            Player.AudioOutput?.Advance(480);
            Clock.Advance(TimeSpan.FromMilliseconds(10));
            Player.Update();
            Assert.Null(Player.Error);
            each?.Invoke();
        }
    }

    /// <summary>The frame due now as its number at 30 a second and a hash of its luma.</summary>
    public (int Number, ulong Hash)? Frame()
    {
        if (!Player.TryGetFrame(out VideoFrame? frame))
        {
            return null;
        }

        using (frame)
        {
            Assert.False(frame.IsCorrupt);
            ulong hash = 14695981039346656037;
            for (int y = 0; y < frame.Visible.Height; y++)
            {
                foreach (byte b in frame.GetVisibleRow(VideoPlane.Y, y))
                {
                    hash = (hash ^ b) * 1099511628211;
                }
            }

            return ((int)Math.Round(frame.Timestamp.TotalSeconds * 30), hash);
        }
    }

    public void Seek(double seconds)
    {
        Player.Seek(TimeSpan.FromSeconds(seconds));
        Player.Update();
        Player.Update();
    }

    /// <summary>The loudest left sample the device played in [from, to) of its recording, in seconds.</summary>
    public float Peak(double from, double to)
    {
        var samples = new float[48_000 * 30 * 2];
        int frames = Backend.CopyRecording(samples) / 2;
        float peak = 0;
        for (int i = (int)(from * 48_000); i < Math.Min(frames, (int)(to * 48_000)); i++)
        {
            peak = Math.Max(peak, Math.Abs(samples[i * 2]));
        }

        return peak;
    }

    public void Dispose()
    {
        Player.Dispose();
        Source.Dispose();
    }
}
