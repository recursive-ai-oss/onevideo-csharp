using RecursiveAI.OneMedia;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>
/// The <c>SourceBuffer</c> of Media Source Extensions. Created by <see cref="MediaSource.AddSourceBuffer"/>; the section
/// numbers in this class are the specification's.
/// </summary>
public sealed partial class SourceBuffer
{
    private enum AppendState
    {
        WaitingForSegment,
        ParsingMediaSegment,
    }

    private readonly MediaSource _source;
    private ISegmentStream _parser;
    private MediaFormatId _format;
    private AppendState _state;
    private bool _removed;
    private bool _removing;
    private bool _firstInitReceived;
    private bool _pendingInit;
    private bool _bufferFull;
    private int _operation;
    private AppendMode _mode;
    private double _timestampOffset;
    private long _offset;
    private double _appendWindowStart;
    private double _appendWindowEnd = double.PositiveInfinity;
    private long? _groupStart;
    private long _groupEnd;

    internal SourceBuffer(MediaSource source, string type)
    {
        _source = source;
        _format = FormatOf(type);
        _parser = CreateParser(_format);
        _mode = GeneratesTimestamps ? AppendMode.Sequence : AppendMode.Segments;
    }

    /// <summary>A DOM event at this buffer.</summary>
    public event Action<SourceBufferEvent>? Event;

    /// <summary>
    /// <c>mode</c>. Byte streams without timestamps (<c>audio/mpeg</c>, <c>audio/aac</c>) start in sequence mode and stay in it.
    /// </summary>
    public AppendMode Mode
    {
        get => _mode;
        set
        {
            ThrowIfRemovedOrUpdating();
            _source.Reopen();
            ThrowIfParsingMediaSegment();
            if (value == AppendMode.Segments && GeneratesTimestamps)
            {
                throw MediaSourceException.Type("A byte stream without timestamps is appended in sequence mode.");
            }

            if (value == AppendMode.Sequence)
            {
                _groupStart = _groupEnd;
            }

            _mode = value;
        }
    }

    /// <summary><c>updating</c>.</summary>
    public bool Updating { get; private set; }

    /// <summary><c>timestampOffset</c>, in seconds.</summary>
    public double TimestampOffset
    {
        get => _timestampOffset;
        set
        {
            if (!double.IsFinite(value))
            {
                throw MediaSourceException.Type("The timestamp offset must be finite.");
            }

            ThrowIfRemovedOrUpdating();
            _source.Reopen();
            ThrowIfParsingMediaSegment();
            _timestampOffset = value;
            _offset = Ticks(value);
            if (_mode == AppendMode.Sequence)
            {
                _groupStart = _offset;
            }
        }
    }

    /// <summary><c>appendWindowStart</c>, in seconds.</summary>
    public double AppendWindowStart
    {
        get => _appendWindowStart;
        set
        {
            ThrowIfRemovedOrUpdating();
            if (!(value >= 0 && value < _appendWindowEnd))
            {
                throw MediaSourceException.Type("The append window would be empty.");
            }

            _appendWindowStart = value;
        }
    }

    /// <summary><c>appendWindowEnd</c>, in seconds.</summary>
    public double AppendWindowEnd
    {
        get => _appendWindowEnd;
        set
        {
            ThrowIfRemovedOrUpdating();
            if (double.IsNaN(value) || value <= _appendWindowStart)
            {
                throw MediaSourceException.Type("The append window would be empty.");
            }

            _appendWindowEnd = value;
        }
    }

    /// <summary><c>buffered</c>.</summary>
    public IReadOnlyList<MediaTimeRange> Buffered
    {
        get
        {
            ThrowIfRemoved();
            lock (_source.Gate)
            {
                return BufferedRanges();
            }
        }
    }

    /// <summary><c>videoTracks</c>.</summary>
    public IReadOnlyList<SourceTrack> VideoTracks { get; private set; } = [];

    /// <summary><c>audioTracks</c>.</summary>
    public IReadOnlyList<SourceTrack> AudioTracks { get; private set; } = [];

    internal List<TrackBuffer> Tracks { get; } = [];

    internal bool Initialized => _firstInitReceived;

    private bool GeneratesTimestamps => _format == MediaFormatId.MpegAudio || _format == MediaFormatId.Adts;

    private long Bytes
    {
        get
        {
            long bytes = 0;
            foreach (TrackBuffer track in Tracks)
            {
                bytes += track.Bytes;
            }

            return bytes;
        }
    }

