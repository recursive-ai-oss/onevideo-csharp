using System.Diagnostics;
using System.Runtime.InteropServices;

/// <summary>
/// Records the null sink's monitor with parec into a file and notes when each part of it arrived, which places every
/// sample on the same clock as the player's observations.
/// </summary>
internal sealed class Recorder : IDisposable
{
    public const int Rate = 48_000;
    private const int FrameBytes = 8; // stereo float

    private readonly string _path;
    private readonly Process _process;
    private readonly Thread _poll;
    private readonly Stopwatch _clock;
    private volatile bool _stop;
    private double _origin = double.MaxValue;
    private float[] _left = [];

    public Recorder(Stopwatch clock, string path, double delay)
    {
        _clock = clock;
        _path = path;
        File.WriteAllBytes(path, []);
        _process = Shell.Start($"sleep {delay.ToString(System.Globalization.CultureInfo.InvariantCulture)}; exec parec --raw --device=nullsink.monitor --rate={Rate} --format=float32le --channels=2 --latency-msec=5 > '{path}'");
        _poll = new Thread(Poll) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
        _poll.Start();
    }

    /// <summary>The time on the shared clock of the first sample: the earliest that any arrival allows.</summary>
    public double Origin => _origin;

    public float[] Left => _left;

    /// <summary>The number of samples recorded by the given time.</summary>
    public long At(double seconds) => (long)((seconds - _origin) * Rate);

    public void Dispose()
    {
        if (_stop)
        {
            return;
        }

        _stop = true;
        _poll.Join();
        try
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit(2000);
        }
        catch (InvalidOperationException)
        {
        }

        ReadOnlySpan<float> samples = MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(_path).AsSpan());
        _left = new float[samples.Length / 2];
        for (int i = 0; i < _left.Length; i++)
        {
            _left[i] = samples[i * 2];
        }
    }

    private void Poll()
    {
        var file = new FileInfo(_path);
        long seen = 0;
        while (!_stop)
        {
            file.Refresh();
            long length = file.Length;
            double now = _clock.Elapsed.TotalSeconds;
            if (length > seen)
            {
                seen = length;
                _origin = Math.Min(_origin, now - ((double)(length / FrameBytes) / Rate));
            }

            Thread.Sleep(1);
        }
    }
}

internal static class Shell
{
    public static Process Start(string command)
    {
        var info = new ProcessStartInfo("sh") { UseShellExecute = false };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(command);
        return Process.Start(info)!;
    }

    public static string Run(string command)
    {
        var info = new ProcessStartInfo("sh") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add(command);
        using Process process = Process.Start(info)!;
        Task<string> errors = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        if (!process.WaitForExit(10_000))
        {
            process.Kill(entireProcessTree: true);
            return "(timed out)";
        }

        return (output + errors.Result).Trim();
    }
}
