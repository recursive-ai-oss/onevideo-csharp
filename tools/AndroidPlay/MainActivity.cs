using System.Diagnostics;
using System.Globalization;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Media;
using Android.OS;
using Android.Views;
using RecursiveAI.OneMedia;
using RecursiveAI.OneVideo;
using RecursiveAI.OneVideo.Av1;
using RecursiveAI.OneVideo.H264;
using RecursiveAI.OneVideo.Playback;
using RecursiveAI.OneVideo.Vp9;
using Activity = Android.App.Activity;
using MediaPlayer = RecursiveAI.OneVideo.Playback.MediaPlayer;
using Path = System.IO.Path;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace AndroidPlay;

/// <summary>
/// Plays a file with <see cref="MediaPlayer"/> and draws its frames. It is driven by extras of the starting intent and writes
/// what it sees to logcat under the tag OVPLAY, so that a run needs no touch input.
/// </summary>
[Android.App.Activity(Name = "ai.recursive.onevideo.androidplay.MainActivity", MainLauncher = true, Exported = true,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.KeyboardHidden)]
public sealed class MainActivity : Activity, Choreographer.IFrameCallback, AudioManager.IOnAudioFocusChangeListener
{
    private const string Tag = "OVPLAY";

    private readonly VideoColorConverter _converter = new();
    private readonly List<double> _offsets = [];
    private SurfaceView? _view;
    private MediaPlayer? _player;
    private Bitmap? _bitmap;
    private TimeSpan _drawn = TimeSpan.MinValue;
    private int _frames;
    private bool _draw = true; // false converts the frames and leaves out the drawing, to tell the two costs apart
    private double _convertMs;
    private double _drawMs;
    private bool _stopped;
    private bool _looping; // the draw loop is scheduled
    private bool _resume; // play again when back in front, or when the focus is
    private AudioManager? _audio;
    private AudioFocusRequestClass? _focus;
    private NoisyReceiver? _noisy;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window!.AddFlags(WindowManagerFlags.KeepScreenOn);
        _view = new SurfaceView(this);
        SetContentView(_view);
        _audio = (AudioManager)GetSystemService(AudioService)!;
        VolumeControlStream = Android.Media.Stream.Music;
        _noisy = new NoisyReceiver(() => Interrupt("becoming noisy", comeBack: false));
        RegisterReceiver(_noisy, new IntentFilter(AudioManager.ActionAudioBecomingNoisy));
        _ = RunAsync(Intent!);
    }

    protected override void OnStart()
    {
        base.OnStart();
        _stopped = false;
        Schedule();
        if (_resume && _player is not null)
        {
            _resume = false;
            Log($"foreground: playing on from {Seconds(_player.CurrentTime)}");
            Start(_player);
        }
    }

    // In the background: nothing is drawn, and nothing is heard.
    protected override void OnStop()
    {
        base.OnStop();
        _stopped = true;
        if (_player is { Paused: false } player)
        {
            _resume = true;
            player.Pause();
            player.Update();
            Log($"background: paused at {Seconds(player.CurrentTime)}");
        }
    }

    protected override void OnDestroy()
    {
        UnregisterReceiver(_noisy);
        _player?.Dispose();
        _player = null;
        base.OnDestroy();
    }

    void AudioManager.IOnAudioFocusChangeListener.OnAudioFocusChange(AudioFocus focusChange)
    {
        Log($"audio focus: {focusChange}");
        switch (focusChange)
        {
            case AudioFocus.Loss:
                Interrupt("focus lost", comeBack: false);
                break;
            case AudioFocus.LossTransient:
                Interrupt("focus lost for a while", comeBack: true);
                break;
            case AudioFocus.Gain when _resume && !_stopped && _player is not null:
                _resume = false;
                Log($"focus back: playing on from {Seconds(_player.CurrentTime)}");
                _ = _player.Play();
                break;
        }
    }

    private void Interrupt(string why, bool comeBack)
    {
        if (_player is { Paused: false } player)
        {
            _resume = comeBack;
            player.Pause();
            Log($"{why}: paused at {Seconds(player.CurrentTime)}");
        }
    }

    private void Start(MediaPlayer player)
    {
        _focus ??= new AudioFocusRequestClass.Builder(AudioFocus.Gain)
            .SetAudioAttributes(new AudioAttributes.Builder().SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Movie)!.Build()!)
            .SetOnAudioFocusChangeListener(this)
            .Build();
        AudioFocusRequest granted = _audio!.RequestAudioFocus(_focus!);
        if (granted != AudioFocusRequest.Granted)
        {
            Log($"audio focus refused: {granted}");
            return;
        }

        _ = player.Play();
    }

    private void Schedule()
    {
        if (!_looping)
        {
            _looping = true;
            Choreographer.Instance!.PostFrameCallback(this);
        }
    }

    void Choreographer.IFrameCallback.DoFrame(long frameTimeNanos)
    {
        _looping = false;
        if (_stopped)
        {
            return;
        }

        if (_player is { } player)
        {
            player.Update();
            if (player.TryGetFrame(out VideoFrame? frame))
            {
                using (frame)
                {
                    if (frame.Timestamp != _drawn)
                    {
                        _drawn = frame.Timestamp;
                        Draw(frame);
                        _frames++;
                        if (!player.Paused && !player.Seeking)
                        {
                            // How far the sound being heard is past the frame's time, as the frame goes to the screen.
                            _offsets.Add((player.CurrentTime - frame.Timestamp).TotalMilliseconds);
                        }
                    }
                }
            }
        }

        Schedule();
    }

    private void Draw(VideoFrame frame)
    {
        int width = frame.Visible.Width;
        int height = frame.Visible.Height;
        if (_bitmap is null || _bitmap.Width != width || _bitmap.Height != height)
        {
            _bitmap?.Dispose();
            _bitmap = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!)!;
        }

        long started = Stopwatch.GetTimestamp();
        IntPtr pixels = _bitmap.LockPixels();
        try
        {
            unsafe
            {
                _converter.Convert(frame, new Span<byte>((void*)pixels, _bitmap.RowBytes * height), _bitmap.RowBytes);
            }
        }
        finally
        {
            _bitmap.UnlockPixels();
        }

        _convertMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (!_draw)
        {
            return;
        }

        started = Stopwatch.GetTimestamp();
        ISurfaceHolder holder = _view!.Holder!;
        Canvas? canvas = holder.Surface?.IsValid == true ? holder.LockHardwareCanvas() : null;
        if (canvas is null)
        {
            return;
        }

        float scale = Math.Min((float)canvas.Width / width, (float)canvas.Height / height);
        float left = (canvas.Width - (width * scale)) / 2;
        float top = (canvas.Height - (height * scale)) / 2;
        canvas.DrawColor(Android.Graphics.Color.Black);
        canvas.DrawBitmap(_bitmap, null, new RectF(left, top, left + (width * scale), top + (height * scale)), null);
        holder.UnlockCanvasAndPost(canvas);
        _drawMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    // am start -n ai.recursive.onevideo.androidplay/.MainActivity --es file <name> [--es action play|controls|mse|steal|bench] [--es draw none]
    private async Task RunAsync(Intent intent)
    {
        try
        {
            string action = intent.GetStringExtra("action") ?? "play";
            string name = intent.GetStringExtra("file") ?? throw new ArgumentException("No file extra.");
            string file = Path.Combine(GetExternalFilesDir(null)!.AbsolutePath, name);
            var decoders = new VideoDecoderRegistry();
            decoders.Register(new Vp8DecoderFactory());
            decoders.Register(new Vp9DecoderFactory());
            decoders.Register(new H264DecoderFactory());
            decoders.Register(new Av1DecoderFactory());
            Log($"start {action} {name} on {Build.SupportedAbis![0]} API {(int)Build.VERSION.SdkInt}, {System.Environment.ProcessorCount} processors, {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
            if (action == "bench")
            {
                string threads = intent.GetStringExtra("threads") ?? "1,2,4";
                await Task.Run(() => Bench(file, decoders, [.. threads.Split(',').Select(t => int.Parse(t, CultureInfo.InvariantCulture))]));
            }
            else
            {
                _draw = intent.GetStringExtra("draw") != "none";
                await PlayAsync(file, decoders, action, intent.GetStringExtra("type"));
            }

            Log("DONE");
        }
        catch (Exception e)
        {
            Log($"FAIL {e}");
        }
    }

    private async Task PlayAsync(string file, VideoDecoderRegistry decoders, string action, string? type)
    {
        var player = new MediaPlayer(new MediaPlayerOptions { Decoders = decoders });
        _player = player;
        player.Event += e =>
        {
            if (e is not (MediaPlayerEvent.TimeUpdate or MediaPlayerEvent.Progress))
            {
                Log($"event {e} at {Seconds(player.CurrentTime)}");
            }
        };

        MediaSource? source = null;
        if (action == "mse")
        {
            source = new MediaSource(new MediaSourceOptions { Types = new MediaTypeSupport(decoders) });
            bool open = false;
            source.Event += e => open |= e == MediaSourceEvent.SourceOpen;
            player.Open(source);
            await Until(() => open, 10, "source open");
            SourceBuffer buffer = source.AddSourceBuffer(type ?? throw new ArgumentException("No type extra."));
            byte[] bytes = await File.ReadAllBytesAsync(file);
            for (int at = 0; at < bytes.Length; at += 65536)
            {
                buffer.AppendBuffer(bytes.AsSpan(at, Math.Min(65536, bytes.Length - at)));
                await Until(() => !buffer.Updating, 10, "append");
            }

            source.EndOfStream();
            Log($"appended {bytes.Length} bytes");
        }
        else
        {
            player.Open(file);
        }

        _offsets.Clear();
        _frames = 0;
        _convertMs = _drawMs = 0;
        Start(player);
        await Until(() => player.CurrentTime > TimeSpan.FromSeconds(0.5) || player.Error is not null, 30, "start");
        Log($"playing {player.VideoWidth}x{player.VideoHeight}, video {player.HasVideo}, audio {player.HasAudio}, duration {Seconds(player.Duration ?? default)}");

        if (action == "controls")
        {
            await ControlsAsync(player);
        }
        else
        {
            if (action == "steal")
            {
                await StealAsync(player);
            }

            var time = Stopwatch.StartNew();
            double limit = ((player.Duration ?? TimeSpan.FromSeconds(60)).TotalSeconds * 3) + 30;
            while (!player.Ended && player.Error is null && time.Elapsed.TotalSeconds < limit)
            {
                await Task.Delay(1000);
                Status(player);
            }

            Check("ended", player.Ended, "");
        }

        Summary(player);
        source?.Dispose();
    }

    private static async Task ControlsAsync(MediaPlayer player)
    {
        await Task.Delay(1500);
        player.Pause();
        await Task.Delay(100);
        TimeSpan held = player.CurrentTime;
        await Task.Delay(1000);
        Check("pause holds", player.CurrentTime == held, Seconds(held));

        _ = player.Play();
        await Task.Delay(1000);
        double moved = (player.CurrentTime - held).TotalSeconds;
        Check("play goes on", moved is > 0.7 and < 1.2, $"{moved:F2} s in 1 s");

        var clock = Stopwatch.StartNew();
        player.Seek(TimeSpan.FromSeconds(5));
        await Until(() => !player.Seeking, 20, "seek");
        Check("seek", player.CurrentTime.TotalSeconds is >= 5 and < 5.5, $"{clock.Elapsed.TotalMilliseconds:F0} ms, at {Seconds(player.CurrentTime)}");

        player.Seek(TimeSpan.FromSeconds(1));
        await Until(() => !player.Seeking, 20, "seek back");
        await Task.Delay(300);
        player.PlaybackRate = 1.5;
        TimeSpan from = player.CurrentTime;
        await Task.Delay(1000);
        Log($"rate 1.5: {(player.CurrentTime - from).TotalSeconds:F2} s in the first second");
        from = player.CurrentTime;
        await Task.Delay(2000);
        moved = (player.CurrentTime - from).TotalSeconds;
        Check("rate 1.5", moved is > 2.6 and < 3.4, $"{moved:F2} s in 2 s");
        player.PlaybackRate = 1;

        player.Volume = 0.25;
        await Task.Delay(500);
        player.Muted = true;
        from = player.CurrentTime;
        await Task.Delay(1000);
        moved = (player.CurrentTime - from).TotalSeconds;
        Check("muted still plays", moved is > 0.7 and < 1.2, $"{moved:F2} s in 1 s");
        player.Muted = false;
        player.Volume = 1;

        TimeSpan duration = player.Duration!.Value;
        player.Loop = true;
        player.Seek(duration - TimeSpan.FromSeconds(1));
        await Until(() => !player.Seeking, 20, "seek to the end");
        await Task.Delay(2500);
        Check("loop", player.CurrentTime < duration - TimeSpan.FromSeconds(2) && !player.Paused, Seconds(player.CurrentTime));

        player.Loop = false;
        player.Seek(duration - TimeSpan.FromSeconds(1));
        await Until(() => player.Ended, 20, "end");
        Check("end", player.Paused, Seconds(player.CurrentTime));

        _ = player.Play();
        await Task.Delay(1000);
        Check("play after end", player.CurrentTime.TotalSeconds is > 0.3 and < 2, Seconds(player.CurrentTime));
        player.Pause();
    }

    // Takes the audio focus for a while, as another app would.
    private async Task StealAsync(MediaPlayer player)
    {
        await Task.Delay(1500);
        var other = new OtherFocus();
        AudioFocusRequestClass request = new AudioFocusRequestClass.Builder(AudioFocus.GainTransient)
            .SetOnAudioFocusChangeListener(other).Build()!;
        _audio!.RequestAudioFocus(request);
        await Task.Delay(1500);
        TimeSpan held = player.CurrentTime;
        Check("focus taken pauses", player.Paused, Seconds(held));
        _audio.AbandonAudioFocusRequest(request);
        await Task.Delay(1500);
        Check("focus back resumes", !player.Paused && player.CurrentTime > held, Seconds(player.CurrentTime));
    }

    private void Bench(string file, VideoDecoderRegistry decoders, int[] threadCounts)
    {
        var packets = new List<(byte[] Data, TimeSpan Time)>();
        VideoCodec codec = file.Contains("av1", StringComparison.OrdinalIgnoreCase) ? VideoCodec.Av1 : VideoCodec.Vp9;
        double seconds;
        using (MediaFile media = MediaFile.Open(FileMediaSource.Open(file)))
        {
            IDemuxer demuxer = media.Demuxer!;
            int track = demuxer.Tracks.First(t => t.Video is not null).Index;
            while (demuxer.TryReadPacket(out PacketView packet))
            {
                if (packet.Info.TrackIndex == track)
                {
                    packets.Add((packet.Data.ToArray(), packet.Info.Pts.ToTimeSpan()));
                }
            }

            seconds = packets.Max(p => p.Time).TotalSeconds * packets.Count / (packets.Count - 1);
        }

        double frameMs = seconds * 1000 / packets.Count;
        foreach (int threads in threadCounts)
        {
            // Decoding alone, then with the conversion to RGBA that drawing needs (on the calling thread, as here in play).
            foreach (bool convert in (bool[])[false, true])
            {
                byte[] rgba = [];
                int frames = 0;
                long cpu = Android.OS.Process.ElapsedCpuTime;
                var wall = Stopwatch.StartNew();
                using (IVideoDecoder decoder = decoders.Create(new VideoCodecConfiguration(codec), new VideoDecoderOptions { ThreadCount = threads }))
                {
                    void Take()
                    {
                        while (decoder.TryReceive(out VideoFrame? frame))
                        {
                            using (frame)
                            {
                                if (convert)
                                {
                                    int stride = frame.Visible.Width * 4;
                                    if (rgba.Length < stride * frame.Visible.Height)
                                    {
                                        rgba = new byte[stride * frame.Visible.Height];
                                    }

                                    _converter.Convert(frame, rgba, stride);
                                }

                                frames++;
                            }
                        }
                    }

                    foreach ((byte[] data, TimeSpan at) in packets)
                    {
                        while (!decoder.TrySend(new VideoPacket(data, at)))
                        {
                            Take();
                        }

                        Take();
                    }

                    decoder.Drain();
                    Take();
                }

                double wallMs = wall.Elapsed.TotalMilliseconds / frames;
                double cpuMs = (double)(Android.OS.Process.ElapsedCpuTime - cpu) / frames;
                Log($"bench {Path.GetFileName(file)} threads {threads} {(convert ? "decode+rgba" : "decode")}: {frames} frames, "
                    + $"{cpuMs:F1} ms CPU, {wallMs:F1} ms wall a frame, {100 * wallMs / frameMs:F0}% of real time");
            }
        }
    }

    private void Status(MediaPlayer player)
    {
        VideoPlaybackQuality quality = player.Quality;
        Log($"at {Seconds(player.CurrentTime)} {(player.Paused ? "paused" : "playing")} drawn {_frames} decoded {quality.Decoded} dropped {quality.Dropped}"
            + (player.Error is { } error ? $" error {error.Code} {error.Message}" : ""));
    }

    private void Summary(MediaPlayer player)
    {
        Status(player);
        if (_frames > 0)
        {
            Log($"cost: {_convertMs / _frames:F1} ms to convert and {_drawMs / _frames:F1} ms to draw a frame");
        }

        if (_offsets.Count > 0)
        {
            double[] sorted = [.. _offsets.Order()];
            Log($"sync: sound past frame time as drawn, {sorted.Length} frames: min {sorted[0]:F1} median {sorted[sorted.Length / 2]:F1} "
                + $"p99 {sorted[sorted.Length * 99 / 100]:F1} max {sorted[^1]:F1} ms");
        }
    }

    private static async Task Until(Func<bool> done, double seconds, string what)
    {
        var time = Stopwatch.StartNew();
        while (!done())
        {
            if (time.Elapsed.TotalSeconds > seconds)
            {
                throw new TimeoutException(what);
            }

            await Task.Delay(10);
        }
    }

    private static void Check(string what, bool passed, string detail) => Log($"{(passed ? "PASS" : "FAIL")} {what} {detail}");

    private static string Seconds(TimeSpan time) => time.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture) + " s";

    private static void Log(string message) => Android.Util.Log.Info(Tag, message);

    private sealed class NoisyReceiver(Action noisy) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent) => noisy();
    }

    private sealed class OtherFocus : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
    {
        public void OnAudioFocusChange(AudioFocus focusChange)
        {
        }
    }
}
