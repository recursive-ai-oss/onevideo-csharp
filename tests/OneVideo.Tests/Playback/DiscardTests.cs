using System.Buffers.Binary;
using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>Packets a container marks to be discarded are decoded, for the frames that need them, and never shown.</summary>
public class DiscardTests
{
    private static string Sample(string name) => Path.Combine(AppContext.BaseDirectory, "Playback", "Data", name);

    [Fact]
    public void InvisibleBlocksAreNeverShown()
    {
        // Eight seconds of VP9 at 30 fps; the first ten frames and ten in the third second are made invisible.
        static bool Hidden(int n) => n is < 10 or (>= 60 and < 70);
        byte[] file = File.ReadAllBytes(Sample("long.webm"));
        HideBlocks(file, Hidden);
        using var rig = new Rig(realCodecs: true);
        rig.Player.Open(new MemoryStream(file));
        rig.Player.Update();
        Assert.Null(rig.Player.Error);
        Assert.Equal(10, Shown(rig));

        _ = rig.Player.Play();
        var seen = new SortedSet<int>();
        rig.Run(3000, () => seen.Add(Shown(rig)));
        Assert.DoesNotContain(seen, Hidden);
        Assert.Equal(Enumerable.Range(10, 80).Where(n => !Hidden(n)), seen.Where(n => n < 90));
        Assert.Equal(0, rig.Player.Quality.Dropped);

        // The keyframe before this time is hidden with what follows it: the next frame there is to show is shown.
        rig.Seek(65.5 / 30);
        Assert.Equal(70, Shown(rig));
        rig.Seek(70.5 / 30);
        Assert.Equal(70, Shown(rig));
        rig.Seek(0);
        Assert.Equal(10, Shown(rig));
        rig.Seek(0, SeekPrecision.Keyframe);
        Assert.Equal(10, Shown(rig));
        Assert.Null(rig.Player.Error);
    }

    [Fact]
    public void FramesBeforeAnEditAreNeverShown()
    {
        // The edit list starts at the 21st frame, five past a keyframe.
        byte[] file = File.ReadAllBytes(Sample("long.mp4"));
        int media = file.AsSpan().IndexOf("elst"u8) + 16;
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(media), 20 * 512);
        using var rig = new Rig(realCodecs: true);
        rig.Player.Open(new MemoryStream(file));
        rig.Player.Update();
        Assert.Null(rig.Player.Error);

        foreach (SeekPrecision precision in (SeekPrecision[])[SeekPrecision.Exact, SeekPrecision.Keyframe])
        {
            rig.Seek(0, precision);
            Assert.True(rig.Player.TryGetFrame(out VideoFrame? frame));
            using (frame)
            {
                Assert.Equal(TimeSpan.Zero, frame.Timestamp);
            }

            Assert.Equal(TimeSpan.Zero, rig.Player.CurrentTime);
        }
    }

    private static int Shown(Rig rig)
    {
        Assert.True(rig.Player.TryGetFrame(out VideoFrame? frame));
        using (frame)
        {
            return (int)Math.Round(frame.Timestamp.TotalSeconds * 30);
        }
    }

    // Sets the invisible bit of the video track's SimpleBlocks (RFC 9559 section 10.2) for the frames chosen, in file order.
    private static void HideBlocks(byte[] file, Func<int, bool> hidden)
    {
        int frame = 0;
        Walk(0, file.Length);
        Assert.Equal(240, frame);

        void Walk(int at, int end)
        {
            while (at < end)
            {
                int idLength = int.LeadingZeroCount(file[at]) - 23;
                long id = Number(at, idLength);
                at += idLength;
                int sizeLength = int.LeadingZeroCount(file[at]) - 23;
                long size = Number(at, sizeLength) & ((1L << (7 * sizeLength)) - 1);
                at += sizeLength;
                int next = (int)Math.Min(end, at + size);
                if (id is 0x18538067 or 0x1F43B675)
                {
                    Walk(at, next);
                }
                else if (id == 0xA3 && file[at] == 0x81 && hidden(frame++))
                {
                    file[at + 3] |= 0x08;
                }

                at = next;
            }
        }

        long Number(int at, int length)
        {
            long value = 0;
            for (int i = 0; i < length; i++)
            {
                value = (value << 8) | file[at + i];
            }

            return value;
        }
    }
}
