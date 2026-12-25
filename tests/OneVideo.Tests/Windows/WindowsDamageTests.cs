using System.Diagnostics;
using RecursiveAI.OneVideo.Tests.Linux;

namespace RecursiveAI.OneVideo.Tests.Windows;

/// <summary>
/// Damaged and cut streams against the system's real decoder, in child processes: a fault inside it ends the process, which
/// is counted and the run goes on. Run it only on a test machine.
/// </summary>
public class WindowsDamageTests
{
    private const int Batch = 24;

    [Fact]
    public void DamagedStreamsEndInAFrameOrATypedError()
    {
        // "name;first seed;count;log file", as the run below sets it
        string? order = Environment.GetEnvironmentVariable("ONEVIDEO_H264_DAMAGE");
        Assert.SkipWhen(!OperatingSystem.IsWindows() || string.IsNullOrEmpty(order), "Run by TheDamageRun.");
        string[] parts = order!.Split(';');
        var factory = WindowsSystemTests.Factory();
        (VideoCodecConfiguration configuration, List<(byte[] Data, bool Key)> packets) = LinuxNvdecTests.Read(parts[0]);
        (_, List<(byte[] Data, bool Key)> other) = LinuxNvdecTests.Read("high720");
        int first = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
        int count = int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture);
        for (int seed = first; seed < first + count; seed++)
        {
            string kind = LinuxDamageTests.Kinds[seed % LinuxDamageTests.Kinds.Length];
            File.AppendAllText(parts[3], $"start {parts[0]} {seed} {kind}\n");
            string outcome = LinuxDamageTests.Run(factory, configuration, packets, other, kind, new Random(seed));
            File.AppendAllText(parts[3], $"end {parts[0]} {seed} {kind} {outcome}\n");
            Assert.False(factory.IsStuck, "the decoder stopped answering");
        }
    }

    [Fact]
    public async Task TheDamageRun()
    {
        string? minutes = Environment.GetEnvironmentVariable("ONEVIDEO_H264_DAMAGE_MINUTES");
        Assert.SkipWhen(!OperatingSystem.IsWindows() || string.IsNullOrEmpty(minutes), "ONEVIDEO_H264_DAMAGE_MINUTES is not set.");
        string media = Environment.GetEnvironmentVariable("ONEVIDEO_H264_MEDIA")!;
        string[] names = [.. Directory.GetFiles(media, "*.mp4").Select(f => Path.GetFileNameWithoutExtension(f)).Order()];
        string log = Path.Combine(AppContext.BaseDirectory, "damage.log");
        File.Delete(log);
        TimeSpan length = TimeSpan.FromMinutes(double.Parse(minutes!, System.Globalization.CultureInfo.InvariantCulture));
        long start = Stopwatch.GetTimestamp();
        int children = 0;
        var bad = new List<string>();
        while (Stopwatch.GetElapsedTime(start) < length && bad.Count < 20)
        {
            string name = names[children % names.Length];
            int first = children / names.Length * Batch;
            children++;
            var info = new ProcessStartInfo(Environment.ProcessPath!)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            if (Path.GetFileNameWithoutExtension(info.FileName) == "dotnet")
            {
                info.ArgumentList.Add(typeof(WindowsDamageTests).Assembly.Location);
            }

            info.ArgumentList.Add("-method");
            info.ArgumentList.Add("*WindowsDamageTests.DamagedStreamsEndInAFrameOrATypedError");
            info.Environment["ONEVIDEO_H264_DAMAGE"] = $"{name};{first};{Batch};{log}";
            using Process child = Process.Start(info)!;
            Task<string> output = child.StandardOutput.ReadToEndAsync();
            Task<string> errors = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit(TimeSpan.FromMinutes(5)))
            {
                child.Kill(entireProcessTree: true);
                bad.Add($"{name} from seed {first}: the child did not end");
            }
            else if (child.ExitCode != 0)
            {
                string said = await output + await errors;
                bad.Add($"{name} from seed {first}: exit 0x{child.ExitCode:X8}: {said[Math.Max(0, said.Length - 1500)..]}");
            }
        }

        string[] lines = File.ReadAllLines(log);
        ITestOutputHelper report = TestContext.Current.TestOutputHelper!;
        report.WriteLine($"children {children}, cases finished {lines.Count(l => l.StartsWith("end ", StringComparison.Ordinal))}, "
            + $"bad children {bad.Count}, {Stopwatch.GetElapsedTime(start).TotalSeconds:0} s");
        foreach (string error in (string[])["VideoDataException", "UnsupportedVideoException", "VideoDecoderBusyException", "VideoLimitExceededException"])
        {
            report.WriteLine($"cases with {error}: {lines.Count(l => l.Contains(error, StringComparison.Ordinal))}");
        }

        Assert.Empty(bad);
    }
}
