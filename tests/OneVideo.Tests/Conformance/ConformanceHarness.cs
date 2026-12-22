using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace RecursiveAI.OneVideo.Tests.Conformance;

/// <summary>The first difference found. <see cref="Frame"/> counts output frames from 0; it is -1 for a whole-output checksum.</summary>
internal sealed record Mismatch(int Frame, VideoPlane? Plane, string Detail)
{
    public override string ToString() => $"frame {Frame}{(Plane is { } p ? $", plane {p}" : "")}: {Detail}";
}

/// <summary>
/// Decodes a stream through <see cref="IVideoDecoder"/> and compares the output with published checksums or raw frames. Output
/// is the visible area of each frame as planar Y, U, V: one byte per sample at 8 bits (I420 for 4:2:0), two, little endian,
/// above. Monochrome frames get neutral chroma planes of 4:2:0 size, as raw I420 output has them. Alpha is not included.
/// </summary>
internal static class ConformanceHarness
{
    /// <summary>The checksums in a published list: the first word of each line that is not blank.</summary>
    public static string[] ParseChecksums(string text) =>
        [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => line.Split(' ', '\t')[0])];

    public static Mismatch? CompareFrameMd5(IEnumerable<TestPacket> packets, IVideoDecoder decoder, IReadOnlyList<string> expected)
    {
        Mismatch? mismatch = null;
        using MemoryStream bytes = new();
        int frames = Decode(packets, decoder, (frame, index) =>
        {
            bytes.SetLength(0);
            Write(frame, bytes);
            string actual = Convert.ToHexStringLower(MD5.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));
            if (index < expected.Count && !actual.Equals(expected[index], StringComparison.OrdinalIgnoreCase))
            {
                mismatch ??= new Mismatch(index, null, $"MD5 {actual}, expected {expected[index]}");
            }

            return mismatch is null;
        });

        return mismatch ?? CountMismatch(frames, expected.Count);
    }

    public static Mismatch? CompareStreamMd5(IEnumerable<TestPacket> packets, IVideoDecoder decoder, string expected)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using MemoryStream bytes = new();
        int frames = Decode(packets, decoder, (frame, _) =>
        {
            bytes.SetLength(0);
            Write(frame, bytes);
            hash.AppendData(bytes.GetBuffer(), 0, (int)bytes.Length);
            return true;
        });

        string actual = Convert.ToHexStringLower(hash.GetHashAndReset());
        return actual.Equals(expected, StringComparison.OrdinalIgnoreCase)
            ? null
            : new Mismatch(-1, null, $"MD5 of {frames} frames is {actual}, expected {expected}");
    }

    /// <summary>Compares with a raw file of frames in the output layout, naming the first differing frame, plane and sample.</summary>
    public static Mismatch? CompareYuv(IEnumerable<TestPacket> packets, IVideoDecoder decoder, Stream expected)
    {
        Mismatch? mismatch = null;
        using MemoryStream bytes = new();
        int frames = Decode(packets, decoder, (frame, index) =>
        {
            foreach (VideoPlane plane in (ReadOnlySpan<VideoPlane>)[VideoPlane.Y, VideoPlane.U, VideoPlane.V])
            {
                bytes.SetLength(0);
                int width = WritePlane(frame, plane, bytes);
                byte[] reference = new byte[bytes.Length];
                int read = expected.ReadAtLeast(reference, reference.Length, throwOnEndOfStream: false);
                if (read < reference.Length)
                {
                    mismatch = new Mismatch(index, plane, "the reference ends here");
                    return false;
                }

                int at = bytes.GetBuffer().AsSpan(0, reference.Length).CommonPrefixLength(reference);
                if (at < reference.Length)
                {
                    int sample = at / frame.Format.BytesPerSample;
                    mismatch = new Mismatch(index, plane, $"first differs at ({sample % width}, {sample / width})");
                    return false;
                }
            }

            return true;
        });

        return mismatch ?? (expected.ReadByte() < 0 ? null : new Mismatch(frames, null, "the reference has more data"));
    }

    /// <summary>Appends a frame in the output layout.</summary>
    public static void Write(VideoFrame frame, Stream output)
    {
        WritePlane(frame, VideoPlane.Y, output);
        WritePlane(frame, VideoPlane.U, output);
        WritePlane(frame, VideoPlane.V, output);
    }

    // Returns the plane's width in samples.
    private static int WritePlane(VideoFrame frame, VideoPlane plane, Stream output)
    {
        VideoFrameFormat format = frame.Format;
        if (plane != VideoPlane.Y && format.Subsampling == ChromaSubsampling.Monochrome)
        {
            int width = (frame.Visible.Width + 1) / 2;
            ushort[] row = new ushort[width];
            row.AsSpan().Fill((ushort)(1 << (format.BitDepth - 1)));
            for (int y = 0; y < (frame.Visible.Height + 1) / 2; y++)
            {
                if (format.BytesPerSample == 1)
                {
                    output.Write([.. row.Select(v => (byte)v)]);
                }
                else
                {
                    WriteLittleEndian(MemoryMarshal.AsBytes<ushort>(row), output);
                }
            }

            return width;
        }

        VideoRect area = frame.GetVisible(plane);
        for (int y = 0; y < area.Height; y++)
        {
            if (format.BytesPerSample == 1)
            {
                output.Write(frame.GetVisibleRow(plane, y));
            }
            else
            {
                WriteLittleEndian(frame.GetVisibleRow(plane, y), output);
            }
        }

        return area.Width;
    }

    private static void WriteLittleEndian(ReadOnlySpan<byte> samples, Stream output)
    {
        // Every platform the library targets is little endian.
        if (!BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException("Big endian.");
        }

        output.Write(samples);
    }

    private static Mismatch? CountMismatch(int actual, int expected) =>
        actual == expected ? null : new Mismatch(Math.Min(actual, expected), null, $"{actual} frames decoded, expected {expected}");

    // Returns the number of frames the visitor saw; it stops the decode by returning false.
    private static int Decode(IEnumerable<TestPacket> packets, IVideoDecoder decoder, Func<VideoFrame, int, bool> visit)
    {
        int count = 0;
        bool Receive()
        {
            if (!decoder.TryReceive(out VideoFrame? frame))
            {
                return false;
            }

            using (frame)
            {
                return visit(frame, count++);
            }
        }

        foreach (TestPacket packet in packets)
        {
            VideoPacket view = new(packet.Data, packet.Timestamp, isKeyframe: packet.IsKeyframe, alphaData: packet.Alpha);
            while (!decoder.TrySend(view))
            {
                int before = count;
                if (!Receive())
                {
                    // Either the visitor stopped, or the decoder broke its contract.
                    if (count == before)
                    {
                        throw new InvalidOperationException("TrySend returned false but no frame was ready.");
                    }

                    return count;
                }
            }

            int seen = count;
            while (Receive())
            {
                seen = count;
            }

            if (count > seen)
            {
                return count;
            }
        }

        decoder.Drain();
        while (Receive())
        {
        }

        return count;
    }
}
