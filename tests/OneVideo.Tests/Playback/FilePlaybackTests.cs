using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>Real files (two seconds, 30 fps, keyframes every 15 frames) with stand-ins for the video codecs.</summary>
public class FilePlaybackTests
{
    private static string Sample(string name) => Path.Combine(AppContext.BaseDirectory, "Playback", "Data", name);

    [Theory]
    [InlineData("av.webm")]
    [InlineData("av.mp4")]
    public void PlaysSeeksAndEnds(string name)
    {
        using var rig = new Rig(recordSeconds: 8);
        rig.Player.Open(Sample(name));
        rig.Player.Update();
        Assert.Null(rig.Player.Error);
        Assert.True(rig.Player is { HasVideo: true, HasAudio: true, VideoWidth: 64, VideoHeight: 48 });
        Assert.Equal(2, rig.Player.Duration!.Value.TotalSeconds, 0.05);

        foreach (int frame in new[] { 40, 7, 59, 0, 31 })
        {
            rig.Player.Seek(TimeSpan.FromSeconds((frame + 0.5) / 30));
            rig.Player.Update();
            Assert.Equal(frame, rig.Frame());
        }

        rig.Seek(1.4, SeekPrecision.Keyframe);
        Assert.Equal(30, rig.Frame());

        rig.Seek(0);
        rig.Player.Play();
        rig.Run(1000, () => Assert.InRange(rig.Player.CurrentTime.TotalSeconds - (rig.Frame() / 30.0), -0.002, 0.040));
        Assert.InRange(rig.Player.CurrentTime.TotalSeconds, 0.93, 1.001);
        float[] recording = new float[48_000 * 8 * 2];
        long frames = rig.Backend.CopyRecording(recording);
        Assert.Contains(recording.Take((int)frames * 2), s => Math.Abs(s) > 0.05f);
        rig.Run(1500);
        Assert.True(rig.Player.Ended);
        Assert.Equal(59, rig.Frame());
    }

    [Fact]
    public void ReportsWhatCannotBePlayed()
    {
        using var player = new MediaPlayer(new MediaPlayerOptions { Decoders = new VideoDecoderRegistry(), Audio = false, DecodeOnCallerThread = true });
        var events = new List<MediaPlayerEvent>();
        player.Event += events.Add;

        player.Open(Sample("av.webm"));
        player.Update();
        Assert.Equal(MediaErrorCode.SourceNotSupported, player.Error!.Code);
        Assert.Equal([MediaPlayerEvent.LoadStart, MediaPlayerEvent.Error], events);

        player.Open(Sample("missing.webm"));
        Assert.Equal(MediaErrorCode.SourceNotSupported, player.Error!.Code);

        player.Open(new MemoryStream(new byte[1000]));
        Assert.Equal(MediaErrorCode.SourceNotSupported, player.Error!.Code);
    }

    [Theory]
    [InlineData("av.webm")]
    [InlineData("av.mp4")]
    [InlineData("late-vorbis.webm")]
    public async Task DamagedFilesEndInAnErrorOrPlay(string name)
    {
        var done = Task.Run(() =>
        {
            byte[] original = File.ReadAllBytes(Sample(name));
            var random = new Random(3);
            for (int round = 0; round < 100; round++)
            {
                byte[] data = (byte[])original.Clone();
                for (int i = random.Next(1, 20); i > 0; i--)
                {
                    data[random.Next(data.Length)] = (byte)random.Next(256);
                }

                if (round % 4 == 0)
                {
                    Array.Resize(ref data, random.Next(data.Length));
                }

                using var rig = new Rig();
                rig.Player.Open(new MemoryStream(data));
                rig.Player.Update();
                rig.Player.Play();
                rig.Run(300);
                rig.Seek(1.5);
                rig.Run(100);
            }
        });
        await done.WaitAsync(TimeSpan.FromSeconds(60));
    }
}

/// <summary>Sound that starts half a second in, its loudness saying where it is: (time - 0.5) / 4.</summary>
public class FileAudioSeekTests
{
    private static readonly double[] Targets = [1.5, 0.75, 2.25, 0.2, 1.0, 0.0];

    [Theory]
    [InlineData("late-opus.webm")]
    [InlineData("late-vorbis.webm")]
    [InlineData("late-aac.mkv")]
    [InlineData("late-aac.mp4")]
    [InlineData("late-flac.mkv")]
    [InlineData("late-mp3.mkv")]
    public async Task SeeksLandOnTheRightSound(string name)
    {
        var done = Task.Run(() =>
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Playback", "Data", name);
            using var feed = new FileAudioFeed(() => RecursiveAI.OneMedia.Media.Open(path), 1);
            // Read straight through: silence up to half a second, then the sound.
            float[] whole = Read(feed, 3 * feed.SampleRate);
            int onset = Array.FindIndex(whole, s => Math.Abs(s) > 0.005f) / feed.Channels;
            Assert.InRange((double)onset / feed.SampleRate, 0.47, 0.56);

            foreach (double at in Targets)
            {
                feed.Seek(TimeSpan.FromSeconds(at));
                float[] heard = Read(feed, feed.SampleRate / 10);
                int from = (int)Math.Round(at * feed.SampleRate) * feed.Channels;
                for (int i = 0; i < heard.Length && from + i < whole.Length; i++)
                {
                    Assert.Equal(whole[from + i], heard[i], 0.01f);
                }
            }
        });
        await done.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static float[] Read(FileAudioFeed feed, int count)
    {
        var all = new float[count * feed.Channels];
        int at = 0;
        while (at < all.Length && feed.Read(all.AsSpan(at), out int frames) == FeedStatus.Data)
        {
            at += frames * feed.Channels;
        }

        return all;
    }
}

/// <summary>Noise from half a second in: the decoder's first frame must land there, not where its first packet does.</summary>
public class FileAudioStartTests
{
    [Theory]
    [InlineData("late-noise-aac.mkv")]
    [InlineData("late-noise-opus.mp4")]
    public void LateSoundStartsOnTime(string name)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Playback", "Data", name);
        using var feed = new FileAudioFeed(() => RecursiveAI.OneMedia.Media.Open(path), 1);
        var samples = new float[feed.SampleRate * feed.Channels];
        int at = 0;
        while (at < samples.Length && feed.Read(samples.AsSpan(at), out int frames) == FeedStatus.Data)
        {
            at += frames * feed.Channels;
        }

        int onset = Array.FindIndex(samples, s => Math.Abs(s) > 0.02f) / feed.Channels;
        Assert.InRange((double)onset / feed.SampleRate, 0.498, 0.503);
    }
}
