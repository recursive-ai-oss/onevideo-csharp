using System.Buffers.Binary;
using RecursiveAI.OneMedia;
using RecursiveAI.OneMedia.Matroska;

namespace RecursiveAI.OneVideo.Tests.Conformance;

internal sealed record TestPacket(byte[] Data, TimeSpan Timestamp, bool IsKeyframe = false, byte[]? Alpha = null);

/// <summary>Just enough container and stream framing to feed conformance vectors to a decoder.</summary>
internal static class PacketReaders
{
    /// <summary>IVF: a 32-byte file header, then each frame behind its 32-bit size and 64-bit timestamp.</summary>
    public static IEnumerable<TestPacket> Ivf(byte[] file)
    {
        if (file.Length < 32 || !file.AsSpan(0, 4).SequenceEqual("DKIF"u8))
        {
            throw new InvalidDataException("Not an IVF file.");
        }

        // The time base is denominator / numerator of a second per tick.
        uint denominator = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(16));
        uint numerator = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(20));
        int position = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(6));
        while (file.Length - position >= 12)
        {
            int size = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(position)));
            long pts = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(position + 4));
            position += 12;
            // Some vectors are truncated on purpose; hand the decoder what there is.
            size = Math.Min(size, file.Length - position);
            TimeSpan time = denominator == 0 ? default : TimeSpan.FromTicks((long)((Int128)pts * numerator * TimeSpan.TicksPerSecond / denominator));
            yield return new TestPacket(file.AsSpan(position, size).ToArray(), time);
            position += size;
        }
    }

    /// <summary>The first video track of a WebM or Matroska file.</summary>
    public static IEnumerable<TestPacket> WebM(string path)
    {
        using MatroskaDemuxer demuxer = MatroskaDemuxer.Open(FileMediaSource.Open(path));
        int track = demuxer.Tracks.First(t => t.Video is not null).Index;
        while (demuxer.TryReadPacket(out PacketView packet))
        {
            if (packet.Info.TrackIndex == track)
            {
                TestPacket owned = new(
                    packet.Data.ToArray(),
                    packet.Info.Pts.ToTimeSpan(),
                    packet.Info.IsKeyframe,
                    demuxer.LastBlockAdditional.IsEmpty ? null : demuxer.LastBlockAdditional.ToArray());
                yield return owned;
            }
        }
    }

    /// <summary>
    /// An H.264 Annex B stream cut into access units, numbered in decode order. A unit ends before the next delimiter, parameter set
    /// or SEI, or before a slice with <c>first_mb_in_slice</c> equal to 0. Arbitrary slice order and redundant pictures are not handled.
    /// </summary>
    public static IEnumerable<TestPacket> AnnexB(byte[] stream)
    {
        int unit = 0;
        int count = 0;
        bool hasSlice = false;
        bool isKeyframe = false;
        for (int i = 0; i + 3 < stream.Length; i++)
        {
            if (stream[i] != 0 || stream[i + 1] != 0 || stream[i + 2] != 1)
            {
                continue;
            }

            int type = stream[i + 3] & 0x1f;
            bool slice = type is 1 or 2 or 5;
            // first_mb_in_slice is ue(v), so 0 is a single 1 bit.
            bool starts = slice ? i + 4 < stream.Length && (stream[i + 4] & 0x80) != 0 : type is (>= 6 and <= 9) or (>= 14 and <= 18);
            if (hasSlice && starts)
            {
                // A zero before the start code belongs to the next unit.
                int end = i > 0 && stream[i - 1] == 0 ? i - 1 : i;
                yield return new TestPacket(stream[unit..end], TimeSpan.FromTicks(count++), isKeyframe);
                unit = end;
                hasSlice = false;
                isKeyframe = false;
            }

            hasSlice |= slice;
            isKeyframe |= type == 5;
            i += 3;
        }

        if (unit < stream.Length)
        {
            yield return new TestPacket(stream[unit..], TimeSpan.FromTicks(count), isKeyframe);
        }
    }

    /// <summary>
    /// An AV1 low-overhead OBU stream (AV1 specification section 5) cut into temporal units at each temporal delimiter.
    /// </summary>
    public static IEnumerable<TestPacket> Obu(byte[] stream)
    {
        int unit = 0;
        int count = 0;
        int position = 0;
        while (position < stream.Length)
        {
            int header = stream[position];
            int type = (header >> 3) & 15;
            if (type == 2 && position > unit)
            {
                yield return new TestPacket(stream[unit..position], TimeSpan.FromTicks(count++));
                unit = position;
            }

            int next = position + 1 + ((header >> 2) & 1);
            if ((header & 2) == 0)
            {
                throw new InvalidDataException("An OBU without a size field.");
            }

            long size = 0;
            int shift = 0;
            int b;
            do
            {
                if (next >= stream.Length || shift > 49)
                {
                    throw new InvalidDataException("Truncated OBU size.");
                }

                b = stream[next++];
                size |= (long)(b & 0x7f) << shift;
                shift += 7;
            }
            while ((b & 0x80) != 0);

            position = (int)Math.Min(next + size, stream.Length);
        }

        if (unit < stream.Length)
        {
            yield return new TestPacket(stream[unit..], TimeSpan.FromTicks(count));
        }
    }
}
