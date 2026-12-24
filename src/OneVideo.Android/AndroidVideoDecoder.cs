using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace RecursiveAI.OneVideo.Android;

/// <summary>A decoder on one of Android's codecs, copying each picture into a frame, that goes on with a managed decoder where the codec cannot.</summary>
/// <remarks>
/// <para>
/// A stream the device cannot decode (another chroma layout or bit depth, alpha, no codec, a codec that will not start) is
/// decoded by the managed decoder from its first packet.
/// </para>
/// <para>
/// The packets since the last keyframe are kept. When the codec fails (taken by another application, crashed or stalled), the
/// managed decoder decodes them again and leaves out the frames already given, so none is lost or given twice. While it
/// catches up <see cref="IsCatchingUp"/> is true. Where the packets since the keyframe outgrew the bound, decoding goes on at
/// the next keyframe instead. After <see cref="Flush"/> the codec is tried again, up to three failures.
/// </para>
/// <para>Like every decoder it is for one thread at a time, but <see cref="Dispose"/> may come from any.</para>
/// </remarks>
public sealed class AndroidVideoDecoder : IVideoDecoder
{
    private const int MaxFailures = 3;
    private const int MaxKeptPackets = 36_000; // ten minutes at 60 frames a second

    // Longest one call spends on frames already given before it returns.
    private static readonly TimeSpan CatchUpSlice = TimeSpan.FromMilliseconds(20);
    private const long WaitSliceUs = 5_000;

    // What a packet sent to the codec says of the frame that comes of it.
    private readonly record struct Stamp(long Id, TimeSpan Timestamp, TimeSpan Duration, int BitDepth, VideoColorDescription Color);

    private readonly record struct Kept(int Offset, int Length, long Id, TimeSpan Timestamp, TimeSpan Duration, bool IsKeyframe);

    private readonly Lock _lock = new();
    private readonly AndroidVideoDecoderFactory _factory;
    private readonly string _mime;
    private readonly VideoCodecConfiguration _configuration;
    private readonly VideoDecoderOptions _options;
    private readonly VideoFramePool _pool;
    private readonly Queue<VideoFrame> _ready = new(2);
    private readonly Stamp[] _stamps = new Stamp[256];

    // The packets sent to the codec since the last keyframe it has not got past, their bytes one after another in _arena.
    private readonly List<Kept> _kept = [];
    private byte[] _arena = [];
    private int _used;
    private long _keyId;
    private bool _lost = true; // nothing to replay until the next keyframe

    // The newest packet whose frame the codec has been done with, and while replaying, the times of frames not to give again.
    private long _settled;
    private readonly Dictionary<TimeSpan, int> _given = [];
    private int _replayNext = -1;
    private StreamProbe _probe;
    private StreamInfo _stream;
    private ICodec? _codec;
    private IVideoDecoder? _software;
    private Exception? _broken;
    private bool _softwareForever;
    private bool _softwareNeedsKeyframe;
    private bool _softwareDrained;
    private bool _produced;
    private bool _keptCurrent;
    private bool _draining;
    private bool _endQueued;
    private bool _ended;
    private bool _disposed;
    private bool _cancel;
    private int _failures;
    private long _sent;
    private TimeSpan? _skipTo;
    private int _held = -1;
    private Stamp _heldStamp;

    internal AndroidVideoDecoder(AndroidVideoDecoderFactory factory, string mime, VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        _factory = factory;
        _mime = mime;
        _configuration = configuration;
        _options = options;
        _pool = new VideoFramePool(options.MaxFrameMemory);
        _probe = new StreamProbe(configuration);
    }

    /// <summary>The name of the Android codec in use, or null.</summary>
    public string? CodecName => _codec?.Name;

    /// <summary>Whether the managed decoder is in use.</summary>
    public bool IsSoftware => _software is not null;

    public bool IsCatchingUp { get; private set; }

    /// <summary>Why the managed decoder was last turned to, or null.</summary>
    public string? FallbackReason { get; private set; }

