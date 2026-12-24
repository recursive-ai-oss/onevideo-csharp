using System.Security.Cryptography;
using RecursiveAI.OneVideo.Av1;
using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests.Av1;

public sealed class Av1DecoderTests
{
    private static IVideoDecoder Create(int threads = 0) =>
        new Av1DecoderFactory().Create(
            new VideoCodecConfiguration(VideoCodec.Av1), VideoDecoderOptions.Default with { ThreadCount = threads });

    private static List<TestPacket> Packets(byte[] ivf) => [.. PacketReaders.Ivf(ivf)];

    private static (byte[] Stream, string[] Checksums) Get(string name) => name switch
    {
        "inter" => (Av1Streams.Inter, Av1Streams.InterChecksums),
        "full" => (Av1Streams.FullChroma, Av1Streams.FullChromaChecksums),
        "half" => (Av1Streams.HalfWidthChroma, Av1Streams.HalfWidthChromaChecksums),
        "screen" => (Av1Streams.Screen, Av1Streams.ScreenChecksums),
        "filtered" => (Av1Streams.Filtered, Av1Streams.FilteredChecksums),
        "grain" => Vector("av1/av1-1-b8-23-film_grain-50.ivf"),
        _ => (Av1Streams.TenBit, Av1Streams.TenBitChecksums),
    };

    // A vector of the corpus: the test is skipped without it.
    private static (byte[] Stream, string[] Checksums) Vector(string name)
    {
        string path = Corpus.Require(name);
        return (File.ReadAllBytes(path), ConformanceHarness.ParseChecksums(File.ReadAllText(path + ".md5")));
    }

    [Theory]
    [InlineData("inter", 1)]
    [InlineData("inter", 8)]
    [InlineData("screen", 1)]
    [InlineData("screen", 8)]
    [InlineData("tenbit", 1)]
    [InlineData("tenbit", 8)]
    [InlineData("filtered", 1)]
    [InlineData("filtered", 8)]
    [InlineData("full", 1)]
    [InlineData("full", 8)]
    [InlineData("half", 1)]
    [InlineData("half", 8)]
    public void OutputIsBitExact(string name, int threads)
    {
        (byte[] stream, string[] checksums) = Get(name);
        using IVideoDecoder decoder = Create(threads);

        Assert.Null(ConformanceHarness.CompareFrameMd5(Packets(stream), decoder, checksums));
    }

