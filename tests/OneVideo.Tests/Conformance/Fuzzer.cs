using System.Diagnostics;
using System.Security.Cryptography;

namespace RecursiveAI.OneVideo.Tests.Conformance;

/// <summary>
/// Decodes damaged streams on several threads and on one. Only <see cref="VideoException"/> may come out, the pictures must be
/// the same, nothing may be written outside a plane or into a picture already handed out, and nothing may hang.
/// ONEVIDEO_FUZZ_SECONDS sets a time budget, ONEVIDEO_FUZZ_SEED the first case, and ONEVIDEO_FUZZ_LOG names a file that holds
/// the case in progress, for the failures that end the process.
/// </summary>
internal static class Fuzzer
{
    private const int PacketsPerStream = 60;

    private static int Setting(string name) => int.TryParse(Environment.GetEnvironmentVariable(name), out int value) ? value : 0;

    private readonly record struct Step(bool Flush, byte[] Data, byte[]? Alpha, bool Receive, bool Hold, int? SkipTo = null);

    private static int _skips;

    public static void Run(IVideoDecoderFactory factory, VideoCodec codec, IReadOnlyList<(string Name, Func<IEnumerable<TestPacket>> Load)> sources, int cases)
    {
        Assert.NotEmpty(sources);
        var loaded = new TestPacket[sources.Count][];
        TestPacket[] Stream(int i) => loaded[i] ??= [.. sources[i].Load().Take(PacketsPerStream)];

        int seconds = Setting("ONEVIDEO_FUZZ_SECONDS");
        int seed = Setting("ONEVIDEO_FUZZ_SEED");
        string? log = Environment.GetEnvironmentVariable("ONEVIDEO_FUZZ_LOG");
        Stopwatch clock = Stopwatch.StartNew();
        int done = 0;
        _skips = 0;
        List<string> failures = [];
        for (; failures.Count < 8 && (seconds > 0 ? clock.Elapsed.TotalSeconds < seconds : done < cases); done++)
        {
            int current = seed + done;
            int first = (int)((uint)current % (uint)sources.Count);
            string name = $"{codec.Name} seed {current} ({sources[first].Name})";
            if (log is not null)
            {
                File.WriteAllText(log, $"{name}\n{done} cases done\n");
            }

            Exception? failure = null;
            Thread thread = new(() =>
            {
                try
                {
                    Case(factory, codec, Stream, sources.Count, first, new Random(current));
                }
                catch (Exception error)
                {
                    failure = error;
                }
            }) { IsBackground = true };
            thread.Start();
            // A hung case leaves its threads behind, so nothing after it could be trusted.
            Assert.True(thread.Join(TimeSpan.FromSeconds(180)), $"{name}: hung.");
            if (failure is not null)
            {
                failures.Add($"{name}: {failure}");
                Console.WriteLine($"FUZZ FAILURE {failures[^1]}");
            }
        }

        Console.WriteLine($"FUZZ {codec.Name}: {failures.Count} failures, {done} cases from seed {seed} on {sources.Count} streams, {_skips} skipping seeks, in {clock.Elapsed.TotalSeconds:F0} s");
        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    private static void Case(IVideoDecoderFactory factory, VideoCodec codec, Func<int, TestPacket[]> streams, int count, int first, Random random)
    {
        // The steps are settled before either decoder runs, so both are given exactly the same.
        List<Step> steps = [];
        TestPacket[] stream = streams(first);
        int rate = random.Next(8) == 0 ? 0 : random.Next(1, 40);
        int limit = random.Next(4) == 0 ? random.Next(1, 30) : 90;

        // An exact seek: a packet's timestamp is its step's index, so the wanted time is a step still to come.
        void Skip()
        {
            _skips++;
            steps.Add(new Step(false, [], null, false, false, steps.Count + random.Next(1, 50)));
        }

        if (random.Next(4) == 0)
        {
            Skip();
        }

        for (int i = 0; i < stream.Length && steps.Count < limit; i++)
        {
            // Now and then carry on in another stream, mostly of another size, at its start or part way in.
            if (random.Next(100) == 0)
            {
                stream = streams(random.Next(count));
                i = random.Next(2) == 0 ? 0 : random.Next(stream.Length);
            }

            // A seek.
            if (random.Next(80) == 0)
            {
                steps.Add(new Step(true, [], null, false, false));
                i = random.Next(2) == 0 ? 0 : random.Next(stream.Length);
                if (random.Next(2) == 0)
                {
                    Skip();
                }
            }

            if (i >= stream.Length)
            {
                break;
            }

            byte[] data = stream[i].Data;
            byte[]? alpha = stream[i].Alpha;

            // The first packet is mostly left alone, so that later ones have references.
            if (random.Next(100) < (i == 0 ? rate / 4 : rate))
            {
                data = Mutate(data, stream, random);
            }

            if (alpha is not null && random.Next(100) < rate)
            {
                alpha = random.Next(5) == 0 ? null : Mutate(alpha, stream, random);
            }

            steps.Add(new Step(false, data, alpha, random.Next(8) != 0, random.Next(16) == 0));
        }

        bool drain = random.Next(5) != 0;
        int threads = Setting("ONEVIDEO_THREADS") is int set and > 0 ? set : random.Next(3) == 0 ? random.Next(2, 8) : 8;
        List<List<string>> many = Decode(factory, codec, steps, drain, threads, 0x5A);
        List<List<string>> one = Decode(factory, codec, steps, drain, 1, 0xB3);

        // What a flush or an early end discards depends on how much was in flight: those parts need only agree as far as both go.
        Assert.Equal(one.Count, many.Count);
        for (int i = 0; i < one.Count; i++)
        {
            int length = Math.Min(one[i].Count, many[i].Count);
            bool whole = i == one.Count - 1 && drain;
            for (int k = 0; k < (whole ? Math.Max(one[i].Count, many[i].Count) : length); k++)
            {
                Assert.True(
                    k < length && one[i][k] == many[i][k],
                    $"{threads} threads and one differ at picture {k} of part {i}: {many[i].ElementAtOrDefault(k)} ({many[i].Count}) against {one[i].ElementAtOrDefault(k)} ({one[i].Count}).");
            }
        }
    }

    // The pictures of each part between flushes.
    private static List<List<string>> Decode(IVideoDecoderFactory factory, VideoCodec codec, List<Step> steps, bool drain, int threads, byte poison)
    {
        var guard = new FrameGuard(poison);
        List<List<string>> parts = [[]];
        List<(VideoFrame Frame, string Hash)> held = [];
        using MemoryStream bytes = new();
        FrameGuard.ForNewPools = guard;
        try
        {
            VideoDecoderOptions options = new() { MaxWidth = 4096, MaxHeight = 4096, MaxPixels = 1920 * 1088, MaxFrameMemory = 1 << 29, ThreadCount = threads };
            using IVideoDecoder decoder = factory.Create(new VideoCodecConfiguration(codec), options);

            string Hash(VideoFrame frame)
            {
                bytes.SetLength(0);
                ConformanceHarness.Write(frame, bytes);
                return Convert.ToHexString(MD5.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));
            }

            void Release(int keep)
            {
                while (held.Count > keep)
                {
                    (VideoFrame frame, string hash) = held[0];
                    held.RemoveAt(0);
                    using (frame)
                    {
                        Assert.True(Hash(frame) == hash, $"A picture changed after it was handed out ({threads} threads).");
                    }
                }
            }

            void Receive(bool hold)
            {
                while (true)
                {
                    try
                    {
                        if (!decoder.TryReceive(out VideoFrame? frame))
                        {
                            return;
                        }

                        string hash = Hash(frame);
                        parts[^1].Add($"{hash} {frame.Visible.Width}x{frame.Visible.Height} at {frame.Timestamp.Ticks} corrupt={frame.IsCorrupt}");
                        if (hold)
                        {
                            held.Add((frame, hash));
                            Release(3);
                        }
                        else
                        {
                            frame.Dispose();
                        }
                    }
                    catch (VideoException)
                    {
                        // With threads, a picture's errors arrive here.
                    }
                }
            }

            for (int i = 0; i < steps.Count; i++)
            {
                Step step = steps[i];
                if (step.Flush)
                {
                    decoder.Flush();
                    parts.Add([]);
                    continue;
                }

                if (step.SkipTo is { } time)
                {
                    decoder.SkipTo(TimeSpan.FromTicks(time));
                    continue;
                }

                try
                {
                    while (!decoder.TrySend(new VideoPacket(step.Data, TimeSpan.FromTicks(i), alphaData: step.Alpha)))
                    {
                        Receive(step.Hold);
                    }
                }
                catch (VideoException)
                {
                    // The packet is consumed and the decoder stays usable.
                }

                if (step.Receive)
                {
                    Receive(step.Hold);
                }
            }

            if (drain)
            {
                decoder.Drain();
                Receive(false);
            }

            Release(0);
        }
        finally
        {
            FrameGuard.ForNewPools = null;
            foreach ((VideoFrame frame, _) in held)
            {
                frame.Dispose();
            }
        }

        // After disposal, so that a worker still writing has stopped.
        Assert.Null(guard.Verify());
        return parts;
    }

