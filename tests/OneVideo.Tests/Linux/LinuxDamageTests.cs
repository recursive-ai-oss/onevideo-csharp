using RecursiveAI.OneVideo.Linux;

namespace RecursiveAI.OneVideo.Tests.Linux;

/// <summary>
/// Damaged and cut streams against the real driver. A fault inside the driver ends the process, so damage-run.py runs this in
/// child processes and counts what becomes of them. Run it only on a machine that may lose its graphics driver.
/// </summary>
public class LinuxDamageTests
{
    private static readonly string[] Kinds =
        ["bits", "bytes", "header", "parameters", "truncate", "drop", "repeat", "swap", "middle", "splice", "record", "mixed"];

    [Fact]
    public void DamagedStreamsEndInAFrameOrATypedError()
    {
        // "name;first seed;count;log file"
        string? order = Environment.GetEnvironmentVariable("ONEVIDEO_H264_DAMAGE");
        Assert.SkipWhen(string.IsNullOrEmpty(order), "ONEVIDEO_H264_DAMAGE is not set; see Linux/damage-run.py.");
        string[] parts = order!.Split(';');
        LinuxVideoDecoderFactory factory = LinuxNvdecTests.Factory();
        (VideoCodecConfiguration configuration, List<(byte[] Data, bool Key)> packets) = LinuxNvdecTests.Read(parts[0]);
        (_, List<(byte[] Data, bool Key)> other) = LinuxNvdecTests.Read("high720");
        int first = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
        int count = int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture);
        for (int seed = first; seed < first + count; seed++)
        {
            string kind = Kinds[seed % Kinds.Length];
            File.AppendAllText(parts[3], $"start {parts[0]} {seed} {kind}\n");
            string outcome = Run(factory, configuration, packets, other, kind, new Random(seed));
            File.AppendAllText(parts[3], $"end {parts[0]} {seed} {kind} {outcome}\n");
            Assert.False(factory.IsStuck, "the driver stopped answering");
        }
    }

    private static string Run(
        LinuxVideoDecoderFactory factory, VideoCodecConfiguration configuration, List<(byte[] Data, bool Key)> packets,
        List<(byte[] Data, bool Key)> other, string kind, Random random)
    {
        List<(byte[] Data, bool Key)> damaged = [.. packets.Take(120).Select(p => (p.Data.ToArray(), p.Key))];
        if (kind == "record")
        {
            byte[] record = configuration.Data.ToArray();
            Flip(record, random, 1 + random.Next(4), 1, record.Length);
            configuration = configuration with { Data = record };
        }

        if (kind == "parameters")
        {
            // An MP4 holds its parameter sets in the record: put them before each keyframe, where they can be damaged.
            byte[] sets = Sets(configuration.Data.Span);
            damaged = [.. damaged.Select(p => (p.Key ? [.. sets, .. p.Data] : p.Data, p.Key))];
        }

        Damage(damaged, other, kind == "mixed" ? Kinds[random.Next(Kinds.Length - 1)] : kind, random);
        if (kind == "mixed")
        {
            Damage(damaged, other, Kinds[random.Next(8)], random);
        }

        var errors = new SortedDictionary<string, int>();
        int frames = 0;
        int corrupt = 0;
        void Count(Exception e) => errors[e.GetType().Name] = errors.GetValueOrDefault(e.GetType().Name) + 1;
        IVideoDecoder decoder;
        try
        {
            decoder = factory.Create(configuration, VideoDecoderOptions.Default);
        }
        catch (VideoException e)
        {
            return "create:" + e.GetType().Name;
        }

        using (decoder)
        {
            void Receive()
            {
                while (true)
                {
                    try
                    {
                        if (decoder.TryReceive(out VideoFrame? frame))
                        {
                            frames++;
                            corrupt += frame.IsCorrupt ? 1 : 0;
                            frame.Dispose();
                        }
                        else if (!decoder.IsCatchingUp)
                        {
                            return;
                        }
                    }
                    catch (VideoException e)
                    {
                        Count(e);
                    }
                }
            }

            for (int i = 0; i < damaged.Count; i++)
            {
                try
                {
                    int tries = 0;
                    while (!decoder.TrySend(new VideoPacket(damaged[i].Data, TimeSpan.FromMilliseconds(33 * i), default, damaged[i].Key)))
                    {
                        Receive();
                        Assert.True(++tries < 10_000, "the decoder takes nothing");
                    }
                }
                catch (VideoException e)
                {
                    Count(e);
                }

                Receive();
            }

            try
            {
                decoder.Drain();
            }
            catch (VideoException e)
            {
                Count(e);
            }

            Receive();
        }

        return $"frames={frames} corrupt={corrupt} {string.Join(' ', errors.Select(e => $"{e.Key}={e.Value}"))}";
    }

    private static void Damage(List<(byte[] Data, bool Key)> packets, List<(byte[] Data, bool Key)> other, string kind, Random random)
    {
        if (packets.Count < 3)
        {
            return;
        }

        int Any() => random.Next(packets.Count);
        for (int n = 1 + random.Next(12); n > 0; n--)
        {
            int i = Any();
            byte[] data = packets[i].Data;
            switch (kind)
            {
                case "bits":
                    Flip(data, random, 1 + random.Next(8), 4, data.Length);
                    break;
                case "bytes" when data.Length > 8:
                    int at = random.Next(4, data.Length);
                    random.NextBytes(data.AsSpan(at, random.Next(1, Math.Min(400, data.Length - at) + 1)));
                    break;
                case "header": // the first bytes of a unit: its type and the slice header
                    Flip(data, random, 1 + random.Next(3), 4, Math.Min(data.Length, 12));
                    break;
                case "parameters":
                    foreach ((int from, int length) in Units(data))
                    {
                        if ((data[from] & 31) is 7 or 8)
                        {
                            Flip(data, random, 1 + random.Next(4), from + 1, from + length);
                        }
                    }
                    break;
                case "truncate" when data.Length > 8:
                    packets[i] = (data[..random.Next(5, data.Length)], packets[i].Key);
                    break;
                case "drop" when packets.Count > 3:
                    packets.RemoveAt(i);
                    break;
                case "repeat":
                    packets.Insert(Any(), packets[i]);
                    break;
                case "swap":
                    int j = Any();
                    (packets[i], packets[j]) = (packets[j], packets[i]);
                    break;
                case "middle": // starts after the keyframe, called one
                    packets.RemoveRange(0, random.Next(1, Math.Min(30, packets.Count - 2)));
                    packets[0] = (packets[0].Data, true);
                    return;
                case "splice":
                    packets.Insert(i, other[random.Next(Math.Min(other.Count, 30))]);
                    break;
            }
        }
    }

    // The parameter sets of an avcC record, each behind a four-byte length.
    private static byte[] Sets(ReadOnlySpan<byte> record)
    {
        var sets = new List<byte>();
        int at = 5;
        for (int list = 0; list < 2 && at < record.Length; list++)
        {
            for (int n = record[at++] & (list == 0 ? 31 : 255); n > 0; n--)
            {
                int size = (record[at] << 8) | record[at + 1];
                sets.AddRange([0, 0, (byte)(size >> 8), (byte)size, .. record.Slice(at + 2, size)]);
                at += 2 + size;
            }
        }

        return [.. sets];
    }

    // The NAL units of a packet with four-byte lengths.
    private static IEnumerable<(int From, int Length)> Units(byte[] data)
    {
        for (int at = 0; at + 4 < data.Length;)
        {
            int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at));
            if (length <= 0 || length > data.Length - at - 4)
            {
                yield break;
            }

            yield return (at + 4, length);
            at += 4 + length;
        }
    }

    private static void Flip(byte[] data, Random random, int times, int from, int to)
    {
        for (int i = 0; i < times && to > from; i++)
        {
            data[random.Next(from, to)] ^= (byte)(1 << random.Next(8));
        }
    }
}
