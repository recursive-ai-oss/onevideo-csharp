using System.Security.Cryptography;
using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>
/// A four second file (30 fps, keyframes every half second, a rising tone) with its edit lists rewritten. What is presented
/// at each time is what the untouched file presents at the media time the edits put there.
/// </summary>
public class EditListTests
{
    // Video ticks are 15360 to the second; audio 48000, after 1024 of encoder delay.
    private static readonly Dictionary<string, (int Length, double Media)[]> Cases = new()
    {
        ["later start"] = [(3000, 1.0)],
        ["empty first"] = [(500, -1), (4000, 0)],
        ["cut end"] = [(2500, 0)],
        ["cut middle"] = [(1200, 0), (1800, 2.2)],
        ["cut twice"] = [(700, 0.3), (600, 1.7), (500, 3.2)],
    };

    private static byte[] Original => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Playback", "Data", "edits.mp4"));

    private static byte[] Edited((int Length, double Media)[] edits) => Mp4Bytes.Edit(
        Original,
        [.. edits.Select(e => (e.Length, e.Media < 0 ? -1 : (int)Math.Round(e.Media * 15360)))],
        [.. edits.Select(e => (e.Length, e.Media < 0 ? -1 : (int)Math.Round(e.Media * 48000) + 1024))]);

    [Theory]
    [InlineData("later start")]
    [InlineData("empty first")]
    [InlineData("cut end")]
    [InlineData("cut middle")]
    [InlineData("cut twice")]
    public void PlaysWhatTheEditsPresent(string name)
    {
        (int Length, double Media)[] edits = Cases[name];
        double length = edits.Sum(e => e.Length) / 1000.0;
        var (frames, sound) = Play(Original, 4);
        var (seen, heard) = Play(Edited(edits), length);

        // The media time presented at a time, or null in an empty edit.
        double? MediaAt(double time)
        {
            foreach ((int milliseconds, double media) in edits)
            {
                if (time < milliseconds / 1000.0)
                {
                    return media < 0 ? null : media + time;
                }

                time -= milliseconds / 1000.0;
            }

            return null;
        }

        // Sound, to the sample: the start of the output is where the untouched file's starts.
        int start = Array.FindIndex(sound, s => s != 0) / 2;
        for (int at = 0; at < (int)(length * 48_000) - 48; at += 7)
        {
            double? media = MediaAt(at / 48_000.0);
            float expected = media is { } m ? sound[(start + (int)Math.Round(m * 48_000)) * 2] : 0;
            float got = heard[(start + at) * 2];
            bool atEdit = MediaAt((at - 2) / 48_000.0) is not { } before || media is not { } now || Math.Abs(now - before - (2 / 48_000.0)) > 1e-6;
            Assert.True(atEdit || Math.Abs(expected - got) < 0.02, $"sample {at}: wanted {expected}, got {got}");
        }

        // Sound after seeks, forwards and back.
        using (var sought = new Rig(recordSeconds: 6))
        {
            sought.Player.Open(new MemoryStream(Edited(edits)));
            sought.Player.Update();
            foreach (double time in (double[])[1.3, 0.2, length - 0.4, 0.9])
            {
                sought.Seek(time);
                int before = Recorded(sought).Length / 2;
                _ = sought.Player.Play();
                sought.Run(300);
                sought.Player.Pause();
                float[] after = Recorded(sought);

                // A decoder started at the seek target takes a few blocks to settle, so the later part is compared.
                for (int i = 4800; i < 12_000; i += 7)
                {
                    double at = time + (i / 48_000.0);
                    if (MediaAt(at) is { } media && MediaAt(at - 0.05) is { } earlier && Math.Abs(media - earlier - 0.05) < 1e-6)
                    {
                        float expected = sound[(start + (int)Math.Round(media * 48_000)) * 2];
                        float got = after[(before + i) * 2];
                        Assert.True(Math.Abs(expected - got) < 0.03, $"after a seek to {time}, sample {i}: wanted {expected}, got {got}");
                    }
                }
            }
        }

        // Picture: every time shows the untouched file's frame for the media there.
        using var rig = new Rig(audio: false, realCodecs: true);
        rig.Player.Open(new MemoryStream(Edited(edits)));
        rig.Player.Update();
        foreach (double time in (double[])[0.01, 0.61, 1.19, 1.21, 1.31, 2.46, length - 0.02, 0.71, 0.01])
        {
            if (time >= length || MediaAt(time) is not { } media)
            {
                continue;
            }

            rig.Seek(time);
            Assert.False(rig.Player.Seeking);
            Assert.True(Picture(rig) == frames[(int)(media * 30 + 1e-6)], $"seek to {time}");
        }

        for (int t = 5; t < (int)(length * 1000) - 40; t += 100)
        {
            if (MediaAt(t / 1000.0) is { } media)
            {
                Assert.True(seen[t / 10] == frames[(int)(media * 30 + 1e-6)], $"playing at {t} ms");
            }
        }
    }

