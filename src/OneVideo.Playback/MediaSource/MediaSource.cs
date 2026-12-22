using System.Collections;
using RecursiveAI.OneMedia;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>The <c>sourceBuffers</c> and <c>activeSourceBuffers</c> lists.</summary>
public sealed class SourceBufferList : IReadOnlyList<SourceBuffer>
{
    internal readonly List<SourceBuffer> Items = [];

    internal SourceBufferList()
    {
    }

    /// <summary>A DOM event at this list.</summary>
    public event Action<SourceBufferListEvent>? Event;

    /// <summary><c>length</c>.</summary>
    public int Count => Items.Count;

    /// <summary>The buffer at <paramref name="index"/>.</summary>
    public SourceBuffer this[int index] => Items[index];

    /// <inheritdoc />
    public IEnumerator<SourceBuffer> GetEnumerator() => Items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal void Raise(SourceBufferListEvent listEvent) => Event?.Invoke(listEvent);
}

/// <summary>
/// The <c>MediaSource</c> of Media Source Extensions: media a script appends in segments. Play it with
/// <see cref="MediaPlayer.Open(MediaSource)"/>.
/// </summary>
/// <remarks>
/// <para>
/// Use it from the player's thread. What the specification does asynchronously (parsing an append, removal) and every event
/// happens in <see cref="RunTasks"/>, which <see cref="MediaPlayer.Update"/> calls for the source it plays. A host with its own
/// event loop may call it as well, as soon as <see cref="TaskQueued"/> says there is work.
/// </para>
/// <para>Times are in seconds, as in JavaScript.</para>
/// </remarks>
public sealed class MediaSource : IDisposable
{
    private readonly Queue<Action> _tasks = new();
    private double _duration = double.NaN;
    private bool _disposed;
    private bool _attached;
    private int _nextTrackId;
    private int _activations; // addsourcebuffer events of activeSourceBuffers still to fire
    private MediaTimeRange[] _buffered = [];
    private int _bufferedVersion = -1;

