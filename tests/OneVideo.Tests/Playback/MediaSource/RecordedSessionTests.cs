using RecursiveAI.OneMedia;
using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback.Media;

/// <summary>
/// Sessions as an adaptive player makes them, with segments ffmpeg wrote: two qualities each of video and sound, in fragmented
/// MP4 (H.264 or AV1, AAC) and WebM (VP9 or AV1, Opus). Video is decoded by this library's decoders and, to say which frame is which, by a
/// stand-in that draws each packet's time; sound is decoded by OneAudio.
/// </summary>
public sealed class RecordedSessionTests
{
    private const int Segments = 4;

    private static byte[] Data(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Playback", "MediaSource", "Data", name));

    private static string VideoType(string codec) => codec switch
    {
        "h264" => "video/mp4; codecs=\"avc1.4d400c\"",
        "av1mp4" => "video/mp4; codecs=\"av01.0.00M.08\"",
        "av1webm" => "video/webm; codecs=\"av01.0.00M.08\"",
        _ => "video/webm; codecs=\"vp9\"",
    };

    private static string AudioType(string codec) => codec == "aac" ? "audio/mp4; codecs=\"mp4a.40.2\"" : "audio/webm; codecs=\"opus\"";

    // The last sound segment the muxer wrote is the tail the codec's delay leaves over.
    private static string[] AudioSegments(string codec, string quality) =>
        [.. Enumerable.Range(1, 9).Select(i => $"{codec}-{quality}-{i}")
            .Where(n => File.Exists(Path.Combine(AppContext.BaseDirectory, "Playback", "MediaSource", "Data", n)))];

    private static VideoDecoderRegistry Decoders(bool real = false)
    {
        var decoders = new VideoDecoderRegistry();
        decoders.Register(real ? new RecursiveAI.OneVideo.H264.H264DecoderFactory() : new FakeCodecFactory(VideoCodec.H264));
        decoders.Register(real ? new RecursiveAI.OneVideo.Vp9.Vp9DecoderFactory() : new FakeCodecFactory(VideoCodec.Vp9));
        decoders.Register(real ? new RecursiveAI.OneVideo.Av1.Av1DecoderFactory() : new FakeCodecFactory(VideoCodec.Av1));
        return decoders;
    }

    [Theory]
    [InlineData("h264", "aac", false)]
    [InlineData("vp9", "opus", false)]
    [InlineData("h264", "aac", true)]
    [InlineData("vp9", "opus", true)]
    [InlineData("av1mp4", "aac", false)]
    [InlineData("av1webm", "opus", false)]
    [InlineData("av1mp4", "aac", true)]
    [InlineData("av1webm", "opus", true)]
    [InlineData("h264", "aac", true, true)]
    [InlineData("h264", "aac", true, false, true)]
    public void PlaysThroughQualitySwitchesAndSeeksWithEveryFrame(string videoCodec, string audioCodec, bool realDecoder, bool system = false, bool windows = false)
    {
        VideoDecoderRegistry decoders = Decoders(realDecoder);
        if (system)
        {
            // The graphics card's decoder, preferred over the managed one by being registered last.
            decoders.Register(Linux.LinuxNvdecTests.Factory());
        }

        if (windows)
        {
            decoders.Register(Windows.WindowsSystemTests.Factory());
        }

        int Number(VideoFrame picture) => realDecoder
            ? (int)Math.Round(picture.Timestamp.TotalSeconds * 30)
            : (int)TestPatternDecoderFactory.ReadFrameNumber(picture);
        var clock = new ManualClock();
        var backend = new OneAudio.Devices.ManualBackend(recordFrames: 48_000 * 30);
        using var player = new MediaPlayer(new MediaPlayerOptions { Decoders = decoders, AudioBackend = backend, Clock = clock, DecodeOnCallerThread = true });
        using var source = new MediaSource(new MediaSourceOptions { Types = new MediaTypeSupport(decoders) });
        player.Open(source);
        player.Update();
        SourceBuffer video = source.AddSourceBuffer(VideoType(videoCodec));
        SourceBuffer audio = source.AddSourceBuffer(AudioType(audioCodec));

        // Video goes low, high, low, high; sound changes quality halfway. A change brings its initialization segment.
        string[] videoQuality = ["lo", "hi", "lo", "hi"];
        var videoQueue = new Queue<byte[]>();
        for (int i = 0; i < Segments; i++)
        {
            videoQueue.Enqueue([.. Data($"{videoCodec}-{videoQuality[i]}-init"), .. Data($"{videoCodec}-{videoQuality[i]}-{i + 1}")]);
        }

        var audioQueue = new Queue<byte[]>();
        string[] lo = AudioSegments(audioCodec, "lo");
        string[] hi = AudioSegments(audioCodec, "hi");
        for (int i = 0; i < lo.Length; i++)
        {
            string quality = i < 2 ? "lo" : "hi";
            byte[] segment = Data((i < 2 ? lo : hi)[i]);
            audioQueue.Enqueue(i is 0 or 2 ? [.. Data($"{audioCodec}-{quality}-init"), .. segment] : segment);
        }

        var random = new Random(7);
        var feeds = new (SourceBuffer Buffer, Queue<byte[]> Queue)[] { (video, videoQueue), (audio, audioQueue) };
        var pending = new byte[2][];
        var at = new int[2];
        var frames = new List<int>();
        var widths = new List<int>();
        player.Play();
        for (int step = 0; step < 800 && !player.Ended; step++)
        {
            for (int i = 0; i < 2; i++)
            {
                (SourceBuffer buffer, Queue<byte[]> queue) = feeds[i];
                if (buffer.Updating)
                {
                    continue;
                }

                // As a script does, fetch the next segment when less than a second and a half is left ahead.
                double ahead = buffer.Buffered.Count == 0 ? 0 : (buffer.Buffered[^1].End - player.CurrentTime).TotalSeconds;
                if (pending[i] is null && ahead < 1.5 && queue.TryDequeue(out byte[]? next))
                {
                    (pending[i], at[i]) = (next, 0);
                }

                if (pending[i] is { } bytes)
                {
                    int length = Math.Min(bytes.Length - at[i], random.Next(1, 3000));
                    buffer.AppendBuffer(bytes.AsSpan(at[i], length));
                    at[i] += length;
                    if (at[i] == bytes.Length)
                    {
                        pending[i] = null!;
                    }
                }
            }

            if (source.ReadyState == MediaSourceReadyState.Open && !video.Updating && !audio.Updating
                && videoQueue.Count == 0 && audioQueue.Count == 0 && pending[0] is null && pending[1] is null)
            {
                source.EndOfStream();
            }

            backend_Advance(player);
            clock.Advance(TimeSpan.FromMilliseconds(10));
            player.Update();
            Assert.Null(player.Error);
            if (player.TryGetFrame(out VideoFrame? frame))
            {
                using (frame)
                {
                    frames.Add(Number(frame));
                    Assert.False(frame.IsCorrupt);
                    widths.Add(frame.Visible.Width);
                }
            }
        }

        Assert.Equal(0, player.Quality.Corrupt);
        Assert.True(player.Ended, $"Not ended: at {player.CurrentTime} {player.ReadyState} {source.ReadyState}, video {string.Join(" ", video.Buffered)}, audio {string.Join(" ", audio.Buffered)}, left {videoQueue.Count} {audioQueue.Count}, last frame {frames.LastOrDefault()}");
        Assert.Equal(Enumerable.Range(0, 120), frames.Distinct());
        Assert.Equal([64, 128, 64, 128], widths.Where((w, i) => i == 0 || widths[i - 1] != w));

        // The tone was heard from start to end without a gap.
        var played = new float[48_000 * 30 * 2];
        int count = backend.CopyRecording(played);
        int first = Array.FindIndex(played, s => Math.Abs(s) > 0.05f) / 2;
        Assert.True(count - first >= 48_000 * 39 / 10, $"Only {count - first} frames after the first sound");
        for (int i = first; i < first + (48_000 * 39 / 10); i += 480)
        {
            Assert.True(played.AsSpan(i * 2, 960).ToArray().Max() > 0.05f, $"Quiet {(i - first) / 48_000.0:F3} s in");
        }

        player.Pause();
        foreach (double time in (double[])[0.2, 3.5, 1.0, 2.99, 0])
        {
            player.Seek(TimeSpan.FromSeconds(time));
            player.Update();
            player.Update();
            Assert.False(player.Seeking);
            Assert.True(player.TryGetFrame(out VideoFrame? frame));
            using (frame)
            {
                Assert.Equal((int)Math.Floor((time * 30) + 0.001), Number(frame));
            }
        }

        static void backend_Advance(MediaPlayer player) => player.AudioOutput?.Advance(480);
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public void TheSoundIsWhatTheFileWouldPlay(string codec)
    {
        byte[] file = [.. Data($"{codec}-lo-init"), .. AudioSegments(codec, "lo").SelectMany(Data)];
        var options = new MediaOpenOptions { LeaveOpen = true };
        using var stream = new StreamMediaSource(new MemoryStream(file), leaveOpen: false);
        using var expected = new FileAudioFeed(() => MediaFile.Open(stream, options: options), 0);
        float[] reference = ReadAll(expected);

        using MediaSource source = Filled(codec, [file], out TrackBuffer track);
        using var feed = new SourceAudioFeed(source, track);
        float[] actual = ReadAll(feed);

        Assert.InRange(actual.Length, reference.Length - 4800, reference.Length + 4800);
        for (int i = 0; i < Math.Min(actual.Length, reference.Length) - 4800; i++)
        {
            Assert.True(Math.Abs(actual[i] - reference[i]) < 0.02, $"Sample {i}: {actual[i]} for {reference[i]}");
        }
    }

    [Theory]
    [InlineData("aac")]
    [InlineData("opus")]
    public void ASwitchOfSoundQualityLeavesNoBreak(string codec)
    {
        string[] lo = AudioSegments(codec, "lo");
        string[] hi = AudioSegments(codec, "hi");
        using MediaSource source = Filled(
            codec,
            [Data($"{codec}-lo-init"), Data(lo[0]), Data(lo[1]), Data($"{codec}-hi-init"), Data(hi[2]), Data(hi[3])],
            out TrackBuffer track);
        using var feed = new SourceAudioFeed(source, track);
        float[] sound = ReadAll(feed);

        Assert.InRange(sound.Length, 2 * 48_000 * 39 / 10, 2 * 48_000 * 41 / 10);

        // A 440 Hz tone at about a tenth of full scale moves by less than 0.0073 a sample.
        for (int i = 4800 * 2; i < sound.Length - (4800 * 2); i += 2)
        {
            Assert.True(Math.Abs(sound[i + 2] - sound[i]) < 0.02, $"A step at {i / 96_000.0:F4} s");
        }

        for (int i = 4800 * 2; i < sound.Length - (4800 * 2) - 960; i += 960)
        {
            Assert.True(sound.AsSpan(i, 960).ToArray().Max() > 0.05f, $"Quiet at {i / 96_000.0:F3} s");
        }
    }

    private static MediaSource Filled(string codec, byte[][] pieces, out TrackBuffer track)
    {
        var source = new MediaSource(new MediaSourceOptions { Types = new MediaTypeSupport(Decoders()) });
        source.Attach();
        SourceBuffer buffer = source.AddSourceBuffer(AudioType(codec));
        foreach (byte[] piece in pieces)
        {
            buffer.AppendBuffer(piece);
            source.RunTasks();
        }

        source.EndOfStream();
        track = buffer.Tracks[0];
        return source;
    }

    // Stereo samples from the start to the end.
    private static float[] ReadAll(IAudioFeed feed)
    {
        Assert.Equal(48_000, feed.SampleRate);
        var samples = new List<float>();
        var block = new float[1024 * feed.Channels];
        for (int i = 0; i < 100_000; i++)
        {
            FeedStatus status = feed.Read(block, out int frames);
            if (status != FeedStatus.Data)
            {
                Assert.Equal(FeedStatus.Ended, status);
                return [.. samples];
            }

            for (int f = 0; f < frames; f++)
            {
                samples.Add(block[f * feed.Channels]);
                samples.Add(block[(f * feed.Channels) + (feed.Channels > 1 ? 1 : 0)]);
            }
        }

        throw new InvalidOperationException("The feed did not end.");
    }
}
