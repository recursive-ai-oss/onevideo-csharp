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

    internal static List<byte[]> Packets(string clip) => Read(Path.Combine(AppContext.BaseDirectory, "Android", "Clips", clip + ".ivf"));

    private static List<byte[]> Read(string path)
    {
        byte[] file = File.ReadAllBytes(path);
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

    private static (IVideoDecoder Decoder, FakeCodec.Faults Faults) Android(string clip, FakeCodec.Faults? faults = null, bool fallback = true, int keptBytes = 32 << 20, int threads = 1)
    {
        faults ??= new FakeCodec.Faults();
        VideoCodec video = CodecOf(clip);
        AndroidVideoDecoderFactory factory = new(_ => new FakeCodec(Managed(video), video, faults), fallback ? [Managed(video)] : [])
        {
            CodecTimeout = TimeSpan.FromMilliseconds(500),
            StallTimeout = TimeSpan.FromMilliseconds(200),
            MaxKeptBytes = keptBytes,
        };
        return (factory.Create(new VideoCodecConfiguration(video), new VideoDecoderOptions { ThreadCount = threads }), faults);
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
                Assert.True(Receive() || decoder.IsCatchingUp);
            }

            Receive();
        }

        decoder.Drain();
        while (Receive() || decoder.IsCatchingUp)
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

    // The clips have keyframes at packets 0 and 20: the first twenty are a stream with one keyframe.
    [Theory]
    [InlineData("vp9", 1, -1, 0)]
    [InlineData("vp9", 7, -1, 0)]
    [InlineData("vp9", 7, -1, 3)]
    [InlineData("av1", -1, 5, 2)]
    [InlineData("vp9-10", -1, 6, 3)]
    [InlineData("av1-10", -1, 17, 4)] // among the last, when draining
    public void AFailureAfterFramesLosesNoneAndGivesNoneTwice(string clip, int input, int output, int lag)
    {
        List<byte[]> packets = Packets(clip)[..20];
        (IVideoDecoder decoder, _) = Android(clip, new FakeCodec.Faults { FailAtInput = input, FailAtOutput = output, Lag = lag });
        using (decoder)
        {
            Assert.Equal(Reference(clip, packets), Decode(decoder, packets));
            Assert.True(((AndroidVideoDecoder)decoder).IsSoftware);
        }
    }

    // A managed decoder on several threads holds pictures, and may have none ready just when it has caught up.
    [Theory]
    [InlineData("av1", 2)]
    [InlineData("av1", 8)]
    [InlineData("vp9", 4)]
    public void AFailureLosesNoFrameWithAThreadedDecoder(string clip, int threads)
    {
        List<byte[]> packets = Packets(clip)[..20];
        for (int at = 2; at < 20; at += 3)
        {
            (IVideoDecoder decoder, _) = Android(clip, new FakeCodec.Faults { FailAtInput = at }, threads: threads);
            using (decoder)
            {
                Assert.Equal(Reference(clip, packets), Decode(decoder, packets));
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void AFailureAfterALaterKeyframeReplaysFromWhatTheCodecStillHeld(int past)
    {
        List<byte[]> once = Packets("vp9")[..20];
        List<byte[]> twice = [.. once, .. once];
        (IVideoDecoder decoder, FakeCodec.Faults faults) = Android("vp9", new FakeCodec.Faults { FailAtInput = once.Count + past, Lag = 3 });
        using (decoder)
        {
            List<string> expected = Reference("vp9", twice);
            Assert.Equal(expected, Decode(decoder, twice));

            // A seek tries the codec again.
            decoder.Flush();
            Assert.Equal(expected, Decode(decoder, twice));
            Assert.False(((AndroidVideoDecoder)decoder).IsSoftware);
            Assert.Equal(2, faults.Opened);
        }
    }

    [Theory]
    [InlineData(3, 2)]
    [InlineData(8, 0)]
    public void AFailureAfterASkipStillGivesTheFrameShowingAndAllAfter(int output, int lag)
    {
        List<byte[]> packets = Packets("vp9");
        (IVideoDecoder decoder, _) = Android("vp9", new FakeCodec.Faults { FailAtOutput = output + 2, Lag = lag });
        using (decoder)
        {
            // The managed VP9 decoder gives every frame, so those the codec left out must not come back. The one it held, not
            // yet given or let go, may.
            List<string> expected = Reference("vp9", packets);
            List<string> frames = Decode(decoder, packets, 5 * Frame);
            Assert.Equal(expected[5..], frames[^(expected.Count - 5)..]);
            Assert.InRange(frames.Count - (expected.Count - 5), 0, 1);
            Assert.True(((AndroidVideoDecoder)decoder).IsSoftware);
        }
    }

    [Fact]
    public void PastTheBoundDecodingGoesOnAtTheNextKeyframe()
    {
        List<byte[]> once = Packets("vp9")[..20];
        List<byte[]> twice = [.. once, .. once];
        (IVideoDecoder decoder, _) = Android("vp9", new FakeCodec.Faults { FailAtInput = 8 }, keptBytes: once[0].Length);
        using (decoder)
        {
            List<string> frames = Decode(decoder, twice);
            Assert.Equal(Reference("vp9", twice)[^once.Count..], frames[^once.Count..]);
            Assert.Equal(8 + once.Count, frames.Count);
        }
    }

    // A stream that changes size on frames that are not keyframes, as a codec that cannot follow sees it.
    [Fact]
    public void ACodecThatFailsAtAResizeLosesNoFrame()
    {
        string path = Path.Combine(Environment.GetEnvironmentVariable("ONEVIDEO_CORPUS") ?? "", "vp9", "vp90-2-05-resize.ivf");
        Assert.SkipUnless(File.Exists(path), "Set ONEVIDEO_CORPUS to run.");
        List<byte[]> packets = Read(path);
        (IVideoDecoder decoder, _) = Android("vp9", new FakeCodec.Faults { FailAtInput = 3 });
        using (decoder)
        {
            List<string> expected = Reference("vp9", packets);
            Assert.Equal(10, expected.Count);
            Assert.Equal(expected, Decode(decoder, packets));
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