    [Fact]
    public void HostileEditListsEndInAnErrorOrPlay()
    {
        int[] values = [int.MinValue, -5, 0, 1, 1000, int.MaxValue];
        var random = new Random(9);
        for (int round = 0; round < 200; round++)
        {
            (int, int)[] Edits() => [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => (values[random.Next(values.Length)], values[random.Next(values.Length)]))];
            byte[] file = Mp4Bytes.Edit(Original, Edits(), Edits());
            using var rig = new Rig(realCodecs: true);
            rig.Player.Open(new MemoryStream(file));
            rig.Player.Update();
            _ = rig.Player.Play();
            rig.Run(50);
            rig.Seek(random.NextDouble() * 4);
            rig.Run(50);
        }
    }

    [Fact]
    public void TrimsAsTheGaplessTagSays()
    {
        // Audio alone, 2000 frames of delay by the tag where the encoder's is 1024, and 96000 frames to hear.
        byte[] original = Mp4Bytes.Edit(AudioOnly(), [(4000, 1024)]);
        byte[] tagged = Mp4Bytes.WithGapless(Mp4Bytes.Edit(AudioOnly(), [[]]), 2000, 193_024 - 2000 - 96_000, 96_000);
        var (_, sound) = Play(original, 4);
        var (_, heard) = Play(tagged, 2);
        int start = Array.FindIndex(sound, s => s != 0) / 2;
        for (int at = 0; at < 96_000; at += 7)
        {
            Assert.InRange(heard[(start + at) * 2] - sound[(start + at + 976) * 2], -0.02f, 0.02f);
        }

        Assert.All(heard.Skip((start + 96_000 + 1) * 2), s => Assert.Equal(0, s));

        using var sought = new Rig(recordSeconds: 4);
        sought.Player.Open(new MemoryStream(tagged));
        sought.Player.Update();
        foreach (double time in (double[])[1.3, 0.2, 1.6])
        {
            sought.Seek(time);
            int before = Recorded(sought).Length / 2;
            _ = sought.Player.Play();
            sought.Run(300);
            sought.Player.Pause();
            float[] after = Recorded(sought);
            for (int i = 4800; i < 12_000; i += 7)
            {
                float expected = sound[(start + 976 + (int)Math.Round(time * 48_000) + i) * 2];
                Assert.InRange(after[(before + i) * 2] - expected, -0.03f, 0.03f);
            }
        }
    }

    // The file without its video track.
    private static byte[] AudioOnly()
    {
        var top = Mp4Bytes.Children(Original);
        int track = 0;
        byte[] moov = Mp4Bytes.Box("moov", [.. Mp4Bytes.Children(top[^1].Body).Where(b => b.Type != "trak" || track++ == 1).Select(b => Mp4Bytes.Box(b.Type, b.Body))]);
        return [.. top[..^1].SelectMany(b => Mp4Bytes.Box(b.Type, b.Body)), .. moov];
    }

    private static float[] Recorded(Rig rig)
    {
        var samples = new float[48_000 * 6 * 2];
        int count = rig.Backend.CopyRecording(samples);
        return samples[..(count / 2 * 2)];
    }

    // Plays to the end: the frame shown at each ten milliseconds, and what the device played.
    private static (string[] Frames, float[] Sound) Play(byte[] file, double length)
    {
        using var rig = new Rig(recordSeconds: 6, realCodecs: true);
        rig.Player.Open(new MemoryStream(file));
        rig.Player.Update();
        Assert.Null(rig.Player.Error);
        Assert.Equal(length, rig.Player.Duration!.Value.TotalSeconds, 0.002);
        _ = rig.Player.Play();
        rig.Events.Clear();

        var shown = new List<string>();
        var byFrame = new List<string>();
        TimeSpan last = TimeSpan.MinValue;
        for (int t = 0; t < (length * 1000) + 300; t += 10)
        {
            if (rig.Player.TryGetFrame(out VideoFrame? frame))
            {
                using (frame)
                {
                    string hash = Hash(frame);
                    shown.Add(hash);
                    if (frame.Timestamp != last)
                    {
                        last = frame.Timestamp;
                        byFrame.Add(hash);
                    }
                }
            }

            rig.Run(10);
        }

        Assert.True(rig.Player.Ended, $"at {rig.Player.CurrentTime}");
        Assert.Equal(length, rig.Player.CurrentTime.TotalSeconds, 0.002);
        Assert.DoesNotContain(MediaPlayerEvent.DurationChange, rig.Events);
        var sound = new float[48_000 * 6 * 2];
        rig.Backend.CopyRecording(sound);

        // For the untouched file, its frames in order; for an edited one, what was up at each moment.
        return (length == 4 && byFrame.Count == 120 ? [.. byFrame] : [.. shown], sound);
    }

    private static string Picture(Rig rig)
    {
        Assert.True(rig.Player.TryGetFrame(out VideoFrame? frame));
        using (frame)
        {
            return Hash(frame);
        }
    }

    private static string Hash(VideoFrame frame)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        for (int row = 0; row < frame.Visible.Height; row++)
        {
            hash.AppendData(frame.GetVisibleRow(VideoPlane.Y, row));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
