using RecursiveAI.OneVideo.Av1;
using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests.Av1;

public sealed class Av1DecoderTests
{
    private static IVideoDecoder Create() =>
        new Av1DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.Av1), VideoDecoderOptions.Default);

    private static List<TestPacket> Packets(byte[] ivf) => [.. PacketReaders.Ivf(ivf)];

    private static (byte[] Stream, string[] Checksums) Get(string name) => name switch
    {
        "inter" => (Av1Streams.Inter, Av1Streams.InterChecksums),
        "screen" => (Av1Streams.Screen, Av1Streams.ScreenChecksums),
        "filtered" => (Av1Streams.Filtered, Av1Streams.FilteredChecksums),
        _ => (Av1Streams.TenBit, Av1Streams.TenBitChecksums),
    };

    [Theory]
    [InlineData("inter")]
    [InlineData("screen")]
    [InlineData("tenbit")]
    [InlineData("filtered")]
    public void OutputIsBitExact(string name)
    {
        (byte[] stream, string[] checksums) = Get(name);
        using IVideoDecoder decoder = Create();

        Assert.Null(ConformanceHarness.CompareFrameMd5(Packets(stream), decoder, checksums));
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

    [Theory]
    [InlineData("inter")]
    [InlineData("screen")]
    [InlineData("tenbit")]
    [InlineData("filtered")]
    public void DamagedStreamsEndOnlyInVideoExceptions(string name)
    {
        List<TestPacket> packets = Packets(Get(name).Stream);
        Random random = new(1234);
        using IVideoDecoder decoder = new Av1DecoderFactory().Create(
            new VideoCodecConfiguration(VideoCodec.Av1), new VideoDecoderOptions { MaxWidth = 512, MaxHeight = 512 });
        for (int round = 0; round < 1500; round++)
        {
            decoder.Flush();
            foreach (TestPacket packet in packets)
            {
                byte[] data = [.. packet.Data];
                if (random.Next(3) == 0 && data.Length > 0)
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

                try
                {
                    while (!decoder.TrySend(new VideoPacket(data, packet.Timestamp)))
                    {
                        Drop(decoder);
                    }

                    Drop(decoder);
                }
                catch (VideoException)
                {
                }
            }
        }
    }

    [Theory]
    [InlineData("inter")]
    [InlineData("filtered")]
    public void SteadyStateDecodingAllocatesNothing(string name)
    {
        List<TestPacket> packets = Packets(Get(name).Stream);
        using IVideoDecoder decoder = Create();
        long allocated = 0;
        for (int round = 0; round < 4; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            foreach (TestPacket packet in packets)
            {
                Assert.True(decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)));
                Drop(decoder);
            }

            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.Equal(0, allocated);
    }

    private static void Drop(IVideoDecoder decoder)
    {
        while (decoder.TryReceive(out VideoFrame? frame))
        {
            frame.Dispose();
        }
    }
}
