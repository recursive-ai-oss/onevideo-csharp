using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.Linux;

/// <summary>An H.264 decoder on the graphics card's, copying each picture into a frame.</summary>
/// <remarks>
/// <para>
/// The graphics card's decoder is taken at the first keyframe and held until <see cref="Dispose"/>; a seek keeps it. Where it
/// has none to give or no memory left, <see cref="VideoDecoderBusyException"/> is thrown, and the next call tries again.
/// </para>
/// <para>
/// The packets since the last keyframe are kept. When the driver fails (the device was lost, after standby for one), a new
/// decoder is given them again and the pictures already given are left out. While it catches up <see cref="IsCatchingUp"/> is
/// true. A driver that fails again and again ends in <see cref="VideoDataException"/>, one that stops answering in
/// <see cref="UnsupportedVideoException"/> for good.
/// </para>
/// <para>
/// Interlaced frames come with both fields woven and <see cref="VideoFrame.FieldOrder"/> set.
/// </para>
/// <para>Like every decoder it is for one thread at a time, but <see cref="Dispose"/> may come from any.</para>
/// </remarks>
public sealed class LinuxVideoDecoder : IVideoDecoder
{
    private const int MaxFailures = 3;
    private const int ReadyLimit = 2;

    // Longest one call spends on packets being decoded again before it returns.
    private static readonly TimeSpan CatchUpSlice = TimeSpan.FromMilliseconds(20);

    // What a packet given to the parser says of the picture that comes of it.
    private record struct Stamp(long Id, TimeSpan Timestamp, TimeSpan Duration, VideoColorDescription Color, PixelAspectRatio Aspect, bool Shown);

    private readonly Lock _lock = new();
    private readonly LinuxVideoDecoderFactory _factory;
    private readonly VideoDecoderOptions _options;
    private readonly AvcStream _avc;
    private readonly VideoFramePool _pool;
    private readonly Queue<VideoFrame> _ready = new(32);
    private readonly KeptPackets _kept;
    private readonly Stamp[] _stamps = new Stamp[256];
    private readonly Action _open;
    private readonly Action _newParser;
    private readonly Action _parse;
    private readonly Action _end;
    private Session? _session;
    private NvCaps _caps;
    private byte[] _input = new byte[4096];
    private int _inputLength;
    private long _inputTime;
    private byte[] _chroma = [];

    private int _next; // the first kept packet the parser has not had
    private long _ids;
    private long _settled;
    private AvcSequence? _sequence; // of the parser's stream; null when it needs a new parser
    private TimeSpan? _floor; // after a start that is not an IDR picture, earlier pictures lack their references
    private bool _waiting = true; // for a keyframe
    private bool _damaged; // a packet was left out since the last IDR picture
    private bool _draining;
    private bool _ended;
    private bool _produced;
    private bool _disposed;
    private int _failures;
    private Exception? _broken;
    private TimeSpan? _skipTo;
    private TimeSpan _latestSent; // of the packets not later than _skipTo

    internal LinuxVideoDecoder(LinuxVideoDecoderFactory factory, VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        _factory = factory;
        _options = options;
        _avc = new AvcStream(configuration, Check);
        _pool = new VideoFramePool(options.MaxFrameMemory);
        _kept = new KeptPackets(factory.MaxKeptBytes);
        _open = () => _session!.Device = factory.Api.Open(_session);
        _newParser = () => _session!.Device!.CreateParser();
        _parse = () => _session!.Device!.Parse(_input.AsSpan(0, _inputLength), _inputTime, false);
        _end = () => _session!.Device!.Parse([], 0, true);
        _latestSent = TimeSpan.MinValue;
    }

    public bool IsCatchingUp { get; private set; }

