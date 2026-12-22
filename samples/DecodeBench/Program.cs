using System.Diagnostics;
using RecursiveAI.OneVideo;
using RecursiveAI.OneVideo.Av1;
using RecursiveAI.OneVideo.Tests.Conformance;
using RecursiveAI.OneVideo.Vp9;

// Decoding speed of a WebM or IVF file of VP9 or AV1, without container reading:
//   DecodeBench <file> [--threads 1,4,8] [--frames N] [--repeat N]
//   DecodeBench --check <file>... [--threads 1,8]
// The packets are read into memory first; the best of the repeats is reported. --check compares every frame with <file>.md5.
List<string> paths = [];
int[] threadCounts = [1];
int limit = int.MaxValue;
int repeats = 1;
bool check = false;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--check":
            check = true;
            break;
        case "--threads":
            threadCounts = [.. args[++i].Split(',').Select(int.Parse)];
            break;
        case "--frames":
            limit = int.Parse(args[++i]);
            break;
        case "--repeat":
            repeats = int.Parse(args[++i]);
            break;
        default:
            paths.Add(args[i]);
            break;
    }
}

if (paths.Count == 0)
{
    Console.Error.WriteLine("usage: DecodeBench [--check] <file>... [--threads 1,4,8] [--frames N] [--repeat N]");
    return 1;
}

int failures = 0;
foreach (string path in paths)
{
    byte[] head = new byte[12];
    using (FileStream file = File.OpenRead(path))
    {
        file.ReadExactly(head);
    }

    List<TestPacket> packets = [.. (head.AsSpan(0, 4).SequenceEqual("DKIF"u8) ? PacketReaders.Ivf(File.ReadAllBytes(path)) : PacketReaders.WebM(path)).Take(limit)];

    // IVF names its codec; the WebM files measured here are VP9.
    bool av1 = head.AsSpan(8, 4).SequenceEqual("AV01"u8);
    IVideoDecoderFactory factory = av1 ? new Av1DecoderFactory() : new Vp9DecoderFactory();
    VideoCodec codec = av1 ? VideoCodec.Av1 : VideoCodec.Vp9;
    foreach (int threads in threadCounts)
    {
        if (check)
        {
            using IVideoDecoder decoder = factory.Create(
                new VideoCodecConfiguration(codec),
                new VideoDecoderOptions { ThreadCount = threads, MaxWidth = 32768 });
            Mismatch? mismatch = ConformanceHarness.CompareFrameMd5(packets, decoder, ConformanceHarness.ParseChecksums(File.ReadAllText(path + ".md5")));
            if (mismatch is not null)
            {
                failures++;
                Console.WriteLine($"FAIL {Path.GetFileName(path)} threads={threads}: {mismatch}");
            }
        }
        else
        {
            Measure(path, factory, codec, packets, threads);
        }
    }
}

if (check)
{
    Console.WriteLine($"checked {paths.Count} files at {threadCounts.Length} thread counts, {failures} failures");
}

return failures == 0 ? 0 : 1;

void Measure(string path, IVideoDecoderFactory factory, VideoCodec codec, List<TestPacket> packets, int threads)
{
    double best = 0;
    double cpu = 0;
    long allocated = 0;
    int frames = 0;
    int count = 0;
    VideoRect size = default;
    for (int repeat = 0; repeat < repeats; repeat++)
    {
        using IVideoDecoder decoder = factory.Create(
            new VideoCodecConfiguration(codec),
            new VideoDecoderOptions { ThreadCount = threads });
        frames = 0;
        TimeSpan cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
        Stopwatch watch = Stopwatch.StartNew();

        void Take()
        {
            while (decoder.TryReceive(out VideoFrame? frame))
            {
                size = frame.Visible;
                frame.Dispose();
                frames++;
            }
        }

        foreach (TestPacket packet in packets)
        {
            while (!decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)))
            {
                Take();
            }

            Take();
        }

        decoder.Drain();
        Take();
        watch.Stop();
        int decoded = frames;
        double fps = decoded / watch.Elapsed.TotalSeconds;
        if (fps > best)
        {
            best = fps;
            count = decoded;
            cpu = (Process.GetCurrentProcess().TotalProcessorTime - cpuBefore).TotalSeconds / watch.Elapsed.TotalSeconds;
            allocated = Replay(decoder, packets, Take) / Math.Max(1, packets.Count);
        }
    }

    Console.WriteLine($"{Path.GetFileName(path)} {size.Width}x{size.Height} threads={threads} frames={count} fps={best:F1} cores={cpu:F1} alloc/frame(replay)={allocated}");
}

// What a second pass through the stream allocates, when every buffer has reached its size.
long Replay(IVideoDecoder decoder, List<TestPacket> packets, Action take)
{
    long allocated = 0;
    for (int pass = 0; pass < 3; pass++)
    {
        decoder.Flush();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        foreach (TestPacket packet in packets)
        {
            while (!decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)))
            {
                take();
            }

            take();
        }

        decoder.Drain();
        take();
        allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
    }

    return allocated;
}
