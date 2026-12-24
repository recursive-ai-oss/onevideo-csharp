using System.Globalization;
using System.Security.Cryptography;
using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>
/// Real files through the whole player, against ffmpeg's checksum of every frame and its decoded sound. Short clips are in
/// the repository; make-media.sh makes the longer ones.
/// </summary>
public class RealMediaTests
{
    private const int Rate = 48_000;
    private const int DeviceQueue = 960;
    private const int Window = 4800;

    [Theory]
    [InlineData("vp8-alpha.webm")]
    [InlineData("h264-aac.mp4")]
    [InlineData("vp8-opus.webm")]
    [InlineData("vp8-vorbis.webm")]
    [InlineData("vp8-alpha-opus.webm")]
    [InlineData("vp9-alpha-opus.webm")]
    [InlineData("vp9-opus.webm")]
    [InlineData("vp9-aac.mp4")]
    [InlineData("late-opus.webm")]
    [InlineData("late-vorbis.webm")]
    [InlineData("late-aac.mkv")]
    [InlineData("av1-aac.mp4")]
    [InlineData("av1-opus.webm")]
    [InlineData("av1-10-opus.mp4")]
    [InlineData("av1-10-vorbis.webm")]
    [InlineData("av1-8.mp4")]
    [InlineData("av1-10.webm")]
    public void SeekingGivesTheFrameAtThatTime(string name)
    {
        (string path, List<Frame> frames) = Media(name);
        using var rig = new Rig(audio: false, realCodecs: true);
        rig.Player.Open(path);
        rig.Player.Update();
        Assert.Null(rig.Player.Error);

        // Forwards, then backwards, then jumping about: the first instant of a frame, its middle and its last millisecond.
        var random = new Random(7);
        int[] picks = [.. Enumerable.Range(0, 12).Select(_ => random.Next(frames.Count - 1)), 0, frames.Count - 1];
        int[] order = [.. picks.Order(), .. picks.OrderDescending(), .. picks];
        for (int i = 0; i < order.Length; i++)
        {
            int n = order[i];
            TimeSpan next = n + 1 < frames.Count ? frames[n + 1].Time : frames[n].Time + frames[n].Duration;
            TimeSpan at = (i % 3) switch
            {
                0 => frames[n].Time,
                1 => frames[n].Time + ((next - frames[n].Time) / 2),
                _ => next - TimeSpan.FromMilliseconds(1),
            };
            rig.Player.Seek(at);
            rig.Player.Update();
            Assert.True(rig.Player.TryGetFrame(out VideoFrame? frame));
            using (frame)
            {
                Assert.True(frames[n].Time == frame.Timestamp && frames[n].Hash == Hash(frame), $"at {at}: wanted frame {n} ({frames[n].Time}), got {frame.Timestamp}");
            }
        }

        Assert.Null(rig.Player.Error);
        Assert.Equal(0, rig.Player.Quality.Corrupt);
    }