    private long Quota => Tracks.Count > 0 && Tracks.TrueForAll(static t => t.Kind == TrackKind.Audio) ? _source.Options.AudioQuota : _source.Options.VideoQuota;

    /// <summary><c>appendBuffer()</c>. The bytes are copied; they are processed by <see cref="MediaSource.RunTasks"/>.</summary>
    public void AppendBuffer(ReadOnlySpan<byte> data)
    {
        // §5.5.4 prepare append.
        ThrowIfRemovedOrUpdating();
        if (_source.Failure is not null)
        {
            throw MediaSourceException.InvalidState("The media element has failed.");
        }

        _source.Reopen();
        Evict(data.Length);
        if (_bufferFull)
        {
            throw MediaSourceException.QuotaExceeded("The source buffer is full.");
        }

        try
        {
            _parser.Append(data);
        }
        catch (MediaException)
        {
            _bufferFull = true;
            throw MediaSourceException.QuotaExceeded("The append is larger than the parser takes.");
        }

        Updating = true;
        int operation = ++_operation;
        Raise(SourceBufferEvent.UpdateStart);
        _source.Queue(() =>
        {
            if (operation == _operation)
            {
                RunAppend();
            }
        });
    }

    /// <summary><c>abort()</c>.</summary>
    public void Abort()
    {
        ThrowIfRemoved();
        if (_source.ReadyState != MediaSourceReadyState.Open)
        {
            throw MediaSourceException.InvalidState("The media source is not open.");
        }

        if (_removing)
        {
            throw MediaSourceException.InvalidState("A removal is running.");
        }

        StopUpdating();
        ResetParserState();
        _appendWindowStart = 0;
        _appendWindowEnd = double.PositiveInfinity;
    }

    /// <summary><c>changeType()</c>.</summary>
    public void ChangeType(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.Length == 0)
        {
            throw MediaSourceException.Type("The type is empty.");
        }

        ThrowIfRemovedOrUpdating();
        if (!_source.Options.Types.IsTypeSupported(type))
        {
            throw MediaSourceException.NotSupported($"The type '{type}' is not supported.");
        }

        _source.Reopen();
        ResetParserState();
        MediaFormatId format = FormatOf(type);

        // An MPEG audio parser reports an initialization segment only on a change, and one is wanted now.
        if (format != _format || format == MediaFormatId.MpegAudio || format == MediaFormatId.Adts)
        {
            ISegmentStream parser = CreateParser(format);
            _parser.Dispose();
            _parser = parser;
            _format = format;
        }

        if (GeneratesTimestamps)
        {
            _mode = AppendMode.Sequence;
            _groupStart = _groupEnd;
        }

