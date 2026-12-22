using System.Security.Cryptography;
using RecursiveAI.OneVideo.Tests.Conformance;
using RecursiveAI.OneVideo.Vp9;

namespace RecursiveAI.OneVideo.Tests.Vp9;

public sealed class Vp9DecoderTests
{
    [Fact]
    public void SupportsProfiles0And2()
    {
        Vp9DecoderFactory factory = new();

        Assert.True(factory.Supports(new VideoFormatQuery(VideoCodec.Vp9)));
        Assert.True(factory.Supports(new VideoFormatQuery(VideoCodec.Vp9) { Profile = 0, BitDepth = 8, Subsampling = ChromaSubsampling.Yuv420 }));
        Assert.True(factory.Supports(new VideoFormatQuery(VideoCodec.Vp9) { Profile = 2, BitDepth = 12 }));
        Assert.True(factory.Supports(new VideoFormatQuery(VideoCodec.Vp9) { BitDepth = 10 }));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.Vp8)));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.Vp9) { Profile = 0, BitDepth = 10 }));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.Vp9) { Profile = 2, BitDepth = 8 }));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.Vp9) { Profile = 1 }));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.Vp9) { Subsampling = ChromaSubsampling.Yuv444 }));
    }

    [Theory]
    [InlineData(0xa0, "VP9 profile 1")]
    [InlineData(0xb0, "VP9 profile 3")]
    public void NamesAnUnsupportedProfile(int firstByte, string feature)
    {
        using IVideoDecoder decoder = Vp9TestStreams.CreateDecoder();

        UnsupportedVideoException error = Assert.Throws<UnsupportedVideoException>(
            () => decoder.TrySend(new VideoPacket([(byte)firstByte, 0, 0, 0], default)));

        Assert.Equal(feature, error.Feature);
    }

    [Fact]
    public void RefusesAPictureBeyondTheLimitsBeforeAllocatingIt()
    {
        // A key frame header for 65536x65536.
        byte[] packet = new byte[256];
        packet.AsSpan().Fill(0xff);
        ReadOnlySpan<byte> start = [0x82, 0x49, 0x83, 0x42, 0x2f, 0xff, 0xff, 0xff, 0xf7];
        start.CopyTo(packet);
        using IVideoDecoder decoder = Vp9TestStreams.CreateDecoder();

        Assert.Throws<VideoLimitExceededException>(() => decoder.TrySend(new VideoPacket(packet, default)));
    }

    [Theory]
    [InlineData(new byte[] { 0 })]
    [InlineData(new byte[] { 0x82, 0x49 })]
    [InlineData(new byte[] { 0x88 })] // Show the picture in an empty slot.
    [InlineData(new byte[] { 0x86, 0x00, 0x00, 0x00, 0x00, 0x00 })] // An inter frame first.
    [InlineData(new byte[] { 0xc9, 0x7f, 0xc9 })] // A superframe index larger than its data.
    public void ReportsDamagedData(byte[] packet)
    {
        using IVideoDecoder decoder = Vp9TestStreams.CreateDecoder();

        Assert.Throws<VideoDataException>(() => decoder.TrySend(new VideoPacket(packet, default)));
        Assert.False(decoder.TryReceive(out _));
    }

    [Fact]
    public void HoldsOneFrameUntilItIsReceivedAndDrains()
    {
        List<TestPacket> packets = Vp9TestStreams.Load("vp90-2-02-size-66x66.webm");
        using IVideoDecoder decoder = Vp9TestStreams.CreateDecoder(new VideoDecoderOptions { ThreadCount = 1 });
        TimeSpan time = TimeSpan.FromMilliseconds(40);

        Assert.True(decoder.TrySend(new VideoPacket(packets[0].Data, time, TimeSpan.FromMilliseconds(33))));
        Assert.False(decoder.TrySend(new VideoPacket(packets[1].Data, default)));
        decoder.Drain();
        Assert.Throws<InvalidOperationException>(() => decoder.TrySend(new VideoPacket(packets[1].Data, default)));
        Assert.True(decoder.TryReceive(out VideoFrame? frame));
        Assert.False(decoder.TryReceive(out _));

        using (frame)
        {
            Assert.Equal(time, frame.Timestamp);
            Assert.Equal(TimeSpan.FromMilliseconds(33), frame.Duration);
            Assert.Equal(new VideoRect(0, 0, 66, 66), frame.Visible);
        }
    }

    [Theory]
    [InlineData("vp90-2-07-frame_parallel-1.webm", 1)]
    [InlineData("vp90-2-07-frame_parallel-1.webm", 8)]
    [InlineData("vp90-2-05-resize.ivf", 8)]
    public void DecodesTheSameAfterAFlush(string vector, int threads)
    {
        List<TestPacket> packets = [.. Vp9TestStreams.Load(vector).Take(30)];
        using IVideoDecoder decoder = Vp9TestStreams.CreateDecoder(new VideoDecoderOptions { ThreadCount = threads });
        List<string> first = Decode(decoder, packets);

        // Leave a frame pending and references in place, as a seek would.
        decoder.Flush();
        Assert.True(decoder.TrySend(new VideoPacket(packets[0].Data, default)));
        decoder.Flush();
        Assert.False(decoder.TryReceive(out _));

        // Flush with frames part way through the threads.
        for (int i = 0; i < 3 && decoder.TrySend(new VideoPacket(packets[i].Data, default)); i++)
        {
        }

        decoder.Flush();

        // The references are gone, so an inter frame cannot be decoded until the key frame comes.
        Assert.Throws<VideoDataException>(() => decoder.TrySend(new VideoPacket(packets[1].Data, default)));
        Assert.Equal(first, Decode(decoder, packets));
    }

    [Fact]
    public void ChangesResolutionMidStream()
    {
        List<TestPacket> packets = Vp9TestStreams.Load("vp90-2-05-resize.ivf");
        using IVideoDecoder decoder = Vp9TestStreams.CreateDecoder();
        HashSet<VideoRect> sizes = [];
        foreach (TestPacket packet in packets)
        {
            Assert.True(decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)));
            while (decoder.TryReceive(out VideoFrame? frame))
            {
                using (frame)
                {
                    sizes.Add(frame.Visible);
                }
            }
        }

        Assert.True(sizes.Count > 1);
    }

    [Fact]
    public void AllocatesNothingInTheSteadyState()
    {
        List<TestPacket> packets = Vp9TestStreams.Load("vp90-2-09-lf_deltas.webm");
        using IVideoDecoder decoder = Vp9TestStreams.CreateDecoder(new VideoDecoderOptions { ThreadCount = 1 });
        long before = 0;
        for (int i = 0; i < packets.Count; i++)
        {
            if (i == packets.Count / 2)
            {
                before = GC.GetAllocatedBytesForCurrentThread();
            }

            decoder.TrySend(new VideoPacket(packets[i].Data, packets[i].Timestamp));
            while (decoder.TryReceive(out VideoFrame? frame))
            {
                frame.Dispose();
            }
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Theory]
    [InlineData("vp91-2-04-yuv444.webm", "VP9 profile 1")]
    public void RefusesTheOtherProfilesVectors(string vector, string feature)
    {
        List<TestPacket> packets = Vp9TestStreams.Load(vector);
        using IVideoDecoder decoder = Vp9TestStreams.CreateDecoder();

        UnsupportedVideoException error = Assert.Throws<UnsupportedVideoException>(
            () => decoder.TrySend(new VideoPacket(packets[0].Data, default)));

        Assert.Equal(feature, error.Feature);
    }

    [Fact]
    public void ReportsAndConcealsDamageTheSameAtEveryThreadCount()
    {
        // Damage in the tile data of one frame, in its compressed header of another: errors that are found by the threads.
        List<TestPacket> packets = [.. Vp9TestStreams.Load("vp90-2-08-tile_1x4.webm")];
        Random random = new(7);
        foreach (int index in (int[])[3, 7])
        {
            byte[] data = [.. packets[index].Data];
            random.NextBytes(data.AsSpan(data.Length / 3));
            packets[index] = packets[index] with { Data = data };
        }

        List<string> expected = DecodeDamaged(1, packets);
        for (int repeat = 0; repeat < 3; repeat++)
        {
            Assert.Equal(expected, DecodeDamaged(8, packets));
            Assert.Equal(expected, DecodeDamaged(2, packets));
        }

        Assert.DoesNotContain("errors: 0", expected);
        Assert.Contains(expected, e => e.EndsWith("True", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(8)]
    public void CanBeDisposedAtAnyMoment(int threads)
    {
        List<TestPacket> packets = [.. Vp9TestStreams.Load("vp90-2-08-tile-4x4.webm").Take(6)];
        for (int count = 0; count <= packets.Count; count++)
        {
            IVideoDecoder decoder = Vp9TestStreams.CreateDecoder(new VideoDecoderOptions { ThreadCount = threads });
            for (int i = 0; i < count && decoder.TrySend(new VideoPacket(packets[i].Data, default)); i++)
            {
            }

            decoder.Dispose();
        }
    }

    // The frames with their corrupt marks, in order, then the number of errors. An error can arrive ahead of frames still in
    // flight, when the calling thread finds it in a header.
    private static List<string> DecodeDamaged(int threads, List<TestPacket> packets)
    {
        List<string> events = [];
        int errors = 0;
        using IVideoDecoder decoder = Vp9TestStreams.CreateDecoder(new VideoDecoderOptions { ThreadCount = threads });
        using MemoryStream bytes = new();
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
                    events.Add($"{Convert.ToHexStringLower(MD5.HashData(bytes.ToArray()))} {frame.IsCorrupt}");
                }
            }
            catch (VideoDataException)
            {
                errors++;
            }

            return true;
        }

        foreach (TestPacket packet in packets)
        {
            try
            {
                while (!decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)))
                {
                    Assert.True(Receive());
                }
            }
            catch (VideoDataException)
            {
                                errors++;
            }

            if (threads == 1)
            {
                while (Receive())
                {
                }
            }
        }

        decoder.Drain();
        while (Receive())
        {
        }

        events.Add($"errors: {errors}");
        return events;
    }

    // The MD5 of every frame.
    private static List<string> Decode(IVideoDecoder decoder, List<TestPacket> packets)
    {
        List<string> frames = [];
        using MemoryStream bytes = new();
        foreach (TestPacket packet in packets)
        {
            Assert.True(decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)));
            while (decoder.TryReceive(out VideoFrame? frame))
            {
                using (frame)
                {
                    bytes.SetLength(0);
                    ConformanceHarness.Write(frame, bytes);
                    frames.Add(Convert.ToHexStringLower(MD5.HashData(bytes.ToArray())));
                }
            }
        }

        decoder.Drain();
        while (decoder.TryReceive(out VideoFrame? frame))
        {
            using (frame)
            {
                bytes.SetLength(0);
                ConformanceHarness.Write(frame, bytes);
                frames.Add(Convert.ToHexStringLower(MD5.HashData(bytes.ToArray())));
            }
        }

        decoder.Flush();
        return frames;
    }
}