    // Little frame memory, so that a frame lost by a flush or left behind would run it out.
    [Theory]
    [InlineData("inter")]
    [InlineData("grain")]
    public void FlushAndDisposeWithPicturesInFlightLeaveNothingBehind(string name)
    {
        (byte[] stream, string[] checksums) = Get(name);
        List<TestPacket> packets = Packets(stream);
        VideoDecoderOptions options = new() { ThreadCount = 8, MaxFrameMemory = 64 << 20 };
        using IVideoDecoder decoder = new Av1DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.Av1), options);
        for (int round = 0; round < 200; round++)
        {
            foreach (TestPacket packet in packets.Take(1 + (round % packets.Count)))
            {
                while (!decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)))
                {
                    Drop(decoder);
                }
            }

            if (round % 2 == 0)
            {
                decoder.Drain();
            }

            decoder.Flush();
            Assert.False(decoder.TryReceive(out _));

            using IVideoDecoder other = new Av1DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.Av1), options);
            Assert.True(other.TrySend(new VideoPacket(packets[0].Data, default)));
        }

        Assert.Null(ConformanceHarness.CompareFrameMd5(packets, decoder, checksums));
    }

    [Fact]
    public void AcceptsAnAv1cRecord()
    {
        // The first temporal unit: a temporal delimiter (2 bytes), then the sequence header OBU with a one byte size.
        byte[] first = Packets(Av1Streams.Inter)[0].Data;
        Assert.Equal(0x0A, first[2]);
        byte[] record = [0x81, 0x00, 0x0C, 0x00, .. first.AsSpan(2, 2 + first[3])];
        using IVideoDecoder decoder = new Av1DecoderFactory().Create(
            new VideoCodecConfiguration(VideoCodec.Av1) { Data = record }, VideoDecoderOptions.Default);

        Assert.Null(ConformanceHarness.CompareFrameMd5(Packets(Av1Streams.Inter), decoder, Av1Streams.InterChecksums));
    }

    [Fact]
    public void DecodesAgainAfterFlushAndAcrossSizeAndDepthChanges()
    {
        using IVideoDecoder decoder = Create();

        // Leave a decode half way, with frames still queued, as a seek does.
        foreach (TestPacket packet in Packets(Av1Streams.Inter).Take(3))
        {
            Assert.True(decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)));
        }

        decoder.Flush();
        Assert.False(decoder.TryReceive(out _));
        Assert.Null(ConformanceHarness.CompareFrameMd5(Packets(Av1Streams.Inter), decoder, Av1Streams.InterChecksums));

        // Drain ended the stream; the next one has another size, then another bit depth, without a flush between them.
        decoder.Flush();
        List<TestPacket> both = [.. Packets(Av1Streams.Screen), .. Packets(Av1Streams.TenBit)];
        string[] checksums = [.. Av1Streams.ScreenChecksums, .. Av1Streams.TenBitChecksums];
        Assert.Null(ConformanceHarness.CompareFrameMd5(both, decoder, checksums));
    }

    [Fact]
    public void WaitsForAKeyFrameAfterFlush()
    {
        using IVideoDecoder decoder = Create();
        List<TestPacket> packets = Packets(Av1Streams.Inter);
        Assert.True(decoder.TrySend(new VideoPacket(packets[0].Data, default)));
        decoder.Flush();

        Assert.True(decoder.TrySend(new VideoPacket(packets[2].Data, default)));

        Assert.False(decoder.TryReceive(out _));
    }

    // The same cases at 1 and 8 threads: errors reach the caller later with threads, but the pictures are the same, which
    // they would not be if one held samples nothing had written. ONEVIDEO_FUZZ_SECONDS lengthens the run.
    [Theory]
    [InlineData("inter")]
    [InlineData("screen")]
    [InlineData("tenbit")]
    [InlineData("filtered")]
    [InlineData("grain")]
    [InlineData("full")]
    [InlineData("half")]
    public void DamagedStreamsGiveTheSamePicturesAtEveryThreadCount(string name)
    {
        List<TestPacket> packets = Packets(Get(name).Stream);
        _ = int.TryParse(Environment.GetEnvironmentVariable("ONEVIDEO_FUZZ_SECONDS"), out int seconds);
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        VideoDecoderOptions options = new() { MaxWidth = 512, MaxHeight = 512, ThreadCount = 1 };
        using IVideoDecoder one = new Av1DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.Av1), options);
        using IVideoDecoder many = new Av1DecoderFactory().Create(
            new VideoCodecConfiguration(VideoCodec.Av1), options with { ThreadCount = 8 });
        using MemoryStream bytes = new();
        for (int round = 0; round < 300 || watch.Elapsed.TotalSeconds < seconds / 4.0; round++)
        {
            Random random = new(round);
            List<TestPacket> damaged = [.. packets.Select(packet => Damage(packet, random))];
            List<string> expected = Decode(one, damaged, bytes);
            List<string> actual = Decode(many, damaged, bytes);

            Assert.True(expected.SequenceEqual(actual), $"Round {round}: {expected.Count} and {actual.Count} pictures differ.");
        }
    }

    private static readonly string[] FuzzStreams = ["inter", "screen", "tenbit", "filtered", "full", "half"];

    private static readonly string[] FuzzSets =
        ["av1", "argon/profile0_core/streams", "argon/profile0_core_special/streams", "argon/profile0_not_annexb/streams", "argon/profile_switching/streams",
            "argon/profile1_core/streams", "argon/profile1_core_special/streams", "argon/profile1_not_annexb/streams",
            "argon/profile2_core/streams", "argon/profile2_core_special/streams", "argon/profile2_not_annexb_special/streams"];

    // Professional profile, 4:2:2 and monochrome at 8 and 10 bits with film grain, as video and as single pictures, made
    // from a generated pattern by libaom. It writes no Professional monochrome, so those are its Main profile streams with
    // the profile number changed, which another decoder accepts.
    private static readonly string[] ProfessionalStreams =
        [.. from format in (string[])["half8", "half10", "mono8", "mono10"] from kind in (string[])["grain", "still"] select $"{format}-{kind}.ivf"];

    [Fact]
    public void DamagedStreamsOnSeveralThreads() => Fuzz(FuzzStreams, FuzzSets);

    // The same for the Professional profile alone, which is a small part of the streams above.
    [Fact]
    public void DamagedProfessionalStreamsOnSeveralThreads() => Fuzz(
        ["half"],
        ["argon/profile2_core/streams", "argon/profile2_core_special/streams", "argon/profile2_not_annexb_special/streams", "argon/profile2_stress/streams"]);

    private static void Fuzz(string[] names, string[] sets)
    {
        List<(string, Func<IEnumerable<TestPacket>>)> streams = [.. names
            .Select(name => (name, (Func<IEnumerable<TestPacket>>)(() => PacketReaders.Ivf(Get(name).Stream)))),
            .. ProfessionalStreams.Select(name => (name, (Func<IEnumerable<TestPacket>>)(() =>
                PacketReaders.Ivf(File.ReadAllBytes(Data(name)))))),
            ("hidden-key.ivf", () => PacketReaders.Ivf(File.ReadAllBytes(Data("hidden-key.ivf"))))];
        string root = Environment.GetEnvironmentVariable("ONEVIDEO_CORPUS") ?? "";
        foreach (string set in sets)
        {
            string directory = Path.Combine(root, set);
            if (Directory.Exists(directory))
            {
                // The first pictures of the large Argon streams take too long to be worth their reach.
                streams.AddRange(Directory.GetFiles(directory)
                    .Where(f => Path.GetExtension(f) is ".ivf" or ".mkv" or ".obu" && new FileInfo(f).Length < 2_000_000).Order(StringComparer.Ordinal)
                    .Select(f => (Path.GetFileName(f), (Func<IEnumerable<TestPacket>>)(() => Av1ConformanceTests.Packets(f)))));
            }
        }

        Fuzzer.Run(new Av1DecoderFactory(), VideoCodec.Av1, streams, 40);
    }

    // One thread never reads what follows a damaged frame in its packet, so a key frame there is not one to go on from.
    [Fact]
    public void ADamagedFrameTakesTheRestOfItsPacketAtEveryThreadCount()
    {
        VideoDecoderOptions options = new() { MaxWidth = 512, MaxHeight = 512, ThreadCount = 1 };
        using IVideoDecoder one = new Av1DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.Av1), options);
        using IVideoDecoder many = new Av1DecoderFactory().Create(
            new VideoCodecConfiguration(VideoCodec.Av1), options with { ThreadCount = 8 });
        using MemoryStream bytes = new();
        List<TestPacket> packets = Packets(Av1Streams.Screen);

        // Zeros from here on fail the key frame in its tile, past everything read before the threads start.
        byte[] damaged = [.. packets[0].Data];
        damaged.AsSpan(363).Clear();
        List<TestPacket> both = [packets[0] with { Data = [.. damaged, .. packets[0].Data] }, packets[1]];

        Assert.Equal(Decode(one, both, bytes), Decode(many, both, bytes));
    }

    // The stream is two groups of four 4:2:2 frames from libaom, with the second key frame made a hidden one that replaces
    // the last reference slot only; another decoder accepts it. The frames after it also use the other slots, which after
    // damage before it must be empty at every thread count, not hold the pictures from before the damage.
    [Fact]
    public void AHiddenKeyFrameAfterDamageStartsFromEmptySlotsAtEveryThreadCount()
    {
        List<TestPacket> sound = [.. PacketReaders.Ivf(File.ReadAllBytes(Data("hidden-key.ivf")))];
        VideoDecoderOptions options = new() { MaxWidth = 512, MaxHeight = 512, ThreadCount = 1 };
        using IVideoDecoder one = new Av1DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.Av1), options);
        using IVideoDecoder many = new Av1DecoderFactory().Create(
            new VideoCodecConfiguration(VideoCodec.Av1), options with { ThreadCount = 8 });
        using MemoryStream bytes = new();
        for (int round = 0; round < 400; round++)
        {
            // Noise over the end of a frame before the hidden key frame. In 4:2:2 much of it gives block sizes there are none
            // of, found only as the tiles are decoded.
            Random random = new(round);
            int damaged = round % 4;
            List<TestPacket> packets = [.. sound];
            byte[] data = [.. packets[damaged].Data];
            random.NextBytes(data.AsSpan(random.Next(data.Length / 8, data.Length)));
            packets[damaged] = packets[damaged] with { Data = data };

            List<string> expected = DecodeReceivingLate(one, packets, bytes);
            List<string> actual = DecodeReceivingLate(many, packets, bytes);

            Assert.True(expected.SequenceEqual(actual), $"Round {round}: {expected.Count} and {actual.Count} pictures.");
        }
    }

    // Receives only when the decoder is full, so that damage is found as late as it can be.
    private static List<string> DecodeReceivingLate(IVideoDecoder decoder, List<TestPacket> packets, MemoryStream bytes)
    {
        List<string> pictures = [];
        bool Receive()
        {
            try
            {
                if (!decoder.TryReceive(out VideoFrame? frame))
                {
                    return false;
                }

                using (frame)
                {
                    bytes.SetLength(0);
                    ConformanceHarness.Write(frame, bytes);
                    pictures.Add($"{frame.Timestamp.Ticks} {Convert.ToHexString(MD5.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)))}");
                }
            }
            catch (VideoException)
            {
            }

            return true;
        }

        decoder.Flush();
        for (int i = 0; i < packets.Count; i++)
        {
            try
            {
                while (!decoder.TrySend(new VideoPacket(packets[i].Data, TimeSpan.FromTicks(i))))
                {
                    Receive();
                }
            }
            catch (VideoException)
            {
            }
        }

        decoder.Drain();
        while (Receive())
        {
        }

        return pictures;
    }

    private static string Data(string name) => Path.Combine(AppContext.BaseDirectory, "Av1", "Data", name);

    private static TestPacket Damage(TestPacket packet, Random random)
    {
        byte[] data = [.. packet.Data];
        if (random.Next(4) == 0 && data.Length > 0)
        {
            for (int i = random.Next(1, 5); i > 0; i--)
            {
                data[random.Next(data.Length)] ^= (byte)(1 << random.Next(8));
            }

            if (random.Next(8) == 0)
            {
                data = data[..random.Next(data.Length)];
            }
        }

        return packet with { Data = data };
    }

    // The checksums of every picture up to the end of the stream; only VideoException may come out of the decoder.
    private static List<string> Decode(IVideoDecoder decoder, List<TestPacket> packets, MemoryStream bytes)
    {
        List<string> pictures = [];
        void Receive()
        {
            while (true)
            {
                try
                {
                    if (!decoder.TryReceive(out VideoFrame? frame))
                    {
                        return;
                    }

                    using (frame)
                    {
                        bytes.SetLength(0);
                        ConformanceHarness.Write(frame, bytes);
                        pictures.Add(Convert.ToHexString(MD5.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length))));
                    }
                }
                catch (VideoException)
                {
                }
            }
        }

        decoder.Flush();
        foreach (TestPacket packet in packets)
        {
            try
            {
                while (!decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)))
                {
                    Receive();
                }
            }
            catch (VideoException)
            {
            }

            Receive();
        }

        decoder.Drain();
        Receive();
        return pictures;
    }

    // With threads the pools grow to whatever the busiest moment needs, which timing decides, so one round in many must do
    // without allocating rather than the last.
    [Theory]
    [InlineData("inter", 1)]
    [InlineData("filtered", 1)]
    [InlineData("inter", 8)]
    [InlineData("filtered", 8)]
    [InlineData("grain", 1)]
    [InlineData("grain", 8)]
    public void SteadyStateDecodingAllocatesNothing(string name, int threads)
    {
        List<TestPacket> packets = Packets(Get(name).Stream);
        using IVideoDecoder decoder = Create(threads);
        List<long> rounds = [];
        for (int round = 0; round < 40; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            foreach (TestPacket packet in packets)
            {
                while (!decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)))
                {
                    Drop(decoder);
                }

                Drop(decoder);
            }

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            rounds.Add(allocated);
            if (round >= 3 && allocated == 0)
            {
                return;
            }
        }

        Assert.Fail($"Every round allocated: {string.Join(' ', rounds)}");
    }

    private static void Drop(IVideoDecoder decoder)
    {
        while (decoder.TryReceive(out VideoFrame? frame))
        {
            frame.Dispose();
        }
    }
}
