using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>
/// Three seconds of a rising tone as MP3, alone and in containers. What plays at each time is checked against the tone itself,
/// to the sample.
/// </summary>
public class ContainerMp3Tests
{
    // LAME's delay and the decoder's own, which a container that states nothing leaves in.
    private const int Delay = 1105;

    [Theory]
    [InlineData("chirp.mp3", false, 0, 3.0)]
    [InlineData("chirp-mp3.mp4", false, 0, 3.0)]
    [InlineData("chirp-mp3.mkv", false, 0, 3.0)]
    [InlineData("chirp-mp3.mp4", true, Delay, 3.04)]
    public void StartsSeeksAndEndsOnTime(string name, bool stripEdits, int late, double length)
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Playback", "Data", name));
        if (stripEdits)
        {
            file = Mp4Bytes.Edit(file, [[]]);
        }

        using var rig = new Rig(recordSeconds: 8);
        rig.Player.Open(new MemoryStream(file));
        rig.Player.Update();
        Assert.Null(rig.Player.Error);
        Assert.Equal(length, rig.Player.Duration!.Value.TotalSeconds, 0.05);
        var recording = new float[48_000 * 8 * 2];

        foreach (double from in (double[])[0, 2.0, 0.5, 1.2345])
        {
            rig.Seek(from);
            int before = rig.Backend.CopyRecording(recording) / 2;
            _ = rig.Player.Play();
            rig.Run(400);
            rig.Player.Pause();
            int count = rig.Backend.CopyRecording(recording) / 2;
            int first = before;
            while (first < count && recording[first * 2] == 0)
            {
                first++;
            }

            // The offset from the tone's own time that fits what was heard best.
            long at = (long)Math.Round(from * 48_000) - late;
            Assert.True(count - first > 9600, $"from {from}: {count - first} frames");
            int best = Enumerable.Range(-2000, 4001).MinBy(shift => Error(recording, first + 100, at + 100 + shift));
            Assert.True(Math.Abs(best) <= 1, $"from {from}: {best} samples out");
            Assert.InRange(Error(recording, first + 100, at + 100 + best) / 4000, 0, 0.001);
        }

        rig.Seek(length - 0.3);
        _ = rig.Player.Play();
        rig.Run(600);
        Assert.True(rig.Player.Ended);
        Assert.Equal(length, rig.Player.CurrentTime.TotalSeconds, 0.05);
    }

    private static double Error(float[] recording, int first, long at)
    {
        double sum = 0;
        for (int i = 0; i < 4000; i++)
        {
            double time = (at + i) / 48_000.0;
            double tone = time < 0 ? 0 : 0.5 * Math.Sin(2 * Math.PI * ((300 * time) + (150 * time * time)));
            double difference = recording[(first + i) * 2] - tone;
            sum += difference * difference;
        }

        return sum;
    }
}