    public bool TrySend(in VideoPacket packet)
    {
        lock (_lock)
        {
            CheckUsable();
            if (_draining)
            {
                throw new InvalidOperationException("Flush the decoder before sending after Drain.");
            }

            IsCatchingUp = false;
            if (_next < _kept.Count)
            {
                Pump();
                if (_next < _kept.Count)
                {
                    return false;
                }
            }

            if (_ready.Count >= ReadyLimit)
            {
                return false;
            }

            AvcSequence? start;
            try
            {
                start = _avc.Read(packet.Data, packet.IsKeyframe).Start;
            }
            catch (VideoDataException)
            {
                _damaged = true;
                throw;
            }
            catch (VideoException)
            {
                // What follows belongs to a stream that was refused.
                Restart();
                throw;
            }

            if (_waiting && start is null)
            {
                return true; // nothing to start from
            }

            _waiting = false;
            long id = ++_ids;
            _kept.Add(packet, id, start is not null);
            if (_skipTo is { } time && packet.Timestamp <= time && packet.Timestamp > _latestSent)
            {
                _latestSent = packet.Timestamp;
            }

            if (_kept.Complete)
            {
                Pump();
            }
            else
            {
                // More since the last keyframe than is kept: decoded without a way back.
                _next = 0;
                Guarded(packet.Data, packet.IsKeyframe, id, packet.Timestamp, packet.Duration);
            }

            return true;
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

            if (_next < _kept.Count || (_draining && !_ended))
            {
                Pump();
            }

            return _ready.TryDequeue(out frame);
        }
    }

    public void SkipTo(TimeSpan time)
    {
        lock (_lock)
        {
            CheckUsable();
            _skipTo = time;
            _latestSent = TimeSpan.MinValue;
        }
    }

    public void Drain()
    {
        lock (_lock)
        {
            CheckUsable();
            _draining = true;
            Pump();
        }
    }

    public void Flush()
    {
        lock (_lock)
        {
            CheckUsable();
            Restart();
            DropReady();
            _draining = false;
            _ended = false;
            _damaged = false;
            _failures = 0;
            _skipTo = null;
            _latestSent = TimeSpan.MinValue;
            IsCatchingUp = false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Close();
            DropReady();
            _pool.Dispose();
        }
    }

    // Forgets the stream up to here; the next packet used must be a place to start.
    private void Restart()
    {
        _kept.Clear();
        _next = 0;
        _sequence = null;
        _waiting = true;
    }

    // Every sequence parameter set, before anything of it reaches the driver.
    private void Check(AvcSequence sequence)
    {
        if (sequence.Profile is not (66 or 77 or 100))
        {
            throw new UnsupportedVideoException($"H.264 profile {sequence.Profile}");
        }

        if (sequence.BitDepth != 8)
        {
            throw new UnsupportedVideoException($"H.264 with {sequence.BitDepth}-bit samples");
        }

        if (sequence.ChromaFormat != 1)
        {
            throw new UnsupportedVideoException("H.264 in a chroma layout other than 4:2:0");
        }

        _options.CheckPictureSize(sequence.CodedWidth, sequence.CodedHeight);
        if (_factory.KnownCaps is { } caps && !caps.Takes(sequence.CodedWidth, sequence.CodedHeight))
        {
            throw new UnsupportedVideoException($"H.264 at {sequence.CodedWidth}x{sequence.CodedHeight} on this graphics card");
        }
    }

    // Gives the parser the kept packets it has not had, and the end of the stream once draining.
    private void Pump()
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            if (_next < _kept.Count)
            {
                KeptPacket kept = _kept[_next];
                _next++;
                Guarded(_kept.Data(_next - 1), kept.IsKeyframe, kept.Id, kept.Timestamp, kept.Duration);
            }
            else if (_draining && !_ended)
            {
                End();
            }
            else
            {
                return;
            }

