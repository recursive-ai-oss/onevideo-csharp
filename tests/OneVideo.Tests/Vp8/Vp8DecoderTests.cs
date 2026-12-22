using System.Security.Cryptography;
using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests.Vp8;

public class Vp8DecoderTests
{
    [Fact]
    public void DecodesColorAndAlphaLikeFfmpeg()
    {
        TestPacket[] packets = WebM(Vp8Streams.Alpha);
        Assert.All(packets, packet => Assert.NotNull(packet.Alpha));
        using IVideoDecoder decoder = Create(hasAlpha: true);

        Assert.Equal(Vp8Streams.AlphaChecksums, Decode(decoder, packets));
    }

    [Fact]
    public void AMissingAlphaFrameIsOpaqueAndMarkedUntilTheNextAlphaKeyFrame()
    {
        TestPacket[] packets = WebM(Vp8Streams.Alpha);
        packets[1] = packets[1] with { Alpha = null };
        using IVideoDecoder decoder = Create(hasAlpha: true);
        for (int i = 0; i < packets.Length; i++)
        {
            using VideoFrame frame = Send(decoder, packets[i]);

            // Key frames are every fifth frame.
            bool broken = i is >= 1 and < 5;
            Assert.Equal(broken, frame.IsCorrupt);
            Assert.Equal(broken, Opaque(frame));
            if (!broken)
            {
                Assert.Equal(Vp8Streams.AlphaChecksums[i], Checksum(frame));
            }
        }

        static bool Opaque(VideoFrame frame) =>
            Enumerable.Range(0, frame.Visible.Height).All(y => !frame.GetVisibleRow(VideoPlane.Alpha, y).ContainsAnyExcept((byte)255));
    }

    [Fact]
    public void ChangesResolutionAtAKeyFrameWhileEarlierFramesAreHeld()
    {
        TestPacket[] small = Ivf(Vp8Streams.Small);
        TestPacket[] tall = Ivf(Vp8Streams.Tall);
        using IVideoDecoder decoder = Create();
        List<VideoFrame> held = [.. small.Concat(tall).Concat(small).Select(packet => Send(decoder, packet))];

        Assert.Equal([.. Vp8Streams.SmallChecksums, .. Vp8Streams.TallChecksums, .. Vp8Streams.SmallChecksums], held.Select(Checksum));
        Assert.Equal(new VideoRect(0, 0, 33, 97), held[small.Length].Visible);
        held.ForEach(frame => frame.Dispose());
    }

    [Fact]
    public void TakesNoPacketWhileAFrameWaitsAndGivesItAfterDrain()
    {
        TestPacket[] packets = Ivf(Vp8Streams.Small);
        using IVideoDecoder decoder = Create();
        Assert.True(decoder.TrySend(new VideoPacket(packets[0].Data, packets[0].Timestamp)));
        Assert.False(decoder.TrySend(new VideoPacket(packets[1].Data, packets[1].Timestamp)));
        decoder.Drain();

        Assert.True(decoder.TryReceive(out VideoFrame? frame));
        using (frame)
        {
            Assert.Equal(Vp8Streams.SmallChecksums[0], Checksum(frame));
            Assert.Equal(MatrixCoefficients.Smpte170M, frame.Color.Matrix);
        }

        Assert.False(decoder.TryReceive(out _));
        Assert.Throws<InvalidOperationException>(() => decoder.TrySend(new VideoPacket(packets[1].Data, default)));
    }

    [Fact]
    public void FlushForgetsTheReferences()
    {
        TestPacket[] packets = Ivf(Vp8Streams.Small);
        using IVideoDecoder decoder = Create();
        Send(decoder, packets[0]).Dispose();
        Assert.True(decoder.TrySend(new VideoPacket(packets[1].Data, default)));
        decoder.Flush();

        Assert.False(decoder.TryReceive(out _));
        Assert.Throws<VideoDataException>(() => decoder.TrySend(new VideoPacket(packets[2].Data, default)));
        Assert.Equal(Vp8Streams.SmallChecksums, Decode(decoder, packets));
    }

    [Fact]
    public void MarksFramesAfterDamageUntilTheNextKeyFrame()
    {
        TestPacket[] packets = Ivf(Vp8Streams.Small);
        using IVideoDecoder decoder = Create();
        Send(decoder, packets[0]).Dispose();
        Assert.Throws<VideoDataException>(() => decoder.TrySend(new VideoPacket(packets[1].Data.AsSpan(0, 5), default)));

        using (VideoFrame after = Send(decoder, packets[2]))
        {
            Assert.True(after.IsCorrupt);
        }

        using VideoFrame key = Send(decoder, packets[0]);
        Assert.False(key.IsCorrupt);
        Assert.Equal(Vp8Streams.SmallChecksums[0], Checksum(key));
    }

    [Fact]
    public void RefusesPicturesOverTheLimit()
    {
        using IVideoDecoder decoder = new Vp8DecoderFactory().Create(
            new VideoCodecConfiguration(VideoCodec.Vp8), new VideoDecoderOptions { MaxWidth = 64 });
        Assert.Throws<VideoLimitExceededException>(() => decoder.TrySend(new VideoPacket(Ivf(Vp8Streams.Small)[0].Data, default)));
    }

    [Fact]
    public void AllocatesNothingPerFrameOnceWarm()
    {
        TestPacket[] packets = WebM(Vp8Streams.Alpha);
        using IVideoDecoder decoder = Create(hasAlpha: true);
        Run();
        Run();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20; i++)
        {
            Run();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Run()
        {
            foreach (TestPacket packet in packets)
            {
                Send(decoder, packet).Dispose();
            }
        }
    }

    private static IVideoDecoder Create(bool hasAlpha = false) =>
        new Vp8DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.Vp8) { HasAlpha = hasAlpha }, VideoDecoderOptions.Default);

    private static VideoFrame Send(IVideoDecoder decoder, TestPacket packet)
    {
        Assert.True(decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp, alphaData: packet.Alpha)));
        Assert.True(decoder.TryReceive(out VideoFrame? frame));
        return frame;
    }

    private static List<string> Decode(IVideoDecoder decoder, TestPacket[] packets) => [.. packets.Select(packet =>
    {
        using VideoFrame frame = Send(decoder, packet);
        return Checksum(frame);
    })];

    // MD5 of the visible planes, alpha included when there is one.
    private static string Checksum(VideoFrame frame)
    {
        using MemoryStream bytes = new();
        ConformanceHarness.Write(frame, bytes);
        for (int y = 0; frame.Format.HasAlpha && y < frame.Visible.Height; y++)
        {
            bytes.Write(frame.GetVisibleRow(VideoPlane.Alpha, y));
        }

        return Convert.ToHexStringLower(MD5.HashData(bytes.ToArray()));
    }

    internal static TestPacket[] Ivf(byte[] file) => [.. PacketReaders.Ivf(file)];

    internal static TestPacket[] WebM(byte[] file)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, file);
            return [.. PacketReaders.WebM(path)];
        }
        finally
        {
            File.Delete(path);
        }
    }
}
