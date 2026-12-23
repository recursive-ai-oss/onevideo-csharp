using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests.Vp9;

/// <summary>
/// Mutated streams must end in frames or typed errors. <c>ONEVIDEO_FUZZ_ITERATIONS</c> lengthens the run and
/// <c>ONEVIDEO_FUZZ_SEED</c> moves it elsewhere.
/// </summary>
public sealed class Vp9FuzzTests
{
    private static readonly VideoDecoderOptions Limits = new() { MaxWidth = 2048, MaxHeight = 2048, MaxPixels = 1 << 20 };

    [Theory]
    [InlineData("vp90-2-02-size-66x66.webm", 1500)]
    [InlineData("vp90-2-03-size-226x226.webm", 200)]
    [InlineData("vp90-2-05-resize.ivf", 100)]
    [InlineData("vp90-2-16-intra-only.webm", 30)]
    [InlineData("vp90-2-22-svc_1280x720_3.ivf", 10)]
    [InlineData("vp90-2-13-largescaling.webm", 10)]
    public void SurvivesMutatedStreams(string vector, int iterations)
    {
        List<TestPacket> packets = Vp9TestStreams.Load(vector);
        iterations = Setting("ONEVIDEO_FUZZ_ITERATIONS", 1) * iterations;
        int seed = Setting("ONEVIDEO_FUZZ_SEED", 1);
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            Random random = new((seed * 1_000_003) + iteration);
            try
            {
                Run(packets, random);
            }
            catch (Exception exception)
            {
                Assert.Fail($"Seed {seed}, iteration {iteration}: {exception}");
            }
        }
    }

    // The 10 and 12-bit paths, and packets whose alpha data is damaged, missing or another frame's.
    [Theory]
    [InlineData(10, 1)]
    [InlineData(10, 8)]
    [InlineData(12, 8)]
    [InlineData(8, 1)]
    [InlineData(8, 8)]
    public void SurvivesMutatedProfile2AndAlphaStreams(int depth, int threads)
    {
        List<TestPacket> packets = [.. Vp8.Vp8DecoderTests.WebM(depth == 10 ? Vp9Streams.Depth10 : depth == 12 ? Vp9Streams.Depth12 : Vp9Streams.Alpha)];
        int iterations = Setting("ONEVIDEO_FUZZ_ITERATIONS", 1) * 250;
        int seed = Setting("ONEVIDEO_FUZZ_SEED", 1);
        VideoDecoderOptions options = Limits with { ThreadCount = threads };
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            Random random = new((seed * 1_000_003) + iteration);
            try
            {
                Run(packets, random, options);
            }
            catch (Exception exception)
            {
                Assert.Fail($"Seed {seed}, iteration {iteration}: {exception}");
            }
        }
    }

    [Fact]
    public void SurvivesNoise()
    {
        Random random = new(1);
        using IVideoDecoder decoder = Vp9TestStreams.CreateDecoder(Limits);
        byte[] key = [0x82, 0x49, 0x83, 0x42, 0x20];
        for (int iteration = 0; iteration < 5000; iteration++)
        {
            byte[] data = new byte[random.Next(1, 400)];
            random.NextBytes(data);
            if (iteration % 2 == 0 && data.Length > 8)
            {
                // A key frame start and a small size, so the noise reaches the headers and tiles.
                key.CopyTo(data, 0);
                data[4] = 0x20;
                data[5] = 0x03;
                data[6] = (byte)random.Next(256);
                data[7] = 0x00;
                data[8] = 0x30;
            }

            Send(decoder, data);
        }
    }

    [Fact]
    public void DamagedStreamsOnSeveralThreads()
    {
        List<(string, Func<IEnumerable<TestPacket>>)> streams =
        [
            ("alpha", () => Vp8.Vp8DecoderTests.WebM(Vp9Streams.Alpha)),
            ("10-bit", () => Vp8.Vp8DecoderTests.WebM(Vp9Streams.Depth10)),
            ("12-bit", () => Vp8.Vp8DecoderTests.WebM(Vp9Streams.Depth12)),
        ];
        string directory = Path.Combine(Environment.GetEnvironmentVariable("ONEVIDEO_CORPUS") ?? "", "vp9");
        if (Directory.Exists(directory))
        {
            streams.AddRange(Directory.GetFiles(directory)
                .Where(f => Path.GetExtension(f) is ".webm" or ".ivf").Order(StringComparer.Ordinal)
                .Select(f => (Path.GetFileName(f), (Func<IEnumerable<TestPacket>>)(() => Vp9TestStreams.Packets(f)))));
        }

        Fuzzer.Run(new RecursiveAI.OneVideo.Vp9.Vp9DecoderFactory(), VideoCodec.Vp9, streams, 40);
    }

    // A blanked frame writes no motion vectors, so the next one reads what a flush has to have dropped.
    [Fact]
    public void AfterAFlushDamagedFramesDecodeAsOnANewDecoder()
    {
        List<TestPacket> packets = Vp9TestStreams.Load("vp90-2-02-size-18x16.webm");
        byte[] before = [.. packets[1].Data];
        Convert.FromHexString("8DCCAD936E").CopyTo(before, 15);
        byte[] key = [.. packets[0].Data];
        key[14] = 0xB3;
        byte[] last = [.. packets[9].Data];
        last.AsSpan(44, last.Length - 44 - 67).Clear();
        using IVideoDecoder used = Vp9TestStreams.CreateDecoder(new VideoDecoderOptions { ThreadCount = 1 });
        using IVideoDecoder fresh = Vp9TestStreams.CreateDecoder(new VideoDecoderOptions { ThreadCount = 1 });

        Pictures(used, [packets[0].Data, before]);
        used.Flush();
        byte[][] after = [key, packets[4].Data, packets[5].Data, packets[6].Data, last];

        Assert.Equal(Pictures(fresh, after), Pictures(used, after));
    }

    private static List<string> Pictures(IVideoDecoder decoder, byte[][] packets)
    {
        List<string> pictures = [];
        foreach (byte[] data in packets)
        {
            try
            {
                Assert.True(decoder.TrySend(new VideoPacket(data, default)));
            }
            catch (VideoException)
            {
            }

            try
            {
                while (decoder.TryReceive(out VideoFrame? frame))
                {
                    using (frame)
                    {
                        using MemoryStream bytes = new();
                        ConformanceHarness.Write(frame, bytes);
                        pictures.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes.ToArray())));
                    }
                }
            }
            catch (VideoException)
            {
            }
        }

        return pictures;
    }

    private static int Setting(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out int value) ? value : fallback;

    private static void Run(List<TestPacket> packets, Random random, VideoDecoderOptions? options = null)
    {
        using IVideoDecoder decoder = Vp9TestStreams.CreateDecoder(options ?? Limits);
        int count = Math.Min(packets.Count, 4 + random.Next(20));
        for (int i = 0; i < count; i++)
        {
            byte[] data = packets[i].Data;

            // The first frame is mostly left alone, so that later ones have references.
            if (random.Next(i == 0 ? 4 : 2) == 0)
            {
                data = Mutate(data, packets, random);
            }

            byte[]? alpha = packets[i].Alpha;
            if (alpha is not null && random.Next(3) == 0)
            {
                alpha = random.Next(5) == 0 ? null : Mutate(alpha, packets, random);
            }

            if (random.Next(16) != 0)
            {
                Send(decoder, data, alpha);
            }
        }
    }

    private static byte[] Mutate(byte[] original, List<TestPacket> packets, Random random)
    {
        byte[] data = [.. original];
        switch (random.Next(5))
        {
            case 0:
                return data[..random.Next(data.Length)];
            case 1:
                // Flips in the headers.
                for (int i = random.Next(1, 6); i > 0; i--)
                {
                    data[random.Next(Math.Min(data.Length, 24))] ^= (byte)(1 << random.Next(8));
                }

                break;
            case 2:
                for (int i = random.Next(1, 20); i > 0; i--)
                {
                    data[random.Next(data.Length)] ^= (byte)random.Next(1, 256);
                }

                break;
            case 3:
                random.NextBytes(data.AsSpan(random.Next(data.Length)));
                break;
            default:
                // The head of one packet on the body of another.
                byte[] other = packets[random.Next(packets.Count)].Data;
                int cut = random.Next(1, Math.Min(32, data.Length + 1));
                return [.. data.AsSpan(0, cut), .. other.AsSpan(Math.Min(cut, other.Length))];
        }

        return data;
    }

    private static void Send(IVideoDecoder decoder, byte[] data, byte[]? alpha = null)
    {
        try
        {
            Assert.True(decoder.TrySend(new VideoPacket(data, default, alphaData: alpha)));
        }
        catch (VideoException)
        {
        }

        // With several threads a frame's errors arrive with it.
        while (true)
        {
            try
            {
                if (!decoder.TryReceive(out VideoFrame? frame))
                {
                    break;
                }

                frame.Dispose();
            }
            catch (VideoException)
            {
            }
        }
    }
}
