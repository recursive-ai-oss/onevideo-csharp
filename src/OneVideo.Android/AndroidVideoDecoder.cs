using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace RecursiveAI.OneVideo.Android;

/// <summary>
/// A decoder on one of Android's codecs, copying each picture into a frame, that goes on with a managed decoder where the
/// codec cannot.
/// </summary>
/// <remarks>
/// <para>
/// A stream the device cannot decode (another chroma layout or bit depth, no codec, a codec that will not start or fails
/// before its first frame) is decoded by the managed decoder from its first packet, and nothing is lost.
/// </para>
/// <para>
/// A codec that fails later (taken by another application, or crashed) loses the frames inside it; decoding goes on with
/// the managed decoder from the next keyframe. After <see cref="Flush"/> the codec is tried again, up to three failures.
/// </para>
/// <para>Like every decoder it is for one thread at a time, but <see cref="Dispose"/> may come from any.</para>
/// </remarks>
public sealed class AndroidVideoDecoder : IVideoDecoder
{
    private const int MaxFailures = 3;
    private const int MaxReplayPackets = 64;
    private const int MaxReplayBytes = 16 << 20;
    private const long WaitSliceUs = 5_000;

    // What a packet sent to the codec says of the frame that comes of it.
    private readonly record struct Stamp(long Id, TimeSpan Timestamp, TimeSpan Duration, int BitDepth, VideoColorDescription Color);

    private sealed record Kept(byte[] Data, byte[] Alpha, TimeSpan Timestamp, TimeSpan Duration, bool IsKeyframe);

    private readonly Lock _lock = new();
    private readonly AndroidVideoDecoderFactory _factory;
    private readonly string _mime;
    private readonly VideoCodecConfiguration _configuration;
    private readonly VideoDecoderOptions _options;
    private readonly VideoFramePool _pool;
    private readonly Queue<VideoFrame> _ready = new(2);
    private readonly Stamp[] _stamps = new Stamp[256];

    // Packets sent to a codec that has not yet given a frame, for the managed decoder should it never give one.
    private readonly List<Kept> _replay = [];
    private StreamProbe _probe;
    private StreamInfo _stream;
    private ICodec? _codec;
    private IVideoDecoder? _software;
    private Exception? _broken;
    private bool _softwareForever;
    private bool _softwareNeedsKeyframe;
    private bool _softwareDrained;
    private bool _produced;
    private bool _replayLost;
    private bool _keptCurrent;
    private bool _draining;
    private bool _endQueued;
    private bool _ended;
    private bool _disposed;
    private bool _cancel;
    private int _failures;
    private int _replayBytes;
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

            StreamInfo? key = _probe.Read(packet.Data);
            if (key is { } stream)
            {
                _options.CheckPictureSize(stream.Width, stream.Height);
                _stream = stream;
                if (stream.Unsupported is { } feature)
                {
                    UseSoftware($"the stream has {feature}", forever: true, needsKeyframe: false);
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
                return SendToCodec(packet);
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

            if (_software is null)
            {
                return false;
            }

            FeedSoftware();
            return _software.TryReceive(out frame);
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
            ForgetReplay();
            _draining = _endQueued = _ended = _softwareDrained = _softwareNeedsKeyframe = false;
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
            ForgetReplay();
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
        _produced = _replayLost = _endQueued = _ended = false;
    }

    private unsafe bool SendToCodec(in VideoPacket packet)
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
        if (!_produced)
        {
            Keep(packet);
        }

        packet.Data.CopyTo(new Span<byte>((void*)buffer, capacity));
        long id = ++_sent;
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
        _produced = true;
        ForgetReplay();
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

        if (Stopwatch.GetElapsedTime(since) > _factory.CodecTimeout)
        {
            throw new CodecException($"The codec did not {what} in {_factory.CodecTimeout.TotalSeconds} s.");
        }

        return since;
    }

    private void Keep(in VideoPacket packet)
    {
        if (_replayLost)
        {
            return;
        }

        if (_replay.Count == MaxReplayPackets || _replayBytes + packet.Data.Length > MaxReplayBytes)
        {
            ForgetReplay();
            _replayLost = true;
            return;
        }

        _replay.Add(new Kept(packet.Data.ToArray(), packet.AlphaData.ToArray(), packet.Timestamp, packet.Duration, packet.IsKeyframe));
        _replayBytes += packet.Data.Length;
        _keptCurrent = true;
    }

    private void ForgetReplay()
    {
        _replay.Clear();
        _replayBytes = 0;
    }

    private void Fail(CodecException error)
    {
        if (error.Hung)
        {
            _factory.ReportHung();
        }

        bool whole = !_produced && !_replayLost;
        _failures++;
        CloseCodec();
        // A codec that never gave a frame is unlikely to after a seek.
        UseSoftware(error.Message, forever: whole, needsKeyframe: !whole);
        if (!whole)
        {
            ForgetReplay();
        }

        FeedSoftware();
    }

    private void UseSoftware(string reason, bool forever, bool needsKeyframe)
    {
        CloseCodec();
        FallbackReason = reason;
        _softwareForever |= forever;
        _softwareNeedsKeyframe = needsKeyframe;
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
    }

    // Gives the managed decoder the packets kept for it, as far as it takes them, and then the drain.
    private void FeedSoftware()
    {
        while (_replay.Count > 0)
        {
            Kept kept = _replay[0];
            VideoPacket packet = new(kept.Data, kept.Timestamp, kept.Duration, kept.IsKeyframe, kept.Alpha);
            bool taken = true;
            try
            {
                taken = _software!.TrySend(packet);
            }
            finally
            {
                if (taken)
                {
                    _replay.RemoveAt(0);
                }
            }

            if (!taken)
            {
                return;
            }
        }

        _replayBytes = 0;
        if (_draining && !_softwareDrained)
        {
            _software!.Drain();
            _softwareDrained = true;
        }
    }

    private bool SendToSoftware(in VideoPacket packet)
    {
        FeedSoftware();
        if (_replay.Count > 0)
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
