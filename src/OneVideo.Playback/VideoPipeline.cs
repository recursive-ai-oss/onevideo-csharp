namespace RecursiveAI.OneVideo.Playback;

/// <summary>
/// Decodes a video feed into a short queue of frames in presentation order. <see cref="Step"/> belongs to one decoding thread;
/// everything else belongs to the player's thread. The lock guards what the two share.
/// </summary>
internal sealed class VideoPipeline : IDisposable
{
    private const int MaxConsecutiveErrors = 30;

    private readonly IVideoFeed _feed;
    private readonly Func<VideoCodecConfiguration, IVideoDecoder>? _createDecoder;
    private IVideoDecoder _decoder;
    private VideoCodecConfiguration _configuration;
    private bool _restarting;
    private TimeSpan? _lastPushed;
    private TimeSpan? _skipThrough; // after a restart, frames up to here have been delivered already
    private readonly Lock _lock = new();
    private readonly VideoFrame[] _queue;
    private int _head;
    private int _count;

    // Requested by the player.
    private int _epoch;
    private TimeSpan _target;
    private SeekPrecision _precision;
    private long _position;

    // Published by the decoding thread, for the current epoch.
    private bool _ended;
    private bool _waiting;
    private bool _dry; // the source has no more for now and every frame of what it gave is out
    private TimeSpan? _resolved;
    private TimeSpan _end;
    private TimeSpan _knownEnd; // as _end, without the durations that are guesses
    private Exception? _failure;
    private long _decoded;
    private long _corrupt;

    // Decoding thread only.
    private int _workingEpoch;
    private TimeSpan _workingTarget;
    private SeekPrecision _workingPrecision;
    private VideoFrame? _candidate; // exact seek: the latest frame at or before the target
    private TimeSpan? _previousTimestamp; // of the frame before, since the last seek
    private TimeSpan _step; // between the last two frames that followed one another
    private bool _prerolling = true;
    private bool _needKeyframe = true;
    private bool _havePacket;
    private long _hidden; // packets sent whose frames are not to be shown
    private bool _draining;
    private int _errors;
    private int _held; // packets the decoder has taken and not given a frame for
    private bool _covered; // a packet at or past the seek target has been sent
    private bool _emptying; // drained for want of data, and giving up its frames
    private bool _emptied; // drained for want of data: to be flushed before it takes more

    // Player thread only.
    private VideoFrame? _current;
    private bool _stale;
    private bool _taken;
    private long _dropped;

    public VideoPipeline(IVideoFeed feed, IVideoDecoder decoder, int capacity, Func<VideoCodecConfiguration, IVideoDecoder>? createDecoder = null)
    {
        _createDecoder = createDecoder;
        _configuration = feed.Configuration;
        _feed = feed;
        _decoder = decoder;
        _queue = new VideoFrame[Math.Max(2, capacity)];
    }

    public VideoFrame? Current => _current;

    public bool HasFrame => _current is not null && !_stale;

    public bool Ended => Volatile.Read(ref _ended);

    public bool Waiting => Volatile.Read(ref _waiting);

    public Exception? Failure => Volatile.Read(ref _failure);

    public VideoPlaybackQuality Quality => new(Interlocked.Read(ref _decoded), _dropped, Interlocked.Read(ref _corrupt));

    /// <summary>Where the last frame ends; meaningful once <see cref="Ended"/>.</summary>
    public TimeSpan End
    {
        get
        {
            lock (_lock)
            {
                return _end;
            }
        }
    }

    /// <summary>How far the frames decoded since the last seek are known to reach: their starts, and the durations they state.</summary>
    public TimeSpan KnownEnd
    {
        get
        {
            lock (_lock)
            {
                return _knownEnd;
            }
        }
    }

    /// <summary>The time the current seek landed on, once its first frame is decoded.</summary>
    public TimeSpan? Resolved
    {
        get
        {
            lock (_lock)
            {
                return _resolved;
            }
        }
    }

    /// <summary>A frame for the current position is held and the next one is ready.</summary>
    public bool Primed
    {
        get
        {
            lock (_lock)
            {
                return (HasFrame && (_count > 0 || _ended || _dry)) || (_ended && _count == 0);
            }
        }
    }

