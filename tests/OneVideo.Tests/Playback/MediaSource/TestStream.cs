using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using OneAudio;
using RecursiveAI.OneMedia;
using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback.Media;

/// <summary>
/// A byte stream just rich enough to drive the source buffers: records of a 4 byte length, a type byte and a payload. It stands
/// where the container parser does, with the same events and the same rules for reset and failure.
/// </summary>
internal static class TestStream
{
    public const byte InitRecord = 1;
    public const byte SegmentStart = 2;
    public const byte PacketRecord = 3;
    public const byte SegmentEnd = 4;
    public const byte Damage = 5;

    /// <summary>An initialization segment. A null size or codec leaves that track out.</summary>
    public static byte[] Init((int Width, int Height)? video = null, string? audio = null, double seconds = -1, string videoCodec = "vp9", int videoId = 1)
    {
        var payload = new MemoryStream();
        var w = new BinaryWriter(payload);
        w.Write(seconds);
        w.Write((byte)((video is null ? 0 : 1) + (audio is null ? 0 : 1)));
        if (video is { } size)
        {
            w.Write((byte)1);
            w.Write(videoId);
            w.Write(videoCodec);
            w.Write(size.Width);
            w.Write(size.Height);
        }

        if (audio is not null)
        {
            w.Write((byte)2);
            w.Write(2);
            w.Write(audio);
        }

        return Record(InitRecord, payload.ToArray());
    }

    /// <summary>One media segment.</summary>
    public static byte[] Segment(params byte[][] packets) =>
        [.. Record(SegmentStart, []), .. packets.SelectMany(p => p), .. Record(SegmentEnd, [])];

    public static byte[] Packet(int track, long pts, long? duration, bool key, byte[] data)
    {
        var payload = new byte[22 + data.Length];
        payload[0] = (byte)track;
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(1), pts);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(9), duration ?? -1);
        payload[17] = key ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(18), data.Length);
        data.CopyTo(payload, 22);
        return Record(PacketRecord, payload);
    }

    public static long Time(long frame) => frame * TimeSpan.TicksPerSecond / 30;

    /// <summary>
    /// Video frames [from, to) at 30 a second, a keyframe every <paramref name="group"/>. The packet holds the frame's number,
    /// which the decoder draws; the number need not follow the time.
    /// </summary>
    public static byte[] Video(int from, int to, int group = 30, int track = 0, bool durations = true, int numberOffset = 0, int padding = 0)
    {
        var packets = new List<byte[]>();
        for (int i = from; i < to; i++)
        {
            var data = new byte[4 + padding];
            BinaryPrimitives.WriteInt32LittleEndian(data, i + numberOffset);
            packets.Add(Packet(track, Time(i), durations ? Time(i + 1) - Time(i) : null, i % group == 0, data));
        }

        return Segment([.. packets]);
    }

    /// <summary>20 ms sound packets [from, to); each says which second of the source it holds.</summary>
    public static byte[] Audio(int from, int to, int track = 0)
    {
        var packets = new List<byte[]>();
        for (int i = from; i < to; i++)
        {
            var data = new byte[12];
            BinaryPrimitives.WriteDoubleLittleEndian(data, i * 0.02);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), 960);
            packets.Add(Packet(track, i * 200_000L, 200_000, true, data));
        }

        return Segment([.. packets]);
    }

    private static byte[] Record(byte type, byte[] payload)
    {
        var record = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(record, payload.Length);
        record[4] = type;
        payload.CopyTo(record, 5);
        return record;
    }
}

internal sealed class TestSegmentStream : ISegmentStream
{
    private readonly List<byte> _bytes = [];
    private byte[] _data = [];
    private PacketInfo _info;
    private bool _hasPacket;
    private bool _failed;

    public IReadOnlyList<MediaTrack> Tracks { get; private set; } = [];

    public MediaTime Duration { get; private set; } = MediaTime.Unknown;

    public RecursiveAI.OneMedia.PacketView Current => _hasPacket ? new(_info, _data) : default;

    public void Append(ReadOnlySpan<byte> data) => _bytes.AddRange(data);

