using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>A WebM whose blocks say nothing of how long they last still ends where it should after a seek.</summary>
public class SeekThenEndTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EndsAndLoopsAfterAForwardSeek(bool sound)
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Playback", "Data", "long.webm"));
        RemoveDefaultDurations(file);
        using var rig = new Rig(audio: sound, realCodecs: true);
        rig.Player.Open(new MemoryStream(file));
        rig.Player.Update();
        TimeSpan duration = rig.Player.Duration!.Value;
        rig.Seek(6.5);
        _ = rig.Player.Play();
        rig.Run(2500, () => Assert.True(rig.Player.CurrentTime <= duration, $"at {rig.Player.CurrentTime}"));
        Assert.True(rig.Player.Ended, $"at {rig.Player.CurrentTime}");
        Assert.Equal(8, rig.Player.CurrentTime.TotalSeconds, 0.02);
        Assert.Equal(8, rig.Player.Duration!.Value.TotalSeconds, 0.02);

        rig.Player.Loop = true;
        rig.Seek(6.5);
        _ = rig.Player.Play();
        rig.Run(2500);
        Assert.InRange(rig.Player.CurrentTime.TotalSeconds, 0.7, 1.3);
    }

    // Turns each TrackEntry's DefaultDuration (ID 0x23E383, four bytes here) into a Void element of the same size.
    private static void RemoveDefaultDurations(byte[] file)
    {
        int removed = 0;
        for (int at = 0; (at = IndexOf(file, at)) >= 0; removed++)
        {
            file[at] = 0xEC;
            file[at + 1] = 0x86;
        }

        Assert.True(removed > 0);

        static int IndexOf(byte[] file, int from)
        {
            int at = file.AsSpan(from).IndexOf((ReadOnlySpan<byte>)[0x23, 0xE3, 0x83, 0x84]);
            return at < 0 ? -1 : from + at;
        }
    }
}
