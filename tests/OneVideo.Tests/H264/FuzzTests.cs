using System.Diagnostics;
using RecursiveAI.OneVideo.H264;
using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests.H264;

/// <summary>
/// Mutated conformance streams must end in typed errors or concealed frames, the same ones at every thread count. ONEVIDEO_FUZZ_SECONDS lengthens the run and
/// ONEVIDEO_FUZZ_SEED moves it; a failure names the seed of its case.
/// </summary>
public sealed class FuzzTests
{
    private static readonly string[] Seeds =
    [
        "AUD_MW_E", "BA1_FT_C", "BA3_SVA_C", "BAMQ1_JVC_C", "CABA3_TOSHIBA_E", "CABREF3_Sand_D", "CAMP_MOT_MBAFF_L30", "CAPCM1_Sand_E",
        "CAPM3_Sony_D", "CAWP1_TOSHIBA_E", "CAPCMNL1_Sand_E", "CVFC1_Sony_C", "CVPCMNL1_SVA_C", "CVSEFDFT3_Sony_E", "CVWP5_TOSHIBA_E",
        "FRExt1_Panasonic_D", "PPH10I1_Panasonic_A", "PPH10I5_Panasonic_A", "PPH10I6_Panasonic_A", "PPH10I7_Panasonic_A", "FREH10-2", "FRExt3_Panasonic_E", "FRExt_MMCO4_Sony_B", "HCHP1_HHI_B", "HPCALQ_BRCM_B", "HPCV_BRCM_A", "MIDR_MW_D",
        "MPS_MW_A", "MR1_BT_A", "MR2_TANDBERG_E", "MR3_TANDBERG_B", "MR5_TANDBERG_C", "MV1_BRCM_D", "NRF_MW_E", "SVA_NL2_E", "freh1_b",
        "CACQP3_Sony_D", "cabac_mot_frm0_full", "cavlc_mot_frm0_full_B",
        "CAFI1_SVA_C", "CVFI1_Sony_D", "Sharp_MP_Field_1_B", "CAPA1_TOSHIBA_B", "CVMA1_TOSHIBA_B", "CAMACI3_Sony_C", "CAPAMA3_Sand_F",
        "MR9_BT_B", "MR6_BT_B", "cavlc_mot_mbaff0_full_B", "cabac_mot_picaff0_full", "HPCAMOLQ_BRCM_B", "HPCVMOLQ_BRCM_B",
    ];

    private const int UnitsPerCase = 60;

    private static readonly (string Pixels, string Encoding)[] TenBitEncodings =
    [
        ("yuv420p10le", "-bf 3 -x264-params weightp=2:ref=4"),
        ("yuv420p10le", "-bf 3 -x264-params tff=1:cabac=0:weightp=2:slices=2"),
        ("gray10le", "-bf 2 -x264-params bff=1"),
    ];

    [Fact]
    public void MutatedStreamsNeverEscapeTheTypedErrors()
    {
        string? root = Environment.GetEnvironmentVariable("ONEVIDEO_CORPUS");
        Assert.SkipWhen(string.IsNullOrEmpty(root), "ONEVIDEO_CORPUS is not set.");
        List<TestPacket[]> streams = [];
        foreach (string name in Seeds)
        {
            string directory = Path.Combine(root!, "h264", name);
            string? file = Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                    .FirstOrDefault(f => Path.GetExtension(f).ToLowerInvariant() is ".264" or ".h264" or ".jsv" or ".jvt" or ".avc" or ".26l")
                : null;
            if (file is not null)
            {
                streams.Add([.. PacketReaders.AnnexB(File.ReadAllBytes(file)).Take(UnitsPerCase)]);
            }
        }

        Assert.NotEmpty(streams);

        // 10-bit streams with prediction between pictures, which the conformance suite has little of.
        using Mp4Tests.Scratch scratch = new();
        foreach ((string pixels, string encoding) in TenBitEncodings)
        {
            string file = scratch.Path($"{streams.Count}.h264");
            Mp4Tests.Ffmpeg.Run($"-f lavfi -i testsrc2=size=178x128:rate=30,noise=alls=10:allf=t -frames:v {UnitsPerCase} -pix_fmt {pixels} -c:v libx264 {encoding} -f h264 {file}");
            streams.Add([.. PacketReaders.AnnexB(File.ReadAllBytes(file)).Take(UnitsPerCase)]);
        }
        int seconds = Setting("ONEVIDEO_FUZZ_SECONDS");
        int seed = Setting("ONEVIDEO_FUZZ_SEED");
        Stopwatch clock = Stopwatch.StartNew();
        int cases = seconds > 0 ? int.MaxValue : 210;
        // Threads by default, whatever the machine: ONEVIDEO_THREADS changes how many.
        VideoDecoderOptions options = new()
        {
            MaxWidth = 1920,
            MaxHeight = 1088,
            MaxFrameMemory = 1 << 27,
            ThreadCount = Setting("ONEVIDEO_THREADS") is int threads and > 0 ? threads : 8,
        };
        for (int i = 0; i < cases && (seconds == 0 || clock.Elapsed.TotalSeconds < seconds); i++)
        {
            int current = seed + i;
            try
            {
                int first = current % streams.Count;
                List<string> frames = Run(streams, first, new Random(current), options, out bool flushed);

                // What a flush discards depends on how many pictures were in flight, so those cases are not compared.
                if (!flushed)
                {
                    List<string> alone = Run(streams, first, new Random(current), options with { ThreadCount = 1 }, out _);
                    Assert.True(alone.SequenceEqual(frames), $"seed {current} (stream {first}): {options.ThreadCount} threads gave other frames than one.");
                }
            }
            catch (Exception error) when (error is not VideoException and not Xunit.Sdk.XunitException)
            {
                Assert.Fail($"seed {current} (stream {current % streams.Count}): {error}");
            }
        }
    }

