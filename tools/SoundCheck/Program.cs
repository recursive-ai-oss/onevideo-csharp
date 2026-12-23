// Plays a file through the real ALSA device layer into a private sound server's null sink, records the sink's monitor and
// reports how picture, player position and sound line up. Start it with run.sh, which makes that server.
//
//   SoundCheck <video> <ffmpeg's f32le stereo decoding of its sound> <scenario> <output directory>
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using RecursiveAI.OneVideo;
using RecursiveAI.OneVideo.H264;
using RecursiveAI.OneVideo.Playback;
using RecursiveAI.OneVideo.Vp9;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 4)
{
    Console.Error.WriteLine("usage: SoundCheck <video> <reference.f32> <drift|seek|underrun|unplug|kill-server> <output directory>");
    return 2;
}

// Refuse to make a sound anywhere but the private server.
string sinks = Shell.Run("pactl list short sinks");
if (Environment.GetEnvironmentVariable("SOUNDCHECK_PRIVATE") != "1" || sinks.Split('\n').Length != 1 || !sinks.Contains("\tnullsink\t", StringComparison.Ordinal))
{
    Console.Error.WriteLine($"not the private server (use run.sh); sinks: {sinks}");
    return 2;
}

(string video, string referencePath, string scenario, string output) = (args[0], args[1], args[2], args[3]);
Directory.CreateDirectory(output);
string name = $"{Path.GetFileName(video)}.{scenario}";

var steps = new List<(string Action, double Argument, double Seconds)>();
void Step(string action, double seconds, double argument = 0) => steps.Add((action, argument, seconds));
switch (scenario)
{
    case "drift":
        Step("play", 63);
        break;
    case "seek":
        Step("play", 6);
        Step("pause", 2);
        Step("play", 5);
        Step("seek", 5, 40);
        Step("seek", 5, 10);
        Step("pause", 1);
        Step("seek", 1, 30);
        Step("play", 5);
        Step("seek", 5, 50);
        break;
    case "underrun":
        Step("play", 6);
        Step("stall", 8, 0.2);
        Step("stall", 8, 1);
        Step("stall", 9, 3);
        break;
    case "unplug":
        Step("play", 6);
        Step("unplug", 5);
        Step("plug", 8);
        Step("pause", 1);
        Step("unplug", 2);
        Step("plug", 2);
        Step("play", 6);
        Step("unplug", 4);
        break;
    case "kill-server":
        Step("play", 5);
        Step("kill-server", 4);
        Step("restart-server", 8);
        Step("kill-server", 3);
        break;
    default:
        Console.Error.WriteLine($"unknown scenario {scenario}");
        return 2;
}

var decoders = new VideoDecoderRegistry();
decoders.Register(new H264DecoderFactory());
decoders.Register(new Vp9DecoderFactory());
var clock = Stopwatch.StartNew();
var recorders = new List<Recorder>();
void Record(double delay, string device = "nullsink.monitor") =>
    recorders.Add(new Recorder(clock, Path.Combine(output, $"{name}.{recorders.Count}.raw"), delay, device));
Record(delay: 0);
var frames = new List<Appearance>();
var samples = new List<Sample>();
var phases = new List<(double Start, string Label)>();
var log = new List<string>();
void Note(string text)
{
    log.Add($"{clock.Elapsed.TotalSeconds,8:F3} {text}");
    Console.WriteLine(log[^1]);
}

// A call that never returns must end the run with a report of where it was.
string doing = "open";
long beat = Stopwatch.GetTimestamp();
new Thread(() =>
{
    while (true)
    {
        Thread.Sleep(500);
        if (Stopwatch.GetElapsedTime(Volatile.Read(ref beat)).TotalSeconds > 10)
        {
            Console.WriteLine($"HANG: no progress for 10 s in '{Volatile.Read(ref doing)}'");
            Environment.Exit(3);
        }
    }
})
{ IsBackground = true }.Start();

var player = new MediaPlayer(new MediaPlayerOptions { Decoders = decoders });
player.Event += e =>
{
    if (e != MediaPlayerEvent.TimeUpdate)
    {
        Note($"event {e}");
    }
};
player.Open(video);
TimeSpan shown = TimeSpan.MinValue;
double sampled = 0;
string lastState = "";

void Turn()
{
    Volatile.Write(ref beat, Stopwatch.GetTimestamp());
    player.Update();
    if (player.TryGetFrame(out VideoFrame? frame))
    {
        using (frame)
        {
            if (frame.Timestamp != shown)
            {
                shown = frame.Timestamp;
                frames.Add(new Appearance(clock.Elapsed.TotalSeconds, shown.TotalSeconds, player.CurrentTime.TotalSeconds, phases.Count - 1, player.Paused));
            }
        }
    }

    double now = clock.Elapsed.TotalSeconds;
    if (player.AudioOutput is { } device)
    {
        var counters = device.Counters;
        string state = $"device {device.State}, losses {counters.DeviceLosses}, reopens {counters.Reopens}";
        if (state != lastState)
        {
            Note(lastState = state);
        }

        if (now - sampled >= 0.05)
        {
            sampled = now;
            samples.Add(new Sample(now, player.CurrentTime.TotalSeconds, counters.FramesPlayed, counters.FramesWritten, counters.SilentFrames, counters.Underruns, phases.Count - 1, player.Paused));
        }
    }

    Thread.Sleep(2);
}