    /// <summary>Where the frames decoded for the current position end, or null before the first.</summary>
    public TimeSpan? DecodedEnd
    {
        get
        {
            lock (_lock)
            {
                VideoFrame? last = _count > 0 ? _queue[(_head + _count - 1) % _queue.Length] : HasFrame ? _current : null;
                return last is null ? null : last.Timestamp + last.Duration;
            }
        }
    }

    /// <summary>
    /// The source has no data, or <paramref name="blocked"/> says a read for it is unanswered, and nothing decoded reaches past
    /// <paramref name="position"/>.
    /// </summary>
    public bool Stalled(TimeSpan position, bool blocked)
    {
        lock (_lock)
        {
            return (_waiting || (blocked && !_ended)) && _count == 0 && !(HasFrame && _current!.Timestamp + _current.Duration > position);
        }
    }

    public void Seek(TimeSpan target, SeekPrecision precision)
    {
        lock (_lock)
        {
            _epoch++;
            _target = target;
            _precision = precision;
            _position = target.Ticks;
            ClearQueue();
            _ended = false;
            _waiting = false;
            _dry = false;
            _resolved = null;
            _end = _knownEnd = default;
        }

        _stale = true;
    }

    /// <summary>Makes the newest frame due at <paramref name="position"/> current; older ones are dropped.</summary>
    public bool Advance(TimeSpan position)
    {
        Volatile.Write(ref _position, position.Ticks);
        bool moved = false;
        lock (_lock)
        {
            while (_count > 0 && (_stale || _current is null || _queue[_head].Timestamp <= position))
            {
                if (_current is not null)
                {
                    if (!_taken && !_stale)
                    {
                        _dropped++;
                    }

                    _current.Dispose();
                }

                _current = _queue[_head];
                _queue[_head] = null!;
                _head = (_head + 1) % _queue.Length;
                _count--;
                _stale = false;
                _taken = false;
                moved = true;
            }
        }

        return moved;
    }

    /// <summary>A new reference to the current frame.</summary>
    public VideoFrame? Take()
    {
        if (_current is null)
        {
            return null;
        }

        _taken = true;
        return _current.AddRef();
    }

    /// <summary>Does one piece of decoding; false when there is nothing to do now.</summary>
    public bool Step()
    {
        try
        {
            return Decode();
        }
        catch (VideoDataException e)
        {
            Interlocked.Increment(ref _corrupt);
            if (++_errors < MaxConsecutiveErrors)
            {
                return true;
            }

            Volatile.Write(ref _failure, e);
            return false;
        }
        catch (Exception e)
        {
            Volatile.Write(ref _failure, e);
            return false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            ClearQueue();
        }

        _candidate?.Dispose();
        _candidate = null;
        _current?.Dispose();
        _current = null;
        _decoder.Dispose();
        _feed.Dispose();
    }

