using System.Security.Cryptography;
using RecursiveAI.OneVideo.Av1;
using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests.Av1;

/// <summary><see cref="IVideoDecoder.SkipTo"/>: what is given out is what a straight decode gives, and less work is done.</summary>
public class Av1SkipTests
{
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(100);

    [Theory]
    [InlineData("pyramid", 1)]
    [InlineData("pyramid", 2)]
    [InlineData("pyramid", 8)]
    [InlineData("inter", 1)]
    [InlineData("inter", 8)]
    [InlineData("filtered", 8)]
    public void GivesTheLatestFrameOverAndAllAfterIt(string name, int threads)
    {
        List<TestPacket> packets = [.. PacketReaders.Ivf(name switch
        {
            "pyramid" => Av1Streams.Pyramid,
            "inter" => Av1Streams.Inter,
            _ => Av1Streams.Filtered,
        })];
        using var decoder = (Av1FrameDecoder)new Av1DecoderFactory().Create(
            new VideoCodecConfiguration(VideoCodec.Av1), VideoDecoderOptions.Default with { ThreadCount = threads });
        List<(TimeSpan Time, string Checksum)> straight = Decode(decoder, packets, null, Frame);
        (int decoded, int grained) = (decoder.DecodedFrames, decoder.GrainedFrames);
        Assert.Equal(packets.Count, straight.Count);

        if (name == "pyramid")
        {
            // Skipping to the end leaves out what the last frames are not decoded from, references included.
            int before = decoder.DecodedFrames;
            Decode(decoder, packets, Frame * (packets.Count - 1), Frame);
            Assert.InRange(decoder.DecodedFrames - before, 1, decoded / 2);
        }

        // On a frame's start, within it, and past the end; with durations and without.
        foreach (TimeSpan duration in (TimeSpan[])[Frame, TimeSpan.Zero])
        {
            for (int half = 0; half <= (2 * packets.Count) + 2; half++)
            {
                TimeSpan target = Frame * half / 2;
                // The frame showing at the target if its duration says so, else the latest before it.
                int last = straight.FindLastIndex(f => f.Time <= target);
                (int decodedBefore, int grainedBefore) = (decoder.DecodedFrames, decoder.GrainedFrames);

                List<(TimeSpan, string)> skipped = Decode(decoder, packets, target, duration);

                Assert.Equal(straight[Math.Max(0, last)..], skipped);
                Assert.InRange(decoder.DecodedFrames - decodedBefore, 1, decoded);
                Assert.InRange(decoder.GrainedFrames - grainedBefore, name == "pyramid" ? skipped.Count : 0, skipped.Count);
            }
        }

        if (name == "pyramid")
        {
            Assert.Equal(packets.Count, grained);
            int before = decoder.DecodedFrames;
            Decode(decoder, packets, Frame * packets.Count, Frame);
            Assert.InRange(decoder.DecodedFrames - before, 1, decoded * 3 / 4);
        }
    }

    // Little frame memory, so that a frame held back and then lost by damage, a flush or a drain would run it out.
    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void DamageWhileSkippingEndsInVideoExceptionsAndLosesNoFrame(int threads)
    {
        List<TestPacket> packets = [.. PacketReaders.Ivf(Av1Streams.Pyramid)];
        using var decoder = (Av1FrameDecoder)new Av1DecoderFactory().Create(
            new VideoCodecConfiguration(VideoCodec.Av1), new VideoDecoderOptions { ThreadCount = threads, MaxWidth = 512, MaxHeight = 512, MaxFrameMemory = 32 << 20 });
        List<(TimeSpan, string)> straight = Decode(decoder, packets, null, Frame);
        for (int round = 0; round < 500; round++)
        {
            Random random = new(round);
            decoder.Flush();
            decoder.SkipTo(Frame * random.Next(packets.Count + 2));
            int count = 1 + random.Next(packets.Count);
            for (int i = 0; i < count; i++)
            {
                byte[] data = [.. packets[i].Data];
                if (random.Next(5) == 0)
                {
                    data[random.Next(data.Length)] ^= (byte)(1 << random.Next(8));
                    data = random.Next(4) == 0 ? data[..random.Next(1, data.Length + 1)] : data;
                }

                try
                {
                    while (!decoder.TrySend(new VideoPacket(data, Frame * i, Frame)))
                    {
                        Drop(decoder);
                    }

                    Drop(decoder);
                }
                catch (VideoException)
                {
                }
            }

            if (round % 2 == 0)
            {
                decoder.Drain();
                for (int attempt = 0; attempt <= 2 * packets.Count; attempt++)
                {
                    try
                    {
                        Drop(decoder);
                        break;
                    }
                    catch (VideoException)
                    {
                    }
                }
            }
        }

        Assert.Equal(straight, Decode(decoder, packets, null, Frame));

        static void Drop(Av1FrameDecoder decoder)
        {
            while (decoder.TryReceive(out VideoFrame? frame))
            {
                frame.Dispose();
            }
        }
    }