        _pendingInit = true;
    }

    /// <summary><c>remove()</c>.</summary>
    /// <param name="start">Seconds.</param>
    /// <param name="end">Seconds; may be positive infinity.</param>
    public void Remove(double start, double end)
    {
        ThrowIfRemovedOrUpdating();
        double duration = _source.Duration;
        if (double.IsNaN(duration) || !(start >= 0 && start <= duration) || !(end > start))
        {
            throw MediaSourceException.Type("The removal range is not valid.");
        }

        _source.Reopen();

        // §5.5.6 range removal.
        Updating = true;
        _removing = true;
        int operation = ++_operation;
        Raise(SourceBufferEvent.UpdateStart);
        _source.Queue(() =>
        {
            if (operation != _operation)
            {
                return;
            }

            lock (_source.Gate)
            {
                RemoveCodedFrames(Ticks(start), Ticks(end));
            }

            _source.Changed();
            Updating = _removing = false;
            Raise(SourceBufferEvent.Update);
            Raise(SourceBufferEvent.UpdateEnd);
        });
    }

    // What the spec does to a buffer whose append or removal is cut short.
    internal void StopUpdating()
    {
        if (Updating)
        {
            _operation++;
            Updating = _removing = false;
            Raise(SourceBufferEvent.Abort);
            Raise(SourceBufferEvent.UpdateEnd);
        }
    }

    internal void Destroy()
    {
        _removed = true;
        _operation++;
        Updating = false;
        foreach (TrackBuffer track in Tracks)
        {
            track.Clear();
        }

        Tracks.Clear();
        DropHeld();
        _parser.Dispose();
        VideoTracks = [];
        AudioTracks = [];
    }

    // The lock is held.
    internal MediaTimeRange[] BufferedRanges()
    {
        var sets = new IReadOnlyList<MediaTimeRange>[Tracks.Count];
        for (int i = 0; i < sets.Length; i++)
        {
            sets[i] = Tracks[i].Ranges;
        }

        return TimeRanges.Buffered(sets, _source.ReadyState == MediaSourceReadyState.Ended);
    }

    // The byte stream of a type that is supported.
    private static MediaFormatId FormatOf(string type)
    {
        int semicolon = type.IndexOf(';', StringComparison.Ordinal);
        string subtype = type[(type.IndexOf('/') + 1)..(semicolon < 0 ? type.Length : semicolon)].Trim().ToLowerInvariant();
        return subtype switch
        {
            "webm" => MediaFormatId.Matroska,
            "mpeg" => MediaFormatId.MpegAudio,
            "aac" => MediaFormatId.Adts,
            _ => MediaFormatId.IsoBmff,
        };
    }

    private static long Ticks(double seconds)
    {
        // Far beyond any media, and far enough from the ends of the range for sums of two not to overflow.
        const long Limit = long.MaxValue / 4;
        double ticks = Math.Round(seconds * TimeSpan.TicksPerSecond);
        return ticks >= Limit ? Limit : ticks <= -Limit ? -Limit : (long)ticks;
    }

    private ISegmentStream CreateParser(MediaFormatId format)
    {
        if (format == MediaFormatId.MpegAudio || format == MediaFormatId.Adts)
        {
            return new MpegAudioSegmentStream(format == MediaFormatId.Adts);
        }

        bool webm = format == MediaFormatId.Matroska;
        return _source.Options.Parser is { } create ? create(webm, _source.Options.Limits) : new OneMediaSegmentStream(webm, _source.Options.Limits);
    }

    // §5.5.1 segment parser loop and §5.5.5 buffer append.
    private void RunAppend()
    {
        try
        {
            if (!ParseAppended())
            {
                AppendError();
                return;
            }
        }
        catch (Exception e) when (e is MediaException or InvalidDataException or MediaSourceException)
        {
            AppendError();
            return;
        }

        _source.Changed();
        _source.Received = true;
        Updating = false;
        Raise(SourceBufferEvent.Update);
        Raise(SourceBufferEvent.UpdateEnd);
    }

    // False when the specification says to run the append error algorithm.
    private bool ParseAppended()
    {
        while (true)
        {
            switch (_parser.Read())
            {
                case SegmentStreamEvent.NeedData:
                    _bufferFull = Bytes > Quota;
                    return true;
                case SegmentStreamEvent.InitializationSegment:
                    FlushHeld();
                    _state = AppendState.WaitingForSegment;
                    if (!InitializationSegmentReceived())
                    {
                        return false;
                    }

                    break;
                case SegmentStreamEvent.MediaSegmentStart:
                    if (!_firstInitReceived || _pendingInit)
                    {
                        return false;
                    }

                    _state = AppendState.ParsingMediaSegment;
                    break;
                case SegmentStreamEvent.Packet:
                    if (!_firstInitReceived || _pendingInit)
                    {
                        return false;
                    }

                    ReceivePacket(_parser.Current);
                    break;
                case SegmentStreamEvent.MediaSegmentEnd:
                    FlushHeld();
                    _state = AppendState.WaitingForSegment;
                    break;
            }
        }
    }

    // §5.5.2 reset parser state.
    private void ResetParserState()
    {
        if (_state == AppendState.ParsingMediaSegment)
        {
            try
            {
                ParseAppended();
                FlushHeld();
            }
            catch (Exception e) when (e is MediaException or InvalidDataException or MediaSourceException)
            {
                // What follows the damage is dropped with the rest of the input.
            }

            _source.Changed();
        }

        DropHeld();
        foreach (TrackBuffer track in Tracks)
        {
            track.ResetGroup();
        }

        if (_mode == AppendMode.Sequence)
        {
            _groupStart = _groupEnd;
        }

        _parser.Reset();
        _state = AppendState.WaitingForSegment;
    }

    // §5.5.3 append error.
    private void AppendError()
    {
        ResetParserState();
        Updating = false;
        Raise(SourceBufferEvent.Error);
        Raise(SourceBufferEvent.UpdateEnd);
        _source.End(EndOfStreamError.Decode);
    }

    // §5.5.7 initialization segment received.
    private bool InitializationSegmentReceived()
    {
        if (double.IsNaN(_source.Duration))
        {
            MediaTime duration = _parser.Duration;
            _source.ChangeDuration(duration.IsKnown && duration.Ticks > 0 ? duration.ToTimeSpan().TotalSeconds : double.PositiveInfinity);
        }

        var tracks = new List<MediaTrack>();
        var ids = new HashSet<long>();
        foreach (MediaTrack track in _parser.Tracks)
        {
            if (!ids.Add(track.Id))
            {
                return false;
            }

            if (track.Kind is TrackKind.Video or TrackKind.Audio)
            {
                if (!_source.Options.Types.Supports(track))
                {
                    return false;
                }

                tracks.Add(track);
            }
        }

        if (tracks.Count is 0 or > 16)
        {
            return false;
        }

        bool first = !_firstInitReceived;
        if (!first && (tracks.Count != Tracks.Count
            || tracks.Count(t => t.Kind == TrackKind.Video) != Tracks.Count(t => t.Kind == TrackKind.Video)))
        {
            return false;
        }

        lock (_source.Gate)
        {
            if (first)
            {
                foreach (MediaTrack track in tracks)
                {
                    Tracks.Add(new TrackBuffer { Kind = track.Kind, TrackIndex = track.Index, TrackId = track.Id, Config = new TrackConfig(track, _format) });
                }
            }
            else
            {
                var matched = new MediaTrack[Tracks.Count];
                for (int i = 0; i < Tracks.Count; i++)
                {
                    TrackBuffer buffer = Tracks[i];

                    // Track IDs may change while there is one track of a type.
                    bool only = Tracks.Count(t => t.Kind == buffer.Kind) == 1;
                    MediaTrack? match = tracks.Find(t => t.Kind == buffer.Kind && (only || t.Id == buffer.TrackId));
                    if (match is null)
                    {
                        return false;
                    }

                    matched[i] = match;
                }

                for (int i = 0; i < Tracks.Count; i++)
                {
                    TrackBuffer buffer = Tracks[i];
                    buffer.TrackIndex = matched[i].Index;
                    buffer.TrackId = matched[i].Id;
                    if (buffer.Config.Container != _format || !buffer.Config.Matches(matched[i]))
                    {
                        buffer.Config = new TrackConfig(matched[i], _format);
                    }
                }
            }

            foreach (TrackBuffer buffer in Tracks)
            {
                buffer.NeedRandomAccessPoint = true;
            }

            _firstInitReceived = true;
            _pendingInit = false;
            if (first)
            {
                VideoTracks = Describe(tracks, TrackKind.Video);
                AudioTracks = Describe(tracks, TrackKind.Audio);
                Activate();
            }
        }

        _source.Changed();
        return true;
    }

    private List<SourceTrack> Describe(List<MediaTrack> tracks, TrackKind kind)
    {
        var described = new List<SourceTrack>();
        foreach (MediaTrack track in tracks)
        {
            if (track.Kind == kind)
            {
                string language = track.Language is null or "und" ? "" : track.Language;
                described.Add(new SourceTrack(_source.NextTrackId(), language, track.Name ?? "", described.Count == 0));
            }
        }

        return described;
    }

    private void Activate()
    {
        // activeSourceBuffers keeps the order of sourceBuffers.
        int at = 0;
        foreach (SourceBuffer buffer in _source.SourceBuffers.Items)
        {
            if (buffer == this)
            {
                break;
            }

            if (_source.ActiveSourceBuffers.Items.Contains(buffer))
            {
                at++;
            }
        }

        _source.ActiveSourceBuffers.Items.Insert(at, this);
        _source.Queue(() => _source.ActiveSourceBuffers.Raise(SourceBufferListEvent.AddSourceBuffer));
    }

    private void Raise(SourceBufferEvent bufferEvent) => _source.Queue(() => Event?.Invoke(bufferEvent));

    private void ThrowIfRemoved()
    {
        if (_removed)
        {
            throw MediaSourceException.InvalidState("The source buffer has been removed.");
        }
    }

    private void ThrowIfRemovedOrUpdating()
    {
        ThrowIfRemoved();
        if (Updating)
        {
            throw MediaSourceException.InvalidState("The source buffer is updating.");
        }
    }

    private void ThrowIfParsingMediaSegment()
    {
        if (_state == AppendState.ParsingMediaSegment)
        {
            throw MediaSourceException.InvalidState("A media segment is being parsed.");
        }
    }
}
