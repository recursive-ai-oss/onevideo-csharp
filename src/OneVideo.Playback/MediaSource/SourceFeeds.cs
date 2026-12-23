using OneAudio;
using OneAudio.Aac;
using OneAudio.Mp3;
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

    public bool IsHidden { get; private set; }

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

    // The key flag is all that decides where decoding can start. That would not do for WebM alpha, whose two streams have their
    // own keyframes and need both (alpha does not come through a source buffer yet).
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
        IsHidden = frame.IsHidden;
        _last = frame;
        _end = Math.Max(_end, frame.End);
    }
}

/// <summary>
/// A source buffer's audio track as 48 kHz PCM on the presentation timeline. A decoder runs over each stretch of frames that
/// follow on from one another with one configuration; where a stretch ends, a new one starts a little before and drops what has
/// been heard already. Where newer sound was appended over older, the two are cross-faded.
/// </summary>
internal sealed class SourceAudioFeed : IAudioFeed
{
    private const int Rate = 48_000;
    private const long Preroll = TrackBuffer.Preroll;
    private const long Seam = TrackBuffer.Seam;
    private const int FadeFrames = 1024; // one AAC block, which is as long as a decoder started cold takes to come up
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
    private long _muteUntil; // the end of an encoder's delay at the start of a stream, which decodes to nothing meant to be heard
    private CursorDemuxer? _packets;
    private int _blockedAt = -1;
    private float[]? _tail; // the end of what was replaced, mixed into the start of what replaced it
    private long _tailAt;
    private int _tailFrames;
    private TrackConfig? _config; // of the stretch being decoded
    private TrackConfig? _reopened;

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
                else
                {
                    CheckSignalling();
                }

