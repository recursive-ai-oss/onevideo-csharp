using System.Diagnostics;
using System.Security.Cryptography;
using OneAudio.Devices;
using RecursiveAI.OneMedia;
using RecursiveAI.OneVideo.Linux;
using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Linux;

/// <summary>
/// The Linux decoder on a real graphics card, against ffmpeg's checksum of every frame. make-media.sh makes the files;
/// without ONEVIDEO_H264_MEDIA these are skipped.
/// </summary>
public class LinuxNvdecTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(333_333);

    private static string? Media => Environment.GetEnvironmentVariable("ONEVIDEO_H264_MEDIA");

    /// <summary>The factory, switched on and ready; the test is skipped where there is nothing to run it on.</summary>
    internal static LinuxVideoDecoderFactory Factory()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "This is about Linux.");
        Assert.SkipWhen(string.IsNullOrEmpty(Media), "ONEVIDEO_H264_MEDIA is not set; see Linux/make-media.sh.");
        var factory = new LinuxVideoDecoderFactory { H264 = true, Log = TestContext.Current.TestOutputHelper!.WriteLine };
        SpinWait.SpinUntil(() => factory.Prepare().IsCompleted);
        Assert.True(factory.Supports(new VideoFormatQuery(VideoCodec.H264)), "no NVDEC here");
        return factory;
    }

    public static TheoryData<string> Files() =>
    [
        "high720", "high1080", "odd-crop", "small", "interlaced", "sizes", "h264-aac", "BA1_Sony_D", "BANM_MW_D", "BA1_FT_C",
        "CAMA1_Sony_C", "MR1_BT_A", "MR1_MW_A", "MR3_TANDBERG_B", "CVFI1_Sony_D", "FRExt1_Panasonic_D", "alphaconformanceG",
        "CAFI1_SVA_C", "CAMP_MOT_MBAFF_L30", "CAMANL3_Sand_E",
    ];

    [Theory]
    [MemberData(nameof(Files))]
    public void EveryFrameMatches(string name)
    {
        LinuxVideoDecoderFactory factory = Factory();
        (VideoCodecConfiguration configuration, List<(byte[] Data, bool Key)> packets) = Read(name);
        using IVideoDecoder decoder = factory.Create(configuration, VideoDecoderOptions.Default);
        List<string> expected = Sums(name);
        List<string> actual = Decode(decoder, packets);
        Assert.Equal(expected.Count, actual.Count);
        Assert.Equal(expected, actual);

        // Again after a seek to the start, on the same decoder.
        decoder.Flush();
        Assert.Equal(expected, Decode(decoder, packets));
    }

    // With the container's times, pictures that come in another order than their packets carry their own.
    [Theory]
    [InlineData("high720")]
    [InlineData("interlaced")]
    [InlineData("sizes")]
    [InlineData("h264-aac")]
    public void EveryPictureCarriesItsOwnTime(string name)
    {
        LinuxVideoDecoderFactory factory = Factory();
        using FileMediaSource source = FileMediaSource.Open(Path.Combine(Media!, name + ".mp4"));
        using MediaFile file = MediaFile.Open(source);
        var feed = new FileVideoFeed(file, file.Video!);
        using IVideoDecoder decoder = factory.Create(feed.Configuration, VideoDecoderOptions.Default);
        var sent = new List<TimeSpan>();
        var given = new List<TimeSpan>();
        void Receive()
        {
            while (decoder.TryReceive(out VideoFrame? frame))
            {
                given.Add(frame.Timestamp);
                frame.Dispose();
            }
        }

        while (feed.Next() == FeedStatus.Data)
        {
            sent.Add(feed.Current.Timestamp);
            while (!decoder.TrySend(feed.Current))
            {
                Receive();
            }

            Receive();
        }

        decoder.Drain();
        Receive();
        Assert.Equal(sent.Order(), given);
    }

    [Fact]
    public void PlaysWithItsSoundAndSeeksToTheExactFrame()
    {
        LinuxVideoDecoderFactory factory = Factory();
        var registry = new VideoDecoderRegistry();
        registry.Register(factory);
        var clock = new ManualClock();
        var backend = new ManualBackend(recordFrames: 48_000 * 30);
        using var player = new MediaPlayer(new MediaPlayerOptions { Decoders = registry, AudioBackend = backend, Clock = clock, DecodeOnCallerThread = true });
        List<string> expected = Sums("h264-aac");
        player.Open(Path.Combine(Media!, "h264-aac.mp4"));
        player.Update();
        Assert.Null(player.Error);
        player.Play();

        var shown = new List<string>();
        TimeSpan last = TimeSpan.MinValue;
        for (int step = 0; step < 2000 && !player.Ended; step++)
        {
            player.AudioOutput?.Advance(480);
            clock.Advance(TimeSpan.FromMilliseconds(10));
            player.Update();
            if (player.TryGetFrame(out VideoFrame? frame))
            {
                using (frame)
                {
                    if (frame.Timestamp != last)
                    {
                        last = frame.Timestamp;
                        shown.Add(Hash(frame));
                    }
                }
            }
        }

        Assert.True(player.Ended);
        Assert.Null(player.Error);
        Assert.Equal(expected, shown);
        Assert.Equal(0, player.Quality.Dropped);
        var sound = new float[48_000 * 30 * 2];
        Assert.InRange(backend.CopyRecording(sound), 48_000 * 2 * 12, 48_000 * 2 * 13); // samples of two channels
        Assert.True(sound.AsSpan(48_000, 9600).ToArray().Max() > 0.05f);

        player.Pause();
        foreach (int n in (int[])[0, 200, 45, 359, 61, 60, 59])
        {
            player.Seek(TimeSpan.FromSeconds((n + 0.5) / 30));
            player.Update();
            player.Update();
            Assert.False(player.Seeking);
            Assert.True(player.TryGetFrame(out VideoFrame? frame));
            using (frame)
            {
                Assert.Equal(expected[n], Hash(frame));
            }
        }
    }

    // Opening, seeking and several decoders at once, timed; the figures are indicative.
    [Fact]
    public void ManyDecodersOpenAndCloseAndASeekKeepsTheDecoder()
    {
        LinuxVideoDecoderFactory factory = Factory();
        ITestOutputHelper output = TestContext.Current.TestOutputHelper!;
        foreach (string name in (string[])["high720", "high1080"])
        {
            (VideoCodecConfiguration configuration, List<(byte[] Data, bool Key)> packets) = Read(name);
            var open = new List<double>();
            var seek = new List<double>();
            for (int round = 0; round < 10; round++)
            {
                long start = Stopwatch.GetTimestamp();
                using IVideoDecoder decoder = factory.Create(configuration, VideoDecoderOptions.Default);
                First(decoder, packets);
                open.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                for (int i = 0; i < 3; i++)
                {
                    start = Stopwatch.GetTimestamp();
                    decoder.Flush();
                    First(decoder, packets);
                    seek.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
            }

            open.Sort();
            seek.Sort();
            output.WriteLine($"{name}: open to first frame {open[open.Count / 2]:0.0} ms (worst {open[^1]:0.0}), "
                + $"seek to first frame {seek[seek.Count / 2]:0.0} ms (worst {seek[^1]:0.0})");

            long before = Stopwatch.GetTimestamp();
            using (IVideoDecoder decoder = factory.Create(configuration, VideoDecoderOptions.Default))
            {
                int frames = 0;
                for (int i = 0; i < 5; i++)
                {
                    frames += Decode(decoder, packets, hash: false).Count;
                    decoder.Flush();
                }

                output.WriteLine($"{name}: {frames / Stopwatch.GetElapsedTime(before).TotalSeconds:0} frames a second with the copy");
            }
        }

        // Sixteen at once, fed in turn.
        (VideoCodecConfiguration c, List<(byte[] Data, bool Key)> p) = Read("high720");
        IVideoDecoder[] decoders = [.. Enumerable.Range(0, 16).Select(_ => factory.Create(c, VideoDecoderOptions.Default))];
        try
        {
            foreach (IVideoDecoder decoder in decoders)
            {
                First(decoder, p);
            }

            output.WriteLine($"16 decoders of 1280x720 open: {GpuMemory()}");
        }
        finally
        {
            foreach (IVideoDecoder decoder in decoders)
            {
                decoder.Dispose();
            }
        }

        output.WriteLine($"all closed: {GpuMemory()}");
        for (int round = 0; round < 100; round++)
        {
            using IVideoDecoder decoder = factory.Create(c, VideoDecoderOptions.Default);
            First(decoder, p);
        }

        output.WriteLine($"after 100 more opened and closed: {GpuMemory()}");
    }

    // Opens decoders of the largest size until the card has no memory left. It takes all of the card: run it only where
    // nothing else needs it.
    [Fact]
    public void WhenTheCardIsFullTheErrorSaysSoAndFreeingOneHelps()
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable("ONEVIDEO_H264_FILL") != "1", "ONEVIDEO_H264_FILL is not set.");
        LinuxVideoDecoderFactory factory = Factory();
        (VideoCodecConfiguration c, List<(byte[] Data, bool Key)> p) = Read("large");
        var open = new List<IVideoDecoder>();
        try
        {
            Exception? full = null;
            while (full is null && open.Count < 1000)
            {
                IVideoDecoder decoder = factory.Create(c, VideoDecoderOptions.Default);
                open.Add(decoder);
                full = Record.Exception(() => First(decoder, p));
            }

            TestContext.Current.TestOutputHelper!.WriteLine($"{open.Count - 1} decoders, then {full?.GetType().Name}: {full?.Message}");
            Assert.IsType<VideoDecoderBusyException>(full);

            // Two go; the one that was refused gets its turn.
            open[0].Dispose();
            open[1].Dispose();
            open[^1].Flush();
            First(open[^1], p);
        }
        finally
        {
            open.ForEach(d => d.Dispose());
        }
    }

    private static string GpuMemory()
    {
        var start = new ProcessStartInfo("nvidia-smi", "--query-compute-apps=pid,used_memory --format=csv,noheader") { RedirectStandardOutput = true };
        using Process smi = Process.Start(start)!;
        string mine = smi.StandardOutput.ReadToEnd().Split('\n').FirstOrDefault(l => l.StartsWith($"{Environment.ProcessId},", StringComparison.Ordinal)) ?? "none";
        smi.WaitForExit();
        return $"GPU memory of this process (pid, used): {mine}";
    }

    internal static (VideoCodecConfiguration, List<(byte[] Data, bool Key)>) Read(string name)
    {
        using FileMediaSource source = FileMediaSource.Open(Path.Combine(Media!, name + ".mp4"));
        using MediaFile file = MediaFile.Open(source);
        var feed = new FileVideoFeed(file, file.Video!);
        var packets = new List<(byte[], bool)>();
        while (feed.Next() == FeedStatus.Data)
        {
            packets.Add((feed.Current.Data.ToArray(), feed.Current.IsKeyframe));
        }

        return (feed.Configuration, packets);
    }

    // The times are the packets' places: the comparison is of pictures, in the order they come out.
    internal static List<string> Decode(IVideoDecoder decoder, List<(byte[] Data, bool Key)> packets, bool hash = true)
    {
        var frames = new List<string>();
        void Receive()
        {
            while (true)
            {
                if (decoder.TryReceive(out VideoFrame? frame))
                {
                    using (frame)
                    {
                        frames.Add(hash ? Hash(frame) : "");
                    }
                }
                else if (!decoder.IsCatchingUp)
                {
                    return;
                }
            }
        }

        for (int i = 0; i < packets.Count; i++)
        {
            while (!decoder.TrySend(new VideoPacket(packets[i].Data, i * Tick, Tick, packets[i].Key)))
            {
                Receive();
            }

            Receive();
        }

        decoder.Drain();
        Receive();
        return frames;
    }

    internal static void First(IVideoDecoder decoder, List<(byte[] Data, bool Key)> packets)
    {
        for (int i = 0; i < packets.Count; i++)
        {
            decoder.TrySend(new VideoPacket(packets[i].Data, i * Tick, Tick, packets[i].Key));
            if (decoder.TryReceive(out VideoFrame? frame))
            {
                frame.Dispose();
                return;
            }
        }

        Assert.Fail("no frame");
    }

    internal static List<string> Sums(string name) =>
        [.. File.ReadLines(Path.Combine(Media!, name + ".framemd5")).Where(l => !l.StartsWith('#')).Select(l => l.Split(',')[^1].Trim())];

    internal static string Hash(VideoFrame frame)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        for (VideoPlane plane = VideoPlane.Y; plane <= VideoPlane.V; plane++)
        {
            for (int row = 0; row < frame.GetVisible(plane).Height; row++)
            {
                md5.AppendData(frame.GetVisibleRow(plane, row));
            }
        }

        return Convert.ToHexStringLower(md5.GetHashAndReset());
    }
}
