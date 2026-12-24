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
    private static readonly TimeSpan LongestSoundQueued = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(350);

    private readonly MediaPlayerOptions _options;
    private readonly Queue<Pending> _events = new(32);
    private readonly List<MediaTimeRange> _played = [];
    private TaskCompletionSource? _playPromise;
    private double _defaultRate = 1;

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
    private long _seekStamp;
    private bool _stalledRaised;
    private bool _primed;
    private bool _loadedData;
    private bool _keyframeSeek;
    private bool _audioSeekPending;
    private bool _deviceLost;
    private bool _endReached;
    private bool _ended;
    private bool _disposed;
    private double _rate = 1;
    private double _volume = 1;
    private bool _preservesPitch = true;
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
    /// <remarks>
    /// Events arrive one at a time in the order the HTML standard queues them. As in a browser, a handler reads the state as it is
    /// now. What calls such as <see cref="Seek"/> or an open queued is delivered before playback moves on, so a handler of
    /// <c>seeking</c> sees <see cref="Seeking"/> true and one of <c>loadedmetadata</c> sees <see cref="MediaReadyState.HaveMetadata"/>.
    /// Events of one later step of playback arrive together, after the state has taken the whole step.
    /// </remarks>
    public event Action<MediaPlayerEvent>? Event;

    /// <summary>How much is ready.</summary>
    public MediaReadyState ReadyState { get; private set; }

    /// <summary>True until <see cref="Play"/>, and again after <see cref="Pause"/> or the end.</summary>
    public bool Paused { get; private set; } = true;

    /// <summary>True from a seek until the picture and sound at its position are ready.</summary>
    public bool Seeking { get; private set; }

    /// <summary>The position is at the end and the player is not looping.</summary>
    public bool Ended => _ended && !Loop;

    /// <summary>The fatal error, if one happened.</summary>
    public MediaError? Error { get; private set; }

    /// <summary>What <c>HTMLMediaElement.networkState</c> says.</summary>
    public MediaNetworkState NetworkState { get; private set; }

    /// <summary>The stretches that have been played.</summary>
    public IReadOnlyList<MediaTimeRange> Played
    {
        get
        {
            Tick();
            return _played.ToArray();
        }
    }

    /// <summary>The duration, or null while unknown.</summary>
    public TimeSpan? Duration { get; private set; }

    /// <summary>The playback position. Setting it seeks exactly.</summary>
    public TimeSpan CurrentTime
    {
        get
        {
            Tick();
            return _startAt ?? _position;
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

    /// <summary>Speed: 0, or from 0.0625 to 16. Sound is silent outside 0.25 to 4.</summary>
    /// <exception cref="NotSupportedException">The rate is outside the supported range.</exception>
    public double PlaybackRate
    {
        get => _rate;
        set
        {
            ThrowIfDisposed();
            if (!IsSupportedRate(value))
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

    /// <summary>
    /// <c>preservesPitch</c>: whether sound keeps its pitch at other speeds, by time stretching, or moves with the speed. True
    /// unless set otherwise, and kept from one source to the next.
    /// </summary>
    public bool PreservesPitch
    {
        get => _preservesPitch;
        set
        {
            ThrowIfDisposed();
            if (value == _preservesPitch)
            {
                return;
            }

            Tick();
            _preservesPitch = value;
            if (_audio is not null)
            {
                _audio.PreservesPitch = value;

                // At a rate of 1 both ways are the same sound.
                if (_rate != 1 && _rate > 0)
                {
                    _audio.Seek(_position, _rate);
                    Wake();
                }
            }
        }
    }

    /// <summary>The rate <see cref="PlaybackRate"/> returns to when a source is opened or closed.</summary>
    public double DefaultPlaybackRate
    {
        get => _defaultRate;
        set
        {
            ThrowIfDisposed();
            if (value != _defaultRate)
            {
                _defaultRate = value;
                Raise(MediaPlayerEvent.RateChange);
            }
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

    private bool Advancing => !Paused && !Seeking && !_ended && Error is null && ReadyState >= MediaReadyState.HaveFutureData;

    /// <summary>Opens a file, replacing what was open. Failures set <see cref="Error"/> and raise the error event.</summary>
    /// <param name="path">The file.</param>
    public void Open(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Load(() => FileMediaSource.Open(path));
    }

    /// <summary>Opens a seekable stream, replacing what was open.</summary>
    /// <remarks>
    /// <para>
    /// A read may block until its data arrives. The player then waits as a media element does (<c>waiting</c>, a lower
    /// <see cref="ReadyState"/>, the position held) and carries on by itself. Opening is done on a thread of its own: a stream
    /// that does not answer at once is still loading when this returns, and <see cref="Update"/> raises what follows.
    /// </para>
    /// <para>
    /// A read under way cannot be called off, so a seek made while one is blocked completes after it returns. Closing does not
    /// wait for it: a stream that is not left open is disposed at once, and one that is may still be read until the read
    /// returns. With <see cref="MediaPlayerOptions.DecodeOnCallerThread"/> the reads are made, and block, in the calls.
    /// </para>
    /// </remarks>
    /// <param name="stream">The media; read from other threads until the player closes it.</param>
    /// <param name="leaveOpen">Leave the stream open afterwards.</param>
    public void Open(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Load(() => new StreamSource(stream, leaveOpen));
    }

    /// <summary>
    /// Stops and forgets the source, as <c>load()</c> does before it loads another. Events not yet raised are discarded, a pending
    /// <see cref="Play"/> is canceled and the rate returns to <see cref="DefaultPlaybackRate"/>.
    /// </summary>
    public void Close()
    {
        ThrowIfDisposed();
        bool had = _video is not null || _audio is not null || _mse is not null || _opening is not null || Error is not null;
        bool abort = had && Error?.Code != MediaErrorCode.SourceNotSupported;
        bool moved = had && _position != TimeSpan.Zero;
        Release();

        // Promises that queued events would have settled are settled all the same, first.
        for (int pending = _events.Count; pending > 0; pending--)
        {
            Pending dropped = _events.Dequeue();
            if (dropped.Promise is not null)
            {
                _events.Enqueue(new Pending(null, dropped.Promise, dropped.Outcome));
            }
        }

        // With nothing loaded, a Play() still stands for the source that comes next.
        if (had)
        {
            Paused = true;
            if (TakePromise() is { } promise)
            {
                _events.Enqueue(new Pending(null, promise, PlayOutcome.Aborted));
            }
        }

        Reset();
        if (abort)
        {
            Raise(MediaPlayerEvent.Abort);
        }

        if (had)
        {
            Raise(MediaPlayerEvent.Emptied);
        }

        if (_detached.Count > 0)
        {
            _events.Enqueue(new Pending(null, SourceTasks: true));
        }

        if (moved)
        {
            Raise(MediaPlayerEvent.TimeUpdate);
        }

        double rate = IsSupportedRate(_defaultRate) ? _defaultRate : 1;
        if (_rate != rate)
        {
            _rate = rate;
            Raise(MediaPlayerEvent.RateChange);
        }
    }

    /// <summary>Starts or resumes playback; from the end, starts over.</summary>
    /// <returns>
    /// The promise of <c>play()</c>. It completes from <see cref="Update"/>, right after the event that settles it: successfully
    /// with <c>playing</c>; canceled (<c>AbortError</c>) by a pause, the end or a new source; faulted with
    /// <see cref="NotSupportedException"/> (<c>NotSupportedError</c>) when the source cannot be played. Disposing cancels it at once.
    /// </returns>
    public Task Play()
    {
        ThrowIfDisposed();
        if (Error?.Code == MediaErrorCode.SourceNotSupported)
        {
            return Task.FromException(new NotSupportedException("The source is not supported."));
        }

        Tick();
        if (_ended)
        {
            Seek(TimeSpan.Zero);
        }

        _output?.Start();
        _playPromise ??= new TaskCompletionSource();
        Task task = _playPromise.Task;
        if (Paused)
        {
            Paused = false;
            Raise(MediaPlayerEvent.Play);
            if (ReadyState >= MediaReadyState.HaveFutureData)
            {
                RaisePlaying();
            }
            else
            {
                Raise(MediaPlayerEvent.Waiting);
            }

            SyncOutput();
        }
        else if (ReadyState >= MediaReadyState.HaveFutureData)
        {
            _events.Enqueue(new Pending(null, TakePromise(), PlayOutcome.Resolved));
        }

        return task;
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
        RaisePause();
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
            _startAt = (_mse is not null || _opening is not null) && Error is null ? (time < TimeSpan.Zero ? TimeSpan.Zero : time) : null;
            return;
        }

        Tick();
        TimeSpan duration = Duration ?? TimeSpan.MaxValue;
        time = time < TimeSpan.Zero ? TimeSpan.Zero : time > duration ? duration : time;
        if (_mse is { } source)
        {
            // HTML drops a seek when nothing is seekable. A stream of unbounded duration is in that state until its first media,
            // which is where a page's chosen start position arrives, so the requested time is kept instead.
            MediaTimeRange[] seekable = source.Seekable();
            if (seekable.Length > 0)
            {
                time = Nearest(seekable, time, _position);
            }
        }

        _position = time;
        Seeking = true;
        _ended = false;
        _endReached = false;
        _primed = false;
        _seekStamp = _options.Clock.GetTimestamp();
        _keyframeSeek = precision == SeekPrecision.Keyframe && _video is not null;
        _video?.Seek(_position, precision);
        _audioSeekPending = _keyframeSeek && _audio is not null;
        if (!_audioSeekPending)
        {
            _audio?.Seek(_position, _rate);
        }

        Raise(MediaPlayerEvent.Seeking);
        SetReadyState(MediaReadyState.HaveMetadata);
        SyncOutput();

        // After the output has been told to hold the sound, so that nothing rendered from here on is from before the seek.
        _output?.Discard();
        Wake();
    }

    /// <summary>Moves the position and states forward to now and raises the events that follow.</summary>
    public void Update()
    {
        if (!_disposed && _opening is not null)
        {
            FinishOpening();
        }

        // What calls made since the last update queued goes out first, so handlers see the state those calls left.
        for (int round = 0; round < 4 && _events.Count > 0; round++)
        {
            Deliver();
        }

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
            // A loop seek. Its events go out while it is still under way; then decode for the new position as well.
            Deliver();
            if (_disposed)
            {
                return;
            }

            Pump();
            Evaluate();
        }

        Deliver();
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
        AdvanceVideo();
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
            while (_events.TryDequeue(out Pending dropped))
            {
                dropped.Promise?.TrySetCanceled();
            }

            TakePromise()?.TrySetCanceled();
        }
    }

    // Takes ownership of the feeds, also when it fails.
    internal void Open(IVideoFeed? video, IAudioFeed? audio, TimeSpan? duration)
    {
        Close();
        StartLoad();
        try
        {
            Attach(video, audio, duration);
        }
        catch (Exception e)
        {
            Fail(e, loading: true);
        }
    }

    private void StartLoad()
    {
        NetworkState = MediaNetworkState.Loading;
        Raise(MediaPlayerEvent.LoadStart);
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
                _audio = new AudioPipeline(audio) { PreservesPitch = _preservesPitch };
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

        if (_mse is not null)
        {
            _events.Enqueue(new Pending(null, Activations: true));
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
        SetError(new MediaError(code, e.Message, e));
    }

    private void SetError(MediaError error)
    {
        Error = error;
        Seeking = false;
        SyncOutput();
        if (error.Code == MediaErrorCode.SourceNotSupported)
        {
            NetworkState = MediaNetworkState.NoSource;
            _events.Enqueue(new Pending(MediaPlayerEvent.Error, TakePromise(), PlayOutcome.Unsupported));
        }
        else
        {
            NetworkState = MediaNetworkState.Idle;
            Raise(MediaPlayerEvent.Error);
        }
    }

    // Moves the position to now. Every entry point calls this before it changes anything the position depends on.
    private void Tick()
    {
        long now = _options.Clock.GetTimestamp();
        TimeSpan elapsed = _options.Clock.GetElapsedTime(_stamp, now);
        _stamp = now;
        bool lost = _output?.CheckLost() ?? false;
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
        bool heardSound = false;
        if (_output is { Started: true } && !lost)
        {
            if (_output.Position() is { } heard && heard > _position)
            {
                _position = heard;
                heardSound = _audio is { Finished: false };
            }
        }
        else
        {
            _position += elapsed * _rate;
        }

        // While the stream owes us data, time does not run past what has been decoded. Any read under way counts, so that
        // the position has not run on by the time one is known to be blocked.
        if (_stream is { Reading: true } && _video is { Ended: false, DecodedEnd: { } decoded } && _position > decoded)
        {
            _position = decoded > before ? decoded : before;
        }

        // A file of known duration does not run past it on the clock, or on the silence that follows its sound, unless
        // there turns out to be more of it.
        if (_mse is null && !heardSound && Duration is { } stated && _position > stated)
        {
            TimeSpan more = Later(_video?.DecodedEnd ?? default, _audio is { Finished: true } ? _audio.End : default);
            TimeSpan limit = Later(Later(stated, more), before);
            _position = _position > limit ? limit : _position;
        }

        _position = WithinBuffered(before, _position);
        if (MediaEnd() is { } end && _position > end)
        {
            _position = end;
        }

        AddPlayed(before, _position);
    }

    private void AddPlayed(TimeSpan from, TimeSpan to)
    {
        if (to <= from)
        {
            return;
        }

        int at = 0;
        while (at < _played.Count && _played[at].End < from)
        {
            at++;
        }

        while (at < _played.Count && _played[at].Start <= to)
        {
            from = _played[at].Start < from ? _played[at].Start : from;
            to = _played[at].End > to ? _played[at].End : to;
            _played.RemoveAt(at);
        }

        _played.Insert(at, new MediaTimeRange(from, to));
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
        TimeSpan end = Later(video, sound);

        // How long a file's last frame lasts may be a guess, which does not carry the end past the stated duration.
        if (_mse is null && Duration is { } stated)
        {
            TimeSpan known = Later(stated, Later(_video?.KnownEnd ?? TimeSpan.Zero, sound));
            end = end > known ? known : end;
        }

        return end;
    }

    private static TimeSpan Later(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private void Pump()
    {
        AdvanceVideo();
        ResolveKeyframeSeek();
        if (!_options.DecodeOnCallerThread || Error is not null)
        {
            return;
        }

        while (true)
        {
            bool progressed = _video?.Step() ?? false;
            AdvanceVideo();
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

            AdvanceVideo();
        }
    }

    private void AdvanceVideo()
    {
        // What the device had queued at a seek and could not discard is still heard: the new picture waits until it has
        // played out. A device that stops reporting without being lost must not hold the seek for ever, hence the limit.
        if (Seeking && !_deviceLost && _output is { Started: true, SoundQueued: true }
            && _options.Clock.GetElapsedTime(_seekStamp) < LongestSoundQueued)
        {
            return;
        }

        if (_video?.Advance(_position) == true)
        {
            _videoWorker?.Wake();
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
        // A stream that has not answered a read starves whatever has run out.
        bool blocked = _stream is { Blocked: true };
        bool stalled = (_video?.Stalled(_position, blocked) ?? false) || (audio is not null && (audio.Stalled || (blocked && audio.Empty)));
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

        bool waiting = (_video?.Waiting ?? false) || (audio?.Waiting ?? false) || (blocked && stalled);
        bool current = _primed || (_video is { } v ? v.HasFrame : audioReady || (blocked && _loadedData && !Seeking));
        bool atEnd = false;
        if (_mse is { } source)
        {
            MonitorSource(source, ref current, ref waiting, ref atEnd);
        }

        bool seekDone = Seeking && _primed;
        MediaReadyState state = Seeking && !_primed ? MediaReadyState.HaveMetadata
            : !current ? MediaReadyState.HaveMetadata
            : !_primed || atEnd ? MediaReadyState.HaveCurrentData
            : waiting ? MediaReadyState.HaveFutureData
            : MediaReadyState.HaveEnoughData;

        // HTML: playback that has ended has nothing to advance to.
        bool ending = (!Seeking || seekDone) && MediaEnd() is { } last && _position >= last - Slack && !(Loop && last > TimeSpan.Zero)
            && (_video is null || _video.Primed);
        if (seekDone)
        {
            Seeking = false;
        }

        SetReadyState(ending && state > MediaReadyState.HaveCurrentData ? MediaReadyState.HaveCurrentData : state, ending, seekDone);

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
            if (Advancing)
            {
                AddPlayed(_position, end);
            }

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
                _ended = true;
                Raise(MediaPlayerEvent.TimeUpdate);
                if (!Paused)
                {
                    Paused = true;
                    RaisePause();
                }

                Raise(MediaPlayerEvent.Ended);
            }
        }

        if (Advancing && _rate > 0 && _options.Clock.GetElapsedTime(_lastTimeUpdate, now) >= TimeUpdateInterval)
        {
            _lastTimeUpdate = now;
            Raise(MediaPlayerEvent.TimeUpdate);
        }

        SyncOutput();
        return looped;
    }

    // The events of HTML's ready state changes.
    private void SetReadyState(MediaReadyState state, bool ending = false, bool sought = false)
    {
        MediaReadyState old = ReadyState;

        ReadyState = state;
        if (state >= MediaReadyState.HaveCurrentData && !_loadedData)
        {
            _loadedData = true;
            Raise(MediaPlayerEvent.LoadedData);
        }

        // A seek that this completes says so before it says that playback can go on, which is Chrome's order; HTML leaves
        // the two to when the data turns out to be there.
        if (sought)
        {
            Raise(MediaPlayerEvent.TimeUpdate);
            Raise(MediaPlayerEvent.Seeked);
        }

        if (state == old)
        {
            return;
        }

        if (old < MediaReadyState.HaveFutureData && state >= MediaReadyState.HaveFutureData)
        {
            Raise(MediaPlayerEvent.CanPlay);
            if (!Paused)
            {
                RaisePlaying();
            }
        }

        if (state == MediaReadyState.HaveEnoughData)
        {
            Raise(MediaPlayerEvent.CanPlayThrough);
        }

        if (old >= MediaReadyState.HaveFutureData && state < MediaReadyState.HaveFutureData && !Paused && !_ended && !ending)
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
            _output.Suspended = Paused;
            _output.Gain = _muted || _rate < 0.25 || _rate > 4 ? 0 : (float)_volume;
        }
    }

    private void Wake()
    {
        _videoWorker?.Wake();
        _audioWorker?.Wake();
    }

    private static bool IsSupportedRate(double rate) => rate == 0 || (rate >= MinRate && rate <= MaxRate);

    // The position of the seekable ranges closest to the one asked for; of two as close, the one nearer to where playback is.
    private static TimeSpan Nearest(MediaTimeRange[] ranges, TimeSpan time, TimeSpan current)
    {
        TimeSpan best = time;
        long distance = long.MaxValue;
        foreach (MediaTimeRange range in ranges)
        {
            TimeSpan candidate = time < range.Start ? range.Start : time > range.End ? range.End : time;
            long away = Math.Abs((candidate - time).Ticks);
            if (away < distance || (away == distance && Math.Abs((candidate - current).Ticks) < Math.Abs((best - current).Ticks)))
            {
                (best, distance) = (candidate, away);
            }
        }

        return best;
    }

    private void Raise(MediaPlayerEvent playerEvent) => _events.Enqueue(new Pending(playerEvent));

    // HTML's "notify about playing" and internal pause steps take the pending promises with their event.
    private void RaisePlaying() => _events.Enqueue(new Pending(MediaPlayerEvent.Playing, TakePromise(), PlayOutcome.Resolved));

    private void RaisePause() => _events.Enqueue(new Pending(MediaPlayerEvent.Pause, TakePromise(), PlayOutcome.Aborted));

    private TaskCompletionSource? TakePromise()
    {
        TaskCompletionSource? promise = _playPromise;
        _playPromise = null;
        return promise;
    }

    // Raises what is queued now; what handlers queue waits for the next call.
    private void Deliver()
    {
        for (int pending = _events.Count; pending > 0 && !_disposed && _events.Count > 0; pending--)
        {
            Pending next = _events.Dequeue();
            if (next.SourceTasks)
            {
                RunDetachedTasks();
            }

            if (next.Activations)
            {
                _mse?.RaiseActivations();
            }

            if (next.Event == MediaPlayerEvent.Suspend)
            {
                NetworkState = MediaNetworkState.Idle;
            }

            try
            {
                if (next.Event is { } playerEvent)
                {
                    Event?.Invoke(playerEvent);
                }
            }
            finally
            {
                Settle(next);
            }
        }
    }

    private static void Settle(in Pending entry)
    {
        if (entry.Promise is not { } promise)
        {
            return;
        }

        switch (entry.Outcome)
        {
            case PlayOutcome.Resolved:
                promise.TrySetResult();
                break;
            case PlayOutcome.Aborted:
                promise.TrySetCanceled();
                break;
            default:
                promise.TrySetException(new NotSupportedException("The source is not supported."));
                _ = promise.Task.Exception; // a host that ignores the promise has nothing to observe
                break;
        }
    }

    private void Release()
    {
        _output?.Dispose();
        if (_opening is { } opening)
        {
            opening.Abandon();
            (_opening, _source, _stream) = (null, null, null);
        }

        Stop(_videoWorker, _audioWorker, _video, _audio, _source, _stream);
        DetachSource();
        (_output, _videoWorker, _audioWorker, _video, _audio, _source, _stream) = (null, null, null, null, null, null, null);
    }

    // Ends the decoding threads and disposes what they used. A thread inside a read the stream is not answering cannot be
    // waited for, so then the rest is left to a thread of its own.
    private static void Stop(
        Worker? videoWorker, Worker? audioWorker, VideoPipeline? video, AudioPipeline? audio, IMediaSource? source, StreamSource? stream)
    {
        videoWorker?.Stop();
        audioWorker?.Stop();
        stream?.Close();
        while (stream is not null && !((videoWorker?.Join(5) ?? true) && (audioWorker?.Join(5) ?? true)))
        {
            if (stream.Blocked)
            {
                stream.Dispose();
                new Thread(Finish) { IsBackground = true, Name = "OneVideo close" }.Start();
                return;
            }
        }

        Finish();

        void Finish()
        {
            videoWorker?.Dispose();
            audioWorker?.Dispose();
            video?.Dispose();
            audio?.Dispose();
            source?.Dispose();
        }
    }

    private void Reset()
    {
        ReadyState = MediaReadyState.HaveNothing;
        NetworkState = MediaNetworkState.Empty;
        _played.Clear();
        _progressDue = false;
        _lastProgress = null;
        Seeking = _ended = false;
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

    private enum PlayOutcome
    {
        Resolved,
        Aborted,
        Unsupported,
    }

    // One queued task: an event, what it settles, or the last tasks of a detached media source.
    private readonly record struct Pending(
        MediaPlayerEvent? Event, TaskCompletionSource? Promise = null, PlayOutcome Outcome = default, bool SourceTasks = false, bool Activations = false);
}