    [Theory]
    [InlineData("h264-aac.mp4")]
    [InlineData("vp8-opus.webm")]
    [InlineData("vp8-vorbis.webm")]
    [InlineData("vp8-alpha-opus.webm")]
    [InlineData("vp9-opus.webm")]
    [InlineData("vp9-aac.mp4")]
    [InlineData("late-opus.webm")]
    [InlineData("late-vorbis.webm")]
    [InlineData("late-aac.mkv")]
    [InlineData("av1-aac.mp4")]
    [InlineData("av1-opus.webm")]
    [InlineData("av1-10-opus.mp4")]
    [InlineData("av1-10-vorbis.webm")]
    public void PlaysEveryFrameOnceInStepWithTheSound(string name)
    {
        (string path, List<Frame> frames) = Media(name);
        float[] reference = Sound(path);
        double seconds = (double)reference.Length / Rate;

        // A track that starts late has nothing to match until it does.
        double sounds = (double)Array.FindIndex(reference, s => Math.Abs(s) > 0.001f) / Rate;
        Assert.InRange(sounds, 0, name.StartsWith("late-", StringComparison.Ordinal) ? 1.6 : 0.1);
        using var rig = new Rig(lagFrames: DeviceQueue, recordSeconds: (int)seconds + 30, realCodecs: true);
        rig.Player.Open(path);
        rig.Player.Update();
        Assert.Null(rig.Player.Error);

        // What was shown, and how much sound had left the device by then.
        var shown = new List<(TimeSpan Time, string? Hash, long Heard)>();
        TimeSpan last = TimeSpan.MinValue;
        List<(long Heard, TimeSpan Time, TimeSpan Duration)> steps = [];
        void Watch(bool hash)
        {
            Assert.True(rig.Player.TryGetFrame(out VideoFrame? frame));
            using (frame)
            {
                long heard = rig.Player.AudioOutput!.Counters.FramesPlayed;
                steps.Add((heard, frame.Timestamp, frame.Duration));
                if (frame.Timestamp != last)
                {
                    last = frame.Timestamp;
                    shown.Add((last, hash ? Hash(frame) : null, heard));
                }
            }
        }

        rig.Player.Play();
        for (int i = 0; i < (seconds + 10) * 100 && !rig.Player.Ended; i++)
        {
            rig.Run(10, () => Watch(hash: true));
        }

        Assert.True(rig.Player.Ended);
        Assert.Null(rig.Player.Error);
        Assert.Equal(frames.Select(f => f.Time), shown.Select(s => s.Time));
        Assert.Equal(frames.Select(f => f.Hash), shown.Select(s => s.Hash!));
        Assert.Equal(0, rig.Player.Quality.Dropped);

        // Where each moment of the device's output lies in ffmpeg's decoding of the sound, found by matching the samples.
        float[] recording = new float[((int)seconds + 30) * Rate * 2];
        long recorded = rig.Backend.CopyRecording(recording);
        double worst = 0;
        int measured = 0;
        for (int i = 1; i < steps.Count; i += 53)
        {
            long heard = steps[i].Heard;
            if (heard < Window || heard > recorded || steps[i].Time.TotalSeconds < sounds + 0.2 || steps[i].Time.TotalSeconds > seconds - 0.2)
            {
                continue;
            }

            double media = Locate(recording, reference, heard, steps[i].Time);
            double offset = media - steps[i].Time.TotalSeconds;

            // Positive while the frame is up: from no earlier than 40 ms before it to 40 ms after it ends.
            Assert.InRange(offset, -0.040, steps[i].Duration.TotalSeconds + 0.040);

            // At the moment a frame appears the offset is the error alone.
            int at = shown.FindIndex(s => s.Time == steps[i].Time);
            if (at > 0)
            {
                double appeared = media - ((heard - shown[at].Heard) / (double)Rate) - steps[i].Time.TotalSeconds;
                worst = Math.Max(worst, Math.Abs(appeared));
                measured++;
            }
        }

        // With the mapping confirmed all along the file, judge every frame by one mapping: that of the middle.
        int middle = steps.FindIndex(s => s.Time.TotalSeconds >= seconds / 2);
        long shift = steps[middle].Heard - (long)Math.Round(Locate(recording, reference, steps[middle].Heard, steps[middle].Time) * Rate);
        double every = shown.Where(s => s.Heard > 0 && s.Time.TotalSeconds > 0.1 && s.Time.TotalSeconds < seconds - 0.2)
            .Max(s => Math.Abs(((s.Heard - shift) / (double)Rate) - s.Time.TotalSeconds));
        Console.WriteLine($"{name}: {shown.Count} frames; worst A/V offset as a frame appears {every * 1000:F1} ms over all frames, {worst * 1000:F1} ms at {measured} points matched one by one");
        Assert.True(measured > 8);
        Assert.InRange(every, 0, 0.040);
        Assert.InRange(worst, 0, 0.040);

        // The same after seeking, both ways.
        worst = 0;
        double worstAppearing = 0;
        foreach (double target in new[] { seconds * 0.7, (seconds * 0.2) + sounds, seconds * 0.5 })
        {
            rig.Seek(target);
            rig.Player.Play();
            int from = steps.Count;
            rig.Run(1500, () => Watch(hash: false));
            recorded = rig.Backend.CopyRecording(recording);
            for (int i = from + 30; i < steps.Count; i++)
            {
                bool appears = steps[i].Time != steps[i - 1].Time;
                if (!appears && (i - from) % 20 != 0)
                {
                    continue;
                }

                double offset = Locate(recording, reference, steps[i].Heard, steps[i].Time) - steps[i].Time.TotalSeconds;
                Assert.InRange(offset, -0.040, steps[i].Duration.TotalSeconds + 0.040);
                worst = Math.Max(worst, offset);
                if (appears)
                {
                    Assert.InRange(offset, -0.040, 0.040);
                    worstAppearing = Math.Max(worstAppearing, Math.Abs(offset));
                }
            }
        }

        Console.WriteLine($"{name}: after seeks, worst A/V offset as a frame appears {worstAppearing * 1000:F1} ms; the sound was at most {worst * 1000:F1} ms past the timestamp of the frame still on screen");
    }

    /// <summary>The same play-through with decoding on worker threads and time passing as it does.</summary>
    [Fact]
    public void PlaysInRealTimeOnWorkerThreads()
    {
        (string path, List<Frame> frames) = Media("vp8-opus.webm");
        var decoders = new VideoDecoderRegistry();
        decoders.Register(new Vp8DecoderFactory());
        var backend = new OneAudio.Devices.ManualBackend { LagFrames = DeviceQueue };
        using var player = new MediaPlayer(new MediaPlayerOptions { Decoders = decoders, AudioBackend = backend });
        player.Open(path);
        player.Play();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        long advanced = 0;
        TimeSpan last = TimeSpan.MinValue;
        int shown = 0;
        double worst = 0;
        while (!player.Ended && watch.Elapsed < frames[^1].Time + TimeSpan.FromSeconds(30))
        {
            int due = (int)((watch.Elapsed.TotalSeconds * Rate) - advanced);
            advanced += due;
            player.AudioOutput!.Advance(due);
            player.Update();
            if (player.TryGetFrame(out VideoFrame? frame))
            {
                using (frame)
                {
                    if (frame.Timestamp != last)
                    {
                        Assert.True(frame.Timestamp > last);
                        last = frame.Timestamp;
                        shown++;
                        if (shown > 30)
                        {
                            worst = Math.Max(worst, Math.Abs((player.CurrentTime - frame.Timestamp).TotalSeconds));
                        }
                    }
                }
            }

            Thread.Sleep(2);
        }

        Console.WriteLine($"real time: {shown} of {frames.Count} frames shown, {player.Quality.Dropped} dropped, a new frame at most {worst * 1000:F1} ms from the position");
        Assert.True(player.Ended);
        // How many frames are shown is the machine's doing as much as the player's, so the count is only reported.
        Assert.Null(player.Error);
    }

