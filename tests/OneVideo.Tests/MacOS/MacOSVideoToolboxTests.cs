using System.Diagnostics;
using RecursiveAI.OneVideo.H264;
using RecursiveAI.OneVideo.MacOS;
using RecursiveAI.OneVideo.Playback;
using RecursiveAI.OneVideo.Tests.Conformance;
using RecursiveAI.OneVideo.Tests.Linux;

namespace RecursiveAI.OneVideo.Tests.MacOS;

/// <summary>
/// The macOS decoder on the system itself. The conformance tests read ONEVIDEO_CORPUS; the others read files made with
/// Linux/make-media.sh and named by ONEVIDEO_H264_MEDIA. Without either, or on another system, the tests are skipped.
/// </summary>
public class MacOSVideoToolboxTests
{
    private static string? Media => Environment.GetEnvironmentVariable("ONEVIDEO_H264_MEDIA");

    private static ITestOutputHelper Output => TestContext.Current.TestOutputHelper!;

    /// <summary>The factory, switched on and ready; the test is skipped where there is no VideoToolbox.</summary>
    private static MacOSVideoDecoderFactory Factory(bool software = false)
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "VideoToolbox is only on macOS.");
        var factory = new MacOSVideoDecoderFactory { H264 = true, SoftwareOnly = software, Log = Output.WriteLine };
        Assert.True(factory.Prepare().Wait(TimeSpan.FromSeconds(10)));
        Assert.True(factory.Supports(new VideoFormatQuery(VideoCodec.H264)), "no H.264 decoder");
        return factory;
    }

    public static TheoryData<string> Streams
    {
        get
        {
            string directory = Path.Combine(Environment.GetEnvironmentVariable("ONEVIDEO_CORPUS") ?? "", "h264");
            TheoryData<string> names = [];
            foreach (string path in Directory.Exists(directory) ? Directory.GetDirectories(directory).Order(StringComparer.Ordinal).ToArray() : [])
            {
                names.Add(Path.GetFileName(path));
            }

            if (names.Count == 0)
            {
                names.Add("(no corpus)");
            }

            return names;
        }
    }

    // The published frames where the folder has them, as raw frames or as published.md5 of the whole file; otherwise the
    // frames of this library's own decoder. Streams outside the scope are refused.
    [Theory]
    [MemberData(nameof(Streams))]
    public void ConformanceStreamMatchesOrIsRefused(string name)
    {
        MacOSVideoDecoderFactory factory = Factory();
        Assert.SkipWhen(name == "(no corpus)", "ONEVIDEO_CORPUS is not set.");
        string[] files = [.. Directory.EnumerateFiles(Path.Combine(Environment.GetEnvironmentVariable("ONEVIDEO_CORPUS")!, "h264", name), "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains("__MACOSX", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
        string? stream = files.FirstOrDefault(f => Path.GetExtension(f).ToLowerInvariant() is ".264" or ".h264" or ".jsv" or ".jvt" or ".avc" or ".26l" or ".bit" or ".jm");
        Assert.SkipWhen(stream is null || name == "alphaconformanceG", "No single bitstream in the folder.");
        Assert.SkipWhen(name == "MR9_BT_B", "The system's decoder gives other pictures for this interlaced stream.");
        List<TestPacket> packets = [.. PacketReaders.AnnexB(File.ReadAllBytes(stream!))];
        packets[0] = packets[0] with { IsKeyframe = true };
        using IVideoDecoder decoder = factory.Create(new VideoCodecConfiguration(VideoCodec.H264), VideoDecoderOptions.Default);
        string? frames = files.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".yuv" or ".qcif")
            .OrderByDescending(f => f.Contains("norpt", StringComparison.Ordinal))
            .ThenByDescending(f => f.Contains("nogray", StringComparison.Ordinal))
            .FirstOrDefault();
        string? sum = files.FirstOrDefault(f => Path.GetFileName(f) == "published.md5");
        try
        {
            Mismatch? mismatch;
            if (frames is not null)
            {
                using FileStream expected = File.OpenRead(frames);
                mismatch = ConformanceHarness.CompareYuv(packets, decoder, expected);
            }
            else if (sum is not null)
            {
                mismatch = ConformanceHarness.CompareStreamMd5(packets, decoder, File.ReadAllText(sum).Trim());
            }
            else
            {
                using var ours = new FileStream(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1 << 20, FileOptions.DeleteOnClose);
                using (IVideoDecoder reference = new H264DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.H264), VideoDecoderOptions.Default))
                {
                    WriteAll(reference, packets, ours);
                }

                ours.Position = 0;
                mismatch = ConformanceHarness.CompareYuv(packets, decoder, ours);
            }

            Assert.True(mismatch is null, $"{name}: {mismatch}");
        }
        catch (UnsupportedVideoException e)
        {
            Assert.SkipWhen(true, e.Feature);
        }
    }

    public static TheoryData<string, bool> Files()
    {
        var files = new TheoryData<string, bool>();
        foreach (string name in (string[])["high720", "high1080", "odd-crop", "small", "interlaced", "sizes", "h264-aac", "large"])
        {
            files.Add(name, false);
            files.Add(name, true);
        }

        return files;
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void EveryFrameMatches(string name, bool software)
    {
        MacOSVideoDecoderFactory factory = Factory(software);
        (VideoCodecConfiguration configuration, List<(byte[] Data, bool Key)> packets) = Read(name);
        using IVideoDecoder decoder = factory.Create(configuration, VideoDecoderOptions.Default);
        List<string> expected = LinuxNvdecTests.Sums(name);
        List<string> actual = LinuxNvdecTests.Decode(decoder, packets);
        Assert.Equal(expected.Count, actual.Count);

        // The system's decoder for interlaced pictures departs from the specification in the chroma of later frames of this file.
        int exact = name == "interlaced" ? 30 : expected.Count;
        Assert.Equal(expected.Take(exact), actual.Take(exact));

        // Again after a seek to the start, on the same decoder.
        decoder.Flush();
        Assert.Equal(actual, LinuxNvdecTests.Decode(decoder, packets));
    }

    [Fact]
    public void PlaysWithItsSoundAndSeeksToTheExactFrame()
    {
        var registry = new VideoDecoderRegistry();
        registry.Register(Factory());
        Assert.SkipWhen(string.IsNullOrEmpty(Media), "ONEVIDEO_H264_MEDIA is not set.");
        using var player = new MediaPlayer(new MediaPlayerOptions { Decoders = registry, Clock = new ManualClock(), DecodeOnCallerThread = true });
        List<string> expected = LinuxNvdecTests.Sums("h264-aac");
        player.Open(Path.Combine(Media!, "h264-aac.mp4"));
        player.Update();
        Assert.Null(player.Error);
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

    // Opening, seeking, several decoders at once and many opened and closed. The figures are indicative.
    [Fact]
    public void ManyDecodersOpenAndCloseAndASeekKeepsTheDecoder()
    {
        MacOSVideoDecoderFactory factory = Factory();
        foreach ((string name, MacOSVideoDecoderFactory with) in (ReadOnlySpan<(string, MacOSVideoDecoderFactory)>)[
            ("high720", factory), ("high1080", factory), ("high1080", Factory(software: true))])
        {
            (VideoCodecConfiguration configuration, List<(byte[] Data, bool Key)> packets) = Read(name);
            var open = new List<double>();
            var seek = new List<double>();
            for (int round = 0; round < 10; round++)
            {
                long start = Stopwatch.GetTimestamp();
                using IVideoDecoder decoder = with.Create(configuration, VideoDecoderOptions.Default);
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
            long before = Stopwatch.GetTimestamp();
            using (IVideoDecoder decoder = with.Create(configuration, VideoDecoderOptions.Default))
            {
                int frames = 0;
                for (int i = 0; i < 5; i++)
                {
                    frames += LinuxNvdecTests.Decode(decoder, packets, hash: false).Count;
                    decoder.Flush();
                }

                Output.WriteLine($"{name}{(with.SoftwareOnly ? " in software" : "")}: open to first frame {open[open.Count / 2]:0.0} ms (worst {open[^1]:0.0}), "
                    + $"seek to first frame {seek[seek.Count / 2]:0.0} ms (worst {seek[^1]:0.0}), {frames / Stopwatch.GetElapsedTime(before).TotalSeconds:0} frames a second with the copy");
            }
        }

        (VideoCodecConfiguration c, List<(byte[] Data, bool Key)> p) = Read("high720");
        List<string> expected = LinuxNvdecTests.Sums("high720");
        Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ =>
        {
            using IVideoDecoder decoder = factory.Create(c, VideoDecoderOptions.Default);
            Assert.Equal(expected, LinuxNvdecTests.Decode(decoder, p));
        });

        // Opened and closed over and over, the process stays the same size.
        void Rounds(int count)
        {
            for (int round = 0; round < count; round++)
            {
                using IVideoDecoder decoder = factory.Create(c, VideoDecoderOptions.Default);
                First(decoder, p);
            }

            GC.Collect();
        }

        Rounds(100);
        long early = Resident();
        Rounds(400);
        long late = Resident();
        Output.WriteLine($"resident after 100 decoders {early >> 20} MB, after 500 {late >> 20} MB");
        Assert.InRange(late - early, long.MinValue, 100L << 20);
    }

    // Damaged and cut streams, in child processes so that a fault inside the system is counted and the run goes on.
    // ONEVIDEO_H264_DAMAGE_MINUTES runs it; ONEVIDEO_H264_DAMAGE is what a child is told.
    [Fact]
    public async Task DamagedStreamsInChildProcessesNeitherCrashNorHang()
    {
        Assert.SkipUnless(double.TryParse(Environment.GetEnvironmentVariable("ONEVIDEO_H264_DAMAGE_MINUTES"), System.Globalization.CultureInfo.InvariantCulture, out double minutes),
            "ONEVIDEO_H264_DAMAGE_MINUTES is not set.");
        Factory();
        string[] names = ["high720", "odd-crop", "small", "interlaced", "sizes", "h264-aac"];
        const int batch = 24;
        long start = Stopwatch.GetTimestamp();
        var failed = new List<string>();
        int rounds = 0;
        for (; Stopwatch.GetElapsedTime(start).TotalMinutes < minutes && failed.Count < 5; rounds++)
        {
            string order = $"{names[rounds % names.Length]};{rounds / names.Length * batch};{batch};{Path.Combine(Path.GetTempPath(), "damage.log")}";
            var info = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
            {
                info.ArgumentList.Add(typeof(MacOSVideoToolboxTests).Assembly.Location);
            }

            info.ArgumentList.Add("-method");
            info.ArgumentList.Add("*MacOSVideoToolboxTests.DamagedStreamsOfOneFile");
            info.Environment["ONEVIDEO_H264_DAMAGE"] = order;
            info.Environment.Remove("ONEVIDEO_H264_DAMAGE_MINUTES");
            using Process child = Process.Start(info)!;
            Task<string> output = child.StandardOutput.ReadToEndAsync();
            Task<string> errors = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit(TimeSpan.FromMinutes(2)))
            {
                child.Kill(entireProcessTree: true);
                failed.Add($"hang: {order}");
                break;
            }

            if (child.ExitCode != 0)
            {
                string text = await output + await errors;
                failed.Add($"exit {child.ExitCode}: {order}: {text[^Math.Min(text.Length, 2000)..]}");
            }
        }

        Output.WriteLine($"{rounds} child processes, up to {rounds * batch} cases, {failed.Count} failed");
        Assert.Empty(failed);
    }

    [Fact]
    public void DamagedStreamsOfOneFile()
    {
        // "name;first seed;count;log file"
        string? order = Environment.GetEnvironmentVariable("ONEVIDEO_H264_DAMAGE");
        Assert.SkipWhen(string.IsNullOrEmpty(order), "ONEVIDEO_H264_DAMAGE is not set.");
        string[] parts = order!.Split(';');
        MacOSVideoDecoderFactory factory = Factory();
        (VideoCodecConfiguration configuration, List<(byte[] Data, bool Key)> packets) = Read(parts[0]);
        (_, List<(byte[] Data, bool Key)> other) = Read("high720");
        int first = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
        int count = int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture);
        for (int seed = first; seed < first + count; seed++)
        {
            string kind = LinuxDamageTests.Kinds[seed % LinuxDamageTests.Kinds.Length];
            string outcome = LinuxDamageTests.Run(factory, configuration, packets, other, kind, new Random(seed));
            File.AppendAllText(parts[3], $"{parts[0]} {seed} {kind} {outcome}\n");
            Assert.False(factory.IsStuck, "the system's decoder stopped answering");
        }
    }

    private static long Resident()
    {
        using Process self = Process.GetCurrentProcess();
        return self.WorkingSet64;
    }

    private static (VideoCodecConfiguration, List<(byte[] Data, bool Key)>) Read(string name)
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Media), "ONEVIDEO_H264_MEDIA is not set.");
        return LinuxNvdecTests.Read(name);
    }

    private static void First(IVideoDecoder decoder, List<(byte[] Data, bool Key)> packets)
    {
        for (int i = 0; i < packets.Count; i++)
        {
            var packet = new VideoPacket(packets[i].Data, TimeSpan.FromTicks(333_333 * (long)i), default, packets[i].Key);
            while (!decoder.TrySend(packet))
            {
                Assert.True(decoder.TryReceive(out VideoFrame? full));
                full.Dispose();
                return;
            }

            if (decoder.TryReceive(out VideoFrame? frame))
            {
                frame.Dispose();
                return;
            }
        }

        Assert.Fail("no frame");
    }

    private static void WriteAll(IVideoDecoder decoder, List<TestPacket> packets, Stream output)
    {
        void Receive()
        {
            while (decoder.TryReceive(out VideoFrame? frame))
            {
                using (frame)
                {
                    ConformanceHarness.Write(frame, output);
                }
            }
        }

        foreach (TestPacket packet in packets)
        {
            while (!decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp, isKeyframe: packet.IsKeyframe)))
            {
                Receive();
            }

            Receive();
        }

        decoder.Drain();
        Receive();
    }
}
