using System.Buffers.Binary;
using OneAudio;
using OneAudio.Aac;
using OneAudio.Mp3;
using RecursiveAI.OneMedia;
using RecursiveAI.OneMedia.Audio;
using RecursiveAI.OneMedia.Matroska;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>The video track of a file, demuxed by OneMedia on its own reader so audio and video read independently.</summary>
internal sealed class FileVideoFeed : IVideoFeed
{
    private readonly MediaFile _file;
    private readonly IDemuxer _demuxer;
    private readonly MediaTrack _track;
    private byte[] _data = new byte[64 * 1024];
    private byte[] _alpha = [];
    private int _length;
    private int _alphaLength;
    private TimeSpan _timestamp;
    private TimeSpan _duration;
    private bool _keyframe;
    private readonly EditMap? _edits;

    public FileVideoFeed(MediaFile file, MediaTrack track)
    {
        _file = file;
        _demuxer = file.Demuxer!;
        _track = track;
        foreach (MediaTrack other in file.Tracks)
        {
            _demuxer.SetTrackEnabled(other.Index, other.Index == track.Index);
        }

        _edits = EditMap.Create(track);
        Configuration = MediaTracks.VideoConfiguration(track);
        RotationDegrees = track.Video?.RotationDegrees ?? 0;
    }

    public VideoCodecConfiguration Configuration { get; }

    public int RotationDegrees { get; }

    public bool IsDisposable { get; private set; }

    public bool IsHidden { get; private set; }

    public VideoPacket Current => new(_data.AsSpan(0, _length), _timestamp, _duration, _keyframe, _alpha.AsSpan(0, _alphaLength));

    public FeedStatus Next()
    {
        while (_demuxer.TryReadPacket(out var packet))
        {
            PacketInfo info = packet.Info;
            if (info.TrackIndex != _track.Index)
            {
                continue;
            }

            _length = Copy(packet.Data, ref _data);
            _alphaLength = _demuxer is MatroskaDemuxer matroska ? Copy(matroska.LastBlockAdditional, ref _alpha) : 0;
            MediaTime time = info.Pts.IsKnown ? info.Pts : info.Dts;
            _duration = info.Duration.IsKnown ? info.Duration.ToTimeSpan() : default;
            if (_edits is { IsCut: true })
            {
                (_timestamp, _duration) = _edits.Present(time.ToTimeSpan(), _duration);
            }
            else
            {
                // OneMedia's placing, which rounds once; a frame that runs past the edit ends with it.
                _timestamp = _track.PresentationTime(time).ToTimeSpan();
                if (_edits?.End is { } end && _timestamp < end && _duration > end - _timestamp)
                {
                    _duration = end - _timestamp;
                }
            }

            _keyframe = info.IsKeyframe;
            IsDisposable = (info.Flags & PacketAttributes.Disposable) != 0;
            IsHidden = (info.Flags & PacketAttributes.Discard) != 0;
            return FeedStatus.Data;
        }

        return FeedStatus.Ended;
    }

    public void Seek(TimeSpan time)
    {
        // The demuxer seeks in packet time; take the edit list's shift back off.
        TimeSpan shift = _track.PresentationTime(MediaTime.FromTimeSpan(TimeSpan.Zero)).ToTimeSpan();
        MediaTime target = MediaTime.FromTimeSpan(_edits is { IsCut: true } ? _edits.MediaAt(time) : time - shift);
        MediaTime landed = _demuxer.Seek(target);

        // A WebM alpha plane is a second stream with keyframes of its own, which need not be where the colour's are.
        // Decoding can only start where both have one, so go back until that is so.
        while (_demuxer is MatroskaDemuxer && landed.IsKnown && landed.ToTimeSpan() > TimeSpan.Zero)
        {
            bool found = false;
            while (!found && Next() == FeedStatus.Data)
            {
                found = _keyframe;
            }

            MediaTime back = MediaTime.FromTimeSpan(landed.ToTimeSpan() - TimeSpan.FromMilliseconds(1));
            if (!found || _alphaLength == 0 || IsAlphaKeyframe(_track.Codec, _alpha))
            {
                _demuxer.Seek(target);
                return;
            }

            MediaTime earlier = _demuxer.Seek(back);
            if (!earlier.IsKnown || earlier.ToTimeSpan() >= landed.ToTimeSpan())
            {
                return;
            }

            (target, landed) = (back, earlier);
        }
    }

    public void Dispose() => _file.Dispose();

    // The frame type bit of the VP8 frame tag (RFC 6386 9.1) and of the VP9 profile 0 uncompressed header (6.2).
    internal static bool IsAlphaKeyframe(RecursiveAI.OneMedia.CodecId codec, ReadOnlySpan<byte> alpha) => codec.Name switch
    {
        "vp8" => (alpha[0] & 1) == 0,
        "vp9" => (alpha[0] & 0x0C) == 0,
        _ => true,
    };