    // The frame held back while skipping is still the one given when damage shows only after later frames were sent: a frame
    // showing at the time, or, with every layer put out and so decoded, any frame behind it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADamagedFrameLeavesTheFrameHeldBackBeforeIt(bool allLayers)
    {
        // 4:2:2, where noise often gives block sizes there are none of: damage found only as the tiles are decoded.
        List<TestPacket> sound = [.. PacketReaders.Ivf(Av1Streams.HalfWidthChroma)];
        int left = 0;
        for (int round = 0; round < 300; round++)
        {
            Random random = new(round);
            int damaged = 1 + (round % 5);
            List<TestPacket> packets = [.. sound];
            byte[] data = [.. packets[damaged].Data];
            random.NextBytes(data.AsSpan(random.Next(data.Length / 8, data.Length)));
            packets[damaged] = packets[damaged] with { Data = data };
            TimeSpan target = allLayers ? Frame * sound.Count : Frame * damaged;

            List<(TimeSpan, string)> one = DecodeDamaged(packets, target, 1, allLayers);
            List<(TimeSpan, string)> many = DecodeDamaged(packets, target, 8, allLayers);

            Assert.True(one.SequenceEqual(many), $"Round {round}: {one.Count} and {many.Count} pictures.");
            // The frame or the one before it: a seek never ends without a picture.
            Assert.NotEmpty(one);
            left += one[0].Item1 == Frame * (damaged - 1) ? 1 : 0;
        }

        Assert.NotEqual(0, left);
    }

    // Receives only when the decoder is full, so that damage is found as late as it can be.
    private static List<(TimeSpan, string)> DecodeDamaged(List<TestPacket> packets, TimeSpan skipTo, int threads, bool allLayers)
    {
        using var decoder = (Av1FrameDecoder)new Av1DecoderFactory().Create(
            new VideoCodecConfiguration(VideoCodec.Av1), VideoDecoderOptions.Default with { ThreadCount = threads });
        decoder.OutputAllLayers = allLayers;
        decoder.SkipTo(skipTo);
        List<(TimeSpan, string)> frames = [];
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
                    frames.Add((frame.Timestamp, Convert.ToHexString(MD5.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)))));
                }
            }
            catch (VideoException)
            {
            }

            return true;
        }

        for (int i = 0; i < packets.Count; i++)
        {
            try
            {
                while (!decoder.TrySend(new VideoPacket(packets[i].Data, Frame * i, Frame)))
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

        return frames;
    }

    private static List<(TimeSpan, string)> Decode(
        Av1FrameDecoder decoder, List<TestPacket> packets, TimeSpan? skipTo, TimeSpan duration)
    {
        List<(TimeSpan, string)> frames = [];
        using MemoryStream bytes = new();
        void Receive()
        {
            while (decoder.TryReceive(out VideoFrame? frame))
            {
                using (frame)
                {
                    bytes.SetLength(0);
                    ConformanceHarness.Write(frame, bytes);
                    frames.Add((frame.Timestamp, Convert.ToHexString(MD5.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)))));
                }
            }
        }

        decoder.Flush();
        if (skipTo is { } time)
        {
            decoder.SkipTo(time);
        }

        for (int i = 0; i < packets.Count; i++)
        {
            while (!decoder.TrySend(new VideoPacket(packets[i].Data, Frame * i, duration)))
            {
                Receive();
            }

            Receive();
        }

        decoder.Drain();
        Receive();
        return frames;
    }
}
