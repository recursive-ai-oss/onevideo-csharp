using System.Globalization;
using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests.Vp8;

/// <summary>
/// Damaged streams must end in typed errors or in frames. A short run by default; ONEVIDEO_FUZZ_ITERATIONS lengthens it, and
/// a corpus adds conformance vectors as seeds.
/// </summary>
public class Vp8FuzzTests
{
    [Fact]
    public void DamagedStreamsOnlyRaiseTypedErrors()
    {
        int iterations = int.TryParse(Environment.GetEnvironmentVariable("ONEVIDEO_FUZZ_ITERATIONS"), CultureInfo.InvariantCulture, out int n) ? n : 1500;
        List<TestPacket[]> seeds =
        [
            Vp8DecoderTests.WebM(Vp8Streams.Alpha),
            Vp8DecoderTests.Ivf(Vp8Streams.Small),
            Vp8DecoderTests.Ivf(Vp8Streams.Tall),
        ];
        string? corpus = Environment.GetEnvironmentVariable("ONEVIDEO_CORPUS");
        if (!string.IsNullOrEmpty(corpus) && Directory.Exists(Path.Combine(corpus, "vp8")))
        {
            seeds.AddRange(Directory.GetFiles(Path.Combine(corpus, "vp8"), "*.ivf").Order()
                .Select(file => Vp8DecoderTests.Ivf(File.ReadAllBytes(file)).Take(12).ToArray()));
        }

        VideoDecoderOptions options = new() { MaxWidth = 2048, MaxHeight = 2048 };
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            Random random = new(iteration);
            using IVideoDecoder decoder = new Vp8DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.Vp8), options);
            TestPacket[] seed = seeds[random.Next(seeds.Count)];
            foreach (TestPacket packet in seed)
            {
                try
                {
                    decoder.TrySend(new VideoPacket(Damage(random, packet.Data), default, alphaData: Damage(random, packet.Alpha ?? [])));
                    if (decoder.TryReceive(out VideoFrame? frame))
                    {
                        frame.Dispose();
                    }
                }
                catch (Exception exception) when (exception is VideoDataException or UnsupportedVideoException or VideoLimitExceededException)
                {
                }
                catch (Exception exception)
                {
                    Assert.Fail($"Iteration {iteration}: {exception}");
                }
            }
        }
    }

    private static byte[] Damage(Random random, byte[] original)
    {
        byte[] data = [.. original];
        if (data.Length == 0 || random.Next(3) == 0)
        {
            return data;
        }

        switch (random.Next(5))
        {
            case 0:
                return data[..random.Next(data.Length)];
            case 1:
                // The frame header and the picture size.
                data[random.Next(Math.Min(data.Length, 16))] ^= (byte)(1 << random.Next(8));
                break;
            case 2:
                random.NextBytes(data.AsSpan(random.Next(data.Length)));
                break;
            case 3:
                random.NextBytes(data.AsSpan(Math.Min(data.Length, data[0] % 2 == 0 ? 10 : 3)));
                break;
            default:
                for (int i = random.Next(1, 8); i > 0; i--)
                {
                    data[random.Next(data.Length)] = (byte)random.Next(256);
                }

                break;
        }

        return data;
    }
}