    private static byte[] Mutate(byte[] data, TestPacket[] stream, Random random)
    {
        if (data.Length == 0)
        {
            return data;
        }

        byte[] copy = [.. data];
        switch (random.Next(9))
        {
            case 0: // Bit flips anywhere.
                for (int i = random.Next(1, 8); i > 0; i--)
                {
                    copy[random.Next(copy.Length)] ^= (byte)(1 << random.Next(8));
                }

                return copy;
            case 1: // Bit flips in the headers.
            case 2:
                for (int i = random.Next(1, 4); i > 0; i--)
                {
                    copy[random.Next(Math.Min(copy.Length, 24))] ^= (byte)(1 << random.Next(8));
                }

                return copy;
            case 3: // Truncation.
                return copy[..random.Next(copy.Length)];
            case 4: // Loss.
                return [];
            case 5: // Another packet's bytes, out of order.
                return stream[random.Next(stream.Length)].Data;
            case 6: // A splice, or one packet's head on another's body.
                byte[] other = stream[random.Next(stream.Length)].Data;
                int cut = random.Next(2) == 0 ? random.Next(copy.Length) : random.Next(Math.Min(32, copy.Length));
                return [.. copy[..cut], .. other[(random.Next(2) == 0 ? random.Next(other.Length + 1) : Math.Min(cut, other.Length))..]];
            case 7: // A run of junk, or of zeros or ones.
            {
                Span<byte> run = copy.AsSpan(random.Next(copy.Length));
                run = run[..random.Next(run.Length + 1)];
                if (random.Next(2) == 0)
                {
                    random.NextBytes(run);
                }
                else
                {
                    run.Fill(random.Next(2) == 0 ? (byte)0 : (byte)255);
                }

                return copy;
            }

            default: // Bit flips after every start code.
                for (int i = 3; i < copy.Length; i++)
                {
                    if (copy[i - 3] == 0 && copy[i - 2] == 0 && copy[i - 1] == 1)
                    {
                        copy[i + random.Next(Math.Min(6, copy.Length - i))] ^= (byte)(1 << random.Next(8));
                    }
                }

                return copy;
        }
    }
}
