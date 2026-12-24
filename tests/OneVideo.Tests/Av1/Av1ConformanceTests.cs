using System.Security.Cryptography;
using RecursiveAI.OneVideo.Av1;
using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests.Av1;

/// <summary>
/// The AOMedia vectors and the Argon streams, when the corpus is there. <c>ONEVIDEO_AV1_SWEEP</c> runs whole sets: a
/// directory of the corpus, <c>av1</c> or <c>argon/profile0_core</c> and the like, optionally followed by <c>:i/n</c> to
/// take the i-th of n parts.
/// </summary>
public sealed class Av1ConformanceTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("av1-1-b8-01-size-66x66.ivf")]
    [InlineData("av1-1-b8-02-allintra.ivf")]
    [InlineData("av1-1-b8-03-sizeup.mkv")]
    [InlineData("av1-1-b8-05-mv.ivf")]
    [InlineData("av1-1-b8-06-mfmv.ivf")]
    [InlineData("av1-1-b8-22-svc-L2T2.ivf")]
    [InlineData("av1-1-b8-23-film_grain-50.ivf")]
    [InlineData("av1-1-b8-24-monochrome.ivf")]
    [InlineData("av1-1-b10-23-film_grain-50.ivf")]
    public void MatchesTheVector(string name) => Assert.Null(Check(Corpus.Require($"av1/{name}")));

    // A very large frame whose global motion vectors reach past the range of a coded vector.
    [Fact]
    public void AVectorPredictedFromBeyondTheCodedRangeMatches() =>
        Assert.Null(Check(Corpus.Require("argon/profile2_core/streams/test15825.obu")));

    [Fact]
    public void Sweep()
    {
        string? sweep = Environment.GetEnvironmentVariable("ONEVIDEO_AV1_SWEEP");
        string? root = Environment.GetEnvironmentVariable("ONEVIDEO_CORPUS");
        Assert.SkipWhen(string.IsNullOrEmpty(sweep) || string.IsNullOrEmpty(root), "ONEVIDEO_AV1_SWEEP is not set.");
        string[] parts = sweep!.Split(':');
        string directory = Path.Combine(root!, parts[0]);
        bool argon = parts[0].StartsWith("argon", StringComparison.Ordinal);
        string[] files = [.. Directory.GetFiles(argon ? Path.Combine(directory, "streams") : directory)
            .Where(f => Path.GetExtension(f) is ".ivf" or ".mkv" or ".obu")
            .Order(StringComparer.Ordinal)];
        if (parts.Length > 1)
        {
            string[] chunk = parts[1].Split('/');
            int index = int.Parse(chunk[0], System.Globalization.CultureInfo.InvariantCulture);
            int count = int.Parse(chunk[1], System.Globalization.CultureInfo.InvariantCulture);
            files = [.. files.Where((_, i) => i % count == index)];
        }

        int passed = 0;
        List<string> failures = [];
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        bool damaged = parts[0].EndsWith("_error", StringComparison.Ordinal);
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, file =>
        {
            // The error streams have no checksum: they must only end, in frames or a VideoException.
            string? failure = Check(file);
            failure = damaged && failure == "no checksum" ? null : failure;
            string line = $"{(failure is null ? "OK  " : "FAIL")} {Path.GetFileName(file)} {failure}";

            // The console shows progress even if the run is cut short.
            Console.Error.WriteLine($"{line} [{watch.Elapsed.TotalSeconds:F0}s]");
            lock (failures)
            {
                if (failure is null)
                {
                    passed++;
                }
                else
                {
                    failures.Add(line);
                }
            }
        });

        output.WriteLine($"{passed} of {files.Length} streams match.");
        Assert.True(failures.Count == 0, $"{passed} of {files.Length} match.\n{string.Join('\n', failures)}");
    }

    // ONEVIDEO_THREADS sets the decoders' thread count; unset, it is the processor count.
    private static int Threads => int.TryParse(Environment.GetEnvironmentVariable("ONEVIDEO_THREADS"), out int threads) ? threads : 0;

    // Null when the decoder's output matches the published checksums, otherwise what differs.
    private static string? Check(string path)
    {
        bool argon = path.EndsWith(".obu", StringComparison.Ordinal);
        string checksumPath = argon
            ? Path.Combine(Path.GetDirectoryName(path)!, "..", "md5_ref", Path.GetFileNameWithoutExtension(path) + ".md5")
            : path + ".md5";
        bool checksummed = File.Exists(checksumPath);
        string[] expected = checksummed ? ConformanceHarness.ParseChecksums(File.ReadAllText(checksumPath)) : [];
        int frames = 0;
        string? mismatch = null;
        try
        {
            using IVideoDecoder decoder = new Av1DecoderFactory().Create(
                new VideoCodecConfiguration(VideoCodec.Av1), VideoDecoderOptions.Default with { MaxWidth = 65536, MaxHeight = 65536, MaxPixels = 1L << 27, MaxFrameMemory = 1L << 32, ThreadCount = Threads });
            ((Av1FrameDecoder)decoder).OutputAllLayers = argon;
            using IncrementalHash whole = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            using MemoryStream bytes = new();
            void Receive()
            {
                while (decoder.TryReceive(out VideoFrame? frame))
                {
                    using (frame)
                    {
                        bytes.SetLength(0);
                        if (argon && frame.Format.Subsampling == ChromaSubsampling.Monochrome)
                        {
                            // Argon checksums cover luma only for monochrome.
                            for (int y = 0; y < frame.Visible.Height; y++)
                            {
                                bytes.Write(frame.GetVisibleRow(VideoPlane.Y, y));
                            }
                        }
                        else
                        {
                            ConformanceHarness.Write(frame, bytes);
                        }

                        ReadOnlySpan<byte> data = bytes.GetBuffer().AsSpan(0, (int)bytes.Length);
                        if (argon)
                        {
                            whole.AppendData(data);
                        }
                        else if (mismatch is null && frames < expected.Length
                            && !Convert.ToHexStringLower(MD5.HashData(data)).Equals(expected[frames], StringComparison.OrdinalIgnoreCase))
                        {
                            mismatch = $"first mismatch at frame {frames} ({frame.Visible.Width}x{frame.Visible.Height})";
                        }

                        frames++;
                    }
                }
            }

            foreach (TestPacket packet in Packets(path))
            {
                try
                {
                    while (!decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)))
                    {
                        Receive();
                    }

                    // With threads a frame's error comes from here.
                    Receive();
                }
                catch (VideoException) when (!checksummed)
                {
                }
            }

            decoder.Drain();
            Receive();
            if (!checksummed)
            {
                return "no checksum";
            }

            if (argon)
            {
                string actual = Convert.ToHexStringLower(whole.GetHashAndReset());
                return actual.Equals(expected[0], StringComparison.OrdinalIgnoreCase) ? null : $"checksum of {frames} frames differs";
            }

            return mismatch ?? (frames == expected.Length ? null : $"{frames} frames, expected {expected.Length}");
        }
        catch (VideoException exception)
        {
            if (!checksummed)
            {
                return "no checksum";
            }

            return $"after {frames} frames{(mismatch is null ? "" : $" ({mismatch})")}: {exception.GetType().Name}: {exception.Message}";
        }
    }

    internal static IEnumerable<TestPacket> Packets(string path)
    {
        if (path.EndsWith(".ivf", StringComparison.Ordinal))
        {
            return PacketReaders.Ivf(File.ReadAllBytes(path));
        }

        if (path.EndsWith(".mkv", StringComparison.Ordinal))
        {
            return PacketReaders.WebM(path);
        }

        bool lowOverhead = path.Contains("not_annexb", StringComparison.Ordinal);
        return lowOverhead ? PacketReaders.Obu(File.ReadAllBytes(path)) : AnnexB(File.ReadAllBytes(path));
    }

    // AV1 Annex B: temporal units, frame units and OBUs each behind their length. Every OBU is rewritten with a size field.
    private static IEnumerable<TestPacket> AnnexB(byte[] stream)
    {
        int position = 0;
        while (position < stream.Length)
        {
            int unitLength = Leb128(stream, ref position);
            int unitEnd = Math.Min(stream.Length, position + unitLength);
            List<byte> packet = [];
            while (position < unitEnd)
            {
                int frameLength = Leb128(stream, ref position);
                int frameEnd = Math.Min(unitEnd, position + frameLength);
                while (position < frameEnd)
                {
                    int length = Math.Min(Leb128(stream, ref position), frameEnd - position);
                    Rewrite(stream.AsSpan(position, length), packet);
                    position += length;
                }
            }

            yield return new TestPacket([.. packet], default);
        }
    }

    private static void Rewrite(ReadOnlySpan<byte> obu, List<byte> packet)
    {
        if (obu.IsEmpty)
        {
            return;
        }

        int header = (obu[0] & 4) != 0 ? 2 : 1;
        if ((obu[0] & 2) != 0 || obu.Length < header)
        {
            packet.AddRange(obu);
            return;
        }

        packet.Add((byte)(obu[0] | 2));
        if (header == 2)
        {
            packet.Add(obu[1]);
        }

        int size = obu.Length - header;
        do
        {
            packet.Add((byte)((size & 0x7F) | (size > 0x7F ? 0x80 : 0)));
            size >>= 7;
        }
        while (size > 0);

        packet.AddRange(obu[header..]);
    }

    private static int Leb128(byte[] data, ref int position)
    {
        long value = 0;
        for (int i = 0; i < 8 && position < data.Length; i++)
        {
            byte b = data[position++];
            value |= (long)(b & 0x7F) << (7 * i);
            if ((b & 0x80) == 0)
            {
                break;
            }
        }

        return (int)Math.Min(value, int.MaxValue);
    }
}
