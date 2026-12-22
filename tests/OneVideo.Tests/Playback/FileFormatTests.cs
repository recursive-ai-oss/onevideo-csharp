using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>
/// The audio file types <see cref="MediaPlayer.CanPlayType"/> answers for: each plays, seeks and reaches its end. The files hold
/// three seconds of a tone that is louder each second.
/// </summary>
public sealed class FileFormatTests
{
    // PCM has no decoder on the player's path, so the player says it cannot play it.
    [Fact]
    public void WaveIsReportedAsItPlays()
    {
        using var player = new MediaPlayer(new MediaPlayerOptions { Decoders = new VideoDecoderRegistry(), Audio = true, AudioBackend = new OneAudio.Devices.ManualBackend(), Clock = new ManualClock(), DecodeOnCallerThread = true });
        Assert.Equal("", player.CanPlayType("audio/wav"));
        player.Open(Path.Combine(AppContext.BaseDirectory, "Playback", "Data", "steps.wav"));
        Assert.Equal(MediaErrorCode.SourceNotSupported, player.Error!.Code);
    }

    [Theory]
    [InlineData("steps.mp3", "audio/mpeg", "mp3")]
    [InlineData("cover.mp3", "audio/mp3", null)]
    [InlineData("steps.aac", "audio/aac", null)]
    [InlineData("steps-vorbis.ogg", "audio/ogg", "vorbis")]
    [InlineData("steps-opus.ogg", "audio/ogg", "opus")]
    [InlineData("steps-flac.ogg", "application/ogg", "flac")]
    [InlineData("steps.flac", "audio/flac", null)]
    public void PlaysSeeksAndEnds(string file, string type, string? codec)
    {
        var clock = new ManualClock();
        var backend = new OneAudio.Devices.ManualBackend(recordFrames: 48_000 * 10);
        using var player = new MediaPlayer(new MediaPlayerOptions
        {
            Decoders = new VideoDecoderRegistry(),
            AudioBackend = backend,
            Clock = clock,
            DecodeOnCallerThread = true,
        });
        Assert.Equal("maybe", player.CanPlayType(type));
        if (codec is not null)
        {
            Assert.Equal("probably", player.CanPlayType($"{type}; codecs=\"{codec}\""));
        }

        player.Open(Path.Combine(AppContext.BaseDirectory, "Playback", "Data", file));
        player.Play();
        Run(3500);
        Assert.True(player.Ended, $"At {player.CurrentTime} {player.ReadyState} {player.Error}");
        Assert.InRange(player.CurrentTime.TotalSeconds, 2.95, 3.1);
        Assert.InRange(player.Duration!.Value.TotalSeconds, 2.95, 3.1);

        var samples = new float[48_000 * 10 * 2];
        int frames = backend.CopyRecording(samples) / 2;
        Assert.InRange(Peak(samples, 0.3 * 48_000, 0.4 * 48_000), 0.07, 0.13);
        Assert.InRange(Peak(samples, 2.3 * 48_000, 0.4 * 48_000), 0.26, 0.34);

        foreach ((double time, double level) in ((double, double)[])[(2.4, 0.3), (0.4, 0.1), (1.4, 0.2)])
        {
            player.Seek(TimeSpan.FromSeconds(time));
            player.Update();
            player.Update();
            Assert.False(player.Seeking);
            Assert.Equal(time, player.CurrentTime.TotalSeconds, 3);
            int before = backend.CopyRecording(samples) / 2;
            player.Play();
            Run(300);
            player.Pause();
            frames = backend.CopyRecording(samples) / 2;

            // What the device played after the seek is what lies there.
            Assert.InRange(Peak(samples, before + 2400, Math.Min(9600, frames - before - 2400)), level - 0.03, level + 0.035);
            Assert.InRange(player.CurrentTime.TotalSeconds, time + 0.2, time + 0.32);
        }

        Assert.Null(player.Error);

        void Run(int milliseconds)
        {
            for (int t = 0; t < milliseconds; t += 10)
            {
                player.AudioOutput?.Advance(480);
                clock.Advance(TimeSpan.FromMilliseconds(10));
                player.Update();
            }
        }

        static float Peak(float[] stereo, double from, double count)
        {
            float peak = 0;
            for (int i = (int)from; i < (int)(from + count); i++)
            {
                peak = Math.Max(peak, Math.Abs(stereo[i * 2]));
            }

            return peak;
        }
    }
}