    private static int Copy(ReadOnlySpan<byte> source, ref byte[] target)
    {
        if (source.Length > target.Length)
        {
            target = new byte[Math.Max(source.Length, target.Length * 2)];
        }

        source.CopyTo(target);
        return source.Length;
    }
}

/// <summary>The audio track of a file, decoded by OneAudio. PCM is read only from WAVE files, by OneAudio's own reader.</summary>
/// <remarks>
/// A seek is the decoder's own. The one over the media's own timeline, for sound an edit list cuts, has none, so there a new
/// decoder is read forward to the target.
/// <para>
/// Sound that turns out to be damaged or cut short ends there, without an error: the rest of what is playing goes on. AAC,
/// whose packets stand alone, conceals or skips what is damaged and carries on.
/// </para>
/// </remarks>
internal sealed class FileAudioFeed : IAudioFeed
{
    private const int SkipFrames = 4096;
    private const int MaxFailures = 50; // reads in a row that damage may spoil

    private readonly IMediaSource? _source;
    private readonly Func<MediaFile> _open;
    private readonly int _trackIndex;
    private readonly bool _media; // the media's own timeline, untrimmed
    private readonly long _start; // where the decoder's frame 0 lies: silence before it, or frames to skip when negative
    private MediaFile? _file;
    private IAudioDecoder _decoder;
    private float[]? _discard;
    private long _silence;
    private long _skip;
    private int _failures;
    private bool _broken; // the sound was given up on: a seek needs a new decoder

    /// <param name="open">Opens the file again, with its own reader.</param>
    /// <param name="trackIndex">The audio track.</param>
    /// <param name="source">The file's bytes, which a WAVE file's sound is read from directly.</param>
    /// <param name="media">Give all of the media's sound at its own times, whatever an edit list says.</param>
    public FileAudioFeed(Func<MediaFile> open, int trackIndex, IMediaSource? source = null, bool media = false)
    {
        _media = media;
        _source = source;
        _open = open;
        _trackIndex = trackIndex;
        TimeSpan first;
        using (MediaFile probe = open())
        {
            Only(probe, trackIndex);
            first = SoundStart(probe, probe.Tracks[trackIndex], media);
        }

        _decoder = CreateDecoder();
        // Containers round packet times to a millisecond.
        _start = first.Duration() <= TimeSpan.FromMilliseconds(1) ? 0 : Frames(first);
        _silence = Math.Max(0, _start);
        _skip = Math.Max(0, -_start);
    }

    public int SampleRate => _decoder.Format.SampleRate;

    public int Channels => _decoder.Format.Channels;

    public FeedStatus Read(Span<float> destination, out int frames)
    {
        int room = destination.Length / Channels;
        if (_silence > 0)
        {
            frames = (int)Math.Min(room, _silence);
            destination[..(frames * Channels)].Clear();
            _silence -= frames;
            return FeedStatus.Data;
        }

        if (_skip > 0)
        {
            // A piece at a time, so a long skip can be abandoned.
            _discard ??= new float[SkipFrames * Channels];
            int skipped = Decode(_discard.AsSpan(0, (int)Math.Min(SkipFrames, _skip) * Channels));
            _skip = skipped > 0 ? _skip - skipped : skipped < 0 ? _skip : 0;
            frames = 0;
            return FeedStatus.Data;
        }

        int read = Decode(destination[..(room * Channels)]);
        frames = Math.Max(0, read);
        return read != 0 ? FeedStatus.Data : FeedStatus.Ended;
    }

    // The frames read: 0 at the end of the sound, -1 when damage gave nothing this time and there may be more.
    private int Decode(Span<float> destination)
    {
        if (_broken)
        {
            return 0;
        }

        long before = _decoder.PositionFrames;
        try
        {
            int frames = _decoder.Read(destination);
            _failures = 0;
            return frames;
        }
        catch (Exception e) when (e is AudioFormatException or InvalidDataException)
        {
            // What the read had decoded before it failed is in place, and counted.
            int good = (int)Math.Clamp(_decoder.PositionFrames - before, 0, destination.Length / Channels);
            if (good > 0)
            {
                return good;
            }

            if (_decoder is AacDecoder && ++_failures <= MaxFailures)
            {
                return -1;
            }

            _broken = true;
            return 0;
        }
    }

    public void Seek(TimeSpan time)
    {
        if (_broken)
        {
            Reopen();
        }

        _failures = 0;
        long frame = Frames(time) - _start;
        _silence = Math.Max(0, -frame);
        _skip = 0;
        frame = Math.Max(0, frame);
        if (_decoder.LengthFrames >= 0)
        {
            frame = Math.Min(frame, _decoder.LengthFrames);
        }

        if (frame == _decoder.PositionFrames)
        {
            return;
        }

        if (_decoder.CanSeek)
        {
            try
            {
                _decoder.Seek(frame);
            }
            catch (Exception e) when (e is AudioFormatException or InvalidDataException)
            {
                // Damage on the way there: read up to it instead, past what can be passed.
                Reopen();
                _skip = frame;
            }

            return;
        }

        // Ahead of where the decoder is, reading on gets there.
        if (frame > _decoder.PositionFrames)
        {
            _skip = frame - _decoder.PositionFrames;
            return;
        }

        Reopen();
        _skip = frame;
    }

