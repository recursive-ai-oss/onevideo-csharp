using System.Numerics;
using System.Runtime.InteropServices;

/// <summary>Finds each appearance's place in the recording and in the file's sound, and sums up by phase.</summary>
internal sealed class Report
{
    private const int Window = Recorder.Rate / 20;
    private const double Bar = 0.040;

    private readonly List<Recorder> _recorders;
    private readonly float[] _reference;
    private readonly List<Sample> _samples;
    private readonly List<(double Start, string Label)> _phases;
    private readonly List<Heard> _heard = [];
    private int _wholeSearches;

    public Report(List<Recorder> recorders, float[] reference, List<Appearance> frames, List<Sample> samples, List<(double, string)> phases)
    {
        (_recorders, _reference, _samples, _phases) = (recorders, reference, samples, phases);
        foreach (Appearance frame in frames)
        {
            if (!frame.Paused && frame.Phase >= 0)
            {
                _heard.Add(Listen(frame));
            }
        }
    }

    /// <summary>What was sounding as a frame appeared: nothing, something not found in the file, or the file at a time.</summary>
    private readonly record struct Heard(Appearance Frame, bool Silent, double? Media, double Score)
    {
        /// <summary>Positive when the sound is ahead of the picture.</summary>
        public double? Offset => Media - Frame.Media;
    }

    public IEnumerable<string> Rows() =>
        _heard.Select(h => $"{h.Frame.Time:F4},{h.Frame.Phase},{h.Frame.Media:F4},{h.Frame.Position:F4},{h.Silent},{h.Media:F4},{h.Offset * 1000:F2},{h.Score:F3}");

    public void Write(TextWriter output, bool drift)
    {
        output.WriteLine();
        output.WriteLine("A/V offset as each new frame appears while playing, ms (positive: sound ahead of picture). 'late' counts matched frames outside 40 ms; 'silent' frames came up where the sound was starting or stopping.");
        output.WriteLine("phase                 frames matched silent other first-frame-s  median     min     max  late  in-sync-after-s  longest-wait-s  position-minus-sound median/min/max");
        for (int phase = 0; phase < _phases.Count; phase++)
        {
            List<Heard> all = _heard.Where(h => h.Frame.Phase == phase).ToList();
            if (all.Count == 0)
            {
                continue;
            }

            double start = _phases[phase].Start;
            List<Heard> matched = all.Where(h => h.Media is not null).ToList();
            double[] offsets = matched.Select(h => h.Offset!.Value * 1000).Order().ToArray();
            double[] position = matched.Select(h => (h.Frame.Position - h.Media!.Value) * 1000).Order().ToArray();
            int lastBad = all.FindLastIndex(h => h.Media is null || Math.Abs(h.Offset!.Value) > Bar);
            string settled = lastBad == all.Count - 1 ? "never" : $"{(lastBad < 0 ? all[0] : all[lastBad + 1]).Frame.Time - start:F3}";
            double wait = 0;
            double previous = start;
            foreach (Heard h in all)
            {
                wait = Math.Max(wait, h.Frame.Time - previous);
                previous = h.Frame.Time;
            }

            output.WriteLine($"{_phases[phase].Label,-20} {all.Count,7} {matched.Count,7} {all.Count(h => h.Silent),6} {all.Count(h => !h.Silent && h.Media is null),5} {all[0].Frame.Time - start,13:F3} "
                + $"{Middle(offsets),7:F1} {(offsets.Length > 0 ? offsets[0] : double.NaN),7:F1} {(offsets.Length > 0 ? offsets[^1] : double.NaN),7:F1} "
                + $"{offsets.Count(o => Math.Abs(o) > Bar * 1000),5} {settled,16} {wait,15:F3}  "
                + $"{Middle(position):F1} / {(position.Length > 0 ? position[0] : double.NaN):F1} / {(position.Length > 0 ? position[^1] : double.NaN):F1}");
        }

        output.WriteLine();
        output.WriteLine("Frames outside 40 ms or unmatched, first ten of each phase (seconds into phase: media time, offset ms):");
        for (int phase = 0; phase < _phases.Count; phase++)
        {
            var bad = _heard.Where(h => h.Frame.Phase == phase && (h.Media is null || Math.Abs(h.Offset!.Value) > Bar)).Take(10).ToList();
            if (bad.Count > 0)
            {
                output.WriteLine($"{_phases[phase].Label}: " + string.Join("; ", bad.Select(h =>
                    $"{h.Frame.Time - _phases[phase].Start:F3}: {h.Frame.Media:F3} {(h.Silent ? "silent" : h.Offset is { } o ? $"{o * 1000:F0}" : "unmatched")}")));
            }
        }

        output.WriteLine();
        output.WriteLine("Silences of 8 ms or more in the recordings (phase, seconds into it, length ms):");
        foreach (Recorder recorder in _recorders)
        {
            float[] left = recorder.Left;
            int run = 0;
            for (int i = 0; i <= left.Length; i++)
            {
                if (i < left.Length && Math.Abs(left[i]) < 1e-4f)
                {
                    run++;
                    continue;
                }

                if (run >= Recorder.Rate * 8 / 1000)
                {
                    double at = recorder.Origin + ((double)(i - run) / Recorder.Rate);
                    int phase = _phases.FindLastIndex(p => p.Start <= at);
                    if (phase >= 0)
                    {
                        output.WriteLine($"  {_phases[phase].Label}: {at - _phases[phase].Start:F3} for {run * 1000.0 / Recorder.Rate:F0}{(i == left.Length ? " (to the end)" : "")}");
                    }
                }

                run = 0;
            }
        }

        if (drift)
        {
            // Past the start, while the file still has sound and picture.
            List<Sample> steady = _samples.Where(s => !s.Paused && s.Phase == 0 && s.Time > _phases[0].Start + 1).ToList();
            double[] time = steady.Select(s => s.Time).ToArray();
            output.WriteLine();
            output.WriteLine($"Drift over {time[^1] - time[0]:F1} s, {time.Length} samples (slope of the difference; spread about the fitted line):");
            Fit(output, "device's played frames - wall clock", time, steady.Select(s => ((double)s.Played / Recorder.Rate) - s.Time).ToArray());
            Fit(output, "player position - device's played frames", time, steady.Select(s => s.Position - ((double)s.Played / Recorder.Rate)).ToArray());
            Fit(output, "player position - wall clock", time, steady.Select(s => s.Position - s.Time).ToArray());
            List<Heard> matched = _heard.Where(h => h.Media is not null && h.Frame.Time > _phases[0].Start + 1).ToList();
            double[] at = matched.Select(h => h.Frame.Time).ToArray();
            Fit(output, "recorded sound - wall clock", at, matched.Select(h => h.Media!.Value - h.Frame.Time).ToArray());
            Fit(output, "player position - recorded sound", at, matched.Select(h => h.Frame.Position - h.Media!.Value).ToArray());
            Fit(output, "picture - recorded sound", at, matched.Select(h => -h.Offset!.Value).ToArray());
        }
    }