    private bool Decode()
    {
        if (_failure is not null)
        {
            return false;
        }

        bool seek = false;
        bool full;
        lock (_lock)
        {
            if (_epoch != _workingEpoch)
            {
                seek = true;
                _workingEpoch = _epoch;
                _workingTarget = _target;
                _workingPrecision = _precision;
            }

            full = _count >= _queue.Length - (_prerolling ? 1 : 0);
        }

        if (seek)
        {
            if (_restarting)
            {
                SwitchDecoder();
            }

            _decoder.Flush();
            _feed.Seek(_workingTarget);
            _lastPushed = _skipThrough = null;
            _candidate?.Dispose();
            _candidate = null;
            _prerolling = _workingPrecision == SeekPrecision.Exact;
            SkipToTarget();
            _needKeyframe = true;
            _havePacket = false;
            _draining = false;
            _previousTimestamp = null;
            _errors = 0;
            _held = 0;
            _covered = _emptying = _emptied = false;
            full = false;
        }

        if (_ended || full)
        {
            return false;
        }

        if (_decoder.TryReceive(out VideoFrame? frame))
        {
            _held = Math.Max(0, _held - 1);
            Accept(frame);
            return true;
        }

        // Work still to do, which comes before a drain or a change of decoders counts as finished.
        if (_decoder.IsCatchingUp)
        {
            return true;
        }

        if (_restarting)
        {
            SwitchDecoder();
            _skipThrough = _lastPushed;
            return true;
        }

        if (_draining)
        {
            Finish();
            return true;
        }

        if (_emptying)
        {
            _emptying = false;
            _emptied = true;
            _held = 0;
            RanDry();
            return true;
        }

        if (!_havePacket)
        {
            FeedStatus status = _feed.Next();
            Volatile.Write(ref _waiting, status == FeedStatus.Waiting);
            if (status == FeedStatus.Waiting)
            {
                return Starved();
            }

            SetDry(false);
            if (_emptied)
            {
                _emptied = false;
                if (status == FeedStatus.Data)
                {
                    if (!Resume())
                    {
                        return true;
                    }
                }
                else
                {
                    // The decoder is drained already: finish, or change decoders, as after any drain.
                    _draining = status == FeedStatus.Ended;
                    _restarting = status == FeedStatus.Restart;
                    return true;
                }
            }

            if (status == FeedStatus.Restart)
            {
                _decoder.Drain();
                _restarting = true;
                return true;
            }

            if (status == FeedStatus.Ended)
            {
                _decoder.Drain();
                _draining = true;
                return true;
            }

            VideoPacket packet = _feed.Current;
            if (_needKeyframe && !packet.IsKeyframe)
            {
                return true;
            }

            _needKeyframe = false;

            // A frame nothing depends on, over before it could be shown, need not be decoded. Not while finding an exact
            // frame: containers can state durations shorter than the frames last.
            TimeSpan due = new(Volatile.Read(ref _position));
            if (!_prerolling && _feed.IsDisposable && packet.Duration > TimeSpan.Zero && packet.Timestamp + packet.Duration <= due)
            {
                return true;
            }

            _havePacket = true;
        }

        try
        {
            _havePacket = !_decoder.TrySend(Packet());
        }
        catch (VideoDataException)
        {
            // The packet that caused the error is consumed. An error from TryReceive is an earlier packet's, and one still
            // waiting to be sent is kept.
            _havePacket = false;
            Sent();
            throw;
        }

        if (!_havePacket)
        {
            Sent();
        }

        return true;
    }

    // A frame to be hidden is told apart, whatever order the decoder gives frames in, by a time no frame to be shown has.
    private VideoPacket Packet()
    {
        VideoPacket packet = _feed.Current;
        return !_feed.IsHidden ? packet
            : new VideoPacket(packet.Data, new TimeSpan(long.MinValue + _hidden), packet.Duration, packet.IsKeyframe, packet.AlphaData);
    }

    private void Sent()
    {
        _hidden += _feed.IsHidden ? 1 : 0;
        _held++;
        VideoPacket sent = _feed.Current;
        _covered |= sent.Timestamp + sent.Duration > _workingTarget;
    }

    // Nothing to send for now. A decoder that reorders holds frames back until more arrives, so when they are wanted it is
    // drained: at once for a seek into them, else when the last frame it did give is being shown.
    private bool Starved()
    {
        if (_emptied || (_prerolling && !_covered))
        {
            return false;
        }

        if (_held == 0)
        {
            RanDry();
            return false;
        }

        if (!_prerolling && _lastPushed is { } last && Volatile.Read(ref _position) < last.Ticks)
        {
            return false;
        }

        _decoder.Drain();
        _emptying = true;
        return true;
    }

    private void RanDry()
    {
        if (_prerolling && _candidate is not null)
        {
            Push(_candidate);
            _candidate = null;
            _prerolling = false;
        }

        SetDry(true);
    }

    private void SetDry(bool dry)
    {
        lock (_lock)
        {
            if (_epoch == _workingEpoch)
            {
                _dry = dry;
            }
        }
    }

