using RecursiveAI.OneMedia;
using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>
/// Sound that turns out to be damaged or cut short part way is played as far as it goes, and whatever else there is goes on:
/// neither is an error of the player's.
/// </summary>
public class AudioDamageTests
{
    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Playback", "Data", name));

    // Three seconds at 48 kHz, then another file at 44.1 kHz: its decoder gives the first and then refuses.
    private static byte[] JoinedMp3
    {
        get
        {
            // Without the first frame, which states the length of the first part, so that the decoder reads on past it.
            byte[] first = Sample("chirp.mp3");
            int info = first.AsSpan().IndexOf("Info"u8);
            int frame = info - 1;
            while (first[frame] != 0xFF || (first[frame + 1] & 0xE0) != 0xE0)
            {
                frame--;
            }

            // 128 kbit/s at 48 kHz: 384 bytes to the frame.
            return [.. first.AsSpan(frame + 384), .. Sample("steps.mp3")];
        }
    }

    [Theory]
    [InlineData("joined.mp3", 2.98, 3.08)]
    [InlineData("cut.flac", 2.2, 2.4)] // cut between two frames
    [InlineData("cut-flac.ogg", 2.0, 2.9)]
    [InlineData("damaged-end.aac", 2.9, 3.1)]
    [InlineData("damaged-middle.aac", 2.8, 3.1)]
    public void PlaysWhatIsThereAndEnds(string name, double least, double most)
    {
        byte[] file = name switch
        {
            "joined.mp3" => JoinedMp3,
            "cut.flac" => Sample("steps.flac")[..49_406],
            "cut-flac.ogg" => Sample("steps-flac.ogg")[..45_000],
            "damaged-end.aac" => Damaged(Sample("steps.aac"), 36_000, 2000),
            _ => Damaged(Sample("steps.aac"), 16_000, 1500),
        };
        using var rig = new Rig(recordSeconds: 8);
        rig.Player.Open(new MemoryStream(file));
        rig.Player.Update();
        Assert.Null(rig.Player.Error);
        _ = rig.Player.Play();
        rig.Run(5000);
        Assert.Null(rig.Player.Error);
        Assert.True(rig.Player.Ended, $"at {rig.Player.CurrentTime}, {rig.Player.ReadyState}");
        double sounded = Sounding(rig) / 48_000.0;
        Assert.InRange(sounded, least, most);

        // And it can be gone back into.
        rig.Seek(1.2);
        _ = rig.Player.Play();
        rig.Run(500);
        Assert.Null(rig.Player.Error);
        Assert.InRange((Sounding(rig) / 48_000.0) - sounded, 0.4, 0.55);
    }

    [Fact]
    public void SoundThatIsRefusedPartWayDoesNotStopThePicture()
    {
        byte[] file = JoinedMp3;
        var source = new StreamMediaSource(new MemoryStream(file));
        using var rig = new Rig(recordSeconds: 8);
        rig.Player.Open(new FakeVideoFeed(150), new FileAudioFeed(() => MediaFile.Open(source, options: new MediaOpenOptions { LeaveOpen = true }), 0, source), TimeSpan.FromSeconds(5));
        rig.Player.Update();
        _ = rig.Player.Play();
        rig.Run(4000);
        Assert.Null(rig.Player.Error);
        Assert.Equal(4, rig.Player.CurrentTime.TotalSeconds, 0.05);
        Assert.Equal(120, rig.Frame(), 2.0);
        rig.Run(1500);
        Assert.True(rig.Player.Ended);
        Assert.Equal(149, rig.Frame());
        Assert.InRange(Sounding(rig) / 48_000.0, 2.98, 3.08);
    }

    [Theory]
    [InlineData(2.9, 3.05)]
    [InlineData(3.9, 4.0)]
    public void DamagedSoundBesideAPictureLeavesThePictureAlone(double from, double to)
    {
        // The AAC packets of that stretch are overwritten; the video is untouched.
        byte[] file = Sample("edits.mp4");
        using (MediaFile media = MediaFile.Open(new StreamMediaSource(new MemoryStream(file))))
        {
            int audio = media.Audio!.Index;
            var random = new Random(11);
            while (media.Demuxer!.TryReadPacket(out var packet))
            {
                double time = media.Audio.PresentationTime(packet.Info).ToTimeSpan().TotalSeconds;
                if (packet.Info.TrackIndex == audio && time >= from && time < to)
                {
                    int at = file.AsSpan().IndexOf(packet.Data);
                    random.NextBytes(file.AsSpan(at, packet.Data.Length));
                }
            }
        }

        using var rig = new Rig(recordSeconds: 8, realCodecs: true);
        rig.Player.Open(new MemoryStream(file));
        rig.Player.Update();
        _ = rig.Player.Play();
        rig.Run(4500);
        Assert.Null(rig.Player.Error);
        Assert.True(rig.Player.Ended, $"at {rig.Player.CurrentTime}");
        Assert.Equal(4, rig.Player.CurrentTime.TotalSeconds, 0.002);
        Assert.InRange(Sounding(rig) / 48_000.0, from - 0.05, 4.01);
    }

    private static byte[] Damaged(byte[] file, int at, int length)
    {
        new Random(5).NextBytes(file.AsSpan(at, Math.Min(length, file.Length - at)));
        return file;
    }

    // Frames the device has played that are not silence.
    private static int Sounding(Rig rig)
    {
        var samples = new float[48_000 * 8 * 2];
        int frames = rig.Backend.CopyRecording(samples) / 2;
        int sounding = 0;
        for (int i = 0; i < frames; i++)
        {
            sounding += samples[i * 2] != 0 ? 1 : 0;
        }

        return sounding;
    }
}
