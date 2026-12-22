using System.Diagnostics;
using RecursiveAI.OneMedia;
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
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true };
        foreach (string argument in (string[])["-v", "error", "-i", source, "-c:a", "copy", "-movflags", "empty_moov+default_base_moof", "-frag_duration", "500000", "-f", format, target])
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start)!;
            string errors = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, errors);
            return File.ReadAllBytes(target);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Skip("ffmpeg is not installed.");
            throw;
        }
        finally
        {
            File.Delete(target);
        }
    }

    // What OneAudio makes of the file itself: stereo at 48 kHz.
    private static float[] FromFile(string path)
    {
        using var stream = new StreamMediaSource(File.OpenRead(path), leaveOpen: false);
        var options = new MediaOpenOptions { LeaveOpen = true };
        using var feed = new FileAudioFeed(() => MediaFile.Open(stream, options: options), 0);
        return Drain(new Resampled(feed));
    }

    private static float[] Drain(Resampled source)
    {
        var all = new List<float>();
        var block = new float[2048];
        int read;
        while ((read = source.Read(block)) > 0)
        {
            all.AddRange(block.AsSpan(0, read * 2));
        }

        return [.. all];
    }

    // A file feed's sound at the rate and layout a source buffer feed gives.
    private sealed class Resampled(IAudioFeed feed)
    {
        private readonly ResamplingRateProcessor _processor = Create(feed.SampleRate);
        private readonly float[] _raw = new float[4096 * 2];
        private int _start;
        private int _end;
        private bool _ended;

        public int Read(Span<float> destination)
        {
            while (true)
            {
                if (_start == _end && !_ended)
                {
                    var channels = new float[4096 * feed.Channels];
                    int frames = 0;
                    while (frames == 0 && !_ended)
                    {
                        _ended = feed.Read(channels, out frames) != FeedStatus.Data;
                    }

                    for (int i = 0; i < frames; i++)
                    {
                        _raw[i * 2] = channels[i * feed.Channels];
                        _raw[(i * 2) + 1] = channels[(i * feed.Channels) + feed.Channels - 1];
                    }

                    (_start, _end) = (0, frames);
                }

                if (_start == _end)
                {
                    return _processor.Flush(destination);
                }

                _processor.Process(_raw.AsSpan(_start * 2, (_end - _start) * 2), destination, out int used, out int written);
                _start += used;
                if (written > 0)
                {
                    return written;
                }
            }
        }

        private static ResamplingRateProcessor Create(int rate)
        {
            var processor = new ResamplingRateProcessor();
            processor.Reset(rate / 48_000.0);
            return processor;
        }
    }

    private static float[] Feed(MediaSource source, TrackBuffer track, Action? whenWaiting = null)
    {
        using var feed = new SourceAudioFeed(source, track);
        var samples = new List<float>();
        var block = new float[2048];
        for (int i = 0; i < 100_000; i++)
        {
            FeedStatus status = feed.Read(block, out int frames);
            if (status == FeedStatus.Ended)
            {
                return [.. samples];
            }

            if (status == FeedStatus.Waiting)
            {
                whenWaiting!();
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
        void More()
        {
            if (at == stream.Length)
            {
                source.EndOfStream();
                return;
            }

            int length = Math.Min(stream.Length - at, random.Next(1, 700));
            buffer.AppendBuffer(stream.AsSpan(at, length));
            source.RunTasks();
            Assert.Null(source.Failure);
            at += length;
        }

        while (buffer.Tracks.Count == 0 || buffer.Tracks[0].Count == 0)
        {
            More();
        }

        return Feed(source, buffer.Tracks[0], More);
    }

    // How far the two are apart, and how much of the reference lies above the AAC-LC core's band.
    private static double Difference(float[] actual, float[] expected, int from, int to)
    {
        double error = 0;
        double power = 0;
        for (int i = from; i < to; i++)
        {
            error += (actual[i] - expected[i]) * (double)(actual[i] - expected[i]);
            power += expected[i] * (double)expected[i];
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
            Assert.True(difference < 0.02, $"Seed {seed}: {difference:F4}");
        }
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
        Assert.True(difference < 0.02, $"{difference:F4}");
        foreach (int from in (int[])[4800, (2 * twoSeconds) + 9600])
        {
            Assert.InRange(actual.AsSpan(from, 9600).ToArray().Max(), 0.05f, 0.2f);
        }
    }
}
