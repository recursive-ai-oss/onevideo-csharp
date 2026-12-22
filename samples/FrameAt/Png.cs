using System.Buffers.Binary;
using System.IO.Compression;
using RecursiveAI.OneVideo;

/// <summary>An 8-bit RGBA PNG of a frame.</summary>
internal static class Png
{
    public static void Write(Stream output, VideoFrame frame, int rotation)
    {
        int width = frame.Visible.Width;
        int height = frame.Visible.Height;
        byte[] pixels = new byte[width * height * 4];
        new VideoColorConverter().Convert(frame, pixels, width * 4);

        bool turned = rotation is 90 or 270;
        (int outWidth, int outHeight) = turned ? (height, width) : (width, height);

        // Each row starts with its filter type, 0 (none).
        byte[] rows = new byte[outHeight * (1 + (outWidth * 4))];
        for (int y = 0; y < outHeight; y++)
        {
            for (int x = 0; x < outWidth; x++)
            {
                (int sx, int sy) = rotation switch
                {
                    90 => (y, height - 1 - x),
                    180 => (width - 1 - x, height - 1 - y),
                    270 => (width - 1 - y, x),
                    _ => (x, y),
                };
                pixels.AsSpan(((sy * width) + sx) * 4, 4).CopyTo(rows.AsSpan((y * (1 + (outWidth * 4))) + 1 + (x * 4)));
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(rows);
        }

        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, outWidth);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], outHeight);
        header[8] = 8; // bit depth
        header[9] = 6; // truecolour with alpha
        header[10..].Clear();

        output.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        Chunk(output, "IHDR"u8, header);
        Chunk(output, "IDAT"u8, compressed.ToArray());
        Chunk(output, "IEND"u8, []);
    }

    private static void Chunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        output.Write(word);
        output.Write(type);
        output.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(word, ~Crc(Crc(uint.MaxValue, type), data));
        output.Write(word);
    }

    // CRC-32 of the PNG specification, section 5.5.
    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1)));
            }
        }

        return crc;
    }
}