    // Data has come after the decoder was drained. A keyframe past what has been delivered carries straight on; anything else
    // needs what came before, so it is decoded again from there. False when the packet in hand is not to be sent.
    private bool Resume()
    {
        _decoder.Flush();
        SkipToTarget();
        VideoPacket packet = _feed.Current;
        if (packet.IsKeyframe && !(_lastPushed >= packet.Timestamp))
        {
            return true;
        }

        // Pictures queued and not yet due may have others, only now here, to be shown before them.
        long position = Volatile.Read(ref _position);
        lock (_lock)
        {
            while (_count > 0 && _queue[(_head + _count - 1) % _queue.Length] is { } queued && queued.Timestamp.Ticks > position)
            {
                queued.Dispose();
                _queue[(_head + _count - 1) % _queue.Length] = null!;
                _count--;
                _lastPushed = _count > 0 ? _queue[(_head + _count - 1) % _queue.Length].Timestamp : new TimeSpan(position);
            }
        }

        _skipThrough = _lastPushed;
        _feed.Seek(_lastPushed ?? _workingTarget);
        _needKeyframe = true;
        return false;
    }

    private void Accept(VideoFrame frame)
    {
        _errors = 0;
        Interlocked.Increment(ref _decoded);
        if (frame.IsCorrupt)
        {
            Interlocked.Increment(ref _corrupt);
        }

        if (frame.Timestamp.Ticks < long.MinValue / 2 || (_skipThrough is { } delivered && frame.Timestamp <= delivered))
        {
            frame.Dispose();
            return;
        }

        // A frame that states no duration is taken to last as long as the one before it did. The first after a seek has no
        // neighbour to measure from.
        if (_previousTimestamp is { } previous && frame.Timestamp > previous)
        {
            _step = frame.Timestamp - previous;
        }

        TimeSpan duration = frame.Duration > TimeSpan.Zero ? frame.Duration : _step;
        _previousTimestamp = frame.Timestamp;
        lock (_lock)
        {
            // Not what was still being decoded for a position since left.
            if (_epoch == _workingEpoch)
            {
                TimeSpan known = frame.Timestamp + (frame.Duration > TimeSpan.Zero ? frame.Duration : default);
                _knownEnd = known > _knownEnd ? known : _knownEnd;
                if (frame.Timestamp + duration > _end)
                {
                    _end = frame.Timestamp + duration;
                }
            }
        }

        if (_prerolling)
        {
            if (frame.Timestamp <= _workingTarget)
            {
                _candidate?.Dispose();
                _candidate = null;
                if (frame.Duration > TimeSpan.Zero && frame.Timestamp + frame.Duration > _workingTarget)
                {
                    _prerolling = false;
                    Push(frame);
                }
                else
                {
                    _candidate = frame;
                }

                return;
            }

            _prerolling = false;
            if (_candidate is not null)
            {
                Push(_candidate);
                _candidate = null;
            }
        }

        Push(frame);
    }

    // The drained decoder is made ready for what follows: replaced if the configuration changed, else flushed.
    private void SwitchDecoder()
    {
        _restarting = false;
        VideoCodecConfiguration configuration = _feed.Configuration;
        if (ReferenceEquals(configuration, _configuration) || _createDecoder is null)
        {
            _decoder.Flush();
        }
        else
        {
            IVideoDecoder decoder = _createDecoder(configuration);
            _decoder.Dispose();
            _decoder = decoder;
            _configuration = configuration;
        }

        _needKeyframe = true;
        SkipToTarget();
    }

    // While finding an exact frame the decoder need only give the last of those before it. Flushing cancels that.
    private void SkipToTarget()
    {
        if (_prerolling && _workingPrecision == SeekPrecision.Exact)
        {
            _decoder.SkipTo(_workingTarget);
        }
    }

    private void Finish()
    {
        if (_candidate is not null)
        {
            Push(_candidate);
            _candidate = null;
        }

        _prerolling = false;
        lock (_lock)
        {
            if (_epoch == _workingEpoch)
            {
                _ended = true;
            }
        }
    }

    private void Push(VideoFrame frame)
    {
        lock (_lock)
        {
            if (_epoch != _workingEpoch)
            {
                frame.Dispose();
                return;
            }

            _lastPushed = frame.Timestamp;
            _resolved ??= _workingPrecision == SeekPrecision.Keyframe ? frame.Timestamp : _workingTarget;
            _queue[(_head + _count) % _queue.Length] = frame;
            _count++;
        }
    }

    private void ClearQueue()
    {
        for (; _count > 0; _count--)
        {
            _queue[_head].Dispose();
            _queue[_head] = null!;
            _head = (_head + 1) % _queue.Length;
        }
    }
}
