using System.Buffers.Binary;
using RecursiveAI.OneMedia;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>
/// The MPEG audio byte streams of Media Source Extensions: MP3 frames (<c>audio/mpeg</c>, ISO/IEC 11172-3 and 13818-3) or ADTS
/// frames (<c>audio/aac</c>, ISO/IEC 14496-3), with ID3 tags and Icecast headers between them. A frame header is the
/// initialization segment and the frame the media segment, so an initialization segment is reported only when what the header
/// says changes. Frames carry no timestamps; each is given its length.
/// </summary>
internal sealed class MpegAudioSegmentStream(bool adts) : ISegmentStream
{
    private const int MaxPending = 64 << 20;
    private const int MaxIcecastHeader = 64 << 10;

    private static readonly int[] AdtsRates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];
    private static readonly int[] Mpeg1Rates = [44100, 48000, 32000];
    private static readonly int[] Mpeg1Bitrates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];
    private static readonly int[] Mpeg2Bitrates = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];

    private byte[] _data = new byte[4096];
    private int _start;
    private int _end;
    private long _skip; // bytes of a tag still to come
    private Header _header;
    private byte[] _frame = new byte[2048];
    private PacketInfo _info;
    private int _length;
    private bool _failed;

    private readonly record struct Header(int Rate, int Channels, int ObjectType, int RateIndex);

    public IReadOnlyList<MediaTrack> Tracks { get; private set; } = [];

    public MediaTime Duration => MediaTime.Unknown;

    public PacketView Current => new(_info, _frame.AsSpan(0, _length));

    public void Append(ReadOnlySpan<byte> data)
    {
        int pending = _end - _start;
        if (data.Length > MaxPending - pending)
        {
            throw Invalid("The append is too large.");
        }

        if (data.Length > _data.Length - _end)
        {
            byte[] target = pending + data.Length > _data.Length ? new byte[Math.Max(pending + data.Length, 2 * _data.Length)] : _data;
            _data.AsSpan(_start, pending).CopyTo(target);
            (_data, _start, _end) = (target, 0, pending);
        }

        data.CopyTo(_data.AsSpan(_end));
        _end += data.Length;
    }

    public SegmentStreamEvent Read()
    {
        while (true)
        {
            if (_failed)
            {
                throw Invalid("The stream is not MPEG audio.");
            }

            if (_skip > 0)
            {
                int skipped = (int)Math.Min(_skip, _end - _start);
                _start += skipped;
                _skip -= skipped;
            }

            ReadOnlySpan<byte> data = _data.AsSpan(_start, _end - _start);

            // Padding some writers leave between tags and frames.
            if (data.Length > 0 && data[0] == 0)
            {
                int zeros = data.IndexOfAnyExcept((byte)0);
                _start += zeros < 0 ? data.Length : zeros;
                continue;
            }

            if (data.Length < 4)
            {
                return SegmentStreamEvent.NeedData;
            }

            if (data.StartsWith("ID3"u8))
            {
                if (data.Length < 10)
                {
                    return SegmentStreamEvent.NeedData;
                }

                // ID3v2: a size of four 7-bit digits after the flags, and a footer when the flag says so.
                if (((data[6] | data[7] | data[8] | data[9]) & 0x80) != 0)
                {
                    Fail();
                }

                _skip = 10 + ((data[5] & 0x10) != 0 ? 10 : 0) + ((long)data[6] << 21) + (data[7] << 14) + (data[8] << 7) + data[9];
                continue;
            }

            if (data.StartsWith("TAG"u8))
            {
                _skip = 128;
                continue;
            }

            if (data.StartsWith("ICY "u8))
            {
                int end = data.IndexOf("\r\n\r\n"u8);
                if (end < 0 && data.Length > MaxIcecastHeader)
                {
                    Fail();
                }

                if (end < 0)
                {
                    return SegmentStreamEvent.NeedData;
                }

                _start += end + 4;
                continue;
            }

            if (data.Length < (adts ? 7 : 4))
            {
                return SegmentStreamEvent.NeedData;
            }

            if (!(adts ? TryAdts(data, out Header header, out int length, out int samples) : TryMp3(data, out header, out length, out samples)))
            {
                Fail();
            }

            if (data.Length < length)
            {
                return SegmentStreamEvent.NeedData;
            }

            // A frame that only describes a variable bit rate file holds no sound.
            if (!adts && IsInfoFrame(data[..length]))
            {
                _start += length;
                continue;
            }

            if (header != _header)
            {
                _header = header;
                Tracks = [Describe(header)];
                return SegmentStreamEvent.InitializationSegment;
            }

            if (length > _frame.Length)
            {
                _frame = new byte[length];
            }

            data[..length].CopyTo(_frame);
            _length = length;
            _start += length;
            var zero = new MediaTime(0, header.Rate);
            _info = new PacketInfo(0, zero, zero, new MediaTime(samples, header.Rate), PacketAttributes.Keyframe, default, length);
            return SegmentStreamEvent.Packet;
        }
    }

    public void Reset()
    {
        _start = _end = 0;
        _skip = 0;
        _failed = false;
    }

    public void Dispose() => Reset();

    private static bool TryAdts(ReadOnlySpan<byte> data, out Header header, out int length, out int samples)
    {
        header = default;
        samples = 1024;
        length = ((data[3] & 3) << 11) | (data[4] << 3) | (data[5] >> 5);
        int rate = (data[2] >> 2) & 15;
        int channels = ((data[2] & 1) << 2) | (data[3] >> 6);
        int headerLength = (data[1] & 1) != 0 ? 7 : 9;

        // The syncword and layer 0; one raw data block a frame; mono or stereo.
        if (data[0] != 0xFF || (data[1] & 0xF6) != 0xF0 || rate >= AdtsRates.Length || channels is < 1 or > 2
            || (data[6] & 3) != 0 || length <= headerLength)
        {
            return false;
        }

        header = new Header(AdtsRates[rate], channels, (data[2] >> 6) + 1, rate);
        return true;
    }

    // Layer III only: the frame header of ISO/IEC 11172-3 §2.4.1.3, with the lower sampling rates of 13818-3 and MPEG-2.5.
    private static bool TryMp3(ReadOnlySpan<byte> data, out Header header, out int length, out int samples)
    {
        header = default;
        length = samples = 0;
        int version = (data[1] >> 3) & 3; // 3: MPEG-1, 2: MPEG-2, 0: MPEG-2.5
        int bitrate = data[2] >> 4;
        int index = (data[2] >> 2) & 3;
        if (data[0] != 0xFF || (data[1] & 0xE0) != 0xE0 || version == 1 || ((data[1] >> 1) & 3) != 1 || bitrate is 0 or 15 || index == 3)
        {
            return false;
        }

        int rate = Mpeg1Rates[index] >> (version == 3 ? 0 : version == 2 ? 1 : 2);
        samples = version == 3 ? 1152 : 576;
        length = (samples / 8 * 1000 * (version == 3 ? Mpeg1Bitrates : Mpeg2Bitrates)[bitrate] / rate) + ((data[2] >> 1) & 1);
        header = new Header(rate, (data[3] >> 6) == 3 ? 1 : 2, 0, 0);
        return true;
    }

    // The "Xing", "Info" and "VBRI" frames encoders put first.
    private static bool IsInfoFrame(ReadOnlySpan<byte> frame)
    {
        bool mpeg1 = ((frame[1] >> 3) & 3) == 3;
        bool mono = (frame[3] >> 6) == 3;
        int at = 4 + ((frame[1] & 1) == 0 ? 2 : 0) + (mpeg1 ? (mono ? 17 : 32) : (mono ? 9 : 17));
        if (frame.Length >= at + 4)
        {
            uint mark = BinaryPrimitives.ReadUInt32BigEndian(frame[at..]);
            if (mark is 0x58696E67 or 0x496E666F)
            {
                return true;
            }
        }

        return frame.Length >= 40 && frame.Slice(36, 4).SequenceEqual("VBRI"u8);
    }

    private MediaTrack Describe(Header header)
    {
        // The AudioSpecificConfig the ADTS header stands for (ISO/IEC 14496-3 §1.6.2.1).
        int bits = (header.ObjectType << 11) | (header.RateIndex << 7) | (header.Channels << 3);
        return new MediaTrack
        {
            Index = 0,
            Id = 1,
            Kind = TrackKind.Audio,
            Codec = adts ? CodecId.Aac : CodecId.Mp3,
            Timescale = header.Rate,
            Audio = new AudioTrackInfo(header.Rate, header.Channels),
            Configuration = adts ? new CodecConfiguration(new byte[] { (byte)(bits >> 8), (byte)bits }) : default,
        };
    }

    private static MediaFormatException Invalid(string message) => new(new MediaDefect(DefectKind.InvalidValue, DefectSeverity.Error, 0, message));

    private void Fail()
    {
        _failed = true;
        throw Invalid("The stream is not MPEG audio.");
    }
}
