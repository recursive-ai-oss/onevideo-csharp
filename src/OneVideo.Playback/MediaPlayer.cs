using System.Diagnostics.CodeAnalysis;
using OneAudio.Devices;
using RecursiveAI.OneMedia;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>
/// Plays a video with its sound, behaving as the WHATWG HTML media element does: the same states, ready states and events.
/// </summary>
/// <remarks>
/// <para>
/// A player is used from one thread. Call <see cref="Update"/> regularly (once per rendered frame): it moves the position,
/// changes states and raises <see cref="Event"/>, always on that thread. Then ask <see cref="TryGetFrame"/> for the picture.
/// </para>
/// <para>
/// The position follows the audio device when there is sound, and <see cref="MediaPlayerOptions.Clock"/> otherwise.
/// </para>
/// </remarks>
public sealed partial class MediaPlayer : IDisposable
{
    private const double MinRate = 0.0625;
    private const double MaxRate = 16;
    private static readonly TimeSpan TimeUpdateInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StalledAfter = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(1);

    private readonly MediaPlayerOptions _options;
    private readonly Queue<MediaPlayerEvent> _events = new(32);

    private IMediaSource? _source;
    private VideoPipeline? _video;
    private AudioPipeline? _audio;
    private AudioOutput? _output;
    private Worker? _videoWorker;
    private Worker? _audioWorker;
    private MediaTimeRange[] _ranges = [];

    private TimeSpan _position;
    private long _stamp;
    private long _lastTimeUpdate;
    private long _waitingSince = -1;
    private bool _stalledRaised;
    private bool _primed;
    private bool _loadedData;
    private bool _keyframeSeek;
    private bool _audioSeekPending;
    private bool _deviceLost;
    private bool _endReached;
    private bool _disposed;
    private double _rate = 1;
    private double _volume = 1;
    private bool _muted;

