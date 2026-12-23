using System.Buffers.Binary;
using System.Text;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>Rewrites boxes of an MP4 file whose movie box comes last, so that nothing it points at moves.</summary>
internal static class Mp4Bytes
{
    public static byte[] Box(string type, params byte[][] parts)
    {
        byte[] box = [.. Int(8 + parts.Sum(p => p.Length)), .. Encoding.Latin1.GetBytes(type), .. parts.SelectMany(p => p)];
        return box;
    }

    public static byte[] Int(long value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, (int)value);
        return bytes;
    }

    public static List<(string Type, byte[] Body)> Children(ReadOnlySpan<byte> body)
    {
        var boxes = new List<(string, byte[])>();
        while (body.Length >= 8)
        {
            int size = BinaryPrimitives.ReadInt32BigEndian(body);
            boxes.Add((Encoding.Latin1.GetString(body[4..8]), body[8..size].ToArray()));
            body = body[size..];
        }

        return boxes;
    }

    /// <summary>
    /// Gives each track an edit list and states the presented length. An edit is its length in milliseconds and where it
    /// starts in the media, in the track's own ticks; -1 for an empty one. No edits takes a track's list away.
    /// </summary>
    public static byte[] Edit(byte[] file, params (int Length, int Media)[][] tracks)
    {
        var top = Children(file);
        Assert.Equal("moov", top[^1].Type);
        int total = (int)Math.Clamp(tracks.Max(t => t.Sum(e => (long)e.Length)), 0, int.MaxValue); // none: the movie header keeps its own
        int track = 0;
        byte[] moov = Box("moov", [.. Children(top[^1].Body).Select(box =>
        {
            if (box.Type == "mvhd")
            {
                if (total > 0)
                {
                    Int(total).CopyTo(box.Body, 16);
                }
            }

            if (box.Type != "trak")
            {
                return Box(box.Type, box.Body);
            }

            (int Length, int Media)[] edits = tracks[track++];
            var parts = Children(box.Body).Where(b => b.Type != "edts").Select(b =>
            {
                if (b.Type == "tkhd" && edits.Length > 0)
                {
                    Int(edits.Sum(e => (long)e.Length)).CopyTo(b.Body, 20);
                }

                return Box(b.Type, b.Body);
            }).ToList();
            if (edits.Length > 0)
            {
                byte[] list = [.. Int(0), .. Int(edits.Length), .. edits.SelectMany(e => (byte[])[.. Int(e.Length), .. Int(e.Media), .. Int(0x10000)])];
                parts.Add(Box("edts", Box("elst", list)));
            }

            return Box("trak", [.. parts]);
        })]);
        return [.. top[..^1].SelectMany(b => Box(b.Type, b.Body)), .. moov];
    }

    /// <summary>Adds the iTunes gapless tag: the encoder's delay, its padding and the frames that are left.</summary>
    public static byte[] WithGapless(byte[] file, int delay, int padding, long frames)
    {
        string value = $" 00000000 {delay:X8} {padding:X8} {frames:X16}" + string.Concat(Enumerable.Repeat(" 00000000", 8));
        byte[] item = Box(
            "----",
            Box("mean", Int(0), "com.apple.iTunes"u8.ToArray()),
            Box("name", Int(0), "iTunSMPB"u8.ToArray()),
            Box("data", Int(1), Int(0), Encoding.ASCII.GetBytes(value)));
        byte[] udta = Box("udta", Box("meta", Int(0), Box("hdlr", Int(0), Int(0), "mdirappl"u8.ToArray(), new byte[9]), Box("ilst", item)));
        var top = Children(file);
        Assert.Equal("moov", top[^1].Type);
        byte[] moov = Box("moov", [.. Children(top[^1].Body).Where(b => b.Type != "udta").Select(b => Box(b.Type, b.Body)), udta]);
        return [.. top[..^1].SelectMany(b => Box(b.Type, b.Body)), .. moov];
    }
}
