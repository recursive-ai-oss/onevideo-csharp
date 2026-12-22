using OneAudio;
using RecursiveAI.OneMedia;
using RecursiveAI.OneMedia.Audio;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>What the two feeds of a source buffer share. Everything here is called with the media source's lock held.</summary>
internal static class SourceFeed
{
    private const long StartAllowance = TimeSpan.TicksPerSecond;

    /// <summary>
    /// The frame at <paramref name="time"/>, or the next one if the gap is small enough to play through; near the presentation
    /// start, data that begins up to a second late counts.
    /// </summary>
    public static int Find(TrackBuffer track, long time) =>
        track.Find(time, time < StartAllowance ? Math.Max(StartAllowance - time, track.GapTolerance) : track.GapTolerance);

    /// <summary>Whether a track with nothing at <paramref name="time"/> has ended rather than is waiting.</summary>
    public static bool Over(MediaSource source, TrackBuffer track, long time) =>
        source.ReadyState == MediaSourceReadyState.Ended && track.Highest.End <= time + track.GapTolerance;
}

/// <summary>A source buffer's video track, read from the random access point before the position.</summary>
internal sealed class SourceVideoFeed : IVideoFeed
{
    private readonly MediaSource _source;
    private readonly TrackBuffer _track;
    private TrackConfig _config;
    private CodedFrame? _last;
    private CodedFrame? _next; // found, and waiting for the decoder to be changed
    private long _target;
    private long _end; // how far what has been delivered reaches
    private byte[] _data = new byte[64 * 1024];
    private int _length;
    private long _pts;
    private long _duration;
    private bool _key;

    public SourceVideoFeed(MediaSource source, TrackBuffer track)
    {
        _source = source;
        _track = track;
        _config = track.Config;
    }

    public VideoCodecConfiguration Configuration => _config.Video!;

    public bool IsDisposable { get; private set; }

    public VideoPacket Current => new(_data.AsSpan(0, _length), new TimeSpan(_pts), new TimeSpan(_duration), _key);

    public FeedStatus Next()
    {
        lock (_source.Gate)
        {
            CodedFrame frame;
            if (_next is { Removed: false } next)
            {
                frame = next;
                _next = null;
            }
            else if (_last is null)
            {
                _next = null;
                int at = SourceFeed.Find(_track, _target);
                if (at < 0)
                {
                    // Past the end of an ended stream, the last picture is the one to show.
                    if (!SourceFeed.Over(_source, _track, _target) || _track.Count == 0 || _end > _target)
                    {
                        return NoFrame(_target);
                    }

                    at = _track.Count - 1;
                }

                frame = RandomAccessPoint(at);
                if (frame.Config != _config)
                {
                    return Restart(frame);
                }
            }
            else if (_track.IndexOf(_last) is int index and >= 0)
            {
                if (index + 1 >= _track.Count)
                {
                    return NoFrame(_end);
                }

                frame = _track[index + 1];
                if (frame.IsKey && frame.Pts > _end + _track.GapTolerance)
                {
                    return NoFrame(_end);
                }

                if (frame.Config != _config)
                {
                    return Restart(frame);
                }
            }
            else
            {
                // What was being read has been replaced or removed: find the new frames at this time.
                int at = _track.Find(_end, _track.GapTolerance);
                if (at < 0)
                {
                    return NoFrame(_end);
                }

                return Restart(RandomAccessPoint(at));
            }

            Copy(frame);
            return FeedStatus.Data;
        }
    }

    public void Seek(TimeSpan time)
    {
        lock (_source.Gate)
        {
            _target = Math.Max(0, time.Ticks);
            _end = 0;
            _last = _next = null;
        }
    }

    public void Dispose()
    {
    }

    private FeedStatus NoFrame(long time) => SourceFeed.Over(_source, _track, time) ? FeedStatus.Ended : FeedStatus.Waiting;