for (int i = 0; i < 100; i++)
{
    Turn();
}

if (player.Error is { } openError)
{
    Console.Error.WriteLine($"{openError.Code}: {openError.Message}");
    return 1;
}

foreach ((string action, double argument, double seconds) in steps)
{
    string label = argument == 0 ? action : $"{action} {argument}";
    Volatile.Write(ref doing, label);
    phases.Add((clock.Elapsed.TotalSeconds, label));
    Note($"--- {label}");
    switch (action)
    {
        case "play":
            _ = player.Play();
            break;
        case "pause":
            player.Pause();
            break;
        case "seek":
            player.Seek(TimeSpan.FromSeconds(argument));
            break;
        case "stall":
            // The whole process stops, device thread included, while the sound server goes on consuming.
            _ = Shell.Start($"kill -STOP {Environment.ProcessId}; sleep {argument}; kill -CONT {Environment.ProcessId}");
            break;
        // The server's commands run on their own, so that the player goes on being driven while they take effect.
        // A recorder is left running until the end for the same reason: ending one takes long enough to drop frames.
        case "unplug":
            _ = Shell.Start("pactl unload-module module-null-sink && echo '         sink removed'; pactl list short sinks | cut -f2");
            // The server makes a stand-in sink, which the player moves to. A recording moved there would lose samples.
            recorders.ForEach(r => r.Until = Math.Min(r.Until, clock.Elapsed.TotalSeconds));
            Record(delay: 0.5, "@DEFAULT_MONITOR@");
            break;
        case "plug":
            _ = Shell.Start("pactl load-module module-null-sink sink_name=nullsink rate=48000 channels=2 >/dev/null && pactl set-default-sink nullsink && echo '         sink back'");
            Record(delay: 0.2);
            break;
        case "kill-server":
            _ = Shell.Start("kill -KILL $(cat \"$SOUNDCHECK_SERVER_PIDS\") && echo '         server killed'");
            break;
        case "restart-server":
            _ = Shell.Start("$SOUNDCHECK_START_SERVER && echo '         server back'");
            Record(delay: 1);
            break;
    }

    if (phases.Count == 1)
    {
        // What the server runs the graph at: the measurement is no finer than this.
        for (int i = 0; i < 300; i++)
        {
            Turn();
        }

        Note(Shell.Run("pw-top -b -n 2 | tail -6"));
    }

    for (double end = clock.Elapsed.TotalSeconds + seconds; clock.Elapsed.TotalSeconds < end && !player.Ended;)
    {
        Turn();
    }

    Note($"    position {player.CurrentTime.TotalSeconds:F3}, ready {player.ReadyState}, paused {player.Paused}, ended {player.Ended}, error {player.Error?.Message ?? "none"}");
}

var final = player.AudioOutput?.Counters;
Note($"quality: {player.Quality}");
Note($"counters: {final}");
Volatile.Write(ref doing, "dispose");
double disposing = clock.Elapsed.TotalSeconds;
player.Dispose();
Note($"dispose took {(clock.Elapsed.TotalSeconds - disposing) * 1000:F0} ms");
Volatile.Write(ref beat, long.MaxValue / 2);
foreach (Recorder recorder in recorders)
{
    recorder.Dispose();
}

byte[] bytes = File.ReadAllBytes(referencePath);
var reference = new float[bytes.Length / 8];
ReadOnlySpan<float> interleaved = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
for (int i = 0; i < reference.Length; i++)
{
    reference[i] = interleaved[i * 2];
}

for (int i = 0; i < recorders.Count; i++)
{
    Note($"recording {i}, from {recorders[i].Origin:F1} s: {string.Join(", ", recorders[i].Slips())}");
}

var report = new Report(recorders, reference, frames, samples, phases);
report.Write(Console.Out, scenario == "drift");
File.WriteAllLines(Path.Combine(output, $"{name}.log"), log);
File.WriteAllLines(Path.Combine(output, $"{name}.frames.csv"), report.Rows());
File.WriteAllLines(Path.Combine(output, $"{name}.samples.csv"), samples.Select(s => $"{s.Time:F4},{s.Position:F4},{s.Played},{s.Written},{s.Silent},{s.Underruns},{s.Phase},{s.Paused}"));
foreach (string raw in Directory.GetFiles(output, $"{name}.*.raw"))
{
    File.Delete(raw);
}

return 0;

/// <summary>A new frame came up: when, what it was, and the player's position then.</summary>
internal readonly record struct Appearance(double Time, double Media, double Position, int Phase, bool Paused);

/// <summary>The player's position and the device's counters at one moment.</summary>
internal readonly record struct Sample(double Time, double Position, long Played, long Written, long Silent, long Underruns, int Phase, bool Paused);
