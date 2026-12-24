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
