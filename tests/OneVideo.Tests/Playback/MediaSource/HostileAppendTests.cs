using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback.Media;

/// <summary>A short smoke fuzz: damaged appends may fail the source, but nothing else.</summary>
public sealed class HostileAppendTests
{
    private const int Rounds = 1500;

    private static byte[] Data(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Playback", "MediaSource", "Data", name));

    [Theory]
    [InlineData("video/mp4; codecs=\"avc1.4d400c\"", "h264-lo", "h264-hi")]
    [InlineData("video/webm; codecs=\"vp9\"", "vp9-lo", "vp9-hi")]
    [InlineData("audio/mp4; codecs=\"mp4a.40.2\"", "aac-lo", "aac-hi")]
    [InlineData("audio/webm; codecs=\"opus\"", "opus-lo", "opus-hi")]
    public void DamagedAppendsEndInErrorsOnly(string type, string first, string second) =>
        Smoke(type, [Data($"{first}-init"), Data($"{first}-1"), Data($"{first}-2"), Data($"{second}-init"), Data($"{second}-2"), Data($"{second}-3")]);

    [Theory]
    [InlineData("audio/mpeg", "cover.mp3")]
    [InlineData("audio/aac", "steps.aac")]
    public void DamagedMpegAudioEndsInErrorsOnly(string type, string file)
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Playback", "Data", file));
        Smoke(type, [.. bytes.Chunk((bytes.Length + 4) / 5)]);
    }

    private static void Smoke(string type, byte[][] pieces)
    {
        var decoders = new VideoDecoderRegistry();
        decoders.Register(new FakeCodecFactory(VideoCodec.H264));
        decoders.Register(new FakeCodecFactory(VideoCodec.Vp9));
        var types = new MediaTypeSupport(decoders);
        var random = new Random(type.Length * 7919);
        for (int round = 0; round < Rounds; round++)
        {
            var clock = new ManualClock();
            using var player = new MediaPlayer(new MediaPlayerOptions
            {
                Decoders = decoders,
                AudioBackend = new OneAudio.Devices.ManualBackend(),
                Clock = clock,
                DecodeOnCallerThread = true,
            });
            using var source = new MediaSource(new MediaSourceOptions { Types = types });
            player.Open(source);
            player.Update();
            SourceBuffer buffer = source.AddSourceBuffer(type);
            player.Play();
            int damaged = random.Next(pieces.Length);
            try
            {
                for (int i = 0; i < pieces.Length && player.Error is null; i++)
                {
                    byte[] bytes = i == damaged || random.Next(5) == 0 ? Damage(pieces[i], random) : pieces[i];
                    int split = random.Next(bytes.Length + 1);
                    foreach (Range range in new Range[] { ..split, split.. })
                    {
                        if (player.Error is null)
                        {
                            buffer.AppendBuffer(bytes.AsSpan(range));
                            Step();
                            Step();
                        }
                    }

                    if (random.Next(8) == 0 && !buffer.Updating && source.ReadyState == MediaSourceReadyState.Open)
                    {
                        buffer.Abort();
                    }

                    if (random.Next(8) == 0 && player.ReadyState != MediaReadyState.HaveNothing)
                    {
                        player.Seek(TimeSpan.FromSeconds(random.NextDouble() * 3));
                    }
                }

                if (player.Error is null && source.ReadyState == MediaSourceReadyState.Open && !buffer.Updating)
                {
                    source.EndOfStream();
                }

                for (int i = 0; i < 20; i++)
                {
                    Step();
                }
            }
            catch (Exception e)
            {
                Assert.Fail($"Round {round}: {e}");
            }

            void Step()
            {
                player.AudioOutput?.Advance(4800);
                clock.Advance(TimeSpan.FromMilliseconds(100));
                player.Update();
                if (player.TryGetFrame(out VideoFrame? frame))
                {
                    frame.Dispose();
                }
            }
        }
    }

    private static byte[] Damage(byte[] original, Random random)
    {
        byte[] bytes = [.. original];
        switch (random.Next(4))
        {
            case 0:
                return bytes[..random.Next(bytes.Length)];
            case 1:
                for (int i = random.Next(1, 8); i > 0; i--)
                {
                    bytes[random.Next(bytes.Length)] ^= (byte)(1 << random.Next(8));
                }

                return bytes;
            case 2:
                // An extreme number somewhere in the structure.
                int at = random.Next(Math.Max(1, Math.Min(bytes.Length, 600) - 8));
                int width = random.Next(2) == 0 ? 4 : 8;
                bytes.AsSpan(at, width).Fill(random.Next(2) == 0 ? (byte)0xFF : (byte)0x7F);
                return bytes;
            default:
                int from = random.Next(bytes.Length);
                return [.. bytes[..from], .. bytes[random.Next(bytes.Length)..]];
        }
    }
}