    public bool TrySend(in VideoPacket packet)
    {
        lock (_lock)
        {
            CheckUsable();
            if (_draining)
            {
                throw new InvalidOperationException("Flush the decoder before sending after Drain.");
            }

            if (_software is not null)
            {
                return SendToSoftware(packet);
            }

            if (_configuration.HasAlpha)
            {
                HandOver("the stream has alpha", forever: true);
                return SendToSoftware(packet);
            }

            StreamInfo? key = _probe.Read(packet.Data);
            if (key is { } stream)
            {
                _options.CheckPictureSize(stream.Width, stream.Height);
                _stream = stream;
                if (stream.Unsupported is { } feature)
                {
                    HandOver($"the stream has {feature}", forever: true);
                    return SendToSoftware(packet);
                }
            }

            if (_codec is null)
            {
                if (key is null)
                {
                    return true; // nothing to start from
                }

                try
                {
                    Open(packet.Data.Length);
                }
                catch (CodecException e)
                {
                    Fail(e);
                    return SendToSoftware(packet);
                }
            }

            _keptCurrent = false;
            try
            {
                return SendToCodec(packet, key?.Restartable == true);
            }
            catch (CodecException e)
            {
                Fail(e);
                // Kept, it is the managed decoder's already; otherwise it follows what was, or waits for a keyframe.
                return _keptCurrent || _software is null || SendToSoftware(packet);
            }
        }
    }

    public bool TryReceive([NotNullWhen(true)] out VideoFrame? frame)
    {
        lock (_lock)
        {
            CheckUsable();
            IsCatchingUp = false;
            if (_ready.TryDequeue(out frame))
            {
                return true;
            }

            if (_software is null && _codec is not null)
            {
                try
                {
                    if (_draining)
                    {
                        FinishCodec();
                    }
                    else
                    {
                        Pump(0);
                    }
                }
                catch (CodecException e)
                {
                    Fail(e);
                }

                if (_ready.TryDequeue(out frame))
                {
                    return true;
                }
            }

            return _software is not null && ReceiveFromSoftware(out frame);
        }
    }

    public void SkipTo(TimeSpan time)
    {
        lock (_lock)
        {
            CheckUsable();
            _skipTo = time;
            _software?.SkipTo(time);
        }
    }

    public void Drain()
    {
        lock (_lock)
        {
            CheckUsable();
            _draining = true;
            if (_software is not null)
            {
                FeedSoftware();
            }
        }
    }

    public void Flush()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _broken = null;
            DropReady();
            Forget();
            _draining = _endQueued = _ended = _softwareDrained = _softwareNeedsKeyframe = IsCatchingUp = false;
            _skipTo = null;
            _held = -1;
            if (_software is not null)
            {
                if (_softwareForever || _failures >= MaxFailures)
                {
                    _software.Flush();
                }
                else
                {
                    _software.Dispose();
                    _software = null;
                }
            }