                return FeedStatus.Data;
            }

            frames = _decoder!.Read(destination[..(room * Channels)]);

            // Sound appended over this stretch takes over at a time of its own.
            if (_packets?.SpliceAt(Ticks(_position)) is long splice)
            {
                long until = Math.Max(0, Frames(splice) - _position);
                if (until <= frames)
                {
                    int allowed = (int)until;
                    Mix(destination[..(allowed * Channels)]);
                    CaptureTail(destination[(allowed * Channels)..(frames * Channels)]);
                    _tailAt = Frames(splice);
                    _position += allowed;
                    frames = allowed;
                    Close();
                    return FeedStatus.Data;
                }
            }

            // A last packet may hold more than its stated duration (the end of an MP4 track); the rest is not played.
            else if (_packets is { Over: true } over)
            {
                frames = (int)Math.Clamp(Frames(over.End) - _position, 0, frames);
            }
        }
        catch (Exception e) when (e is AudioFormatException and not UnsupportedAudioFormatException or InvalidDataException)
        {
            // Damaged sound is silence; the next stretch starts after it.
            frames = 0;
        }

        destination[..((int)Math.Clamp(_muteUntil - _position, 0, frames) * Channels)].Clear();
        Mix(destination[..(frames * Channels)]);
        _position += frames;
        if (frames == 0)
        {
            Finish();
        }
        else
        {
            CheckSignalling();
        }

        return FeedStatus.Data;
    }

    public void Seek(TimeSpan time)
    {
        Close();
        _position = Frames(Math.Max(0, time.Ticks));
        _silence = _discard = 0;
        _blockedAt = -1;
        _tailFrames = 0;
        _reopened = null;
    }

    public void Dispose() => Close();

    private static long Frames(long ticks) => (long)Math.Round((double)ticks * Rate / TimeSpan.TicksPerSecond);

    private static long Ticks(long frames) => (long)Math.Round((double)frames * TimeSpan.TicksPerSecond / Rate);

    private static bool Follows(CodedFrame previous, CodedFrame next) =>
        !previous.Cut && next.Trim == 0 && next.Lead.Length == 0
        && Math.Abs(next.Pts - previous.End) <= Seam
        && (next.Config == previous.Config || next.Config.Matches(previous.Config.Track));

    private void Close()
    {
        _decoder?.Dispose();
        _decoder = null;
    }

    // A config that does not announce SBR (implicit HE-AAC) is judged by the packets there are when the decoder is opened. If it
    // shows later, a new decoder sees it.
    private void CheckSignalling()
    {
        if (_decoder?.Inner is AacDecoder { SbrDataIgnored: true } && _reopened != _config)
        {
            _reopened = _config;
            Close();
            _discard = 0;
        }
    }

    // Decodes on past a splice, to have something to fade from.
    private void CaptureTail(ReadOnlySpan<float> decoded)
    {
        _tail ??= new float[FadeFrames * Channels];
        int count = Math.Min(FadeFrames, decoded.Length / Channels);
        decoded[..(count * Channels)].CopyTo(_tail);
        while (count < FadeFrames)
        {
            int read = _decoder!.Read(_tail.AsSpan(count * Channels));
            if (read <= 0)
            {
                break;
            }

            count += read;
        }

        _tailFrames = count;
    }

    // Fades from the tail into what is about to be delivered at the position.
    private void Mix(Span<float> block)
    {
        long from = _position - _tailAt;
        if (_tailFrames == 0 || from < 0 || from >= _tailFrames)
        {
            return;
        }

        int count = (int)Math.Min(block.Length / Channels, _tailFrames - from);
        for (int i = 0; i < count; i++)
        {
            int at = (int)from + i;
            float gain = (at + 1f) / (_tailFrames + 1f);
            for (int c = 0; c < Channels; c++)
            {
                int s = (i * Channels) + c;
                block[s] = (_tail![(at * Channels) + c] * (1 - gain)) + (block[s] * gain);
            }
        }
    }

    // The decoder has given all it will.
    private void Finish()
    {
        // OneAudio's Opus and Vorbis decoders stay ended once their source has returned false (still so in 1.9.1), so a
        // decoder is never resumed: the next data gets a new one.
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
        bool streamStart;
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

            CodedFrame head = _track[first];
            packets = new CursorDemuxer(_source, _track, head);
            _config = head.Config;

            streamStart = head.Lead.Length == 0 && head.Pts - head.Trim <= Sliver;

            // Where the decoder's output starts: before the frame by what is cut from it and by the packets that lead to it.
            start = head.Pts - head.Trim;
            foreach (CodedFrame lead in head.Lead)
            {
                start -= lead.Full;
            }

            // The first Vorbis packet of a stream only primes the decoder; the sound starts with the second.
            if (head.Config.Track.Codec == RecursiveAI.OneMedia.CodecId.Vorbis)
            {
                CodedFrame? primer = head.Lead.Length > 0 ? head.Lead[0] : first + 1 < _track.Count ? head : null;
                start += primer is null ? 0 : primer.Full;
            }
        }

        _openedAt = _position;
        _muteUntil = streamStart && packets.PreSkip > 0 ? Frames(start) + packets.PreSkip : 0;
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

    internal static IAudioDecoder OpenDecoder(IDemuxer demuxer, MediaTrack track)
    {
        // MP3 is decoded from a stream of bytes, and its frames are one.
        if (track.Codec == RecursiveAI.OneMedia.CodecId.Mp3)
        {
            return Mp3Decoder.Open(new PacketStream(demuxer), new AudioLimits());
        }

        var source = new UntrimmedPacketSource(MediaTrackPacketSource.Create(demuxer, track));
        return MediaAudioExtensions.CreateRegistry().GetCodec(source.Codec).CreateDecoder(source, new AudioLimits());
    }

    /// <summary>The packets of one stretch of a track buffer, as a container would give them.</summary>
    private sealed class CursorDemuxer : IDemuxer
    {
        // More than a decoder reads ahead of what it has given out.
        private const int Remembered = 320;

        private readonly MediaSource _source;
        private readonly TrackBuffer _buffer;
        private readonly Queue<CodedFrame> _given = new();
        private readonly CodedFrame _head;
        private CodedFrame? _previous;
        private CodedFrame? _cut; // the stretch ends with this frame; its tail follows
        private int _lead;
        private int _tail;
        private int _version = -1;
        private long? _splice;
        private byte[] _data = new byte[4096];

        public CursorDemuxer(MediaSource source, TrackBuffer buffer, CodedFrame first)
        {
            _source = source;
            _buffer = buffer;
            _head = first;
            MediaTrack track = first.Config.Track;
            Format = first.Config.Container;

            // Placement and trimming are done by presentation time, so the container's own are taken away.
            // So is an Opus decoder's own trimming of the pre-skip its setup names, which the frames' times allow for already.
            (CodecConfiguration setup, PreSkip) = WithoutPreSkip(track);
            Track = track with { Edit = default, DurationIsPartial = true, Configuration = setup };
            Tracks = [.. Enumerable.Range(0, track.Index).Select(i => track with { Index = i }), Track];
        }

        public MediaTrack Track { get; }

        /// <summary>The Opus pre-skip, in frames at 48 kHz; else 0.</summary>
        public int PreSkip { get; }

        /// <summary>Where the last frame of the buffer given ends.</summary>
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

        /// <summary>
        /// Where this stretch has to stop: where a frame of it was cut short, or removed with <paramref name="now"/> not yet
        /// past it. Null while what it was given still stands.
        /// </summary>
        public long? SpliceAt(long now)
        {
            lock (_source.Gate)
            {
                if (_version != _source.Version)
                {
                    _version = _source.Version;
                    foreach (CodedFrame frame in _given)
                    {
                        long? at = frame.Cut ? frame.End : frame.Removed && frame.Pts >= now ? frame.Pts : null;
                        if (at < (_splice ?? long.MaxValue) - Sliver)
                        {
                            _splice = at;
                        }
                    }
                }

                return _cut is { } cut && !(_splice < cut.End - Sliver) ? cut.End : _splice;
            }
        }

        // The setup as Matroska carries it (RFC 7845 §5.1, little-endian at offset 10 of "OpusHead") or as MP4's dOps does
        // (big-endian at offset 2).
        private static (CodecConfiguration Setup, int PreSkip) WithoutPreSkip(MediaTrack track)
        {
            ReadOnlySpan<byte> data = track.Configuration.Data.Span;
            bool head = data.StartsWith("OpusHead"u8);
            int at = head ? 10 : 2;
            if (track.Codec != RecursiveAI.OneMedia.CodecId.Opus || data.Length < at + 2)
            {
                return (track.Configuration, 0);
            }

            byte[] copy = data.ToArray();
            int preSkip = head ? copy[at] | (copy[at + 1] << 8) : (copy[at] << 8) | copy[at + 1];
            copy[at] = copy[at + 1] = 0;
            return (track.Configuration with { Data = copy }, preSkip);
        }

        public bool TryReadPacket(out RecursiveAI.OneMedia.PacketView packet)
        {
            packet = default;
            lock (_source.Gate)
            {
                CodedFrame? frame = Following(out bool main);
                if (frame is null || frame.Removed)
                {
                    Over = true;
                    return false;
                }

                Over = false;
                if (main)
                {
                    _previous = frame;
                    End = frame.End;
                    _given.Enqueue(frame);
                    if (_given.Count > Remembered)
                    {
                        _given.Dequeue();
                    }

                    if (frame.Cut)
                    {
                        _cut = frame;
                    }
                }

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

        // The packets that lead to the first frame, the frames that follow on from it, then what followed a cut one.
        private CodedFrame? Following(out bool main)
        {
            main = false;
            if (_previous is null)
            {
                if (_lead < _head.Lead.Length)
                {
                    return _head.Lead[_lead++];
                }

                main = true;
                return _head;
            }

            if (_cut is null && _previous.Cut)
            {
                _cut = _previous;
            }

            if (_cut is { } cut)
            {
                return _tail < cut.Tail.Length ? cut.Tail[_tail++] : null;
            }

            int index = _buffer.IndexOf(_previous);
            if (index < 0 || index + 1 >= _buffer.Count || !Follows(_previous, _buffer[index + 1]))
            {
                return null;
            }

            main = true;
            return _buffer[index + 1];
        }

        public MediaTime Seek(MediaTime target, SeekMode mode = SeekMode.PreviousKeyframe) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    /// <summary>The packets' bytes end to end.</summary>
    private sealed class PacketStream(IDemuxer demuxer) : Stream
    {
        private byte[] _data = new byte[2048];
        private int _start;
        private int _end;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_start == _end)
            {
                if (!demuxer.TryReadPacket(out RecursiveAI.OneMedia.PacketView packet))
                {
                    return 0;
                }

                if (packet.Data.Length > _data.Length)
                {
                    _data = new byte[Math.Max(packet.Data.Length, 2 * _data.Length)];
                }

                packet.Data.CopyTo(_data);
                (_start, _end) = (0, packet.Data.Length);
            }

            int length = Math.Min(buffer.Length, _end - _start);
            _data.AsSpan(_start, length).CopyTo(buffer);
            _start += length;
            return length;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                demuxer.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>A packet source that keeps the codec from dropping its delay, so output sample 0 is the first packet's time.</summary>
    private sealed class UntrimmedPacketSource(IPacketSource inner) : IPacketSource
    {
        public OneAudio.CodecId Codec => inner.Codec;

        public long LengthFrames => -1;

        public bool CanSeek => false;

        public ReadOnlyMemory<byte> CodecConfig => inner.CodecConfig;

        public int SampleRate => inner.SampleRate;

        public int Channels => inner.Channels;

        public int TimeScale => inner.TimeScale;

        public int PrimingFrames => 0;

        public bool TryReadPacket(out OneAudio.PacketView packet) => inner.TryReadPacket(out packet);

        public void SeekToFrame(long frame, out long startFrame) => throw new NotSupportedException();

        public void Dispose() => inner.Dispose();
    }
}