            // Only packets decoded again can be many.
            if (_next < _kept.Count && Stopwatch.GetElapsedTime(start) >= CatchUpSlice)
            {
                IsCatchingUp = true;
                return;
            }
        }
    }

    private void Guarded(ReadOnlySpan<byte> data, bool isKeyframe, long id, TimeSpan timestamp, TimeSpan duration)
    {
        try
        {
            Feed(data, isKeyframe, id, timestamp, duration);
            int trimmed = _kept.Settle(_settled);
            _next = Math.Max(0, _next - trimmed);
        }
        catch (NvException e)
        {
            Recover(e, opened: _session?.Device is not null);
        }
        catch (VideoException)
        {
            Restart();
            throw;
        }
    }

    private void Feed(ReadOnlySpan<byte> data, bool isKeyframe, long id, TimeSpan timestamp, TimeSpan duration)
    {
        AvcAccessUnit unit = _avc.Read(data, isKeyframe);
        if (_input.Length < unit.Data.Length)
        {
            _input = new byte[Math.Max(unit.Data.Length, 2 * _input.Length)];
        }

        unit.Data.CopyTo(_input);
        _inputLength = unit.Data.Length;
        _inputTime = timestamp.Ticks;
        if (_session is null)
        {
            _caps = _factory.Caps();
            _session = new Session(this);
            _session.Thread.Run(_open, _factory.CodecTimeout);
            _sequence = null;
        }

        if (unit.Start is { } start)
        {
            if (_sequence is { } old && unit.Idr && start != old)
            {
                // New parameter sets: the pictures still in the parser come out first, at their own size.
                Call(_end);
                _sequence = null;
            }

            if (unit.Idr)
            {
                _damaged = false;
            }
        }

        if (_sequence is null)
        {
            Call(_newParser);
            _floor = unit.Idr ? null : timestamp;
        }

        AvcSequence sequence = unit.Start ?? _sequence ?? throw new VideoDataException("The stream does not begin at a keyframe.");
        _sequence = sequence;
        _stamps[id % _stamps.Length] = new Stamp(id, timestamp, duration, sequence.Color, sequence.PixelAspectRatio, false);
        Call(_parse);
    }

    private void End()
    {
        try
        {
            if (_session is not null && _sequence is not null)
            {
                Call(_end);
                _sequence = null;
            }

            _ended = true;
        }
        catch (NvException e)
        {
            Recover(e, opened: true);
        }
        catch (VideoException)
        {
            Restart();
            throw;
        }
    }

    // One call into the parser, with whatever went wrong in its callbacks thrown from here.
    private void Call(Action call)
    {
        Session session = _session!;
        session.Error = null;
        try
        {
            session.Thread.Run(call, _factory.CodecTimeout);
        }
        catch (NvException e) when (!e.Hung && session.Error is not null)
        {
            // The callback's error says more.
        }

        if (session.Error is { } error)
        {
            throw error is NvException or VideoException ? error : new NvException($"{error.GetType().Name}: {error.Message}");
        }
    }

    // The driver failed. Another decoder is given the kept packets, unless that has been tried often enough.
    private void Recover(NvException error, bool opened)
    {
        Close();
        _sequence = null;
        _factory.Log?.Invoke($"H.264: {error.Message}");
        if (error.Hung)
        {
            _broken = new UnsupportedVideoException($"H.264: {error.Message}");
            DropReady();
            throw _broken;
        }

        _next = 0;
        if (error.OutOfMemory)
        {
            // The host may free a decoder and call again; what is kept is then decoded from the start.
            if (!_kept.Complete)
            {
                Restart();
            }

            throw new VideoDecoderBusyException($"The graphics card has no decoder or memory to give now: {error.Message}.");
        }

        if (++_failures > MaxFailures)
        {
            _failures = 0;
            Restart();
            throw opened
                ? new VideoDataException($"The system's decoder fails on this stream: {error.Message}.")
                : new UnsupportedVideoException($"H.264: no decoder can be opened ({error.Message})");
        }

        if (!_kept.Complete)
        {
            Restart();
        }
    }

    private int OnSequence(in NvFormat format)
    {
        // What the driver says is checked like the stream itself.
        if (format.Codec != 4 || format.BitDepth != 8 || format.ChromaFormat != 1)
        {
            throw new UnsupportedVideoException("H.264 other than 8-bit 4:2:0");
        }

        if (format.CodedWidth <= 0 || format.CodedHeight <= 0)
        {
            throw new VideoDataException("The decoder reports no picture size.");
        }

        _options.CheckPictureSize(format.CodedWidth, format.CodedHeight);
        if (!_caps.Takes(format.CodedWidth, format.CodedHeight))
        {
            throw new UnsupportedVideoException($"H.264 at {format.CodedWidth}x{format.CodedHeight} on this graphics card");
        }

        if (format.Left < 0 || format.Top < 0 || format.Right > format.CodedWidth || format.Bottom > format.CodedHeight
            || format.Right <= format.Left || format.Bottom <= format.Top
            || ((format.Right - format.Left) & 1) != 0 || ((format.Bottom - format.Top) & 1) != 0)
        {
            throw new VideoDataException("The decoder reports a cropping that cannot be.");
        }

        Session session = _session!;
        int surfaces = format.MinSurfaces > 0 ? Math.Clamp(format.MinSurfaces + 4, 8, 32) : 20;
        if (session.Format != format)
        {
            session.Format = null;
            session.Device!.CreateDecoder(format, surfaces);
            session.Format = format;
            session.Surfaces = surfaces;
        }

        return session.Surfaces;
    }

    private void OnDecode(int widthInMacroblocks, int heightInMacroblocks, int index, nint picture)
    {
        Session session = _session!;
        if (session.Format is not { } format
            || widthInMacroblocks <= 0 || widthInMacroblocks > (format.CodedWidth + 15) / 16
            || heightInMacroblocks <= 0 || heightInMacroblocks > (format.CodedHeight + 15) / 16
            || (uint)index >= (uint)session.Surfaces)
        {
            throw new VideoDataException("The decoder asks for a picture that does not fit.");
        }

        session.Device!.Decode(picture);
    }

    private void OnDisplay(in NvDisplay display)
    {
        Session session = _session!;
        if (session.Format is not { } format || (uint)display.Index >= (uint)session.Surfaces)
        {
            throw new VideoDataException("The decoder shows a picture that is not there.");
        }

        if (!TryTake(display.Timestamp, out Stamp stamp))
        {
            return;
        }

        int at = _kept.Count > 0 && stamp.Id >= _kept[0].Id && stamp.Id - _kept[0].Id < _kept.Count ? (int)(stamp.Id - _kept[0].Id) : -1;
        bool given = at >= 0 && _kept[at].Done; // being decoded again
        bool skip = given || stamp.Timestamp < _floor || (_skipTo is not null && stamp.Timestamp < _latestSent);
        if (!skip)
        {
            Give(session.Device!, format, display, stamp);
        }

        if (at >= 0)
        {
            _kept[at].Done = true;
        }

        _settled = Math.Max(_settled, stamp.Id);
    }

    // The parser hands back the times it was given, each with the picture it belongs to in presentation order, which need
    // not be the picture of the packet that brought it: it is the time that says what else belongs to the picture.
    private bool TryTake(long time, out Stamp stamp)
    {
        for (long id = Math.Max(1, _ids - _stamps.Length + 1); id <= _ids; id++)
        {
            ref Stamp sent = ref _stamps[id % _stamps.Length];
            if (sent.Id == id && !sent.Shown && sent.Timestamp.Ticks == time)
            {
                sent.Shown = true;
                stamp = sent;
                return true;
            }
        }

        stamp = default;
        return false;
    }

    private void Give(INvDevice device, in NvFormat format, in NvDisplay display, in Stamp stamp)
    {
        int width = format.Right - format.Left;
        int height = format.Bottom - format.Top;
        int chromaWidth = width / 2;
        int chromaHeight = height / 2;
        if (_chroma.Length < 2 * chromaWidth * chromaHeight)
        {
            _chroma = new byte[2 * chromaWidth * chromaHeight];
        }

        VideoFrame frame = _pool.Rent(new VideoFrameFormat(width, height), clear: false);
        try
        {
            VideoPlaneLayout y = frame.GetLayout(VideoPlane.Y);
            bool sound = device.Copy(display, frame.GetPlane(VideoPlane.Y)[y.Origin..], y.Stride, _chroma, 2 * chromaWidth);
            VideoPlaneLayout u = frame.GetLayout(VideoPlane.U);
            VideoPlaneLayout v = frame.GetLayout(VideoPlane.V);
            Span<byte> us = frame.GetPlane(VideoPlane.U)[u.Origin..];
            Span<byte> vs = frame.GetPlane(VideoPlane.V)[v.Origin..];
            for (int row = 0; row < chromaHeight; row++)
            {
                Deinterleave(_chroma.AsSpan(2 * chromaWidth * row, 2 * chromaWidth), us.Slice(row * u.Stride, chromaWidth), vs.Slice(row * v.Stride, chromaWidth));
            }

            frame.Timestamp = stamp.Timestamp;
            frame.Duration = stamp.Duration;
            frame.Color = stamp.Color;
            frame.PixelAspectRatio = stamp.Aspect;
            frame.FieldOrder = display.Progressive ? VideoFieldOrder.Progressive
                : display.TopFieldFirst ? VideoFieldOrder.TopFieldFirst : VideoFieldOrder.BottomFieldFirst;
            frame.IsCorrupt = !sound || _damaged || display.RepeatFirstField < 0;
        }
        catch
        {
            frame.Dispose();
            throw;
        }

        if (_session?.Thread.IsAbandoned != false)
        {
            frame.Dispose(); // the copy came back after it was given up on
            return;
        }

        _ready.Enqueue(frame);
        _failures = 0;
        if (!_produced)
        {
            _produced = true;
            _factory.Log?.Invoke($"H.264: first picture from NVDEC, {width}x{height}");
        }
    }

    private static void Deinterleave(ReadOnlySpan<byte> pairs, Span<byte> first, Span<byte> second)
    {
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            for (; i + 16 <= first.Length; i += 16)
            {
                var low = Vector128.Create(pairs.Slice(2 * i, 16)).AsUInt16();
                var high = Vector128.Create(pairs.Slice((2 * i) + 16, 16)).AsUInt16();
                Vector128.Narrow(low, high).CopyTo(first[i..]);
                Vector128.Narrow(low >> 8, high >> 8).CopyTo(second[i..]);
            }
        }

        for (; i < first.Length; i++)
        {
            first[i] = pairs[2 * i];
            second[i] = pairs[(2 * i) + 1];
        }
    }

    private void Close()
    {
        if (_session is { } session)
        {
            session.Thread.Stop(_factory.CodecTimeout);
            session.Thread.Dispose();
            _session = null;
        }
    }

    private void DropReady()
    {
        while (_ready.TryDequeue(out VideoFrame? frame))
        {
            frame.Dispose();
        }
    }

    private void CheckUsable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_broken is not null)
        {
            throw _broken;
        }
    }

    // One device with its thread. The driver's calls come back here, on that thread, while the decoder waits.
    private sealed class Session : INvSink
    {
        private readonly LinuxVideoDecoder _decoder;

        public Session(LinuxVideoDecoder decoder)
        {
            _decoder = decoder;
            Thread = new DriverThread(() => Device?.Dispose(), decoder._factory.ReportStuck);
        }

        public DriverThread Thread { get; }

        public INvDevice? Device { get; set; }

        public NvFormat? Format { get; set; }

        public int Surfaces { get; set; }

        public Exception? Error { get; set; }

        public int Sequence(in NvFormat format)
        {
            // A thread that was given up on touches nothing of the decoder's.
            if (Thread.IsAbandoned)
            {
                return 0;
            }

            try
            {
                return _decoder.OnSequence(format);
            }
            catch (Exception e)
            {
                Error ??= e;
                return 0;
            }
        }

        public bool Decode(int widthInMacroblocks, int heightInMacroblocks, int index, nint picture)
        {
            if (Thread.IsAbandoned || Error is not null)
            {
                return false;
            }

            try
            {
                _decoder.OnDecode(widthInMacroblocks, heightInMacroblocks, index, picture);
                return true;
            }
            catch (Exception e)
            {
                Error ??= e;
                return false;
            }
        }

        public bool Display(in NvDisplay display)
        {
            if (Thread.IsAbandoned || Error is not null)
            {
                return false;
            }

            try
            {
                _decoder.OnDisplay(display);
                return true;
            }
            catch (Exception e)
            {
                Error ??= e;
                return false;
            }
        }
    }
}