            if (_codec is not null)
            {
                // A codec flushed before its first frame may forget its configuration data: a new one is as cheap.
                if (!_produced)
                {
                    CloseCodec();
                    return;
                }

                try
                {
                    _codec.Flush();
                }
                catch (CodecException)
                {
                    CloseCodec();
                }
            }
        }
    }

    public void Dispose()
    {
        // Seen by a wait in progress, which then lets go of the lock.
        Volatile.Write(ref _cancel, true);
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CloseCodec();
            _software?.Dispose();
            _software = null;
            DropReady();
            Forget();
            _pool.Dispose();
        }
    }

    private void CheckUsable()
    {
        ObjectDisposedException.ThrowIf(_disposed || Volatile.Read(ref _cancel), this);
        if (_broken is not null)
        {
            throw new UnsupportedVideoException($"continuing this stream ({_broken.Message})");
        }
    }

    private void Open(int packetSize)
    {
        ICodec codec = _factory.OpenCodec(_mime);
        try
        {
            // Room for the keyframes of a later, larger rendition too.
            int input = (int)Math.Clamp(Math.Max((long)_stream.Width * _stream.Height, 2L * packetSize), 1 << 21, 1 << 25);
            byte[] csd = _configuration.Codec == VideoCodec.Av1 ? _configuration.Data.ToArray() : [];
            codec.Start(new CodecSettings(
                _mime, _stream.Width, _stream.Height, _stream.BitDepth > 8 ? OutputCopy.P010 : OutputCopy.SemiPlanar, input, csd));
        }
        catch
        {
            codec.Dispose();
            throw;
        }

        _codec = codec;
        _produced = _endQueued = _ended = false;
        Forget();
        _settled = _sent;
        _factory.Log?.Invoke($"{_mime} {_stream.Width}x{_stream.Height} {_stream.BitDepth}-bit: codec {codec.Name}");
    }

    private unsafe bool SendToCodec(in VideoPacket packet, bool restartable)
    {
        long waiting = 0;
        int index;
        while ((index = _codec!.DequeueInput(0)) < 0)
        {
            // Full. A frame ready for the caller is the way to make room.
            if (_ready.Count > 0 || Pump(WaitSliceUs))
            {
                if (_ready.Count > 0)
                {
                    return false;
                }

                waiting = 0;
                continue;
            }

            waiting = CheckProgress(waiting, "take a packet");
        }

        nint buffer = _codec.GetInput(index, out int capacity);
        if (packet.Data.Length > capacity)
        {
            throw new CodecException($"A packet of {packet.Data.Length} bytes does not fit the codec's buffers.");
        }

        // Kept before it is queued, so that a failure to queue it finds it here.
        long id = ++_sent;
        Keep(packet, id, restartable);
        packet.Data.CopyTo(new Span<byte>((void*)buffer, capacity));
        _stamps[id % _stamps.Length] = new Stamp(id, packet.Timestamp, packet.Duration, _stream.BitDepth, _stream.Color);
        // The codec only carries the time along. A count, spaced like frames, is unique whatever the timestamps are.
        _codec.QueueInput(index, packet.Data.Length, id * 33_333, endOfStream: false);
        return true;
    }

    // Takes one output of the codec, if there is one in time. Call with no frame ready.
    private bool Pump(long timeoutUs)
    {
        if (_ready.Count > 0 || _ended || !_codec!.DequeueOutput(timeoutUs, out CodecOutput output))
        {
            return false;
        }

        long id = output.PresentationTimeUs / 33_333;
        Stamp stamp = id > 0 ? _stamps[id % _stamps.Length] : default;
        if (!output.HasData || stamp.Id != id || id == 0)
        {
            _codec.ReleaseOutput(output.Index);
        }
        else
        {
            Take(output.Index, stamp);
        }

        if (output.EndOfStream)
        {
            _ended = true;
            GiveHeld();
        }

        return true;
    }

    private void Take(int index, in Stamp stamp)
    {
        if (_skipTo is not { } time)
        {
            Give(index, stamp);
            return;
        }

        if (_held >= 0)
        {
            if (stamp.Timestamp < _heldStamp.Timestamp)
            {
                _codec!.ReleaseOutput(index);
                return;
            }

            // A later frame showing at the time takes the place of the one held; one that only comes after it does not.
            if (stamp.Timestamp <= time)
            {
                _codec!.ReleaseOutput(_held);
                _held = -1;
                Settle(_heldStamp.Id);
            }
            else
            {
                GiveHeld();
            }
        }

        if (stamp.Timestamp + stamp.Duration <= time)
        {
            // Over by then. Its buffer is kept, uncopied, until the next frame shows whether it is the latest such one.
            (_held, _heldStamp) = (index, stamp);
        }
        else
        {
            Give(index, stamp);
        }
    }

    private void GiveHeld()
    {
        if (_held >= 0)
        {
            int index = _held;
            _held = -1;
            Give(index, _heldStamp);
        }
    }

    // Copies an output buffer into a frame and lets the codec have it back.
    private unsafe void Give(int index, in Stamp stamp)
    {
        nint data = _codec!.GetOutput(index, out int length, out OutputLayout layout);
        if (!OutputCopy.TryPlan(layout, stamp.BitDepth, length, out CopyPlan plan))
        {
            throw new CodecException($"The codec's output cannot be read: {layout}, {length} bytes, for {stamp.BitDepth}-bit samples.");
        }

        _options.CheckPictureSize(plan.Width, plan.Height);
        VideoFrame frame = _pool.Rent(new VideoFrameFormat(plan.Width, plan.Height, BitDepth: stamp.BitDepth), clear: false);
        long start = Stopwatch.GetTimestamp();
        OutputCopy.Copy(new ReadOnlySpan<byte>((void*)data, length), plan, frame);
        CopyTime += Stopwatch.GetElapsedTime(start);
        CopiedFrames++;
        frame.Timestamp = stamp.Timestamp;
        frame.Duration = stamp.Duration;
        frame.Color = stamp.Color;
        frame.PixelAspectRatio = _configuration.PixelAspectRatio;
        _ready.Enqueue(frame);
        _codec.ReleaseOutput(index);
        if (!_produced)
        {
            _factory.Log?.Invoke($"first frame from {_codec.Name}: {layout}");
        }

        _produced = true;
        Settle(stamp.Id);
    }

    /// <summary>Time spent copying pictures out of the codec's buffers, and how many.</summary>
    public TimeSpan CopyTime { get; private set; }

    public int CopiedFrames { get; private set; }

    // Draining: queues the end of the stream and waits for the next frame or the end.
    private void FinishCodec()
    {
        long waiting = 0;
        while (_ready.Count == 0 && !_ended)
        {
            if (!_endQueued)
            {
                int index = _codec!.DequeueInput(0);
                if (index >= 0)
                {
                    _codec.QueueInput(index, 0, 0, endOfStream: true);
                    _endQueued = true;
                }
            }

            waiting = Pump(WaitSliceUs) ? 0 : CheckProgress(waiting, "finish");
        }
    }

    // Counts a wait in which the codec did nothing, and gives up after the time limit.
    private long CheckProgress(long since, string what)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _cancel), this);
        if (since == 0)
        {
            return Stopwatch.GetTimestamp();
        }

        TimeSpan limit = _produced ? _factory.StallTimeout : _factory.CodecTimeout;
        if (Stopwatch.GetElapsedTime(since) > limit)
        {
            throw new CodecException($"The codec did not {what} in {limit.TotalSeconds} s.");
        }

        return since;
    }

    private void Keep(in VideoPacket packet, long id, bool restartable)
    {
        if (restartable)
        {
            if (_lost)
            {
                Forget();
                _lost = false;
            }

            _keyId = id;
        }

        if (_lost)
        {
            return;
        }

        int length = packet.Data.Length;
        if (!Fits(length))
        {
            Trim();
            if (!Fits(length))
            {
                Forget();
                return;
            }
        }

        if (_arena.Length - _used < length)
        {
            Array.Resize(ref _arena, (int)Math.Max(_used + length, Math.Min(2L * _arena.Length, _factory.MaxKeptBytes)));
        }

        packet.Data.CopyTo(_arena.AsSpan(_used));
        _kept.Add(new Kept(_used, length, id, packet.Timestamp, packet.Duration, packet.IsKeyframe));
        _used += length;
        _keptCurrent = true;

        bool Fits(int more) => _kept.Count < MaxKeptPackets && (long)_used + more <= _factory.MaxKeptBytes;
    }

    // Lets go of what came before the newest keyframe.
    private void Trim()
    {
        int count = 0;
        while (count < _kept.Count && _kept[count].Id < _keyId)
        {
            count++;
        }

        if (count == 0)
        {
            return;
        }

        int start = count < _kept.Count ? _kept[count].Offset : _used;
        _arena.AsSpan(start, _used - start).CopyTo(_arena);
        _used -= start;
        _kept.RemoveRange(0, count);
        for (int i = 0; i < _kept.Count; i++)
        {
            _kept[i] = _kept[i] with { Offset = _kept[i].Offset - start };
        }
    }

    // The codec gives frames in packet order: past a keyframe's, it needs nothing from before it.
    private void Settle(long id)
    {
        _settled = Math.Max(_settled, id);
        if (_settled >= _keyId && _kept.Count > 0 && _kept[0].Id < _keyId)
        {
            Trim();
        }
    }

    private void Forget()
    {
        _kept.Clear();
        _given.Clear();
        _used = 0;
        _lost = true;
        _replayNext = -1;
    }

    private void Fail(CodecException error)
    {
        if (error.Hung)
        {
            _factory.ReportHung();
        }

        _failures++;
        // A codec that never gave a frame is unlikely to after a seek.
        HandOver(error.Message, forever: !_produced);
    }

    // Turns to the managed decoder, which decodes the kept packets again, or waits for a keyframe when they are not all there.
    private void HandOver(string reason, bool forever)
    {
        bool replay = !_lost;
        CloseCodec();
        FallbackReason = reason;
        _factory.Log?.Invoke($"{_mime}: managed decoder after {_sent} packets to a codec: {reason}; "
            + (replay ? $"replaying {_kept.Count}" : "from a keyframe"));
        if (replay)
        {
            _replayNext = 0;
            foreach (Kept kept in _kept)
            {
                if (kept.Id <= _settled)
                {
                    _given[kept.Timestamp] = _given.GetValueOrDefault(kept.Timestamp) + 1;
                }
            }
        }
        else
        {
            Forget();
        }

        _softwareForever |= forever;
        _softwareNeedsKeyframe = !replay;
        _softwareDrained = false;
        _software = _factory.CreateFallback(_configuration, _options);
        if (_software is null)
        {
            _broken = new CodecException(reason);
            throw new UnsupportedVideoException($"this stream on this device with no software decoder ({reason})");
        }

        if (_skipTo is { } time)
        {
            _software.SkipTo(time);
        }

        FeedSoftware();
    }

    // Gives the managed decoder the packets kept for it, as far as it takes them, and then the drain.
    private void FeedSoftware()
    {
        while (_replayNext >= 0 && _replayNext < _kept.Count)
        {
            Kept kept = _kept[_replayNext];
            VideoPacket packet = new(_arena.AsSpan(kept.Offset, kept.Length), kept.Timestamp, kept.Duration, kept.IsKeyframe);
            bool taken = true;
            try
            {
                taken = _software!.TrySend(packet);
            }
            finally
            {
                // A packet that ends in an error counts as taken.
                _replayNext += taken ? 1 : 0;
            }

            if (!taken)
            {
                return;
            }
        }

        if (_replayNext >= 0)
        {
            _replayNext = -1;
            _kept.Clear();
            _arena = [];
            _used = 0;
            _lost = true;
        }

        if (_draining && !_softwareDrained)
        {
            _software!.Drain();
            _softwareDrained = true;
        }
    }

    private bool ReceiveFromSoftware([NotNullWhen(true)] out VideoFrame? frame)
    {
        long start = Stopwatch.GetTimestamp();

        // Whether this call did some of the catching up: a false return then says nothing about the decoder being full.
        bool worked = _replayNext >= 0;
        while (true)
        {
            FeedSoftware();
            if (_software!.TryReceive(out frame))
            {
                if (!_given.TryGetValue(frame.Timestamp, out int times))
                {
                    return true;
                }

                if (times == 1)
                {
                    _given.Remove(frame.Timestamp);
                }
                else
                {
                    _given[frame.Timestamp] = times - 1;
                }

                frame.Dispose();
                frame = null;
                worked = true;
            }
            else if (_replayNext < 0)
            {
                IsCatchingUp = worked;
                return false;
            }

            ObjectDisposedException.ThrowIf(Volatile.Read(ref _cancel), this);
            if (Stopwatch.GetElapsedTime(start) >= CatchUpSlice)
            {
                IsCatchingUp = true;
                return false;
            }
        }
    }

    private bool SendToSoftware(in VideoPacket packet)
    {
        FeedSoftware();
        if (_replayNext >= 0)
        {
            return false;
        }

        if (_softwareNeedsKeyframe)
        {
            if (_probe.Read(packet.Data) is null)
            {
                return true;
            }

            _softwareNeedsKeyframe = false;
        }

        return _software!.TrySend(packet);
    }

    private void CloseCodec()
    {
        _codec?.Dispose();
        _codec = null;
        _held = -1;
    }

    private void DropReady()
    {
        while (_ready.TryDequeue(out VideoFrame? frame))
        {
            frame.Dispose();
        }
    }
}
