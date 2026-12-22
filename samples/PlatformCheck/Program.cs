// Decodes a short clip of each codec, with the decoders and with the player, and compares the frames with ffmpeg's. For trying
// a platform or a publish mode; the exit code is the number of failures.
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;
using RecursiveAI.OneVideo;
using RecursiveAI.OneVideo.Av1;
using RecursiveAI.OneVideo.H264;
using RecursiveAI.OneVideo.Playback;
using RecursiveAI.OneVideo.Tests.Conformance;
using RecursiveAI.OneVideo.Vp9;

const int Frames = 40;
int vectorBits = Vector512.IsHardwareAccelerated ? 512 : Vector256.IsHardwareAccelerated ? 256 : Vector128.IsHardwareAccelerated ? 128 : 0;
Console.WriteLine($"{RuntimeInformation.RuntimeIdentifier}, {RuntimeInformation.FrameworkDescription}, {Environment.ProcessorCount} processors, {vectorBits}-bit vectors");

(string Name, string Bare, string Container, VideoCodec Codec, IVideoDecoderFactory Factory)[] clips =
[
    ("h264", "h264", "mp4", VideoCodec.H264, new H264DecoderFactory()),
    ("vp8", "ivf", "webm", VideoCodec.Vp8, new Vp8DecoderFactory()),
    ("vp9", "ivf", "webm", VideoCodec.Vp9, new Vp9DecoderFactory()),
    ("vp9-10", "ivf", "webm", VideoCodec.Vp9, new Vp9DecoderFactory()),
    ("av1", "ivf", "mp4", VideoCodec.Av1, new Av1DecoderFactory()),
    ("av1-10", "ivf", "webm", VideoCodec.Av1, new Av1DecoderFactory()),
];

var registry = new VideoDecoderRegistry();
foreach (var clip in clips)
{
    registry.Register(clip.Factory);
}

int failures = 0;
foreach (var clip in clips)
{
    string expected = Encoding.ASCII.GetString(Load(clip.Name + ".sha256")).Trim();
    byte[] bare = Load($"{clip.Name}.{clip.Bare}");
    List<TestPacket> packets = [.. clip.Bare == "ivf" ? PacketReaders.Ivf(bare) : PacketReaders.AnnexB(bare)];

    // The default thread count first: it is what a host that sets nothing gets.
    foreach (int threads in new[] { 0, 1, 4 })
    {
        Check($"{clip.Name} decoder, {threads} threads", expected, hash => Decode(clip.Factory, clip.Codec, packets, threads, hash));
    }

    byte[] file = Load($"{clip.Name}.{clip.Container}");
    Check($"{clip.Name} player, caller's thread", expected, hash => PlayStepped(registry, file, hash));
    Check($"{clip.Name} player, default options", null, _ => PlayLive(registry, file));
}

Console.WriteLine(failures == 0 ? "all passed" : $"{failures} FAILED");
return failures;

void Check(string what, string? expected, Func<IncrementalHash, int> run)
{
    var watch = Stopwatch.StartNew();
    try
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int frames = run(hash);
        string actual = Convert.ToHexStringLower(hash.GetHashAndReset());
        bool passed = expected is null ? frames > 0 : frames == Frames && actual == expected;
        failures += passed ? 0 : 1;
        Console.WriteLine($"{(passed ? "ok  " : "FAIL")} {what}: {frames} frames, {watch.ElapsedMilliseconds} ms{(passed ? "" : " " + actual)}");
    }
    catch (Exception e)
    {
        failures++;
        Console.WriteLine($"FAIL {what}: {e}");
    }
}

static byte[] Load(string name)
{
    using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new FileNotFoundException(name);
    byte[] data = new byte[stream.Length];
    stream.ReadExactly(data);
    return data;
}

// The visible samples of each plane, 16-bit ones little endian, as ffmpeg writes raw frames.
static void Add(IncrementalHash hash, VideoFrame frame)
{
    foreach (VideoPlane plane in new[] { VideoPlane.Y, VideoPlane.U, VideoPlane.V })
    {
        for (int row = 0; row < frame.GetVisible(plane).Height; row++)
        {
            hash.AppendData(frame.GetVisibleRow(plane, row));
        }
    }
}

static int Decode(IVideoDecoderFactory factory, VideoCodec codec, List<TestPacket> packets, int threads, IncrementalHash hash)
{
    using IVideoDecoder decoder = factory.Create(new VideoCodecConfiguration(codec), new VideoDecoderOptions { ThreadCount = threads });
    int frames = 0;

    void Take()
    {
        while (decoder.TryReceive(out VideoFrame? frame))
        {
            using (frame)
            {
                Add(hash, frame);
                frames++;
            }
        }
    }

    foreach (TestPacket packet in packets)
    {
        while (!decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)))
        {
            Take();
        }

        Take();
    }

    decoder.Drain();
    Take();
    return frames;
}

// A clock moved by hand, a third of a frame at a time, so that every frame is seen.
static int PlayStepped(VideoDecoderRegistry decoders, byte[] file, IncrementalHash hash)
{
    var clock = new ManualClock();
    using var player = new MediaPlayer(new MediaPlayerOptions { Decoders = decoders, Clock = clock, DecodeOnCallerThread = true, Audio = false });
    player.Open(new MemoryStream(file));
    _ = player.Play();
    int frames = 0;
    TimeSpan last = TimeSpan.MinValue;
    for (int step = 0; step < 1000 && !player.Ended; step++)
    {
        player.Update();
        Fail(player);
        if (player.TryGetFrame(out VideoFrame? frame))
        {
            using (frame)
            {
                if (frame.Timestamp != last)
                {
                    last = frame.Timestamp;
                    Add(hash, frame);
                    frames++;
                }
            }
        }

        clock.Advance(TimeSpan.FromSeconds(1.0 / 90));
    }

    return player.Ended ? frames : throw new TimeoutException("Playback did not end.");
}

// Worker threads where the platform has them, real time, sound muted.
static int PlayLive(VideoDecoderRegistry decoders, byte[] file)
{
    using var player = new MediaPlayer(new MediaPlayerOptions { Decoders = decoders });
    player.Muted = true;
    player.Open(new MemoryStream(file));
    _ = player.Play();
    int frames = 0;
    TimeSpan last = TimeSpan.MinValue;
    var watch = Stopwatch.StartNew();
    while (!player.Ended)
    {
        player.Update();
        Fail(player);
        if (player.TryGetFrame(out VideoFrame? frame))
        {
            using (frame)
            {
                frames += frame.Timestamp != last ? 1 : 0;
                last = frame.Timestamp;
            }
        }

        if (watch.Elapsed > TimeSpan.FromSeconds(60))
        {
            throw new TimeoutException($"Playback did not end; at {player.CurrentTime}.");
        }

        if (!OperatingSystem.IsBrowser())
        {
            Thread.Sleep(5);
        }
    }

    return frames;
}

static void Fail(MediaPlayer player)
{
    if (player.Error is { } error)
    {
        throw new InvalidOperationException($"{error.Code}: {error.Message}");
    }
}