    private static void Fit(TextWriter output, string name, double[] x, double[] y)
    {
        if (x.Length < 2)
        {
            output.WriteLine($"  {name}: too few samples");
            return;
        }

        double mx = x.Average();
        double my = y.Average();
        double slope = x.Zip(y, (a, b) => (a - mx) * (b - my)).Sum() / x.Sum(a => (a - mx) * (a - mx));
        double[] residual = x.Zip(y, (a, b) => b - my - (slope * (a - mx))).ToArray();
        output.WriteLine($"  {name}: {slope * 1e6:F1} ppm ({slope * (x[^1] - x[0]) * 1000:F2} ms in all), mean {my * 1000:F2} ms, spread {residual.Min() * 1000:F2} to {residual.Max() * 1000:F2} ms");
    }

    private static double Middle(double[] sorted) => sorted.Length > 0 ? sorted[sorted.Length / 2] : double.NaN;

    // The sound leaving the sink as the frame came up is the 50 ms of recording that ends then.
    private Heard Listen(Appearance frame)
    {
        Recorder? recorder = _recorders.LastOrDefault(r => r.Origin <= frame.Time);
        long end = recorder?.At(frame.Time) ?? 0;
        if (recorder is null || frame.Time >= recorder.Until || end < Window || end > recorder.Left.Length)
        {
            return new Heard(frame, true, null, 0);
        }

        ReadOnlySpan<float> window = recorder.Left.AsSpan((int)end - Window, Window);
        double loudness = Dot(window, window);
        // A frame held until sound has played out comes up as it ends, so the gap is looked for a little past the frame.
        ReadOnlySpan<float> around = recorder.Left.AsSpan((int)end - Window, Math.Min(Window + (Recorder.Rate * 3 / 1000), recorder.Left.Length - (int)end + Window));
        if (loudness / Window < 1e-5 || LongestSilence(around) >= Recorder.Rate * 2 / 1000)
        {
            return new Heard(frame, true, null, 0);
        }

        // Near the frame's own time first, then anywhere: sound that is badly out is still worth placing.
        (int best, double score) = Search(window, loudness, (int)(frame.Media * Recorder.Rate), Recorder.Rate);
        if (score < 0.8 && _wholeSearches++ < 20)
        {
            (best, score) = Search(window, loudness, _reference.Length / 2, _reference.Length / 2);
        }

        return new Heard(frame, false, score < 0.8 ? null : (double)best / Recorder.Rate, score);
    }

    // A window with a gap in it straddles a start or stop of the sound, and belongs to neither side.
    private static int LongestSilence(ReadOnlySpan<float> samples)
    {
        int longest = 0;
        int run = 0;
        foreach (float sample in samples)
        {
            run = Math.Abs(sample) < 1e-4f ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        return longest;
    }

    private (int Best, double Score) Search(ReadOnlySpan<float> window, double loudness, int centre, int radius)
    {
        int from = Math.Max(Window, centre - radius);
        int to = Math.Min(_reference.Length, centre + radius);
        int best = 0;
        double bestScore = 0;
        double power = 0;
        for (int end = from; end <= to; end++)
        {
            ReadOnlySpan<float> piece = _reference.AsSpan(end - Window, Window);
            power = (end - from) % 4096 == 0
                ? Dot(piece, piece)
                : power + (piece[^1] * piece[^1]) - ((double)_reference[end - Window - 1] * _reference[end - Window - 1]);
            double dot = Dot(window, piece);
            if (dot > 0 && dot * dot > bestScore * bestScore * power * loudness)
            {
                (best, bestScore) = (end, dot / Math.Sqrt(power * loudness));
            }
        }

        return (best, bestScore);
    }

    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        ReadOnlySpan<Vector<float>> x = MemoryMarshal.Cast<float, Vector<float>>(a);
        ReadOnlySpan<Vector<float>> y = MemoryMarshal.Cast<float, Vector<float>>(b);
        Vector<float> sum = default;
        for (int i = 0; i < x.Length; i++)
        {
            sum += x[i] * y[i];
        }

        float total = Vector.Sum(sum);
        for (int i = x.Length * Vector<float>.Count; i < a.Length; i++)
        {
            total += a[i] * b[i];
        }

        return total;
    }
}
