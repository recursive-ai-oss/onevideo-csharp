using System.Buffers.Binary;
using System.Security.Cryptography;
using RecursiveAI.OneVideo.H264;
using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests;

public class TestPatternTests
{
    private static readonly VideoCodecConfiguration Configuration = new(VideoCodec.TestPattern) { Width = 66, Height = 34 };

    private static VideoDecoderRegistry Registry()
    {
        VideoDecoderRegistry registry = new();
        registry.Register(new TestPatternDecoderFactory());
        registry.Register(new H264DecoderFactory());
        return registry;
    }

    private static TestPacket[] Packets(int count) => [.. Enumerable.Range(0, count).Select(i =>
    {
        byte[] data = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(data, i);
        return new TestPacket(data, TimeSpan.FromMilliseconds(40 * i));
    })];

    // The raw output of decoding the packets, one array per frame.
    private static List<byte[]> Decode(TestPacket[] packets, VideoCodecConfiguration configuration)
    {
        using IVideoDecoder decoder = Registry().Create(configuration);
        List<byte[]> frames = [];
        foreach (TestPacket packet in packets)
        {
            Assert.True(decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)));
            Assert.True(decoder.TryReceive(out VideoFrame? frame));
            using (frame)
            {
                Assert.Equal(packet.Timestamp, frame.Timestamp);
                Assert.Equal((uint)frames.Count, TestPatternDecoderFactory.ReadFrameNumber(frame));
                using MemoryStream bytes = new();
                ConformanceHarness.Write(frame, bytes);
                frames.Add(bytes.ToArray());
            }
        }

        return frames;
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    public void HarnessAcceptsMatchingOutput(int depth)
    {
        VideoCodecConfiguration configuration = Configuration with { Data = new[] { (byte)depth } };
        TestPacket[] packets = Packets(9);
        List<byte[]> frames = Decode(packets, configuration);
        Assert.Equal((66 * 34 + 2 * 33 * 17) * (depth > 8 ? 2 : 1), frames[0].Length);
        byte[] all = [.. frames.SelectMany(f => f)];
        string[] sums = ConformanceHarness.ParseChecksums(string.Concat(frames.Select(f => $"{Convert.ToHexString(MD5.HashData(f))}  frame.i420\r\n")));

        VideoDecoderRegistry registry = Registry();
        using (IVideoDecoder decoder = registry.Create(configuration))
        {
            Assert.Null(ConformanceHarness.CompareFrameMd5(packets, decoder, sums));
        }

        using (IVideoDecoder decoder = registry.Create(configuration))
        {
            Assert.Null(ConformanceHarness.CompareStreamMd5(packets, decoder, Convert.ToHexString(MD5.HashData(all))));
        }

        using (IVideoDecoder decoder = registry.Create(configuration))
        {
            Assert.Null(ConformanceHarness.CompareYuv(packets, decoder, new MemoryStream(all)));
        }
    }

    [Fact]
    public void HarnessReportsTheFirstMismatch()
    {
        TestPacket[] packets = Packets(6);
        List<byte[]> frames = Decode(packets, Configuration);
        string[] sums = [.. frames.Select(f => Convert.ToHexString(MD5.HashData(f)))];
        string[] good = [.. sums];
        // One sample of the V plane of frame 3, at (2, 1).
        frames[3][(66 * 34) + (33 * 17) + 33 + 2] ^= 1;
        sums[3] = Convert.ToHexString(MD5.HashData(frames[3]));

        using (IVideoDecoder decoder = Registry().Create(Configuration))
        {
            Mismatch? mismatch = ConformanceHarness.CompareYuv(packets, decoder, new MemoryStream([.. frames.SelectMany(f => f)]));
            Assert.Equal("frame 3, plane V: first differs at (2, 1)", mismatch?.ToString());
        }

        using (IVideoDecoder decoder = Registry().Create(Configuration))
        {
            Assert.Equal(3, ConformanceHarness.CompareFrameMd5(packets, decoder, sums)?.Frame);
        }

        using (IVideoDecoder decoder = Registry().Create(Configuration))
        {
            Assert.Equal(5, ConformanceHarness.CompareFrameMd5(packets[..5], decoder, good)?.Frame);
        }
    }

    [Fact]
    public void FullDecoderPushesBackAndFlushAndDrainBehave()
    {
        using IVideoDecoder decoder = Registry().Create(Configuration);
        TestPacket[] packets = Packets(TestPatternDecoderFactory.Capacity + 1);
        foreach (TestPacket packet in packets[..^1])
        {
            Assert.True(decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)));
        }

        Assert.False(decoder.TrySend(new VideoPacket(packets[^1].Data, default)));
        decoder.Flush();
        Assert.False(decoder.TryReceive(out _));

        // A new size mid-stream: number 7 at 128x72.
        Assert.True(decoder.TrySend(new VideoPacket([7, 0, 0, 0, 128, 0, 72, 0], default)));
        decoder.Drain();
        Assert.True(decoder.TryReceive(out VideoFrame? frame));
        Assert.Equal(new VideoRect(0, 0, 128, 72), frame.Visible);
        Assert.Equal(7u, TestPatternDecoderFactory.ReadFrameNumber(frame));
        frame.Dispose();
        Assert.False(decoder.TryReceive(out _));
        Assert.Throws<InvalidOperationException>(() => decoder.TrySend(new VideoPacket(packets[0].Data, default)));
        decoder.Flush();
        Assert.Throws<VideoDataException>(() => decoder.TrySend(new VideoPacket([1], default)));
        Assert.Throws<VideoLimitExceededException>(() => decoder.TrySend(new VideoPacket([0, 0, 0, 0, 0xff, 0xff, 0xff, 0xff], default)));
    }

    [Fact]
    public void RegistryPrefersTheLatestDecoderThatAccepts()
    {
        VideoDecoderRegistry registry = Registry();
        Assert.False(registry.IsSupported(new VideoFormatQuery(VideoCodec.H264)));
        Assert.Equal("video codec hevc", Assert.Throws<UnsupportedVideoException>(() => registry.Create(new VideoCodecConfiguration(VideoCodec.Hevc))).Feature);

        HostFactory hevc = new(VideoCodec.Hevc);
        HostFactory refusing = new(VideoCodec.TestPattern);
        registry.Register(hevc);
        registry.Register(refusing);
        Assert.Same(hevc, registry.Find(new VideoFormatQuery(VideoCodec.Hevc) { Profile = 1, BitDepth = 8 }));
        Assert.Same(refusing, registry.Find(new VideoFormatQuery(VideoCodec.TestPattern)));
        // Refused at creation, so the next factory is asked.
        using IVideoDecoder decoder = registry.Create(Configuration);
    }

    private sealed class HostFactory(VideoCodec codec) : IVideoDecoderFactory
    {
        public string Name => "Host";

        public bool Supports(in VideoFormatQuery query) => query.Codec == codec;

        public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options) =>
            throw new UnsupportedVideoException("host decoder unavailable");
    }
}