    private CodedFrame RandomAccessPoint(int at)
    {
        while (at > 0 && !_track[at].IsKey)
        {
            at--;
        }

        return _track[at];
    }

    private FeedStatus Restart(CodedFrame frame)
    {
        _config = frame.Config;
        _next = frame;
        return FeedStatus.Restart;
    }

    private void Copy(CodedFrame frame)
    {
        if (frame.Length > _data.Length)
        {
            _data = new byte[Math.Max(frame.Length, _data.Length * 2)];
        }

        frame.Data.AsSpan(0, frame.Length).CopyTo(_data);
        _length = frame.Length;
        _pts = frame.Pts;
        _duration = frame.End - frame.Pts;
        _key = frame.IsKey;
        IsDisposable = frame.IsDisposable;
        _last = frame;
        _end = Math.Max(_end, frame.End);
    }
}

/// <summary>
/// A source buffer's audio track as 48 kHz PCM on the presentation timeline. A decoder runs over each stretch of frames that
/// follow on from one another with one configuration; where a stretch ends, a new one starts a little before and drops what has
/// been heard already.
/// </summary>
internal sealed class SourceAudioFeed : IAudioFeed
{
    private const int Rate = 48_000;
    private const long Preroll = 100 * TimeSpan.TicksPerMillisecond;
    private const long Seam = 5 * TimeSpan.TicksPerMillisecond;
    private const long Sliver = TimeSpan.TicksPerMillisecond;
    private const int SkipFrames = 4096;

    private readonly MediaSource _source;
    private readonly TrackBuffer _track;
    private float[]? _discardBuffer;
    private StereoDecoder? _decoder;
    private long _position; // the next frame to deliver, at Rate
    private long _openedAt;
    private long _discard;
    private long _silence;
    private CursorDemuxer? _packets;
    private int _blockedAt = -1;

    public SourceAudioFeed(MediaSource source, TrackBuffer track)
    {
        _source = source;
        _track = track;
    }

    public int SampleRate => Rate;

    public int Channels => 2;

    public FeedStatus Read(Span<float> destination, out int frames)
    {
        frames = 0;
        int room = destination.Length / Channels;
        if (_silence > 0)
        {
            frames = (int)Math.Min(room, _silence);
            destination[..(frames * Channels)].Clear();
            _silence -= frames;
            _position += frames;
            return FeedStatus.Data;
        }

        if (_decoder is null)
        {
            FeedStatus status = Open();
            if (status != FeedStatus.Data || _silence > 0 || _decoder is null)
            {
                return status;
            }
        }

        try
        {
            if (_discard > 0)
            {
                // A piece at a time, so a long skip can be abandoned.
                _discardBuffer ??= new float[SkipFrames * Channels];
                int skipped = _decoder!.Read(_discardBuffer.AsSpan(0, (int)Math.Min(SkipFrames, _discard) * Channels));
                _discard -= skipped;
                if (skipped <= 0)
                {
                    Finish();
                }

                return FeedStatus.Data;
            }

            frames = _decoder!.Read(destination[..(room * Channels)]);

            // A last packet may hold more than its stated duration (the end of an MP4 track); the rest is not played.
            if (_packets is { Over: true } over)
            {
                frames = (int)Math.Clamp(Frames(over.End) - _position, 0, frames);
            }
        }
        catch (Exception e) when (e is AudioFormatException and not UnsupportedAudioFormatException or InvalidDataException)
        {
            // Damaged sound is silence; the next stretch starts after it.
            frames = 0;
        }

        _position += frames;
        if (frames == 0)
        {
            Finish();
        }

        return FeedStatus.Data;
    }

    public void Seek(TimeSpan time)
    {
        Close();
        _position = Frames(Math.Max(0, time.Ticks));
        _silence = _discard = 0;
        _blockedAt = -1;
    }

    public void Dispose() => Close();

    private static long Frames(long ticks) => (long)Math.Round((double)ticks * Rate / TimeSpan.TicksPerSecond);