    // The media time, in ffmpeg's decoding, of the sound that ended at output frame 'heard'; searched within half a second of 'near'.
    private static double Locate(float[] recording, float[] reference, long heard, TimeSpan near)
    {
        ReadOnlySpan<float> window = recording.AsSpan((int)(heard - Window) * 2, Window * 2);
        int centre = (int)(near.TotalSeconds * Rate);
        int best = 0;
        double bestScore = double.MinValue;
        double loudness = 1e-9;
        for (int i = 0; i < Window; i += 8)
        {
            loudness += window[i * 2] * window[i * 2];
        }

        for (int end = Math.Max(Window, centre - (Rate / 2)); end <= Math.Min(reference.Length, centre + (Rate / 2)); end++)
        {
            // Left channel only; every eighth sample is plenty to tell one stretch of noise from another.
            double dot = 0;
            double power = 1e-9;
            for (int i = 0; i < Window; i += 8)
            {
                float r = reference[end - Window + i];
                dot += window[i * 2] * r;
                power += r * r;
            }

            double score = dot / Math.Sqrt(power * loudness);
            if (score > bestScore)
            {
                (best, bestScore) = (end, score);
            }
        }

        Assert.True(bestScore > 0.7, $"the output around {near} is not the file's sound");
        return (double)best / Rate;
    }

    // ffmpeg's decoding of the sound, left channel.
    private static float[] Sound(string path)
    {
        byte[] bytes = File.ReadAllBytes(Reference(path, ".f32"));
        var left = new float[bytes.Length / 8];
        for (int i = 0; i < left.Length; i++)
        {
            left[i] = BitConverter.ToSingle(bytes, i * 8);
        }

        return left;
    }

    private static (string Path, List<Frame> Frames) Media(string name)
    {
        string? directory = name is "vp8-alpha.webm" or "av1-8.mp4" or "av1-10.webm"
            ? System.IO.Path.Combine(AppContext.BaseDirectory, "Playback", "Data")
            : Environment.GetEnvironmentVariable("ONEVIDEO_PLAYBACK_MEDIA");
        Assert.SkipWhen(string.IsNullOrEmpty(directory), "ONEVIDEO_PLAYBACK_MEDIA is not set; see Playback/make-media.sh.");
        string path = System.IO.Path.Combine(directory!, name);
        var frames = new List<Frame>();
        long numerator = 1;
        long denominator = 1000;
        foreach (string line in File.ReadLines(Reference(path, ".framemd5")))
        {
            // "#tb 0: 1/1000", then stream, dts, pts, duration, size, md5.
            if (line.StartsWith("#tb ", StringComparison.Ordinal))
            {
                string[] parts = line[(line.IndexOf(':', StringComparison.Ordinal) + 1)..].Split('/');
                numerator = long.Parse(parts[0], CultureInfo.InvariantCulture);
                denominator = long.Parse(parts[1], CultureInfo.InvariantCulture);
            }
            else if (!line.StartsWith('#'))
            {
                string[] field = line.Split(',', StringSplitOptions.TrimEntries);
                TimeSpan Time(string ticks) => new((long)Math.Round(
                    long.Parse(ticks, CultureInfo.InvariantCulture) * (decimal)TimeSpan.TicksPerSecond * numerator / denominator,
                    MidpointRounding.AwayFromZero));
                frames.Add(new Frame(Time(field[2]), Time(field[3]), field[5]));
            }
        }

        return (path, frames);
    }

    private static string Reference(string path, string extension) => System.IO.Path.ChangeExtension(path, null) + extension;

    private static string Hash(VideoFrame frame)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        for (VideoPlane plane = VideoPlane.Y; plane <= VideoPlane.Alpha; plane++)
        {
            if (frame.Format.HasPlane(plane))
            {
                int rows = frame.GetVisible(plane).Height;
                for (int row = 0; row < rows; row++)
                {
                    md5.AppendData(frame.GetVisibleRow(plane, row));
                }
            }
        }

        return Convert.ToHexStringLower(md5.GetHashAndReset());
    }

    private readonly record struct Frame(TimeSpan Time, TimeSpan Duration, string Hash);
}
