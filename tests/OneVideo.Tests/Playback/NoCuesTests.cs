using System.Security.Cryptography;
using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>
/// A WebM without Cues, whose Clusters mostly start between keyframes (six seconds, keyframes every three): a seek gives the
/// frame and the sound that straight playback has at that time.
/// </summary>
public class NoCuesTests
{
    [Fact]
    public void SeeksToTheMiddleAndBack()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Playback", "Data", "no-cues.webm");
        var frames = new Dictionary<TimeSpan, string>();
        float[] straight;
        using (var rig = new Rig(recordSeconds: 8))
        {
            rig.Player.Open(path);
            rig.Player.Update();
            _ = rig.Player.Play();
            for (int t = 0; t < 620; t++)
            {
                (TimeSpan time, string hash) = Picture(rig);
                frames[time] = hash;
                rig.Run(10);
            }

            Assert.True(rig.Player.Ended);
            straight = Left(rig);
        }

        Assert.Equal(180, frames.Count);
        int start = Array.FindIndex(straight, s => s != 0);
        TimeSpan[] times = [.. frames.Keys.Order()];

        using var sought = new Rig(recordSeconds: 8);
        sought.Player.Open(path);
        sought.Player.Update();
        foreach (int frame in (int[])[130, 0, 75, 0, 179, 91, 45, 0])
        {
            sought.Seek(times[frame].TotalSeconds + 0.01);
            (TimeSpan time, string hash) = Picture(sought);
            Assert.Equal(times[frame], time);
            Assert.Equal(frames[time], hash);
            if (frame == 179)
            {
                continue;
            }

            double from = sought.Player.CurrentTime.TotalSeconds;
            int before = Left(sought).Length;
            _ = sought.Player.Play();
            sought.Run(300);
            sought.Player.Pause();
            float[] heard = Left(sought);

            // The same sound as straight through, once the decoder has had a few packets to settle.
            for (int i = 4800; i < 12_000; i += 7)
            {
                float expected = straight[start + (int)Math.Round(from * 48_000) + i];
                Assert.True(Math.Abs(heard[before + i] - expected) < 0.05f, $"after a seek to {from}, sample {i}: {heard[before + i]} for {expected}");
            }
        }

        Assert.Null(sought.Player.Error);
    }

    private static (TimeSpan Time, string Hash) Picture(Rig rig)
    {
        Assert.True(rig.Player.TryGetFrame(out VideoFrame? frame));
        using (frame)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            for (int row = 0; row < frame.Visible.Height; row++)
            {
                hash.AppendData(frame.GetVisibleRow(VideoPlane.Y, row));
            }

            return (frame.Timestamp, Convert.ToHexString(hash.GetHashAndReset()));
        }
    }

    private static float[] Left(Rig rig)
    {
        var samples = new float[48_000 * 8 * 2];
        int frames = rig.Backend.CopyRecording(samples) / 2;
        return [.. Enumerable.Range(0, frames).Select(i => samples[i * 2])];
    }
}