    private static long Ticks(long frames) => (long)Math.Round((double)frames * TimeSpan.TicksPerSecond / Rate);

    private static bool Follows(CodedFrame previous, CodedFrame next) =>
        Math.Abs(next.Pts - previous.End) <= Seam
        && (next.Config == previous.Config || next.Config.Matches(previous.Config.Track));

    private void Close()
    {
        _decoder?.Dispose();
        _decoder = null;
    }

    // The decoder has given all it will.
    private void Finish()
    {
        // OneAudio 1.9.0: an Opus decoder stays ended once its source has returned false, so a decoder is never resumed.
        // Once that is fixed, a source that only ran dry may carry on with the same decoder.
        Close();
        _discard = 0;
        if (_position > _openedAt)
        {
            return;
        }

        // Nothing came of it. Move on past what cannot be decoded, or else wait for more data.
        lock (_source.Gate)
        {
            long now = Ticks(_position);
            int at = SourceFeed.Find(_track, now + Sliver);
            if (at >= 0 && at + 1 < _track.Count)
            {
                long resume = _track[at].Pts > now + Sliver ? _track[at].Pts : _track[at].End;
                _silence = Math.Max(1, Frames(resume) - _position);
            }
            else
            {
                _blockedAt = _source.Version;
            }
        }
    }

    private FeedStatus Open()
    {
        CursorDemuxer packets;
        long start;
        lock (_source.Gate)
        {
            long now = Ticks(_position);
            int at = SourceFeed.Find(_track, now + Sliver);
            if (at < 0 || _blockedAt == _source.Version)
            {
                return _source.ReadyState == MediaSourceReadyState.Ended && (at < 0 ? SourceFeed.Over(_source, _track, now) : at + 1 >= _track.Count)
                    ? FeedStatus.Ended
                    : FeedStatus.Waiting;
            }

            CodedFrame frame = _track[at];
            if (frame.Pts > now + Seam)
            {
                _silence = Frames(frame.Pts) - _position;
                return FeedStatus.Data;
            }

            int first = at;
            while (first > 0 && frame.Pts - _track[first - 1].Pts <= Preroll && Follows(_track[first - 1], _track[first]))
            {
                first--;
            }

            packets = new CursorDemuxer(_source, _track, _track[first]);

            // The first Vorbis packet of a stream only primes the decoder; the sound starts with the second.
            start = _track[first].Config.Track.Codec == RecursiveAI.OneMedia.CodecId.Vorbis && first + 1 < _track.Count ? _track[first + 1].Pts : _track[first].Pts;
        }

        _openedAt = _position;
        try
        {
            IAudioDecoder decoder = (_source.Options.AudioDecoder ?? OpenDecoder)(packets, packets.Track);
            _decoder = new StereoDecoder(decoder);
            _packets = packets;
        }
        catch (Exception e) when (e is AudioFormatException and not UnsupportedAudioFormatException or InvalidDataException)
        {
            Finish();
            return FeedStatus.Data;
        }

        _discard = _position - Frames(start);
        if (_discard < 0)
        {
            _silence = -_discard;
            _discard = 0;
        }

        return FeedStatus.Data;
    }

    private static IAudioDecoder OpenDecoder(IDemuxer demuxer, MediaTrack track)
    {
        var source = new UntrimmedPacketSource(MediaTrackPacketSource.Create(demuxer, track));
        return MediaAudioExtensions.CreateRegistry().GetCodec(source.Codec).CreateDecoder(source, new AudioLimits());
    }

    /// <summary>The packets of one stretch of a track buffer, as a container would give them.</summary>
    private sealed class CursorDemuxer : IDemuxer
    {
        private readonly MediaSource _source;
        private readonly TrackBuffer _buffer;
        private CodedFrame? _previous;
        private CodedFrame? _next;
        private byte[] _data = new byte[4096];