    /// <summary>Creates a player with nothing open.</summary>
    /// <param name="options">Decoders, audio and clock.</param>
    public MediaPlayer(MediaPlayerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Decoders);
        _options = options;
        _stamp = options.Clock.GetTimestamp();
    }

    /// <summary>A media element event, raised from <see cref="Update"/>.</summary>
    public event Action<MediaPlayerEvent>? Event;

    /// <summary>How much is ready.</summary>
    public MediaReadyState ReadyState { get; private set; }

    /// <summary>True until <see cref="Play"/>, and again after <see cref="Pause"/> or the end.</summary>
    public bool Paused { get; private set; } = true;

    /// <summary>True from a seek until the picture and sound at its position are ready.</summary>
    public bool Seeking { get; private set; }

    /// <summary>The position is at the end and the player is not looping.</summary>
    public bool Ended { get; private set; }

    /// <summary>The fatal error, if one happened.</summary>
    public MediaError? Error { get; private set; }

    /// <summary>The duration, or null while unknown.</summary>
    public TimeSpan? Duration { get; private set; }

    /// <summary>The playback position. Setting it seeks exactly.</summary>
    public TimeSpan CurrentTime
    {
        get
        {
            Tick();
            return _position;
        }

        set => Seek(value);
    }

    /// <summary>True when the source has a video track.</summary>
    public bool HasVideo => _video is not null;

    /// <summary>True when the source has a sound track that is being played.</summary>
    public bool HasAudio => _audio is not null;

    /// <summary>Display width in square pixels after rotation, or 0.</summary>
    public int VideoWidth { get; private set; }

    /// <summary>Display height in square pixels after rotation, or 0.</summary>
    public int VideoHeight { get; private set; }

    /// <summary>Clockwise rotation the renderer applies to frames: 0, 90, 180 or 270.</summary>
    public int RotationDegrees { get; private set; }

    /// <summary>Restart from the beginning on reaching the end.</summary>
    public bool Loop { get; set; }

    /// <summary>Speed: 0, or from 0.0625 to 16. Sound is silent outside 0.25 to 4. The pitch moves with the speed.</summary>
    /// <exception cref="NotSupportedException">The rate is outside the supported range.</exception>
    public double PlaybackRate
    {
        get => _rate;
        set
        {
            ThrowIfDisposed();
            if (value != 0 && !(value >= MinRate && value <= MaxRate))
            {
                throw new NotSupportedException($"Playback rate {value} is not supported.");
            }

            if (value == _rate)
            {
                return;
            }

            Tick();
            _rate = value;
            if (value > 0)
            {
                _audio?.Seek(_position, value);
            }

            SyncOutput();
            Raise(MediaPlayerEvent.RateChange);
        }
    }

    /// <summary>Loudness from 0 to 1.</summary>
    public double Volume
    {
        get => _volume;
        set
        {
            ThrowIfDisposed();
            if (!(value >= 0 && value <= 1))
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            if (value != _volume)
            {
                _volume = value;
                SyncOutput();
                Raise(MediaPlayerEvent.VolumeChange);
            }
        }
    }

    /// <summary>Silences without changing <see cref="Volume"/>.</summary>
    public bool Muted
    {
        get => _muted;
        set
        {
            ThrowIfDisposed();
            if (value != _muted)
            {
                _muted = value;
                SyncOutput();
                Raise(MediaPlayerEvent.VolumeChange);
            }
        }
    }

    /// <summary>The stretches of the media that can be played without waiting.</summary>
    public IReadOnlyList<MediaTimeRange> Buffered => _ranges;

    /// <summary>The stretches that can be sought to.</summary>
    public IReadOnlyList<MediaTimeRange> Seekable => _mse is null ? _ranges : _seekable;

    /// <summary>Frame counts for the open source.</summary>
    public VideoPlaybackQuality Quality => _video?.Quality ?? default;

    /// <summary>The audio device, for its state, counters and selection; null without sound. The player owns it.</summary>
    public AudioOutputDevice? AudioOutput => _output?.Device;

    private bool Advancing => !Paused && !Seeking && !Ended && Error is null && ReadyState >= MediaReadyState.HaveFutureData;

    /// <summary>Opens a file, replacing what was open. Failures set <see cref="Error"/> and raise the error event.</summary>
    /// <param name="path">The file.</param>
    public void Open(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Load(() => FileMediaSource.Open(path));
    }

    /// <summary>Opens a seekable stream, replacing what was open.</summary>
    /// <param name="stream">The media; read from the decoding threads until the player closes it.</param>
    /// <param name="leaveOpen">Leave the stream open afterwards.</param>
    public void Open(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Load(() => new StreamMediaSource(stream, leaveOpen));
    }

    /// <summary>Stops and forgets the source. Events not yet raised are discarded, and the rate returns to 1.</summary>
    public void Close()
    {
        ThrowIfDisposed();
        bool had = _video is not null || _audio is not null || _mse is not null || Error is not null;
        bool abort = had && Error?.Code != MediaErrorCode.SourceNotSupported;
        bool moved = had && _position != TimeSpan.Zero;
        bool rateChanged = _rate != 1;
        Release();
        Reset();
        _events.Clear();
        if (abort)
        {
            Raise(MediaPlayerEvent.Abort);
        }

        if (had)
        {
            Raise(MediaPlayerEvent.Emptied);
        }

        if (moved)
        {
            Raise(MediaPlayerEvent.TimeUpdate);
        }

        if (rateChanged)
        {
            _rate = 1;
            Raise(MediaPlayerEvent.RateChange);
        }
    }

    /// <summary>Starts or resumes playback; from the end, starts over.</summary>
    public void Play()
    {
        ThrowIfDisposed();
        if (Error?.Code == MediaErrorCode.SourceNotSupported)
        {
            return;
        }

        Tick();
        if (Ended)
        {
            Seek(TimeSpan.Zero);
        }

        _output?.Start();
        if (!Paused)
        {
            return;
        }

        Paused = false;
        Raise(MediaPlayerEvent.Play);
        Raise(ReadyState >= MediaReadyState.HaveFutureData ? MediaPlayerEvent.Playing : MediaPlayerEvent.Waiting);
        SyncOutput();
    }

    /// <summary>Holds the position.</summary>
    public void Pause()
    {
        ThrowIfDisposed();
        Tick();
        if (Paused)
        {
            return;
        }

        Paused = true;
        SyncOutput();
        Raise(MediaPlayerEvent.TimeUpdate);
        Raise(MediaPlayerEvent.Pause);
    }

    /// <summary>Moves the position. A new seek replaces one still in progress.</summary>
    /// <param name="time">Where to; limited to the media.</param>
    /// <param name="precision">Exact, or the keyframe before, which is quicker.</param>
    public void Seek(TimeSpan time, SeekPrecision precision = SeekPrecision.Exact)
    {
        ThrowIfDisposed();
        if (ReadyState == MediaReadyState.HaveNothing || Error is not null)
        {
            // HTML's default playback start position: a media source often loads after the page has chosen where to start.
            _startAt = _mse is not null && Error is null ? time : null;
            return;
        }

        Tick();
        TimeSpan duration = Duration ?? TimeSpan.MaxValue;
        _position = time < TimeSpan.Zero ? TimeSpan.Zero : time > duration ? duration : time;
        bool wasPlaying = Advancing;
        Seeking = true;
        Ended = false;
        _endReached = false;
        _primed = false;
        _keyframeSeek = precision == SeekPrecision.Keyframe && _video is not null;
        _video?.Seek(_position, precision);
        _audioSeekPending = _keyframeSeek && _audio is not null;
        if (!_audioSeekPending)
        {
            _audio?.Seek(_position, _rate);
        }

        ReadyState = MediaReadyState.HaveMetadata;
        SyncOutput();
        Raise(MediaPlayerEvent.Seeking);
        if (wasPlaying)
        {
            Raise(MediaPlayerEvent.Waiting);
        }

        Wake();
    }

    /// <summary>Moves the position and states forward to now and raises the events that follow.</summary>
    public void Update()
    {
        if (_disposed)
        {
            return;
        }

        Tick();
        UpdateSource();
        if (_disposed)
        {
            return;
        }

        Pump();
        if (Evaluate())
        {
            // A loop seek: decode for the new position as well.
            Pump();
            Evaluate();
        }

        for (int pending = _events.Count; pending > 0 && !_disposed && _events.Count > 0; pending--)
        {
            Event?.Invoke(_events.Dequeue());
        }
    }

    /// <summary>
    /// The frame to show now: the latest one due at the current position, or while seeking the previous one until the new one is
    /// decoded. The caller disposes it.
    /// </summary>
    /// <param name="frame">The frame.</param>
    /// <returns>False when there is no picture.</returns>
    public bool TryGetFrame([NotNullWhen(true)] out VideoFrame? frame)
    {
        ThrowIfDisposed();
        Tick();
        if (_video is not null && _video.Advance(_position))
        {
            _videoWorker?.Wake();
        }

        frame = _video?.Take();
        return frame is not null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            Release();
            _events.Clear();
        }
    }

    // Takes ownership of the feeds, also when it fails.
    internal void Open(IVideoFeed? video, IAudioFeed? audio, TimeSpan? duration)
    {
        Close();
        Raise(MediaPlayerEvent.LoadStart);
        try
        {
            Attach(video, audio, duration);
        }
        catch (Exception e)
        {
            Fail(e, loading: true);
        }
    }

    private void Load(Func<IMediaSource> open)
    {
        Close();
        Raise(MediaPlayerEvent.LoadStart);
        FileVideoFeed? video = null;
        FileAudioFeed? audio = null;
        MediaFile? file = null;
        try
        {
            _source = open();
            var options = new MediaOpenOptions { LeaveOpen = true };
            file = MediaFile.Open(_source, options: options);
            MediaTrack? videoTrack = file.Video;
            MediaTrack? audioTrack = _options.Audio ? file.Audio : null;
            TimeSpan? duration = file.Duration;
            int rotation = 0;
            if (videoTrack is not null)
            {
                var feed = new FileVideoFeed(file, videoTrack);
                video = feed;
                rotation = feed.RotationDegrees;
                file = null;
            }

            if (audioTrack is not null)
            {
                // Audio reads through its own demuxer.
                IMediaSource source = _source;
                audio = new FileAudioFeed(() => MediaFile.Open(source, options: options), audioTrack.Index);
            }

            RotationDegrees = rotation;
            (FileVideoFeed? v, FileAudioFeed? a) = (video, audio);
            (video, audio) = (null, null);
            Attach(v, a, duration);
        }
        catch (Exception e)
        {
            video?.Dispose();
            audio?.Dispose();
            Fail(e, loading: true);
        }
        finally
        {
            file?.Dispose();
        }
    }

    private void Attach(IVideoFeed? video, IAudioFeed? audio, TimeSpan? duration)
    {
        if (!_options.Audio)
        {
            audio?.Dispose();
            audio = null;
        }

        try
        {
            if (video is null && audio is null)
            {
                throw new UnsupportedVideoException("a source with no playable track");
            }

            if (video is not null)
            {
                VideoCodecConfiguration configuration = video.Configuration;
                IVideoDecoder decoder = _options.Decoders.Create(configuration, _options.DecoderOptions);
                _video = new VideoPipeline(
                    video, decoder, _options.VideoQueueLength, changed => _options.Decoders.Create(changed, _options.DecoderOptions));
                video = null;
                SetSize(configuration.Width, configuration.Height, configuration.PixelAspectRatio);
            }

            if (audio is not null)
            {
                _audio = new AudioPipeline(audio, new ResamplingRateProcessor());
                audio = null;
                _audio.PadUntil = _video is null ? TimeSpan.Zero : TimeSpan.FromTicks(-1);
                _audio.Seek(TimeSpan.Zero, _rate == 0 ? 1 : _rate);
                _output = new AudioOutput(_audio, _options.AudioBackend, _options.Clock);
                if (!Paused)
                {
                    // Play() came before there was sound to start: a media source loads later.
                    _output.Start();
                }
            }
        }
        finally
        {
            video?.Dispose();
            audio?.Dispose();
        }

        Duration = duration;
        _ranges = _mse is null && duration is { } d ? [new MediaTimeRange(TimeSpan.Zero, d)] : [];
        ReadyState = MediaReadyState.HaveMetadata;
        SyncOutput();
        if (duration is not null)
        {
            Raise(MediaPlayerEvent.DurationChange);
        }

        if (_video is not null)
        {
            Raise(MediaPlayerEvent.Resize);
        }

        Raise(MediaPlayerEvent.LoadedMetadata);
        if (_mse is null)
        {
            Raise(MediaPlayerEvent.Progress);
            Raise(MediaPlayerEvent.Suspend);
        }

        if (!_options.DecodeOnCallerThread)
        {
            if (_video is not null)
            {
                _videoWorker = new Worker("OneVideo decode", _video.Step);
            }

            if (_audio is not null)
            {
                _audioWorker = new Worker("OneVideo audio", _audio.Step);
            }
        }
    }

    private void Fail(Exception e, bool loading)
    {
        if (Error is not null)
        {
            return;
        }

        // HTML: whatever stops a source from loading, unreadable included, is "not supported"; later failures say which kind.
        MediaErrorCode code = loading ? MediaErrorCode.SourceNotSupported
            : e is IOException or UnauthorizedAccessException ? MediaErrorCode.Network : MediaErrorCode.Decode;
        Error = new MediaError(code, e.Message, e);
        Seeking = false;
        SyncOutput();
        Raise(MediaPlayerEvent.Error);
    }

    // Moves the position to now. Every entry point calls this before it changes anything the position depends on.
    private void Tick()
    {
        long now = _options.Clock.GetTimestamp();
        TimeSpan elapsed = _options.Clock.GetElapsedTime(_stamp, now);
        _stamp = now;
        bool lost = _output?.Lost ?? false;
        if (_deviceLost && !lost)
        {
            // The device is back: start its sound again from where the picture got to.
            _audio?.Seek(_position, _rate);
        }

        _deviceLost = lost;
        if (!Advancing)
        {
            return;
        }

        TimeSpan before = _position;
        if (_output is { Started: true } && !lost)
        {
            if (_output.Position() is { } heard && heard > _position)
            {
                _position = heard;
            }
        }
        else
        {
            _position += elapsed * _rate;
        }

        _position = WithinBuffered(before, _position);
        if (MediaEnd() is { } end && _position > end)
        {
            _position = end;
        }
    }

    // Known once every track that is playing has been decoded to its end.
    private TimeSpan? MediaEnd()
    {
        AudioPipeline? audio = _deviceLost ? null : _audio;
        if ((_video is null && audio is null) || _video is { Ended: false } || audio is { Finished: false })
        {
            // With the sound device gone, a source without video ends at its stated duration.
            return _video is null && _audio is not null && _deviceLost ? Duration : null;
        }

        TimeSpan video = _video?.End ?? TimeSpan.Zero;
        TimeSpan sound = audio?.End ?? TimeSpan.Zero;
        return video > sound ? video : sound;
    }

    private void Pump()
    {
        if (_video?.Advance(_position) == true)
        {
            _videoWorker?.Wake();
        }

        ResolveKeyframeSeek();
        if (!_options.DecodeOnCallerThread || Error is not null)
        {
            return;
        }

        while (true)
        {
            bool progressed = _video?.Step() ?? false;
            _video?.Advance(_position);
            ResolveKeyframeSeek();
            if (_video is { Ended: true })
            {
                SetPadding();
            }

            progressed |= !_audioSeekPending && (_audio?.Step() ?? false);
            if (!progressed)
            {
                return;
            }
        }
    }

    private void ResolveKeyframeSeek()
    {
        // A stream that ends without a frame has no keyframe to land on; the requested time stands.
        if (_keyframeSeek && (_video!.Resolved ?? (_video.Ended ? _position : null)) is { } landed)
        {
            _keyframeSeek = false;
            _position = landed;
            if (_audioSeekPending)
            {
                _audioSeekPending = false;
                _audio?.Seek(landed, _rate);
            }

            _video.Advance(_position);
        }
    }

    private void SetPadding()
    {
        if (_audio is not null)
        {
            _audio.PadUntil = _video is null ? TimeSpan.Zero : _video.Ended ? _video.End : TimeSpan.FromTicks(-1);
        }
    }

    // Returns true when it started a loop, which wants another round of decoding.
    private bool Evaluate()
    {
        if (ReadyState == MediaReadyState.HaveNothing || Error is not null)
        {
            return false;
        }

        if ((_video?.Failure ?? _audio?.Failure) is { } failure)
        {
            Fail(failure, loading: false);
            return false;
        }

        SetPadding();
        if (_video?.Current is { } frame)
        {
            int width = VideoWidth;
            int height = VideoHeight;
            SetSize(frame.Visible.Width, frame.Visible.Height, frame.PixelAspectRatio);
            if (width != VideoWidth || height != VideoHeight)
            {
                Raise(MediaPlayerEvent.Resize);
            }
        }

        AudioPipeline? audio = _deviceLost ? null : _audio;
        bool stalled = (_video?.Stalled(_position) ?? false) || (audio?.Stalled ?? false);
        bool videoReady = _video?.Primed ?? true;
        bool audioReady = audio is null || (!_audioSeekPending && audio.Primed);
        if (stalled)
        {
            _primed = false;
        }
        else if (videoReady && audioReady)
        {
            _primed = true;
        }

        bool waiting = (_video?.Waiting ?? false) || (audio?.Waiting ?? false);
        bool current = _primed || (_video is { } v ? v.HasFrame : audioReady);
        bool atEnd = false;
        if (_mse is { } source)
        {
            MonitorSource(source, ref current, ref waiting, ref atEnd);
        }

        bool seekDone = Seeking && _primed;
        SetReadyState(Seeking && !_primed ? MediaReadyState.HaveMetadata
            : !current ? MediaReadyState.HaveMetadata
            : !_primed || atEnd ? MediaReadyState.HaveCurrentData
            : waiting ? MediaReadyState.HaveFutureData
            : MediaReadyState.HaveEnoughData);
        if (seekDone)
        {
            Seeking = false;
            Raise(MediaPlayerEvent.TimeUpdate);
            Raise(MediaPlayerEvent.Seeked);
        }

        long now = _options.Clock.GetTimestamp();
        if (!waiting || !stalled)
        {
            _waitingSince = -1;
            _stalledRaised = false;
        }
        else if (_waitingSince < 0)
        {
            _waitingSince = now;
        }
        else if (!_stalledRaised && _options.Clock.GetElapsedTime(_waitingSince, now) >= StalledAfter)
        {
            _stalledRaised = true;
            Raise(MediaPlayerEvent.Stalled);
        }

        bool looped = false;
        if (!Seeking && !_endReached && MediaEnd() is { } end && _position >= end - Slack
            && (_video is null || _video.Primed))
        {
            _position = end;
            _video?.Advance(end);
            _endReached = true;
            if (_mse is null && (Duration is not { } stated || (stated - end).Duration() > Slack))
            {
                Duration = end;
                _ranges = [new MediaTimeRange(TimeSpan.Zero, end)];
                Raise(MediaPlayerEvent.DurationChange);
            }

            if (Loop && end > TimeSpan.Zero)
            {
                Seek(TimeSpan.Zero);
                looped = true;
            }
            else
            {
                Ended = true;
                Raise(MediaPlayerEvent.TimeUpdate);
                if (!Paused)
                {
                    Paused = true;
                    Raise(MediaPlayerEvent.Pause);
                }

                Raise(MediaPlayerEvent.Ended);
            }
        }

        if (Advancing && _options.Clock.GetElapsedTime(_lastTimeUpdate, now) >= TimeUpdateInterval)
        {
            _lastTimeUpdate = now;
            Raise(MediaPlayerEvent.TimeUpdate);
        }

        SyncOutput();
        return looped;
    }

    private void SetReadyState(MediaReadyState state)
    {
        MediaReadyState old = ReadyState;
        if (state == old)
        {
            return;
        }

        ReadyState = state;
        if (state >= MediaReadyState.HaveCurrentData && !_loadedData)
        {
            _loadedData = true;
            Raise(MediaPlayerEvent.LoadedData);
        }

        if (old < MediaReadyState.HaveFutureData && state >= MediaReadyState.HaveFutureData)
        {
            Raise(MediaPlayerEvent.CanPlay);
            if (!Paused)
            {
                Raise(MediaPlayerEvent.Playing);
            }
        }

        if (state == MediaReadyState.HaveEnoughData)
        {
            Raise(MediaPlayerEvent.CanPlayThrough);
        }

        if (old >= MediaReadyState.HaveFutureData && state < MediaReadyState.HaveFutureData && !Paused && !Ended && !Seeking)
        {
            Raise(MediaPlayerEvent.TimeUpdate);
            Raise(MediaPlayerEvent.Waiting);
        }
    }

    private void SetSize(int width, int height, PixelAspectRatio aspect)
    {
        if (aspect.Numerator > 0 && aspect.Denominator > 0 && aspect.Numerator != aspect.Denominator)
        {
            width = (int)Math.Clamp(((long)width * aspect.Numerator) + (aspect.Denominator / 2), 0, int.MaxValue) / aspect.Denominator;
        }

        (VideoWidth, VideoHeight) = RotationDegrees is 90 or 270 ? (height, width) : (width, height);
    }

    private void SyncOutput()
    {
        if (_output is not null)
        {
            _output.Playing = Advancing && _rate > 0;
            _output.Gain = _muted || _rate < 0.25 || _rate > 4 ? 0 : (float)_volume;
        }
    }

    private void Wake()
    {
        _videoWorker?.Wake();
        _audioWorker?.Wake();
    }

    private void Raise(MediaPlayerEvent playerEvent) => _events.Enqueue(playerEvent);

    private void Release()
    {
        _output?.Dispose();
        _videoWorker?.Dispose();
        _audioWorker?.Dispose();
        _video?.Dispose();
        _audio?.Dispose();
        _source?.Dispose();
        DetachSource();
        (_output, _videoWorker, _audioWorker, _video, _audio, _source) = (null, null, null, null, null, null);
    }

    private void Reset()
    {
        ReadyState = MediaReadyState.HaveNothing;
        Paused = true;
        Seeking = Ended = false;
        Error = null;
        Duration = null;
        _ranges = [];
        _position = default;
        VideoWidth = VideoHeight = RotationDegrees = 0;
        _primed = _loadedData = _keyframeSeek = _audioSeekPending = _deviceLost = _endReached = _stalledRaised = false;
        _waitingSince = -1;
        _lastTimeUpdate = _options.Clock.GetTimestamp();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