    public void Dispose() => CloseDecoder();

    private void Reopen()
    {
        CloseDecoder();
        _decoder = CreateDecoder();
        _broken = false;
        _failures = 0;
    }

    private static void Only(MediaFile file, int trackIndex)
    {
        foreach (MediaTrack other in file.Tracks)
        {
            file.Demuxer!.SetTrackEnabled(other.Index, other.Index == trackIndex);
        }
    }

    // Where the first frame the decoder delivers belongs on the timeline. That is not where the first packet is when the
    // decoder trims the encoder's delay off the front (AAC, MP3, Opus), or when the first packet only primes it (Vorbis).
    private static TimeSpan SoundStart(MediaFile file, MediaTrack track, bool media)
    {
        // An MP3 file's decoder trims what its own header says, and starts where the file does.
        if (file.Format == MediaFormatId.MpegAudio && track.Codec == RecursiveAI.OneMedia.CodecId.Mp3)
        {
            return TimeSpan.Zero;
        }

        IDemuxer demuxer = file.Demuxer!;
        if (!demuxer.TryReadPacket(out var packet))
        {
            return TimeSpan.Zero;
        }

        TimeSpan Time(in PacketInfo info) => media ? info.Pts.ToTimeSpan() : track.PresentationTime(info).ToTimeSpan();
        TimeSpan start = Time(packet.Info);
        if (track.Codec == RecursiveAI.OneMedia.CodecId.Vorbis)
        {
            return demuxer.TryReadPacket(out var second) ? Time(second.Info) : start;
        }

        if (track.Codec == RecursiveAI.OneMedia.CodecId.Opus)
        {
            // The decoder trims the header's pre-skip, which an MP4 edit list does not always repeat: little-endian after
            // "OpusHead" (RFC 7845 section 5.1) in Matroska, big-endian in MP4's dOps.
            ReadOnlySpan<byte> header = track.Configuration.Data.Span;
            int preSkip = header.StartsWith("OpusHead"u8) && header.Length >= 12 ? BinaryPrimitives.ReadUInt16LittleEndian(header[10..])
                : header.Length >= 4 ? BinaryPrimitives.ReadUInt16BigEndian(header[2..]) : 0;
            return start + TimeSpan.FromSeconds(preSkip / 48000.0);
        }

        bool delayed = !media && (track.Codec == RecursiveAI.OneMedia.CodecId.Aac || track.Codec == RecursiveAI.OneMedia.CodecId.Mp3);
        return delayed && track.Edit.Priming.IsKnown ? start + track.Edit.Priming.ToTimeSpan() : start;
    }

    private IAudioDecoder CreateDecoder()
    {
        _file = _open();
        Only(_file, _trackIndex);
        MediaTrack track = _file.Tracks[_trackIndex];

        // WAVE and MP3 files are read by OneAudio's own readers, which seek to the sample.
        if (_source is not null && _file.Format == MediaFormatId.Wav)
        {
            return WavDecoder.Open(new SourceStream(_source));
        }

        if (_source is not null && _file.Format == MediaFormatId.MpegAudio && track.Codec == RecursiveAI.OneMedia.CodecId.Mp3)
        {
            return Mp3Decoder.Open(new SourceStream(_source), new AudioLimits());
        }

        if (track.Codec == RecursiveAI.OneMedia.CodecId.Mp3 && _file.Format != MediaFormatId.MpegAudio)
        {
            return Mp3Codec.Instance.CreateDecoder(new Mp3PacketSource(_file.Demuxer!, track, ownsDemuxer: false), new AudioLimits());
        }

        IAudioDecoder decoder = _media ? SourceAudioFeed.OpenDecoder(_file.Demuxer!, track) : _file.Decode(track);
        if (decoder is AacDecoder aac)
        {
            // Silence in the place of a damaged packet, so that what follows stays in time.
            aac.ConcealErrors = true;
        }

        return decoder;
    }

    private void CloseDecoder()
    {
        _decoder.Dispose();
        _file?.Dispose();
    }

    private long Frames(TimeSpan time) => (long)Math.Round(time.TotalSeconds * _decoder.Format.SampleRate);
}

/// <summary>A file's bytes as a stream with a position of its own.</summary>
internal sealed class SourceStream(IMediaSource source) : Stream
{
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => source.Length;

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int read = source.Read(_position, buffer);
        _position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin) =>
        Position = offset + (origin == SeekOrigin.Begin ? 0 : origin == SeekOrigin.Current ? _position : Length);

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