        public CursorDemuxer(MediaSource source, TrackBuffer buffer, CodedFrame first)
        {
            _source = source;
            _buffer = buffer;
            _next = first;
            MediaTrack track = first.Config.Track;
            Format = first.Config.Container;

            // Placement and trimming are done by presentation time, so the container's own are taken away.
            Track = track with { Edit = default, DurationIsPartial = true };
            Tracks = [.. Enumerable.Range(0, track.Index).Select(i => track with { Index = i }), Track];
        }

        public MediaTrack Track { get; }

        /// <summary>Where the last packet given ends.</summary>
        public long End { get; private set; }

        /// <summary>No packet followed the last one.</summary>
        public bool Over { get; private set; }

        public MediaFormatId Format { get; }

        public IReadOnlyList<MediaTrack> Tracks { get; }

        public MediaTime Duration => MediaTime.Unknown;

        public DefectLog Defects { get; } = new(MediaLimits.Default);

        public bool CanSeek => false;

        public void SetTrackEnabled(int trackIndex, bool enabled)
        {
        }

        public bool TryReadPacket(out RecursiveAI.OneMedia.PacketView packet)
        {
            packet = default;
            lock (_source.Gate)
            {
                CodedFrame? frame = _next;
                _next = null;
                if (frame is null)
                {
                    int index = _previous is null ? -1 : _buffer.IndexOf(_previous);
                    if (index < 0 || index + 1 >= _buffer.Count || !Follows(_previous!, _buffer[index + 1]))
                    {
                        Over = true;
                        return false;
                    }

                    frame = _buffer[index + 1];
                }

                if (frame.Removed)
                {
                    return false;
                }

                _previous = frame;
                End = frame.End;
                if (frame.Length > _data.Length)
                {
                    _data = new byte[Math.Max(frame.Length, _data.Length * 2)];
                }

                frame.Data.AsSpan(0, frame.Length).CopyTo(_data);
                var info = new PacketInfo(
                    Track.Index,
                    MediaTime.FromTimeSpan(new TimeSpan(frame.Pts)),
                    MediaTime.FromTimeSpan(new TimeSpan(frame.Dts)),
                    MediaTime.FromTimeSpan(new TimeSpan(frame.End - frame.Pts)),
                    PacketAttributes.Keyframe,
                    default,
                    frame.Length,
                    frame.DiscardPadding);
                packet = new RecursiveAI.OneMedia.PacketView(info, _data.AsSpan(0, frame.Length));
                return true;
            }
        }

        public MediaTime Seek(MediaTime target, SeekMode mode = SeekMode.PreviousKeyframe) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    /// <summary>A packet source that keeps the codec from dropping its delay, so output sample 0 is the first packet's time.</summary>
    private sealed class UntrimmedPacketSource(IPacketSource inner) : IPacketSource
    {
        private readonly ReadOnlyMemory<byte> _config = WithoutPreSkip(inner);

        public OneAudio.CodecId Codec => inner.Codec;

        public long LengthFrames => -1;

        public bool CanSeek => false;

        public ReadOnlyMemory<byte> CodecConfig => _config;

        public int SampleRate => inner.SampleRate;

        public int Channels => inner.Channels;

        public int TimeScale => inner.TimeScale;

        public int PrimingFrames => 0;

        public bool TryReadPacket(out OneAudio.PacketView packet) => inner.TryReadPacket(out packet);

        public void SeekToFrame(long frame, out long startFrame) => throw new NotSupportedException();

        public void Dispose() => inner.Dispose();

        // RFC 7845 §5.1: the pre-skip is the two bytes at offset 10 of the identification header.
        private static ReadOnlyMemory<byte> WithoutPreSkip(IPacketSource inner)
        {
            if (inner.Codec.Name != "opus" || !inner.CodecConfig.Span.StartsWith("OpusHead"u8) || inner.CodecConfig.Length < 12)
            {
                return inner.CodecConfig;
            }

            byte[] head = inner.CodecConfig.ToArray();
            head[10] = head[11] = 0;
            return head;
        }
    }
}