    public SegmentStreamEvent Read()
    {
        _hasPacket = false;
        while (true)
        {
            if (_failed)
            {
                throw Invalid();
            }

            if (_bytes.Count < 5)
            {
                return SegmentStreamEvent.NeedData;
            }

            int length = BinaryPrimitives.ReadInt32LittleEndian([.. _bytes.GetRange(0, 4)]);
            byte type = _bytes[4];
            if (length is < 0 or > 1 << 20 || type is 0 or > TestStream.Damage)
            {
                _failed = true;
                throw Invalid();
            }

            if (_bytes.Count - 5 < length)
            {
                return SegmentStreamEvent.NeedData;
            }

            byte[] payload = [.. _bytes.GetRange(5, length)];
            _bytes.RemoveRange(0, 5 + length);
            switch (type)
            {
                case TestStream.InitRecord:
                    ReadInit(payload);
                    return SegmentStreamEvent.InitializationSegment;
                case TestStream.SegmentStart:
                    return SegmentStreamEvent.MediaSegmentStart;
                case TestStream.SegmentEnd:
                    return SegmentStreamEvent.MediaSegmentEnd;
                case TestStream.PacketRecord:
                    long pts = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(1));
                    long duration = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(9));
                    _data = payload[22..];
                    _info = new PacketInfo(
                        payload[0],
                        Ticks(pts),
                        Ticks(pts),
                        duration < 0 ? MediaTime.Unknown : Ticks(duration),
                        payload[17] != 0 ? PacketAttributes.Keyframe : default,
                        default,
                        _data.Length);
                    _hasPacket = true;
                    return SegmentStreamEvent.Packet;
                default:
                    _failed = true;
                    break;
            }
        }
    }

    public void Reset()
    {
        _bytes.Clear();
        _failed = false;
        _hasPacket = false;
    }

    public void Dispose() => _bytes.Clear();

    private static MediaTime Ticks(long ticks) => new(ticks, TimeSpan.TicksPerSecond);

    private static MediaFormatException Invalid() => new(new MediaDefect(DefectKind.InvalidValue, DefectSeverity.Error, 0, "Damaged."));

    private void ReadInit(byte[] payload)
    {
        var r = new BinaryReader(new MemoryStream(payload));
        double seconds = r.ReadDouble();
        Duration = seconds < 0 ? MediaTime.Unknown : MediaTime.FromTimeSpan(TimeSpan.FromSeconds(seconds));
        var tracks = new MediaTrack[r.ReadByte()];
        for (int i = 0; i < tracks.Length; i++)
        {
            bool video = r.ReadByte() == 1;
            int id = r.ReadInt32();
            string codec = r.ReadString();
            tracks[i] = new MediaTrack
            {
                Index = i,
                Id = id,
                Kind = video ? TrackKind.Video : TrackKind.Audio,
                Codec = new RecursiveAI.OneMedia.CodecId(codec),
                Timescale = TimeSpan.TicksPerSecond,
                Video = video ? new VideoTrackInfo { Width = r.ReadInt32(), Height = r.ReadInt32() } : null,
                Audio = video ? null : new AudioTrackInfo(48_000, 2),
            };
        }

        Tracks = tracks;
    }
}

/// <summary>
/// A video decoder that draws the number each packet carries, holds three frames as a reordering decoder does, and refuses a
/// sequence that does not decode: the first packet, and any that jumps, must be a keyframe.
/// </summary>
internal sealed class SequenceDecoderFactory : IVideoDecoderFactory
{
    public int Created;

    public string Name => "sequence";

    public bool Supports(in VideoFormatQuery query) => query.Codec == VideoCodec.Vp9 && query.BitDepth is null or 8;

    public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        Created++;
        return new Decoder(new TestPatternDecoderFactory().Create(
            new VideoCodecConfiguration(VideoCodec.TestPattern) { Width = configuration.Width, Height = configuration.Height }, options));
    }

    private sealed class Decoder(IVideoDecoder pattern) : IVideoDecoder
    {
        private const int Delay = 3;
        private readonly Queue<VideoFrame> _held = new();
        private int? _previous;
        private bool _draining;

        public bool TrySend(in VideoPacket packet)
        {
            if (_held.Count > Delay)
            {
                return false;
            }

            Assert.False(_draining, "Sent after drain.");
            int number = BinaryPrimitives.ReadInt32LittleEndian(packet.Data);
            Assert.True(packet.IsKeyframe || number == _previous + 1, $"Frame {number} after {_previous} cannot be decoded.");
            _previous = number;
            pattern.TrySend(new VideoPacket(packet.Data[..4], packet.Timestamp, packet.Duration, packet.IsKeyframe));
            pattern.TryReceive(out VideoFrame? frame);
            _held.Enqueue(frame!);
            return true;
        }

        public bool TryReceive([NotNullWhen(true)] out VideoFrame? frame)
        {
            frame = _held.Count > (_draining ? 0 : Delay) ? _held.Dequeue() : null;
            return frame is not null;
        }

        public void Drain() => _draining = true;

        public void Flush()
        {
            while (_held.TryDequeue(out VideoFrame? frame))
            {
                frame.Dispose();
            }

            _previous = null;
            _draining = false;
        }

        public void Dispose()
        {
            Flush();
            pattern.Dispose();
        }
    }
}

/// <summary>
/// An audio decoder for the test stream's sound: every sample is the source time it holds, in seconds, divided by 100. Once its
/// packets have run out it stays ended, as OneAudio 1.9.0's Opus decoder does.
/// </summary>
internal sealed class TestAudioDecoder(IDemuxer packets) : IAudioDecoder
{
    private double _start;
    private int _frames;
    private int _next;
    private long _position;
    private bool _ended;

    public AudioFormat Format { get; } = new(48_000, 2, ChannelMask.FrontLeft | ChannelMask.FrontRight, NativeSampleType.IeeeFloat32, 32);

    public long LengthFrames => -1;

    public long PositionFrames => _position;

    public bool CanSeek => false;

    public bool HasNativeIntegers => false;

    public int Read(Span<float> destination)
    {
        int written = 0;
        while (written < destination.Length / 2)
        {
            if (_next == _frames)
            {
                if (_ended || !packets.TryReadPacket(out RecursiveAI.OneMedia.PacketView packet))
                {
                    _ended = true;
                    break;
                }

                _start = BinaryPrimitives.ReadDoubleLittleEndian(packet.Data);
                _frames = BinaryPrimitives.ReadInt32LittleEndian(packet.Data[8..]);
                _next = 0;
            }

            destination.Slice(written * 2, 2).Fill((float)((_start + (_next++ / 48_000.0)) / 100));
            written++;
        }

        _position += written;
        return written;
    }

    public int ReadInteger(Span<int> destination) => throw new NotSupportedException();

    public void Seek(long frame) => throw new NotSupportedException();

    public void Dispose() => packets.Dispose();
}
