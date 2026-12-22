namespace RecursiveAI.OneVideo.Playback;

// Playing a MediaSource: what differs from a file is that data comes and goes while it plays.
public sealed partial class MediaPlayer
{
    private const long EnoughAhead = 3 * TimeSpan.TicksPerSecond;
    private static readonly TimeSpan StartAllowance = TimeSpan.FromSeconds(1);

    private MediaSource? _mse;
    private readonly List<MediaSource> _detached = []; // their last events are still to be fired
    private bool _progressDue;
    private long? _lastProgress;
    private MediaTimeRange[] _seekable = [];
    private TimeSpan? _startAt;
    private int _sourceVersion;

    /// <summary>
    /// Plays a media source, replacing what was open. The source opens, and the media loads once every source buffer has its
    /// first initialization segment. The player does not own the source; closing detaches it.
    /// </summary>
    /// <param name="source">A closed media source.</param>
    public void Open(MediaSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Close();
        StartLoad();
        try
        {
            source.Attach();
        }
        catch (Exception e) when (e is MediaSourceException or ObjectDisposedException)
        {
            Fail(e, loading: true);
            return;
        }

        _mse = source;
        _sourceVersion = source.Version - 1;
        source.Position = () => _position;
    }

    /// <summary><c>canPlayType()</c> with the registered decoders.</summary>
    /// <returns><c>""</c>, <c>"maybe"</c> or <c>"probably"</c>.</returns>
    public string CanPlayType(string type) => new MediaTypeSupport(_options.Decoders).CanPlayType(type);

    private void DetachSource()
    {
        if (_mse is { } source)
        {
            _mse = null;
            source.Detach();
            _detached.Add(source);
        }

        _seekable = [];
        _startAt = null;
    }

    private void RunDetachedTasks()
    {
        MediaSource[] sources = [.. _detached];
        _detached.Clear();
        foreach (MediaSource source in sources)
        {
            source.RunTasks();
        }
    }

    private void UpdateSource()
    {
        MediaSource? source = _mse;
        source?.RunTasks();

        // An event handler may have closed or replaced what was open.
        if (_disposed || source is null || source != _mse || Error is not null)
        {
            return;
        }

        if (source.Failure is { } failure)
        {
            // The element fails after the buffer's error and updateend and the source's sourceended have fired.
            if (!source.HasTasks)
            {
                FailSource(failure);
            }

            return;
        }

        if (ReadyState == MediaReadyState.HaveNothing)
        {
            LoadSource(source);
            if (ReadyState == MediaReadyState.HaveNothing)
            {
                return;
            }
        }

        double seconds = source.Duration;
        TimeSpan? duration = double.IsNaN(seconds) ? null : MediaSource.ToTime(seconds);
        if (duration != Duration)
        {
            Duration = duration;
            Raise(MediaPlayerEvent.DurationChange);
            if (duration is { } limit && _position > limit)
            {
                Seek(limit);
            }
        }

        bool resync = source.Resync;
        source.Resync = false;
        if (source.Version != _sourceVersion)
        {
            _sourceVersion = source.Version;
            _ranges = source.Buffered();
            _seekable = source.Seekable();

            // Data after the end had been reached: decode on from here.
            resync |= source.ReadyState == MediaSourceReadyState.Open && (_video is { Ended: true } || _audio is { Finished: true });
            Wake();
        }

        // HTML: progress for data received, at most every 350 ms.
        _progressDue |= source.Received;
        source.Received = false;
        if (_progressDue && (_lastProgress is not { } last || _options.Clock.GetElapsedTime(last) >= ProgressInterval))
        {
            _progressDue = false;
            _lastProgress = _options.Clock.GetTimestamp();
            Raise(MediaPlayerEvent.Progress);
        }

        if (resync)
        {
            Resync();
        }
    }

    private void LoadSource(MediaSource source)
    {
        if (source.SourceBuffers.Count == 0 || !source.SourceBuffers.All(b => b.Initialized))
        {
            return;
        }

        IVideoFeed? video = null;
        IAudioFeed? audio = null;
        lock (source.Gate)
        {
            foreach (SourceBuffer buffer in source.ActiveSourceBuffers)
            {
                foreach (TrackBuffer track in buffer.Tracks)
                {
                    if (track.Kind == RecursiveAI.OneMedia.TrackKind.Video && video is null)
                    {
                        video = new SourceVideoFeed(source, track);
                        RotationDegrees = track.Config.Track.Video?.RotationDegrees ?? 0;
                    }
                    else if (track.Kind == RecursiveAI.OneMedia.TrackKind.Audio && audio is null)
                    {
                        audio = new SourceAudioFeed(source, track);
                    }
                }
            }
        }

        source.TracksFixed = true;
        double seconds = source.Duration;
        try
        {
            Attach(video, audio, double.IsNaN(seconds) ? null : MediaSource.ToTime(seconds));
        }
        catch (Exception e)
        {
            Fail(e, loading: true);
            return;
        }

        if (_startAt is { } start)
        {
            _startAt = null;
            Seek(start);
        }
    }

    private void FailSource(EndOfStreamError failure)
    {
        bool loading = ReadyState == MediaReadyState.HaveNothing;
        string message = failure == EndOfStreamError.Network ? "The media source reported a network error." : "The media could not be decoded.";
        MediaErrorCode code = loading ? MediaErrorCode.SourceNotSupported
            : failure == EndOfStreamError.Network ? MediaErrorCode.Network : MediaErrorCode.Decode;
        SetError(new MediaError(code, message, null));
    }

    // Throws away what was decoded ahead and decodes again from the position, without a seek the page can see.
    private void Resync()
    {
        _video?.Seek(_position, SeekPrecision.Exact);
        _audio?.Seek(_position, _rate == 0 ? 1 : _rate);
        _keyframeSeek = _audioSeekPending = false;
        _primed = _endReached = _ended = false;
        Wake();
    }

    // The buffered range the position is in, counting data that starts just after the start of the presentation.
    private static MediaTimeRange? RangeAt(MediaTimeRange[] ranges, TimeSpan position)
    {
        foreach (MediaTimeRange range in ranges)
        {
            TimeSpan start = range.Start <= StartAllowance ? TimeSpan.Zero : range.Start;
            if (position >= start && position <= range.End)
            {
                return range;
            }
        }

        return null;
    }

    // SourceBuffer monitoring (Media Source Extensions, §3.15.4).
    private void MonitorSource(MediaSource source, ref bool current, ref bool waiting, ref bool atEnd)
    {
        // A stream ended by an error has not given the player all of its data.
        bool ended = source.ReadyState == MediaSourceReadyState.Ended && source.Failure is null;
        if (RangeAt(_ranges, _position) is not { } range)
        {
            // At the very end of an ended stream the last picture is still current.
            if (!(ended && _ranges.Length > 0 && _position >= _ranges[^1].End))
            {
                _primed = current = false;
            }

            waiting = !ended;
            return;
        }

        // At the end of the data the position cannot advance, though a seek there has what it needs and finishes.
        atEnd = !ended && _position >= range.End - Slack;
        if (atEnd && !Seeking)
        {
            _primed = false;
        }

        waiting = !ended && range.End.Ticks - _position.Ticks < EnoughAhead && (Duration is not { } duration || range.End < duration - Slack);
    }

    // Time does not run past the data there is while more may come; an ended stream stops where its decoding does.
    private TimeSpan WithinBuffered(TimeSpan from, TimeSpan to) =>
        _mse is { ReadyState: not MediaSourceReadyState.Ended } && RangeAt(_ranges, from) is { } range && to > range.End && range.End >= from ? range.End : to;
}
