using System.Buffers.Binary;
using System.Security.Cryptography;
using RecursiveAI.OneVideo.Android;
using RecursiveAI.OneVideo.Av1;
using RecursiveAI.OneVideo.Vp9;

namespace RecursiveAI.OneVideo.Tests.Android;

// The Android decoder against a stand-in codec: states, fallbacks and copies, not any device's behaviour.
public sealed class AndroidDecoderTests
{
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(40);

    private static List<byte[]> Packets(string clip)
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Android", "Clips", clip + ".ivf"));
        List<byte[]> packets = [];
        for (int at = 32; at < file.Length;)
        {
            int size = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(at));
            packets.Add(file.AsSpan(at + 12, size).ToArray());
            at += 12 + size;
        }

        return packets;
    }

    private static VideoCodec CodecOf(string clip) => clip.StartsWith("av1", StringComparison.Ordinal) ? VideoCodec.Av1 : VideoCodec.Vp9;

    private static IVideoDecoderFactory Managed(VideoCodec codec) => codec == VideoCodec.Av1 ? new Av1DecoderFactory() : new Vp9DecoderFactory();

    private static (IVideoDecoder Decoder, FakeCodec.Faults Faults) Android(string clip, FakeCodec.Faults? faults = null, bool fallback = true)
    {
        faults ??= new FakeCodec.Faults();
        VideoCodec video = CodecOf(clip);
        AndroidVideoDecoderFactory factory = new(_ => new FakeCodec(Managed(video), video, faults), fallback ? [Managed(video)] : [])
        {
            CodecTimeout = TimeSpan.FromMilliseconds(500),
        };
        return (factory.Create(new VideoCodecConfiguration(video), new VideoDecoderOptions { ThreadCount = 1 }), faults);
    }

    // Sends the packets from the first one given, drains, and describes every frame given out.
    private static List<string> Decode(IVideoDecoder decoder, List<byte[]> packets, TimeSpan? skipTo = null)
    {
        List<string> frames = [];
        if (skipTo is { } time)
        {
            decoder.SkipTo(time);
        }

        for (int i = 0; i < packets.Count; i++)
        {
            while (!decoder.TrySend(new VideoPacket(packets[i], i * Frame, Frame)))
            {
                Assert.True(Receive());
            }

            Receive();
        }

        decoder.Drain();
        while (Receive())
        {
        }

        return frames;

        bool Receive()
        {
            if (!decoder.TryReceive(out VideoFrame? frame))
            {
                return false;
            }

            using (frame)
            {
                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                for (VideoPlane plane = VideoPlane.Y; plane <= VideoPlane.V; plane++)
                {
                    for (int row = 0; row < frame.GetVisible(plane).Height; row++)
                    {
                        hash.AppendData(frame.GetVisibleRow(plane, row));
                    }
                }

                frames.Add($"{frame.Timestamp.TotalMilliseconds} {frame.Visible.Width}x{frame.Visible.Height} {frame.Format.BitDepth} {frame.Color} {Convert.ToHexString(hash.GetHashAndReset())}");
            }

            return true;
        }
    }

    private static List<string> Reference(string clip, List<byte[]> packets)
    {
        using IVideoDecoder decoder = Managed(CodecOf(clip)).Create(new VideoCodecConfiguration(CodecOf(clip)), new VideoDecoderOptions { ThreadCount = 1 });
        return Decode(decoder, packets);
    }

    [Theory]
    [InlineData("vp9")]
    [InlineData("vp9-10")]
    [InlineData("av1")]
    [InlineData("av1-10")]
    public void GivesTheFramesTheManagedDecoderGives(string clip)
    {
        List<byte[]> packets = Packets(clip);
        (IVideoDecoder decoder, _) = Android(clip);
        using (decoder)
        {
            Assert.Equal(Reference(clip, packets), Decode(decoder, packets));
            Assert.False(((AndroidVideoDecoder)decoder).IsSoftware);

            // And again after a seek back.
            decoder.Flush();
            Assert.Equal(Reference(clip, packets), Decode(decoder, packets));
        }
    }

    [Theory]
    [InlineData("vp9", 0, -1, false)] // refuses a packet before its first frame
    [InlineData("av1", -1, 0, false)] // fails giving its first frame
    [InlineData("vp9-10", -1, -1, true)] // gives 8 bits for 10
    public void NothingIsLostWhenTheCodecNeverGivesAFrame(string clip, int input, int output, bool eightBit)
    {
        List<byte[]> packets = Packets(clip);
        (IVideoDecoder decoder, _) = Android(clip, new FakeCodec.Faults { FailAtInput = input, FailAtOutput = output, EightBitOnly = eightBit });
        using (decoder)
        {
            Assert.Equal(Reference(clip, packets), Decode(decoder, packets));
            Assert.True(((AndroidVideoDecoder)decoder).IsSoftware);
        }
    }

    [Fact]
    public void ALaterFailureGoesOnFromTheNextKeyframeAndASeekTriesTheCodecAgain()
    {
        List<byte[]> once = Packets("vp9");
        List<byte[]> twice = [.. once, .. once];
        (IVideoDecoder decoder, FakeCodec.Faults faults) = Android("vp9", new FakeCodec.Faults { FailAtInput = 5 });
        using (decoder)
        {
            List<string> frames = Decode(decoder, twice);
            List<string> expected = Reference("vp9", twice);
            Assert.Equal(expected[^once.Count..], frames[^once.Count..]);
            Assert.True(frames.Count < twice.Count, "frames before the next keyframe are lost");

            decoder.Flush();
            Assert.Equal(expected, Decode(decoder, twice));
            Assert.False(((AndroidVideoDecoder)decoder).IsSoftware);
            Assert.Equal(2, faults.Opened);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACodecThatStopsAnsweringIsGivenUp(bool hangs)
    {
        List<byte[]> packets = Packets("vp9");
        (IVideoDecoder decoder, FakeCodec.Faults faults) = Android("vp9", new FakeCodec.Faults { HangAtInput = hangs ? 0 : -1, Silent = !hangs });
        using (decoder)
        {
            Assert.Equal(Reference("vp9", packets), Decode(decoder, packets));
            Assert.True(((AndroidVideoDecoder)decoder).IsSoftware);
        }

        faults.Release.SetResult();
    }

    [Fact]
    public void WithNoSoftwareDecoderAFailureIsATypedError()
    {
        (IVideoDecoder decoder, _) = Android("vp9", new FakeCodec.Faults { FailAtInput = 0 }, fallback: false);
        using (decoder)
        {
            Assert.Throws<UnsupportedVideoException>(() => Decode(decoder, Packets("vp9")));
            Assert.Throws<UnsupportedVideoException>(() => decoder.TryReceive(out _));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(400)]
    [InlineData(420)]
    [InlineData(100_000)]
    public void ASkipGivesTheFrameShowingAtTheTimeAndAllAfter(int milliseconds)
    {
        List<byte[]> packets = Packets("vp9");
        (IVideoDecoder decoder, _) = Android("vp9");
        using (decoder)
        {
            int first = Math.Min(milliseconds / 40, packets.Count - 1);
            Assert.Equal(Reference("vp9", packets)[first..], Decode(decoder, packets, TimeSpan.FromMilliseconds(milliseconds)));
        }
    }

    [Fact]
    public async Task DisposalEndsAWaitInProgress()
    {
        (IVideoDecoder decoder, _) = Android("vp9", new FakeCodec.Faults { Silent = true });
        byte[] key = Packets("vp9")[0];
        Assert.True(decoder.TrySend(new VideoPacket(key, default, Frame)));
        decoder.Drain();
        Task waiting = Task.Run(() => decoder.TryReceive(out _));
        await Task.Delay(50);
        decoder.Dispose();
        try
        {
            await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (ObjectDisposedException)
        {
        }

        Assert.Throws<ObjectDisposedException>(() => decoder.TrySend(new VideoPacket(key, default)));
    }

    [Fact]
    public void DamagedPacketsEndInDataErrors()
    {
        Random random = new(1);
        foreach (string clip in (string[])["vp9", "av1"])
        {
            byte[] key = Packets(clip)[0];
            StreamProbe probe = new(new VideoCodecConfiguration(CodecOf(clip)));
            for (int i = 0; i < 20_000; i++)
            {
                byte[] data = key[..random.Next(1, Math.Min(key.Length, 64))];
                data[random.Next(data.Length)] = (byte)random.Next(256);
                try
                {
                    probe.Read(data);
                }
                catch (VideoException)
                {
                }
            }
        }
    }
}
