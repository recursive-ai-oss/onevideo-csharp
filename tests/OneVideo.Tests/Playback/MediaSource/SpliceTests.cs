using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback.Media;

/// <summary>The start of a stream, the append window, and sound appended over sound.</summary>
public sealed class SpliceTests
{
    private static MediaSource Attached()
    {
        var source = new MediaSource(new MediaSourceOptions { Types = new MediaTypeSupport(new VideoDecoderRegistry()) });
        source.Attach();
        return source;
    }

    private static void Append(MediaSource source, SourceBuffer buffer, params byte[][] pieces)
    {
        foreach (byte[] piece in pieces)
        {
            buffer.AppendBuffer(piece);
            source.RunTasks();
            Assert.False(buffer.Updating);
        }

        Assert.Null(source.Failure);
    }

    // The left channel from the start to the end.
    private static float[] ReadAll(MediaSource source, SourceBuffer buffer)
    {
        source.EndOfStream();
        using var feed = new SourceAudioFeed(source, buffer.Tracks[0]);
        var samples = new List<float>();
        var block = new float[1000 * 2];
        for (int i = 0; i < 100_000; i++)
        {
            FeedStatus status = feed.Read(block, out int frames);
            if (status != FeedStatus.Data)
            {
                Assert.Equal(FeedStatus.Ended, status);
                return [.. samples];
            }

            for (int f = 0; f < frames; f++)
            {
                samples.Add(block[f * 2]);
            }
        }

        throw new InvalidOperationException("The feed did not end.");
    }

    private static (string Type, string Stream) Codec(string codec) => (codec == "aac" ? Session.Aac : Session.Opus, $"{codec}-lo");

    private static float[] Whole(string codec, double windowStart = 0)
    {
        (string type, string stream) = Codec(codec);
        using MediaSource source = Attached();
        SourceBuffer buffer = source.AddSourceBuffer(type);
        buffer.AppendWindowStart = windowStart;
        Append(source, buffer, Session.Data($"{stream}-init"), Session.Segments(stream, 1, 4));
        Assert.Equal(windowStart, Assert.Single(buffer.Buffered).Start.TotalSeconds, 6);
        return ReadAll(source, buffer);
    }

    [Theory]
    [InlineData("aac", 0.5)]
    [InlineData("aac", 0.93)]
    [InlineData("opus", 0.5)]
    [InlineData("opus", 0.93)]
    public void SoundBeforeTheAppendWindowPrimesTheDecoderAndIsNotPlayed(string codec, double start)
    {
        float[] whole = Whole(codec);
        float[] windowed = Whole(codec, start);
        int skipped = (int)Math.Round(start * 48_000);
        Assert.InRange(windowed.Length, whole.Length - 48, whole.Length + 48);

        // Silence up to the window, then exactly the sound that was there, from the first sample.
        Assert.All(windowed.Take(skipped), s => Assert.Equal(0, s));
        // WebM gives times in milliseconds, so a decoder started partway may sit that far from one started at the beginning.
        int lag = codec == "aac" ? 0 : Enumerable.Range(-48, 97).MinBy(l => Enumerable.Range(skipped, 4800).Sum(i => Math.Abs(windowed[i] - whole[i + l])));
        for (int i = skipped; i < whole.Length - 2000; i++)
        {
            Assert.True(Math.Abs(windowed[i] - whole[i + lag]) < 0.02, $"Sample {i}: {windowed[i]} for {whole[i + lag]} at lag {lag}");
        }
    }

    [Fact]
    public void SoundAppendedOverSoundIsCrossFadedWhereItStartsAndDoesNotDrift()
    {
        using var source = new MediaSource(new MediaSourceOptions
        {
            Types = new MediaTypeSupport(new VideoDecoderRegistry()),
            Parser = static (_, _) => new TestSegmentStream(),
            AudioDecoder = static (demuxer, _) => new TestAudioDecoder(demuxer),
        });
        source.Attach();
        SourceBuffer buffer = source.AddSourceBuffer(SourceRig.AudioType);

        // Two seconds, then other sound (from 5 s of its source on) appended from the middle of a packet at 0.99 s to 1.49 s.
        Append(source, buffer, TestStream.Init(audio: "opus"), TestStream.Audio(0, 100));
        buffer.TimestampOffset = 0.99 - 5;
        Append(source, buffer, TestStream.Audio(250, 275));
        Assert.Equal([(0, 2)], SourceRig.Seconds(buffer.Buffered));
        float[] heard = ReadAll(source, buffer);
        Assert.InRange(heard.Length, 95_999, 96_001);

        double At(int i) => heard[i] * 100;
        int splice = (int)Math.Round(0.99 * 48_000);
        int back = (int)Math.Round(1.49 * 48_000);
        for (int i = 0; i < splice; i++)
        {
            Assert.Equal(i / 48_000.0, At(i), 0.001);
        }

        // From the old sound to the new in even steps over the cross-fade.
        for (int i = 0; i < 1024; i += 100)
        {
            double gain = (i + 1) / 1025.0;
            double old = (splice + i) / 48_000.0;
            double fresh = 5 + (i / 48_000.0);
            Assert.Equal((old * (1 - gain)) + (fresh * gain), At(splice + i), 0.002);
        }

        for (int i = splice + 1100; i < back; i += 7)
        {
            Assert.Equal(5 + ((i - splice) / 48_000.0), At(i), 0.001);
        }

        // What is left of the old sound follows exactly where it belongs.
        for (int i = back + 1; i < heard.Length - 1; i += 7)
        {
            Assert.Equal(i / 48_000.0, At(i), 0.001);
        }
    }

    [Theory]
    [InlineData("aac", 0.0)]
    [InlineData("aac", 0.013)]
    [InlineData("opus", 0.0)]
    [InlineData("opus", 0.013)]
    public void AnOverlappingAppendOfRealSoundHasNoClick(string codec, double shift)
    {
        (string type, string stream) = Codec(codec);
        using MediaSource source = Attached();
        SourceBuffer buffer = source.AddSourceBuffer(type);
        Append(source, buffer, Session.Data($"{stream}-init"), Session.Segments(stream, 1, 4));

        // The second segment again, of the other quality: over the middle of what is buffered.
        buffer.TimestampOffset = shift;
        Append(source, buffer, Session.Data($"{codec}-hi-init"), Session.Data($"{codec}-hi-2"));
        float[] heard = ReadAll(source, buffer);
        Assert.InRange(heard.Length, 48_000 * 39 / 10, 48_000 * 41 / 10);

        // A 440 Hz tone at about a tenth of full scale moves by less than 0.0073 a sample. A shifted copy of it is out of phase
        // where the old sound comes back, which the spec does not smooth: the step there is bounded by the tone itself.
        for (int i = 4800; i < heard.Length - 4800; i++)
        {
            double limit = shift != 0 && i is > (48_000 * 18 / 10) and < (48_000 * 22 / 10) ? 0.3 : 0.02;
            Assert.True(Math.Abs(heard[i + 1] - heard[i]) < limit, $"A step of {heard[i + 1] - heard[i]} at {i / 48_000.0:F4} s");
        }

        for (int i = 4800; i < heard.Length - 5760; i += 960)
        {
            Assert.True(heard.AsSpan(i, 960).ToArray().Max() > 0.05f, $"Quiet at {i / 48_000.0:F3} s");
        }
    }
}
