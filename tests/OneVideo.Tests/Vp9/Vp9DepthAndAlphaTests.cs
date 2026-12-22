using System.Security.Cryptography;
using RecursiveAI.OneVideo.Tests.Conformance;
using RecursiveAI.OneVideo.Tests.Playback;
using RecursiveAI.OneVideo.Tests.Vp8;

namespace RecursiveAI.OneVideo.Tests.Vp9;

public sealed class Vp9DepthAndAlphaTests
{
    [Theory]
    [InlineData(10, 1)]
    [InlineData(10, 8)]
    [InlineData(12, 1)]
    [InlineData(12, 8)]
    public void DecodesProfile2LikeFfmpeg(int depth, int threads)
    {
        using IVideoDecoder decoder = Create(threads);
        List<VideoFrame> frames = Decode(decoder, Packets(depth == 10 ? Vp9Streams.Depth10 : Vp9Streams.Depth12));

        Assert.All(frames, frame => Assert.Equal(depth, frame.Format.BitDepth));
        Assert.Equal(depth == 10 ? Vp9Streams.Depth10Checksums : Vp9Streams.Depth12Checksums, frames.Select(Checksum));
        frames.ForEach(frame => frame.Dispose());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void DecodesColorAndAlphaLikeFfmpeg(int threads)
    {
        TestPacket[] packets = Packets(Vp9Streams.Alpha);
        Assert.All(packets, packet => Assert.NotNull(packet.Alpha));
        using IVideoDecoder decoder = Create(threads);

        // Twice with a flush between, as a seek does.
        for (int pass = 0; pass < 2; pass++)
        {
            List<VideoFrame> frames = Decode(decoder, packets);
            Assert.All(frames, frame => Assert.False(frame.IsCorrupt));
            Assert.Equal(Vp9Streams.AlphaChecksums, frames.Select(Checksum));
            frames.ForEach(frame => frame.Dispose());
            decoder.Flush();
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(8, false)]
    [InlineData(1, true)]
    [InlineData(8, true)]
    public void AMissingOrDamagedAlphaFrameIsOpaqueAndMarkedUntilTheNextAlphaKeyFrame(int threads, bool damaged)
    {
        TestPacket[] packets = Packets(Vp9Streams.Alpha);
        packets[1] = packets[1] with { Alpha = damaged ? [0x86, 0, 0] : null };
        using IVideoDecoder decoder = Create(threads);
        List<VideoFrame> frames = Decode(decoder, packets);

        Assert.Equal(packets.Length, frames.Count);
        for (int i = 0; i < frames.Count; i++)
        {
            // Key frames are every fifth frame.
            bool broken = i is >= 1 and < 5;
            Assert.Equal(broken, frames[i].IsCorrupt);
            Assert.Equal(broken, Opaque(frames[i]));
            if (!broken)
            {
                Assert.Equal(Vp9Streams.AlphaChecksums[i], Checksum(frames[i]));
            }
        }

        frames.ForEach(frame => frame.Dispose());

        static bool Opaque(VideoFrame frame) =>
            Enumerable.Range(0, frame.Visible.Height).All(y => !frame.GetVisibleRow(VideoPlane.Alpha, y).ContainsAnyExcept((byte)255));
    }

    [Fact]
    public void AlphaAllocatesNothingPerFrameOnceWarm()
    {
        TestPacket[] packets = Packets(Vp9Streams.Alpha);
        using IVideoDecoder decoder = Create(1);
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
                Assert.True(decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp, alphaData: packet.Alpha)));
                Assert.True(decoder.TryReceive(out VideoFrame? frame));
                frame.Dispose();
            }
        }
    }

    [Fact]
    public void APlayedFileCarriesItsAlpha()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, Vp9Streams.Alpha);
            using var rig = new Rig(audio: false, realCodecs: true);
            rig.Player.Open(path);
            rig.Player.Update();
            Assert.Null(rig.Player.Error);

            // Ten frames a second; the middle of each, forwards and back.
            foreach (int n in (int[])[0, 3, 7, 9, 2, 6])
            {
                rig.Player.Seek(TimeSpan.FromMilliseconds((n * 100) + 50));
                rig.Player.Update();
                Assert.True(rig.Player.TryGetFrame(out VideoFrame? frame));
                using (frame)
                {
                    Assert.Equal(Vp9Streams.AlphaChecksums[n], Checksum(frame));
                }
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    // The bitstream says BT.2020; only the container can say PQ. Both have to reach the frame for it to be tone mapped.
    [Fact]
    public void APlayedHdrFileSaysHowItIsToBeShown()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, Vp9Streams.HdrMp4);
            using var rig = new Rig(audio: false, realCodecs: true);
            rig.Player.Open(path);
            rig.Player.Update();
            Assert.Null(rig.Player.Error);
            Assert.True(rig.Player.TryGetFrame(out VideoFrame? frame));
            using (frame)
            {
                Assert.Equal(10, frame.Format.BitDepth);
                Assert.Equal(
                    (ColorPrimaries.Bt2020, TransferCharacteristics.Pq, MatrixCoefficients.Bt2020NonConstant, false),
                    (frame.Color.Primaries, frame.Color.Transfer, frame.Color.Matrix, frame.Color.FullRange));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static IVideoDecoder Create(int threads) => Vp9TestStreams.CreateDecoder(new VideoDecoderOptions { ThreadCount = threads });

    private static TestPacket[] Packets(byte[] webm) => Vp8DecoderTests.WebM(webm);

    private static List<VideoFrame> Decode(IVideoDecoder decoder, TestPacket[] packets)
    {
        List<VideoFrame> frames = [];
        void Receive()
        {
            while (decoder.TryReceive(out VideoFrame? frame))
            {
                frames.Add(frame);
            }
        }

        foreach (TestPacket packet in packets)
        {
            while (!decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp, alphaData: packet.Alpha)))
            {
                Receive();
            }

            Receive();
        }

        decoder.Drain();
        Receive();
        return frames;
    }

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
}
