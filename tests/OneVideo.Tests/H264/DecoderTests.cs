using RecursiveAI.OneVideo.H264;
using RecursiveAI.OneVideo.Tests.Conformance;
using static RecursiveAI.OneVideo.Tests.H264.Mp4Tests;

namespace RecursiveAI.OneVideo.Tests.H264;

/// <summary>The decoder's behaviour around the stream: order, delay, seeking, size changes, refusals and allocation.</summary>
public sealed class DecoderTests
{
    // One thread decodes each picture as it is sent, so what comes out after each packet is exact.
    private static IVideoDecoder Create(int threads = 1) =>
        new H264DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.H264), new VideoDecoderOptions { ThreadCount = threads });

    // An Annex B stream with a keyframe every ten frames, and the checksum of each frame.
    private static (TestPacket[] Packets, string[] Checksums) Encode(Scratch scratch, string name, string size, int frames, string options)
    {
        string file = scratch.Path(name + ".h264");
        Ffmpeg.Run($"-f lavfi -i testsrc2=size={size}:rate=30 -frames:v {frames} -pix_fmt yuv420p -c:v libx264 {options} -f h264 {file}");
        return ([.. PacketReaders.AnnexB(File.ReadAllBytes(file))], Ffmpeg.FrameChecksums(file));
    }

    // Sends one packet and returns the checksums and timestamps of the frames it releases.
    private static List<(string Md5, TimeSpan Time, VideoRect Visible)> Send(IVideoDecoder decoder, TestPacket packet)
    {
        VideoPacket view = new(packet.Data, packet.Timestamp);
        Assert.True(decoder.TrySend(view));
        return Receive(decoder);
    }

    private static List<(string Md5, TimeSpan Time, VideoRect Visible)> Receive(IVideoDecoder decoder)
    {
        List<(string, TimeSpan, VideoRect)> frames = [];
        while (decoder.TryReceive(out VideoFrame? frame))
        {
            using (frame)
            {
                Assert.False(frame.IsCorrupt);
                using MemoryStream bytes = new();
                ConformanceHarness.Write(frame, bytes);
                frames.Add((Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(bytes.ToArray())), frame.Timestamp, frame.Visible));
            }
        }

        return frames;
    }

    [Fact]
    public void WithoutReorderingEveryPacketReleasesItsFrame()
    {
        using Scratch scratch = new();
        (TestPacket[] packets, string[] checksums) = Encode(scratch, "p", "320x240", 25, "-bf 0 -g 10");
        using IVideoDecoder decoder = Create();
        for (int i = 0; i < packets.Length; i++)
        {
            var frames = Send(decoder, packets[i]);
            Assert.Equal(checksums[i], Assert.Single(frames).Md5);
        }
    }

    [Fact]
    public void ReorderingDelaysNoMoreThanTheStreamDeclares()
    {
        using Scratch scratch = new();
        (TestPacket[] packets, string[] checksums) = Encode(scratch, "b", "320x240", 40, "-bf 2 -g 20 -x264-params b-pyramid=none:b-adapt=0");
        using IVideoDecoder decoder = Create();
        List<string> output = [];
        for (int i = 0; i < packets.Length; i++)
        {
            output.AddRange(Send(decoder, packets[i]).Select(f => f.Md5));

            // max_num_reorder_frames is 1 without a B pyramid.
            Assert.InRange(output.Count, i, i + 1);
        }

        decoder.Drain();
        output.AddRange(Receive(decoder).Select(f => f.Md5));
        Assert.Equal(checksums, output);
    }

    [Fact]
    public void DrainReleasesEverythingAndFlushStartsAgain()
    {
        using Scratch scratch = new();
        (TestPacket[] packets, string[] checksums) = Encode(scratch, "s", "320x240", 30, "-bf 3 -x264-params keyint=10:min-keyint=10:scenecut=0:open-gop=0");
        using IVideoDecoder decoder = Create();
        foreach (TestPacket packet in packets.Take(17))
        {
            Send(decoder, packet);
        }

        // A seek: what was waiting is gone, and decoding resumes at a keyframe.
        decoder.Flush();
        Assert.False(decoder.TryReceive(out _));
        List<(string Md5, TimeSpan Time, VideoRect Visible)> after = [];
        foreach (TestPacket packet in packets.Skip(20))
        {
            after.AddRange(Send(decoder, packet));
        }

        decoder.Drain();
        after.AddRange(Receive(decoder));
        Assert.Equal(checksums[20..], after.Select(f => f.Md5));
        Assert.Throws<InvalidOperationException>(() => decoder.TrySend(new VideoPacket(packets[0].Data, default)));
        decoder.Flush();
        Send(decoder, packets[0]);
    }

    [Fact]
    public void TimestampsComeOutInPresentationOrder()
    {
        using Scratch scratch = new();
        string file = scratch.Path("t.mp4");
        Ffmpeg.Run($"-f lavfi -i testsrc2=size=160x128:rate=25 -frames:v 30 -pix_fmt yuv420p -c:v libx264 -bf 3 {file}");
        using OneMedia.IsoBmff.IsoBmffDemuxer demuxer = OneMedia.IsoBmff.IsoBmffDemuxer.Open(OneMedia.FileMediaSource.Open(file));
        using IVideoDecoder decoder = new H264DecoderFactory().Create(
            new VideoCodecConfiguration(VideoCodec.H264) { Data = demuxer.Tracks[0].Configuration.Data.ToArray() }, new VideoDecoderOptions { ThreadCount = 1 });
        List<TimeSpan> times = [];
        foreach (TestPacket packet in Mp4Tests.Packets(demuxer))
        {
            times.AddRange(Send(decoder, packet).Select(f => f.Time));
        }

        decoder.Drain();
        times.AddRange(Receive(decoder).Select(f => f.Time));
        Assert.Equal(30, times.Count);
        Assert.Equal(times.Order(), times);
        Assert.Equal(30, times.Distinct().Count());
    }

    [Fact]
    public void ResolutionMayChangeMidStream()
    {
        using Scratch scratch = new();
        (TestPacket[] small, string[] smallSums) = Encode(scratch, "a", "178x98", 12, "-bf 2 -g 10");
        (TestPacket[] large, string[] largeSums) = Encode(scratch, "c", "640x360", 12, "-bf 2 -g 10");
        using IVideoDecoder decoder = Create();
        List<(string Md5, TimeSpan Time, VideoRect Visible)> output = [];
        foreach (TestPacket packet in small.Concat(large).Concat(small))
        {
            VideoPacket view = new(packet.Data, packet.Timestamp);
            while (!decoder.TrySend(view))
            {
                output.AddRange(Receive(decoder));
            }

            output.AddRange(Receive(decoder));
        }

        decoder.Drain();
        output.AddRange(Receive(decoder));
        Assert.Equal([.. smallSums, .. largeSums, .. smallSums], output.Select(f => f.Md5));
        Assert.Equal(new VideoRect(0, 0, 178, 98), output[0].Visible);
        Assert.Equal(new VideoRect(0, 0, 640, 360), output[12].Visible);
    }

    // What the 10-bit conformance streams leave out: prediction from interlaced pictures, weights, and monochrome.
    [Theory]
    [InlineData("yuv420p10le", "-bf 3 -x264-params weightp=2:ref=4:direct=temporal")]
    [InlineData("yuv420p10le", "-bf 3 -flags +ildct+ilme -x264-params tff=1:weightp=2:ref=4:direct=temporal")]
    [InlineData("yuv420p10le", "-bf 3 -x264-params bff=1:cabac=0:slices=3:constrained-intra=1:cqm=jvt")]
    [InlineData("gray10le", "-bf 3 -x264-params weightp=2")]
    public void TenBitStreamsMatchFfmpeg(string pixels, string options)
    {
        using Scratch scratch = new();
        string file = scratch.Path("h.h264");
        string reference = scratch.Path("h.yuv");
        Ffmpeg.Run($"-f lavfi -i testsrc2=size=178x128:rate=30,noise=alls=10:allf=t,fade=in:0:12 -frames:v 24 -pix_fmt {pixels} -c:v libx264 {options} -f h264 {file}");
        Ffmpeg.Run($"-i {file} -fps_mode passthrough -f rawvideo -pix_fmt {pixels} {reference}");
        byte[] expected = File.ReadAllBytes(reference);
        if (pixels == "gray10le")
        {
            // The harness writes a monochrome frame with grey chroma planes.
            const int Luma = 178 * 128 * 2;
            byte[] grey = [.. Enumerable.Range(0, 89 * 64 * 2).SelectMany(_ => (byte[])[0, 2])];
            expected = [.. expected.Chunk(Luma).SelectMany(plane => plane.Concat(grey))];
        }

        using IVideoDecoder decoder = Create(threads: 4);
        Mismatch? mismatch = ConformanceHarness.CompareYuv(PacketReaders.AnnexB(File.ReadAllBytes(file)), decoder, new MemoryStream(expected));
        Assert.True(mismatch is null, $"{mismatch}");
    }

    [Theory]
    [InlineData("-pix_fmt yuv444p", "H.264 4:4:4 chroma")]
    [InlineData("-pix_fmt yuv422p", "H.264 4:2:2 chroma")]
    [InlineData("-pix_fmt yuv422p10le", "H.264 4:2:2 chroma")]
    public void UnsupportedStreamsAreRefusedByName(string options, string feature)
    {
        using Scratch scratch = new();
        string file = scratch.Path("u.mp4");
        Ffmpeg.Run($"-f lavfi -i testsrc2=size=160x128:rate=30 -frames:v 3 -c:v libx264 {options} {file}");
        using OneMedia.IsoBmff.IsoBmffDemuxer demuxer = OneMedia.IsoBmff.IsoBmffDemuxer.Open(OneMedia.FileMediaSource.Open(file));
        byte[] record = demuxer.Tracks[0].Configuration.Data.ToArray();
        UnsupportedVideoException refusal = Assert.Throws<UnsupportedVideoException>(() =>
            new H264DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.H264) { Data = record }, VideoDecoderOptions.Default));
        Assert.Equal(feature, refusal.Feature);
    }

    [Fact]
    public void PicturesBeyondTheLimitsAreRefused()
    {
        using Scratch scratch = new();
        (TestPacket[] packets, _) = Encode(scratch, "l", "640x360", 1, "");
        using IVideoDecoder decoder = new H264DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.H264), new VideoDecoderOptions { MaxWidth = 320 });
        Assert.Throws<VideoLimitExceededException>(() => decoder.TrySend(new VideoPacket(packets[0].Data, default)));
    }

    [Fact]
    public void JoiningPartWayMarksFramesUntilTheNextKeyframe()
    {
        using Scratch scratch = new();
        (TestPacket[] packets, string[] checksums) = Encode(scratch, "j", "320x240", 20, "-bf 0 -x264-params keyint=10:min-keyint=10:scenecut=0");
        using IVideoDecoder decoder = Create();

        // Packet 0 carries the parameter sets; drop the pictures between it and packet 3.
        List<bool> corrupt = [];
        byte[] parameters = packets[0].Data[..packets[0].Data.AsSpan().IndexOf((ReadOnlySpan<byte>)[0, 0, 1, 0x65])];
        decoder.TrySend(new VideoPacket(parameters, default));
        for (int i = 3; i < packets.Length; i++)
        {
            Assert.True(decoder.TrySend(new VideoPacket(packets[i].Data, default)));
            Assert.True(decoder.TryReceive(out VideoFrame? frame));
            using (frame)
            {
                corrupt.Add(frame.IsCorrupt);
            }
        }

        Assert.All(corrupt.Take(7), Assert.True);
        Assert.All(corrupt.Skip(7), Assert.False);
        Assert.Equal(checksums.Length - 3, corrupt.Count);
    }

    [Theory]
    [InlineData("-vf setfield=tff -x264-params tff=1", VideoFieldOrder.TopFieldFirst)]
    [InlineData("-vf setfield=bff -x264-params bff=1", VideoFieldOrder.BottomFieldFirst)]
    [InlineData("", VideoFieldOrder.Progressive)]
    public void FramesSayHowTheirFieldsAreOrdered(string options, VideoFieldOrder expected)
    {
        using Scratch scratch = new();
        (TestPacket[] packets, _) = Encode(scratch, "f", "160x128", 5, options);
        using IVideoDecoder decoder = Create();
        List<VideoFieldOrder> orders = [];
        foreach (TestPacket packet in packets)
        {
            Assert.True(decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)));
            Take();
        }

        decoder.Drain();
        Take();
        Assert.Equal(Enumerable.Repeat(expected, 5), orders);

        void Take()
        {
            while (decoder.TryReceive(out VideoFrame? frame))
            {
                using (frame)
                {
                    orders.Add(frame.FieldOrder);
                }
            }
        }
    }

    // The frames a decoder gives when used as a player uses it, flushed and started again part way.
    private static List<string> DecodeAll(int threads, TestPacket[] packets, int flushAt)
    {
        using IVideoDecoder decoder = Create(threads);
        List<string> output = [];
        for (int i = 0; i < packets.Length; i++)
        {
            if (i == flushAt)
            {
                decoder.Flush();
                output.Clear();
                i = 0;
                flushAt = -1;
            }

            while (!decoder.TrySend(new VideoPacket(packets[i].Data, packets[i].Timestamp)))
            {
                Assert.True(decoder.TryReceive(out VideoFrame? frame));
                output.Add(Checksum(frame));
            }
        }

        decoder.Drain();
        while (decoder.TryReceive(out VideoFrame? frame))
        {
            output.Add(Checksum(frame));
        }

        return output;
    }

    private static string Checksum(VideoFrame frame)
    {
        using (frame)
        {
            Assert.False(frame.IsCorrupt);
            using MemoryStream bytes = new();
            ConformanceHarness.Write(frame, bytes);
            return Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(bytes.ToArray()));
        }
    }

    [Theory]
    [InlineData("-bf 3 -g 30 -x264-params ref=4:direct=temporal:weightp=2")]
    [InlineData("-bf 3 -g 30 -x264-params direct=spatial:b-pyramid=normal")]
    [InlineData("-profile:v baseline -g 25 -slices 3")]
    [InlineData("-bf 3 -g 30 -x264-params tff=1:ref=4:direct=temporal:weightp=2")]
    [InlineData("-bf 3 -g 30 -x264-params bff=1:direct=spatial:b-pyramid=normal:slices=3:constrained-intra=1")]
    [InlineData("-g 30 -x264-params tff=1:cabac=0:8x8dct=1:cqm=jvt")]
    public void EveryThreadCountGivesTheSameFrames(string options)
    {
        using Scratch scratch = new();
        (TestPacket[] packets, string[] checksums) = Encode(scratch, "t", "320x240", 90, options);
        foreach (int threads in (int[])[1, 2, 4, 8, 32])
        {
            foreach (int flushAt in (int[])[-1, 47])
            {
                Assert.Equal(checksums, DecodeAll(threads, packets, flushAt));
            }
        }
    }

    [Theory]
    [InlineData("-bf 3 -x264-params keyint=12:ref=4:weightp=2:direct=temporal:repeat-headers=1")]
    [InlineData("-profile:v baseline -g 12 -slices 4")]
    public void SteadyStateDecodingAllocatesNothing(string options)
    {
        using Scratch scratch = new();
        (TestPacket[] packets, _) = Encode(scratch, "m", "320x240", 48, options);
        using IVideoDecoder decoder = Create();
        long allocated = 0;
        for (int pass = 0; pass < 4; pass++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            foreach (TestPacket packet in packets)
            {
                VideoPacket view = new(packet.Data, packet.Timestamp);
                while (!decoder.TrySend(view))
                {
                    DiscardOne(decoder);
                }

                while (decoder.TryReceive(out VideoFrame? frame))
                {
                    frame.Dispose();
                }
            }

            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.Equal(0, allocated);
    }

    private static void DiscardOne(IVideoDecoder decoder)
    {
        Assert.True(decoder.TryReceive(out VideoFrame? frame));
        frame.Dispose();
    }

    [Fact]
    public void FactoryAnswersForWhatItDecodes()
    {
        H264DecoderFactory factory = new();
        Assert.True(factory.Supports(new VideoFormatQuery(VideoCodec.H264)));
        foreach (int profile in (int[])[66, 77, 100])
        {
            Assert.True(factory.Supports(new VideoFormatQuery(VideoCodec.H264) { Profile = profile, Level = 51, BitDepth = 8, Width = 3840, Height = 2160 }));
        }

        Assert.True(factory.Supports(new VideoFormatQuery(VideoCodec.H264) { Profile = 110, BitDepth = 10 }));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264) { Profile = 122 }));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264) { Profile = 88 }));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264) { BitDepth = 12 }));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264) { Subsampling = ChromaSubsampling.Yuv444 }));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264) { Width = 16384, Height = 16384 }));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.Vp9)));
    }
}