    // A slice that fails after its last macroblock takes it back; the next one must not deblock across the hole.
    [Fact]
    public void DeblocksNoMacroblockThatAFailedSliceTookBack()
    {
        TestPacket[] stream = [.. PacketReaders.AnnexB(File.ReadAllBytes(Corpus.Require("h264/SVA_CL1_E/SVA_CL1_E.264")))];
        byte[] damaged = [.. stream[48].Data];
        Convert.FromHexString("223AD3337C").CopyTo(damaged, 15);
        using IVideoDecoder decoder = new H264DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.H264), new VideoDecoderOptions { ThreadCount = 1 });
        List<string> frames = [];

        foreach (byte[] data in new[] { stream[0].Data, damaged })
        {
            try
            {
                Assert.True(decoder.TrySend(new VideoPacket(data, default)));
            }
            catch (VideoDataException)
            {
            }

            Receive(decoder, frames);
        }

        decoder.Drain();
        Receive(decoder, frames);
        Assert.Equal(2, frames.Count);
    }

    // Every stream of the corpus: progressive, field, macroblock-adaptive and monochrome.
    [Fact]
    public void DamagedStreamsOnSeveralThreads()
    {
        string directory = Path.Combine(Environment.GetEnvironmentVariable("ONEVIDEO_CORPUS") ?? "", "h264");
        Assert.SkipUnless(Directory.Exists(directory), "No H.264 corpus.");
        List<(string, Func<IEnumerable<TestPacket>>)> streams = [];
        foreach (string folder in Directory.GetDirectories(directory).Order(StringComparer.Ordinal))
        {
            foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".264" or ".h264" or ".jsv" or ".jvt" or ".avc" or ".26l" or ".bit" or ".jm" && !f.Contains("__MACOSX", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal).Take(1))
            {
                streams.Add((Path.GetFileName(folder), () => PacketReaders.AnnexB(File.ReadAllBytes(file))));
            }
        }

        // The 10-bit streams are few, so they are listed several times: about a case in four starts at that depth, and
        // carrying on in another stream then often changes it.
        List<(string, Func<IEnumerable<TestPacket>>)> high = [.. streams.Where(s => s.Item1.StartsWith("PPH10", StringComparison.Ordinal) || s.Item1.StartsWith("FREH10", StringComparison.Ordinal))];
        // ONEVIDEO_FUZZ_STREAMS names a directory of further streams, for machines without ffmpeg.
        using Mp4Tests.Scratch scratch = new();
        string? made = Environment.GetEnvironmentVariable("ONEVIDEO_FUZZ_STREAMS");
        if (made is null)
        {
            made = scratch.Path("");
            for (int i = 0; i < TenBitEncodings.Length; i++)
            {
                (string pixels, string encoding) = TenBitEncodings[i];
                Mp4Tests.Ffmpeg.Run($"-f lavfi -i testsrc2=size=178x128:rate=30,noise=all_seed=1:alls=10:allf=t -frames:v {UnitsPerCase} -pix_fmt {pixels} -c:v libx264 {encoding} -f h264 {scratch.Path($"{i}.h264")}");
            }
        }

        foreach (string file in Directory.GetFiles(made, "*.h264").Order(StringComparer.Ordinal))
        {
            byte[] stream = File.ReadAllBytes(file);
            high.Add((Path.GetFileName(file), () => PacketReaders.AnnexB(stream)));
        }

        for (int i = 0; i < 5; i++)
        {
            streams.AddRange(high);
        }

        Fuzzer.Run(new H264DecoderFactory(), VideoCodec.H264, streams, 40);
    }

    private static int Setting(string name) => int.TryParse(Environment.GetEnvironmentVariable(name), out int value) ? value : 0;

    private static List<string> Run(List<TestPacket[]> streams, int first, Random random, VideoDecoderOptions options, out bool flushed)
    {
        List<string> frames = [];
        flushed = false;
        TestPacket[] stream = streams[first];
        using IVideoDecoder decoder = new H264DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.H264), options);
        int rate = random.Next(1, 40);
        for (int i = 0, sent = 0; i < stream.Length && sent < 200; i++, sent++)
        {
            // Now and then carry on in another stream, mostly of another size, at its start or part way in.
            if (random.Next(100) == 0)
            {
                stream = streams[random.Next(streams.Count)];
                i = random.Next(2) == 0 ? 0 : random.Next(stream.Length);
            }

            TestPacket packet = stream[i];
            byte[] data = packet.Data;
            if (random.Next(100) < rate)
            {
                data = Mutate(data, stream, random);
            }

            if (random.Next(200) == 0)
            {
                decoder.Flush();
                flushed = true;
            }

            try
            {
                while (!decoder.TrySend(new VideoPacket(data, packet.Timestamp)))
                {
                    Receive(decoder, frames);
                }
            }
            catch (VideoException)
            {
                // The packet is consumed and the decoder stays usable.
            }

            Receive(decoder, frames);
        }

        decoder.Drain();
        Receive(decoder, frames);
        return frames;
    }

    private static void Receive(IVideoDecoder decoder, List<string> frames)
    {
        while (true)
        {
            VideoFrame? frame;
            try
            {
                if (!decoder.TryReceive(out frame))
                {
                    return;
                }
            }
            catch (VideoException)
            {
                // With threads, a picture's errors arrive here.
                continue;
            }

            using (frame)
            {
                // Reading the whole visible area faults if a frame or its visible rectangle is inconsistent.
                using MemoryStream bytes = new();
                ConformanceHarness.Write(frame, bytes);
                frames.Add($"{Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)))} {frame.IsCorrupt}");
            }
        }
    }

    private static byte[] Mutate(byte[] data, TestPacket[] stream, Random random)
    {
        if (data.Length == 0)
        {
            return data;
        }

        byte[] copy = [.. data];
        switch (random.Next(8))
        {
            case 0: // Bit flips anywhere.
                for (int i = random.Next(1, 8); i > 0; i--)
                {
                    copy[random.Next(copy.Length)] ^= (byte)(1 << random.Next(8));
                }

                return copy;
            case 1: // Bit flips in the headers.
                for (int i = random.Next(1, 4); i > 0; i--)
                {
                    copy[random.Next(Math.Min(copy.Length, 24))] ^= (byte)(1 << random.Next(8));
                }

                return copy;
            case 2: // Truncation.
                return copy[..random.Next(copy.Length)];
            case 3: // Loss.
                return [];
            case 4: // Another access unit's bytes, out of order.
                return stream[random.Next(stream.Length)].Data;
            case 5: // A splice.
                byte[] other = stream[random.Next(stream.Length)].Data;
                return [.. copy[..random.Next(copy.Length)], .. other[random.Next(other.Length)..]];
            case 6: // A run of junk, or of zeros.
            {
                int at = random.Next(copy.Length);
                Span<byte> run = copy.AsSpan(at, random.Next(copy.Length - at));
                if (random.Next(2) == 0)
                {
                    random.NextBytes(run);
                }
                else
                {
                    run.Fill(random.Next(2) == 0 ? (byte)0 : (byte)255);
                }

                return copy;
            }

            default: // Bit flips in every NAL unit's header.
                for (int i = 3; i + 4 < copy.Length; i++)
                {
                    if (copy[i - 3] == 0 && copy[i - 2] == 0 && copy[i - 1] == 1)
                    {
                        copy[i + random.Next(Math.Min(6, copy.Length - i))] ^= (byte)(1 << random.Next(8));
                    }
                }

                return copy;
        }
    }
}
