using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using RecursiveAI.OneVideo;
using RecursiveAI.OneVideo.Android;
using RecursiveAI.OneVideo.Av1;
using RecursiveAI.OneVideo.Vp9;

namespace AndroidCodecSmoke;

// check <file.ivf>...: each file through the device's codec and through the managed decoder, frames compared, then a seek,
// a disposal mid-stream and damaged packets. kill <file.ivf>...: decodes slowly, so that the codec can be killed from outside
// meanwhile, and compares. time <file.ivf>...: how fast each decodes. Exits 1 on a difference.
internal static class Smoke
{
    public static int Main(string[] args)
    {
        if (args.Length < 2 || args[0] is not ("check" or "time" or "kill"))
        {
            Console.WriteLine("usage: AndroidCodecSmoke check|time|kill <file.ivf>...");
            return 2;
        }

        bool failed = false;
        TimeSpan frameTime = TimeSpan.FromMilliseconds(40);
        AndroidVideoDecoderFactory android = new(new Vp9DecoderFactory(), new Av1DecoderFactory()) { UseSoftwareCodecs = true, Log = Console.WriteLine };
        foreach (string path in args[1..])
        {
            byte[] file = File.ReadAllBytes(path);
            VideoCodec codec = file.AsSpan(8, 4).SequenceEqual("AV01"u8) ? VideoCodec.Av1 : VideoCodec.Vp9;
            List<byte[]> packets = [];
            for (int at = 32; at + 12 <= file.Length;)
            {
                int size = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(at));
                packets.Add(file.AsSpan(at + 12, size).ToArray());
                at += 12 + size;
            }

            VideoCodecConfiguration configuration = new(codec);
            IVideoDecoderFactory managed = codec == VideoCodec.Av1 ? new Av1DecoderFactory() : new Vp9DecoderFactory();
            string name = Path.GetFileName(path);
            if (args[0] == "kill")
            {
                List<string> whole = [];
                using (IVideoDecoder reference = managed.Create(configuration, VideoDecoderOptions.Default))
                {
                    Run(reference, packets, null, whole);
                }

                using AndroidVideoDecoder killed = (AndroidVideoDecoder)android.Create(configuration, VideoDecoderOptions.Default);
                Console.WriteLine($"{name} DECODING");
                List<string> given = [];
                Run(killed, packets, null, given, pause: 40);
                Report("killed", given, whole, killed);
                continue;
            }

            if (args[0] == "time")
            {
                foreach ((string label, IVideoDecoderFactory factory) in ((string, IVideoDecoderFactory)[])[("codec", android), ("managed", managed)])
                {
                    using IVideoDecoder timed = factory.Create(configuration, VideoDecoderOptions.Default);
                    using Process process = Process.GetCurrentProcess();
                    TimeSpan cpu = process.TotalProcessorTime;
                    Stopwatch clock = Stopwatch.StartNew();
                    int count = Run(timed, packets, null, null);
                    clock.Stop();
                    process.Refresh();
                    string copy = timed is AndroidVideoDecoder { CopiedFrames: > 0 } a
                        ? $", codec {a.CodecName}, copy {a.CopyTime.TotalMilliseconds / a.CopiedFrames:F3} ms/frame"
                        : timed is AndroidVideoDecoder b ? $", fallback: {b.FallbackReason}" : "";
                    Console.WriteLine($"{name} {label}: {count} frames, {count / clock.Elapsed.TotalSeconds:F0} fps, own CPU {(process.TotalProcessorTime - cpu).TotalMilliseconds / count:F1} ms/frame{copy}");
                }

                continue;
            }

            List<string> expected = [];
            using (IVideoDecoder reference = managed.Create(configuration, VideoDecoderOptions.Default))
            {
                Run(reference, packets, null, expected);
            }

            using (IVideoDecoder decoder = android.Create(configuration, VideoDecoderOptions.Default))
            {
                AndroidVideoDecoder d = (AndroidVideoDecoder)decoder;
                List<string> frames = [];
                Run(decoder, packets, null, frames);
                Report("whole", frames, expected, d);

                // A seek: flush, then ask for the frame two thirds in.
                int target = expected.Count * 2 / 3;
                decoder.Flush();
                frames.Clear();
                Run(decoder, packets, target * frameTime, frames);
                // Earlier frames may be given too; a decoder is free not to leave them out.
                frames.RemoveAll(line => double.Parse(line[..line.IndexOf(' ')], CultureInfo.InvariantCulture) < (target * frameTime).TotalMilliseconds);
                Report($"seek to {target}", frames, [.. expected.Skip(target)], d);

                // A seek in mid-stream, with pictures still inside.
                decoder.Flush();
                for (int i = 0; i < packets.Count / 2; i++)
                {
                    while (!decoder.TrySend(new VideoPacket(packets[i], i * frameTime, frameTime)) && decoder.TryReceive(out VideoFrame? f))
                    {
                        f.Dispose();
                    }
                }

                decoder.Flush();
                frames.Clear();
                Run(decoder, packets, null, frames);
                Report("after a flush", frames, expected, d);
            }

            // Disposal from another thread while decoding.
            for (int delay = 1; delay <= 64; delay *= 4)
            {
                IVideoDecoder doomed = android.Create(configuration, VideoDecoderOptions.Default);
                Task running = Task.Run(() =>
                {
                    try
                    {
                        Run(doomed, packets, null, null);
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                });
                Thread.Sleep(delay);
                doomed.Dispose();
                if (!running.Wait(TimeSpan.FromSeconds(20)))
                {
                    Console.WriteLine($"{name} FAIL: disposal after {delay} ms left decoding waiting");
                    failed = true;
                }
            }

            // Damaged packets: errors are expected, a hang or a crash is not.
            Random random = new(1);
            for (int round = 0; round < 6; round++)
            {
                using IVideoDecoder decoder = android.Create(configuration, VideoDecoderOptions.Default);
                List<byte[]> damaged = [.. packets.Select((p, i) => i % 7 != 3 && !(round == 0 && i == 0) ? p : Damage(p, round, random))];
                Stopwatch clock = Stopwatch.StartNew();
                int count = 0, errors = 0;
                string end = "";
                try
                {
                    count = Run(decoder, damaged, null, null, () => errors++);
                }
                catch (VideoException e)
                {
                    end = $", ended with {e.GetType().Name}: {e.Message}";
                }

                Console.WriteLine($"{name} damaged {round}: {count} frames, {errors} data errors, {clock.Elapsed.TotalSeconds:F1} s, {((AndroidVideoDecoder)decoder).FallbackReason ?? "codec kept"}{end}");
            }
        }

        Console.WriteLine(failed ? "FAIL" : "PASS");
        return failed ? 1 : 0;

        void Report(string what, List<string> got, List<string> wanted, AndroidVideoDecoder decoder)
        {
            int same = got.Zip(wanted).TakeWhile(pair => pair.First == pair.Second).Count();
            bool ok = same == wanted.Count && got.Count == wanted.Count;
            failed |= !ok;
            string detail = ok ? "" : $"; first difference at {same}: '{(same < got.Count ? got[same] : "-")}' wanted '{(same < wanted.Count ? wanted[same] : "-")}'";
            Console.WriteLine($"{(ok ? "ok" : "FAIL")} {what}: {got.Count}/{wanted.Count} frames, {decoder.CodecName ?? "managed: " + decoder.FallbackReason}{detail}");
        }

        static byte[] Damage(byte[] packet, int round, Random random)
        {
            byte[] data = round % 3 == 2 ? packet[..Math.Max(1, packet.Length / 2)] : [.. packet];
            for (int i = 0; i < 1 + round * 4; i++)
            {
                data[random.Next(data.Length)] ^= (byte)random.Next(1, 256);
            }

            return data;
        }

        int Run(IVideoDecoder decoder, List<byte[]> packets, TimeSpan? skipTo, List<string>? frames, Action? dataError = null, int pause = 0)
        {
            int count = 0;
            if (skipTo is { } time)
            {
                decoder.SkipTo(time);
            }

            for (int i = 0; i < packets.Count; i++)
            {
                try
                {
                    while (!decoder.TrySend(new VideoPacket(packets[i], i * frameTime, frameTime)))
                    {
                        if (!Receive() && !decoder.IsCatchingUp)
                        {
                            throw new InvalidOperationException("full, and no frame");
                        }
                    }

                    Receive();
                    Thread.Sleep(pause);
                }
                catch (VideoDataException) when (dataError is not null)
                {
                    dataError();
                }
            }

            decoder.Drain();
            while (true)
            {
                try
                {
                    if (!Receive() && !decoder.IsCatchingUp)
                    {
                        return count;
                    }
                }
                catch (VideoDataException) when (dataError is not null)
                {
                    dataError();
                }
            }

            bool Receive()
            {
                if (!decoder.TryReceive(out VideoFrame? frame))
                {
                    return false;
                }

                using (frame)
                {
                    count++;
                    if (frames is not null)
                    {
                        ulong hash = 14695981039346656037;
                        for (VideoPlane plane = VideoPlane.Y; plane <= VideoPlane.V; plane++)
                        {
                            for (int row = 0; frame.Format.HasPlane(plane) && row < frame.GetVisible(plane).Height; row++)
                            {
                                foreach (byte b in frame.GetVisibleRow(plane, row))
                                {
                                    hash = (hash ^ b) * 1099511628211;
                                }
                            }
                        }

                        frames.Add($"{frame.Timestamp.TotalMilliseconds} {frame.Visible.Width}x{frame.Visible.Height} {frame.Format.BitDepth} {frame.Color.Matrix} {hash:x16}");
                    }
                }

                return true;
            }
        }
    }
}