    /// <summary>Creates a closed media source.</summary>
    /// <param name="options">What can be decoded, and limits.</param>
    public MediaSource(MediaSourceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Types);
        Options = options;
    }

    /// <summary>A DOM event at the media source.</summary>
    public event Action<MediaSourceEvent>? Event;

    /// <summary>Raised when a task is queued, so the host can schedule <see cref="RunTasks"/>. The handler must not call back in.</summary>
    public event Action? TaskQueued;

    /// <summary><c>readyState</c>.</summary>
    public MediaSourceReadyState ReadyState { get; private set; }

    /// <summary><c>duration</c>: NaN until known, positive infinity for a live stream.</summary>
    /// <exception cref="MediaSourceException">As the specification says for the setter.</exception>
    public double Duration
    {
        get => ReadyState == MediaSourceReadyState.Closed ? double.NaN : _duration;
        set
        {
            if (value < 0 || double.IsNaN(value))
            {
                throw MediaSourceException.Type("The duration must be a number that is not negative.");
            }

            ThrowUnlessOpen();
            ThrowIfUpdating();
            ChangeDuration(value);
        }
    }

    /// <summary><c>sourceBuffers</c>.</summary>
    public SourceBufferList SourceBuffers { get; } = new();

    /// <summary><c>activeSourceBuffers</c>: those providing the video shown and the sound played.</summary>
    public SourceBufferList ActiveSourceBuffers { get; } = new();

    /// <summary>True when <see cref="RunTasks"/> has something to do.</summary>
    public bool HasTasks => _tasks.Count > 0;

    internal MediaSourceOptions Options { get; }

    /// <summary>Guards the track buffers, which the decoding threads read.</summary>
    internal Lock Gate { get; } = new();

    /// <summary>Changes whenever anything a player looks at does.</summary>
    internal int Version { get; private set; }

    internal bool IsAttached => _attached;

    internal TimeSpan? LiveSeekableStart { get; private set; }

    internal TimeSpan? LiveSeekableEnd { get; private set; }

    // Set by the player that has this source attached.
    internal Func<TimeSpan> Position { get; set; } = static () => TimeSpan.Zero;

    /// <summary>The player has decoded ahead of something that is gone: the current position was removed, or the stream reopened.</summary>
    internal bool Resync { get; set; }

    internal EndOfStreamError? Failure { get; private set; }

    /// <summary>Appended data has been parsed since the player last looked.</summary>
    internal bool Received { get; set; }

    /// <summary>The player takes no more tracks once it has metadata.</summary>
    internal bool TracksFixed { get; set; }

    /// <summary>Runs the pending asynchronous steps and fires the events queued before the call.</summary>
    public void RunTasks()
    {
        for (int pending = _tasks.Count; pending > 0 && _tasks.Count > 0; pending--)
        {
            _tasks.Dequeue()();
        }
    }

    /// <summary><c>addSourceBuffer()</c>.</summary>
    /// <param name="type">A MIME type with codecs, such as <c>video/mp4; codecs="avc1.640028"</c>.</param>
    public SourceBuffer AddSourceBuffer(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.Length == 0)
        {
            throw MediaSourceException.Type("The type is empty.");
        }

        if (!Options.Types.IsTypeSupported(type))
        {
            throw MediaSourceException.NotSupported($"The type '{type}' is not supported.");
        }

        ThrowUnlessOpen();
        if (SourceBuffers.Count >= 8 || TracksFixed)
        {
            throw MediaSourceException.QuotaExceeded("No more source buffers can be added.");
        }

        var buffer = new SourceBuffer(this, type);
        SourceBuffers.Items.Add(buffer);
        Changed();
        Queue(() => SourceBuffers.Raise(SourceBufferListEvent.AddSourceBuffer));
        return buffer;
    }

    /// <summary><c>removeSourceBuffer()</c>.</summary>
    /// <param name="sourceBuffer">A buffer of this source.</param>
    public void RemoveSourceBuffer(SourceBuffer sourceBuffer)
    {
        ArgumentNullException.ThrowIfNull(sourceBuffer);
        if (!SourceBuffers.Items.Contains(sourceBuffer))
        {
            throw MediaSourceException.NotFound("The source buffer is not one of this media source's.");
        }

        sourceBuffer.StopUpdating();
        lock (Gate)
        {
            if (ActiveSourceBuffers.Items.Remove(sourceBuffer))
            {
                Queue(() => ActiveSourceBuffers.Raise(SourceBufferListEvent.RemoveSourceBuffer));
            }

            SourceBuffers.Items.Remove(sourceBuffer);
            sourceBuffer.Destroy();
        }

        Queue(() => SourceBuffers.Raise(SourceBufferListEvent.RemoveSourceBuffer));
        Changed();
    }

    /// <summary><c>endOfStream()</c>.</summary>
    /// <param name="error">Null when all the media has been appended.</param>
    public void EndOfStream(EndOfStreamError? error = null)
    {
        ThrowUnlessOpen();
        ThrowIfUpdating();
        if (error is null)
        {
            foreach (SourceBuffer buffer in SourceBuffers.Items)
            {
                buffer.FlushHeld();
            }
        }

        End(error);
    }

    /// <summary><c>setLiveSeekableRange()</c>.</summary>
    public void SetLiveSeekableRange(double start, double end)
    {
        ThrowUnlessOpen();
        if (!(start >= 0 && start <= end))
        {
            throw MediaSourceException.Type("The range is not valid.");
        }

        LiveSeekableStart = ToTime(start);
        LiveSeekableEnd = ToTime(end);
        Changed();
    }

    /// <summary><c>clearLiveSeekableRange()</c>.</summary>
    public void ClearLiveSeekableRange()
    {
        ThrowUnlessOpen();
        LiveSeekableStart = LiveSeekableEnd = null;
        Changed();
    }

    /// <summary>Closes the source and frees its buffers.</summary>
    public void Dispose()
    {
        if (!_disposed)
        {
            Detach();
            _disposed = true;
        }
    }

    internal static TimeSpan ToTime(double seconds) =>
        seconds >= TimeSpan.MaxValue.TotalSeconds ? TimeSpan.MaxValue
        : seconds <= TimeSpan.MinValue.TotalSeconds ? TimeSpan.MinValue
        : new TimeSpan((long)Math.Round(seconds * TimeSpan.TicksPerSecond));

    internal void Attach()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_attached || ReadyState != MediaSourceReadyState.Closed)
        {
            throw MediaSourceException.InvalidState("The media source is already attached.");
        }

        _attached = true;
        Failure = null;
        SetReadyState(MediaSourceReadyState.Open);
    }

    internal void Detach()
    {
        if (!_attached)
        {
            return;
        }

        _attached = false;
        TracksFixed = false;
        Position = static () => TimeSpan.Zero;
        ReadyState = MediaSourceReadyState.Closed;
        _duration = double.NaN;
        LiveSeekableStart = LiveSeekableEnd = null;
        Changed();
        lock (Gate)
        {
            if (ActiveSourceBuffers.Count > 0)
            {
                ActiveSourceBuffers.Items.Clear();
                Queue(() => ActiveSourceBuffers.Raise(SourceBufferListEvent.RemoveSourceBuffer));
            }

            if (SourceBuffers.Count > 0)
            {
                foreach (SourceBuffer buffer in SourceBuffers.Items)
                {
                    buffer.Destroy();
                }

                SourceBuffers.Items.Clear();
                Queue(() => SourceBuffers.Raise(SourceBufferListEvent.RemoveSourceBuffer));
            }
        }

        Queue(() => Event?.Invoke(MediaSourceEvent.SourceClose));
    }

    internal void QueueActivation()
    {
        _activations++;
        Queue(RaiseActivations);
    }

    // A player that gets its metadata calls this first: these events come before loadedmetadata (§5.5.7).
    internal void RaiseActivations()
    {
        while (_activations > 0)
        {
            _activations--;
            ActiveSourceBuffers.Raise(SourceBufferListEvent.AddSourceBuffer);
        }
    }

    internal void Queue(Action task)
    {
        _tasks.Enqueue(task);
        TaskQueued?.Invoke();
    }

    internal void Changed() => Version++;

    internal string NextTrackId() => (++_nextTrackId).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A source that had ended takes data again.</summary>
    internal void Reopen()
    {
        if (ReadyState == MediaSourceReadyState.Ended)
        {
            Resync = true;
            SetReadyState(MediaSourceReadyState.Open);
        }
    }

    /// <summary>The end of stream algorithm.</summary>
    internal void End(EndOfStreamError? error)
    {
        SetReadyState(MediaSourceReadyState.Ended);
        if (error is null)
        {
            ChangeDuration(HighestEnd().TotalSeconds);
        }
        else
        {
            Failure = error;
        }
    }

    /// <summary>The duration change algorithm.</summary>
    internal void ChangeDuration(double duration)
    {
        if (duration == _duration)
        {
            return;
        }

        TimeSpan time = ToTime(duration);
        TimeSpan highestPts = TimeSpan.Zero;
        lock (Gate)
        {
            foreach (SourceBuffer buffer in SourceBuffers.Items)
            {
                foreach (TrackBuffer track in buffer.Tracks)
                {
                    var pts = new TimeSpan(track.Highest.Pts);
                    highestPts = pts > highestPts ? pts : highestPts;
                }
            }
        }

        if (time < highestPts)
        {
            throw MediaSourceException.InvalidState("The duration would cut off buffered media; remove it first.");
        }

        TimeSpan highestEnd = HighestEnd();
        _duration = time < highestEnd ? highestEnd.TotalSeconds : duration;
        Changed();
    }

    /// <summary><c>HTMLMediaElement.buffered</c> while this source is attached.</summary>
    internal MediaTimeRange[] Buffered()
    {
        if (_bufferedVersion != Version)
        {
            lock (Gate)
            {
                _bufferedVersion = Version;
                var sets = ActiveSourceBuffers.Items.Select(b => (IReadOnlyList<MediaTimeRange>)b.BufferedRanges()).ToArray();
                _buffered = TimeRanges.Buffered(sets, ReadyState == MediaSourceReadyState.Ended);
            }
        }

        return _buffered;
    }

    /// <summary><c>HTMLMediaElement.seekable</c> while this source is attached.</summary>
    internal MediaTimeRange[] Seekable()
    {
        double duration = Duration;
        if (double.IsNaN(duration))
        {
            return [];
        }

        if (!double.IsPositiveInfinity(duration))
        {
            return [new(TimeSpan.Zero, ToTime(duration))];
        }

        MediaTimeRange[] buffered = Buffered();
        if (LiveSeekableStart is { } start && LiveSeekableEnd is { } end)
        {
            if (buffered.Length > 0)
            {
                start = buffered[0].Start < start ? buffered[0].Start : start;
                end = buffered[^1].End > end ? buffered[^1].End : end;
            }

            return [new(start, end)];
        }

        return buffered.Length == 0 ? [] : [new(TimeSpan.Zero, buffered[^1].End)];
    }

    private TimeSpan HighestEnd()
    {
        TimeSpan highest = TimeSpan.Zero;
        lock (Gate)
        {
            foreach (SourceBuffer buffer in SourceBuffers.Items)
            {
                foreach (TrackBuffer track in buffer.Tracks)
                {
                    IReadOnlyList<MediaTimeRange> ranges = track.Ranges;
                    if (ranges.Count > 0 && ranges[^1].End > highest)
                    {
                        highest = ranges[^1].End;
                    }
                }
            }
        }

        return highest;
    }

    private void SetReadyState(MediaSourceReadyState state)
    {
        lock (Gate)
        {
            ReadyState = state;
        }

        Changed();
        MediaSourceEvent raised = state == MediaSourceReadyState.Open ? MediaSourceEvent.SourceOpen : MediaSourceEvent.SourceEnded;
        Queue(() => Event?.Invoke(raised));
    }

    private void ThrowUnlessOpen()
    {
        if (ReadyState != MediaSourceReadyState.Open)
        {
            throw MediaSourceException.InvalidState("The media source is not open.");
        }
    }

    private void ThrowIfUpdating()
    {
        foreach (SourceBuffer buffer in SourceBuffers.Items)
        {
            if (buffer.Updating)
            {
                throw MediaSourceException.InvalidState("A source buffer is updating.");
            }
        }
    }
}
