using System.Diagnostics;
using RecursiveAI.OneMedia;
using RecursiveAI.OneMedia.Audio;
using RecursiveAI.OneVideo.Playback;
using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests.Playback.Media;

/// <summary>
/// HE-AAC whose configuration says plain AAC-LC at half the rate (implicit signalling), from the ISO/IEC 14496-26 conformance
/// streams, repackaged into fragments by ffmpeg.
/// </summary>
public sealed class HeAacTests
{
    private static byte[] Repackage(string source, string format)
    {
        string target = Path.Combine(Path.GetTempPath(), $"heaac-{Guid.NewGuid():N}");
        try
        {
            Ffmpeg(["-i", source, "-c:a", "copy", "-movflags", "empty_moov+default_base_moof", "-frag_duration", "500000", "-f", format, target]);
            return File.ReadAllBytes(target);
        }
        finally
        {
            File.Delete(target);
        }
    }

    private static void Ffmpeg(string[] arguments)
    {
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true };
        foreach (string argument in (string[])["-v", "error", .. arguments])
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start)!;
            string errors = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, errors);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Skip("ffmpeg is not installed.");
        }
    }

    // What OneAudio makes of the file itself, brought to 48 kHz stereo as a source buffer's sound is.
    private static float[] FromFile(string path)
    {
        using var stream = new StreamMediaSource(File.OpenRead(path), leaveOpen: false);
        using var file = MediaFile.Open(stream, options: new MediaOpenOptions { LeaveOpen = true });
        using var decoder = new StereoDecoder(file.Decode(file.Audio!));
        var all = new List<float>();
        var block = new float[2048];
        int read;
        while ((read = decoder.Read(block)) > 0)
        {
            all.AddRange(block.AsSpan(0, read * 2));
        }

        return [.. all];
    }

    private static float[] Feed(MediaSource source, TrackBuffer track, Func<bool>? append = null)
    {
        using var feed = new SourceAudioFeed(source, track);
        var samples = new List<float>();
        var block = new float[2048];
        for (int i = 0; i < 100_000; i++)
        {
            // As playback does, keep a second ahead of what is read; only the first read finds as little as there can be.
            while (i > 0 && append is not null && track.Highest.End < (samples.Count / 2 * TimeSpan.TicksPerSecond / 48_000) + TimeSpan.TicksPerSecond && append())
            {
            }

            FeedStatus status = feed.Read(block, out int frames);
            if (status == FeedStatus.Ended)
            {
                return [.. samples];
            }

            if (status == FeedStatus.Waiting)
            {
                append!();
            }

            samples.AddRange(block.AsSpan(0, frames * 2));
        }

        throw new InvalidOperationException("The feed did not end.");
    }

    // Appended in random pieces while the sound is read, so that the decoder opens on as little as there is.
    private static float[] Play(string type, byte[] stream, int seed)
    {
        using var source = new MediaSource(new MediaSourceOptions { Types = new MediaTypeSupport(new VideoDecoderRegistry()) });
        source.Attach();
        SourceBuffer buffer = source.AddSourceBuffer(type);
        var random = new Random(seed);
        int at = 0;
        bool More()
        {
            if (at == stream.Length)
            {
                if (source.ReadyState == MediaSourceReadyState.Open)
                {
                    source.EndOfStream();
                }

                return false;
            }

            int length = Math.Min(stream.Length - at, random.Next(1, 700));
            buffer.AppendBuffer(stream.AsSpan(at, length));
            source.RunTasks();
            Assert.Null(source.Failure);
            at += length;
            return true;
        }

        while (buffer.Tracks.Count == 0 || buffer.Tracks[0].Count == 0)
        {
            More();
        }

        return Feed(source, buffer.Tracks[0], More);
    }

    // How far the two are apart, and how much of the reference lies above the AAC-LC core's band.
    private static double Difference(float[] actual, float[] expected, int from, int to, int shift = 0)
    {
        double error = 0;
        double power = 0;
        for (int i = from; i < to; i++)
        {
            error += (actual[i] - expected[i + shift]) * (double)(actual[i] - expected[i + shift]);
            power += expected[i + shift] * (double)expected[i + shift];
        }

        return Math.Sqrt(error / power);
    }

    [Theory]
    [InlineData("al_sbr_e_44_1", Session.Aac, "mp4")]
    [InlineData("al_sbr_e_44_2", Session.Aac, "mp4")]
    [InlineData("al_sbr_e_44_1", "audio/aac", "adts")]
    [InlineData("al_sbr_e_44_2", "audio/aac", "adts")]
    public void PlaysAtItsRealRate(string name, string type, string format)
    {
        string path = Corpus.Require($"aac/{name}.mp4");
        float[] expected = FromFile(path);
        foreach (int seed in (int[])[1, 2, 3])
        {
            float[] actual = Play(type, Repackage(path, format), seed);
            Assert.InRange(actual.Length, expected.Length - 9000, expected.Length + 9000);
            double difference = Difference(actual, expected, 9600, Math.Min(actual.Length, expected.Length) - 9600);
            int lag = Enumerable.Range(-6000, 12001).MinBy(l => Difference(actual, expected, 48000, 52000, 2 * l));
            Assert.True(difference < 0.02, $"Seed {seed}: {difference:F4}, lengths {actual.Length} {expected.Length}, best lag {lag}: {Difference(actual, expected, 48000, 90000, 2 * lag):F4}");
        }
    }

    // The decoder opens on sound that shows no SBR at all, under the very configuration the HE-AAC that follows has.
    [Fact]
    public void SbrThatShowsOnlyLaterIsHeard()
    {
        string path = Corpus.Require("aac/al_sbr_e_44_2.mp4");
        float[] expected = FromFile(path);
        string plain = Path.Combine(Path.GetTempPath(), $"lc-{Guid.NewGuid():N}.m4a");
        byte[] lc;
        try
        {
            Ffmpeg(["-f", "lavfi", "-i", "sine=frequency=440:sample_rate=22050:duration=1", "-ac", "2", "-c:a", "aac", plain]);
            lc = Repackage(plain, "mp4");
        }
        finally
        {
            File.Delete(plain);
        }

        using var source = new MediaSource(new MediaSourceOptions { Types = new MediaTypeSupport(new VideoDecoderRegistry()) });
        source.Attach();
        SourceBuffer buffer = source.AddSourceBuffer(Session.Aac);
        void Append(byte[] bytes)
        {
            buffer.AppendBuffer(bytes);
            source.RunTasks();
            Assert.Null(source.Failure);
        }

        Append(lc);
        using var feed = new SourceAudioFeed(source, buffer.Tracks[0]);
        var block = new float[2048];
        var samples = new List<float>();

        // Half a second in, the decoder is open and has seen plain AAC-LC only.
        while (samples.Count < 48_000)
        {
            Assert.Equal(FeedStatus.Data, feed.Read(block, out int frames));
            samples.AddRange(block.AsSpan(0, frames * 2));
        }

        double joint = buffer.Buffered[^1].End.TotalSeconds;
        buffer.TimestampOffset = joint;
        Append(Repackage(path, "mp4"));
        source.EndOfStream();
        for (FeedStatus status = FeedStatus.Data; status == FeedStatus.Data;)
        {
            status = feed.Read(block, out int frames);
            samples.AddRange(block.AsSpan(0, frames * 2));
        }

        // Well into the HE-AAC, with its high band, it is what the file gives.
        int shift = 2 * (int)Math.Round(joint * 48_000);
        float[] actual = [.. samples];
        Assert.True(actual.Length > 10 * 48_000, $"{actual.Length} samples");
        double difference = Enumerable.Range(-1500, 3001).Min(lag => Difference(actual, expected, 8 * 48_000, (8 * 48_000) + 4000, (2 * lag) - shift));
        Assert.True(difference < 0.05, $"{difference:F4}");
    }

    [Theory]
    [InlineData("al_sbr_e_44_1")]
    [InlineData("al_sbr_e_44_2")]
    public void ASwitchBetweenAacLcAndHeAacKeepsRateAndChannels(string name)
    {
        string path = Corpus.Require($"aac/{name}.mp4");
        float[] expected = FromFile(path);
        using var session = new Session();
        SourceBuffer audio = session.Source.AddSourceBuffer(Session.Aac);

        // The AAC-LC tone, HE-AAC from 2 s, the tone again from 4 s.
        session.Append(audio, [.. Session.Data("aac-lo-init"), .. Session.Segments("aac-lo", 1, 2)]);
        audio.TimestampOffset = 2;
        audio.AppendWindowEnd = 4;
        session.Append(audio, Repackage(path, "mp4"));
        audio.AppendWindowEnd = double.PositiveInfinity;
        audio.TimestampOffset = 2;
        session.Append(audio, [.. Session.Data("aac-lo-init"), .. Session.Segments("aac-lo", 3, 3)]);
        session.Source.EndOfStream();

        float[] actual = Feed(session.Source, audio.Tracks[0]);
        int twoSeconds = 2 * 48_000 * 2;
        double difference = Difference(actual, [.. new float[twoSeconds], .. expected], twoSeconds + 19200, (2 * twoSeconds) - 9600);
        int lag = Enumerable.Range(-3000, 6001).MinBy(l => Difference(actual, [.. new float[twoSeconds], .. expected], twoSeconds + 48000, twoSeconds + 52000, 2 * l));
        Assert.True(difference < 0.02, $"{difference:F4} best lag {lag}: {Difference(actual, [.. new float[twoSeconds], .. expected], twoSeconds + 19200, (2 * twoSeconds) - 9600, 2 * lag):F4}");
        foreach (int from in (int[])[4800, (2 * twoSeconds) + 9600])
        {
            Assert.InRange(actual.AsSpan(from, 9600).ToArray().Max(), 0.05f, 0.2f);
        }
    }
}
