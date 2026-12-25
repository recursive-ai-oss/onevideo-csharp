using System.Diagnostics;
using OneAudio.Devices;
using RecursiveAI.OneMedia;
using RecursiveAI.OneVideo.Playback;
using RecursiveAI.OneVideo.Tests.Linux;
using RecursiveAI.OneVideo.Windows;

namespace RecursiveAI.OneVideo.Tests.Windows;

/// <summary>
/// The Windows decoder on the system's own, against ffmpeg's checksum of every frame. Linux/make-media.sh makes the files;
/// off Windows, or without ONEVIDEO_H264_MEDIA, these are skipped.
/// </summary>
public class WindowsSystemTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromTicks(333_333);

    private static string? Media => Environment.GetEnvironmentVariable("ONEVIDEO_H264_MEDIA");

    /// <summary>The factory, switched on and ready; the test is skipped where there is nothing to run it on.</summary>
    internal static WindowsVideoDecoderFactory Factory(bool softwareOnly = false)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "This is about Windows.");
        Assert.SkipWhen(string.IsNullOrEmpty(Media), "ONEVIDEO_H264_MEDIA is not set; see Linux/make-media.sh.");
        var factory = new WindowsVideoDecoderFactory { H264 = true, SoftwareOnly = softwareOnly, Log = TestContext.Current.TestOutputHelper!.WriteLine };
        SpinWait.SpinUntil(() => factory.Prepare().IsCompleted);
        Assert.True(factory.Supports(new VideoFormatQuery(VideoCodec.H264)), "no H.264 decoder here");
        return factory;
    }

    public static TheoryData<string, bool> Files()
    {
        var files = new TheoryData<string, bool>();
        foreach (string name in (string[])[
            "high720", "high1080", "odd-crop", "small", "large", "interlaced", "sizes", "h264-aac", "BA1_Sony_D", "BANM_MW_D",
            "BA1_FT_C", "CAMA1_Sony_C", "MR1_BT_A", "MR1_MW_A", "MR3_TANDBERG_B", "CVFI1_Sony_D",
            "FRExt1_Panasonic_D", "alphaconformanceG", "CAFI1_SVA_C", "CAMP_MOT_MBAFF_L30", "CAMANL3_Sand_E"])
        {
            files.Add(name, false);
            files.Add(name, true);
        }

        return files;
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void EveryFrameMatches(string name, bool softwareOnly)
    {
        WindowsVideoDecoderFactory factory = Factory(softwareOnly);
        (VideoCodecConfiguration configuration, List<(byte[] Data, bool Key)> packets) = LinuxNvdecTests.Read(name);
        using IVideoDecoder decoder = factory.Create(configuration, VideoDecoderOptions.Default);
        List<string> expected = LinuxNvdecTests.Sums(name);
        List<string> actual = LinuxNvdecTests.Decode(decoder, packets);
        Assert.Equal(expected.Count, actual.Count);
        Assert.Equal(expected, actual);

        // The same again after a seek back to the start.
        decoder.Flush();
        Assert.Equal(expected, LinuxNvdecTests.Decode(decoder, packets));
    }

    // Cropped at the left and top, which the system's software decoder gets wrong.
    [Fact]
    public void CroppingAtTheLeftAndTopIsRefused()
    {
        WindowsVideoDecoderFactory factory = Factory(softwareOnly: true);
        (VideoCodecConfiguration configuration, List<(byte[] Data, bool Key)> packets) = LinuxNvdecTests.Read("CVFC1_Sony_C");
        using IVideoDecoder decoder = factory.Create(configuration, VideoDecoderOptions.Default);
        Assert.Throws<UnsupportedVideoException>(() => LinuxNvdecTests.Decode(decoder, packets));
    }

    [Theory]
    [InlineData("high720")]
    [InlineData("h264-aac")]
    [InlineData("interlaced")]
    public void PicturesComeInPresentationOrderWithTheirPacketsTimes(string name)
    {
        WindowsVideoDecoderFactory factory = Factory();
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
                using (frame)
                {
                    given.Add(frame.Timestamp);
                }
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
        WindowsVideoDecoderFactory factory = Factory();
        var registry = new VideoDecoderRegistry();
        registry.Register(factory);
        var clock = new ManualClock();
        var backend = new ManualBackend(recordFrames: 48_000 * 30);
        using var player = new MediaPlayer(new MediaPlayerOptions { Decoders = registry, AudioBackend = backend, Clock = clock, DecodeOnCallerThread = true });
        List<string> expected = LinuxNvdecTests.Sums("h264-aac");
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
                        shown.Add(LinuxNvdecTests.Hash(frame));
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
                Assert.Equal(expected[n], LinuxNvdecTests.Hash(frame));
            }
        }
    }

    // Opening, seeking and several decoders at once, timed; the figures are indicative.
    [Fact]
    public void ManyDecodersOpenAndCloseAndASeekKeepsTheDecoder()
    {
        WindowsVideoDecoderFactory factory = Factory();
        ITestOutputHelper output = TestContext.Current.TestOutputHelper!;
        foreach (string name in (string[])["high720", "high1080"])
        {
            (VideoCodecConfiguration configuration, List<(byte[] Data, bool Key)> packets) = LinuxNvdecTests.Read(name);
            var open = new List<double>();
            var seek = new List<double>();
            for (int round = 0; round < 10; round++)
            {
                long start = Stopwatch.GetTimestamp();
                using IVideoDecoder decoder = factory.Create(configuration, VideoDecoderOptions.Default);
                LinuxNvdecTests.First(decoder, packets);
                open.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                for (int i = 0; i < 3; i++)
                {
                    start = Stopwatch.GetTimestamp();
                    decoder.Flush();
                    LinuxNvdecTests.First(decoder, packets);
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
                    frames += LinuxNvdecTests.Decode(decoder, packets, hash: false).Count;
                    decoder.Flush();
                }

                output.WriteLine($"{name}: {frames / Stopwatch.GetElapsedTime(before).TotalSeconds:0} frames a second with the copy");
            }
        }

        // Sixteen at once, then a hundred one after another: nothing is to stay behind.
        (VideoCodecConfiguration c, List<(byte[] Data, bool Key)> p) = LinuxNvdecTests.Read("high720");
        IVideoDecoder[] decoders = [.. Enumerable.Range(0, 16).Select(_ => factory.Create(c, VideoDecoderOptions.Default))];
        try
        {
            foreach (IVideoDecoder decoder in decoders)
            {
                LinuxNvdecTests.First(decoder, p);
            }

            output.WriteLine($"16 decoders of 1280x720 open: {Usage()}");
        }
        finally
        {
            foreach (IVideoDecoder decoder in decoders)
            {
                decoder.Dispose();
            }
        }

        output.WriteLine($"all closed: {Usage()}");
        for (int round = 0; round < 300; round++)
        {
            using (IVideoDecoder decoder = factory.Create(c, VideoDecoderOptions.Default))
            {
                LinuxNvdecTests.First(decoder, p);
            }

            if (round % 100 == 99)
            {
                output.WriteLine($"after {round + 1} more opened and closed: {Usage()}");
            }
        }
    }

    // What the process holds, the driver's share of it included.
    private static string Usage()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        using Process me = Process.GetCurrentProcess();
        return $"{me.PrivateMemorySize64 >> 20} MB private, {me.HandleCount} handles, {me.Threads.Count} threads";
    }
}
