using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.Windows;

/// <summary>An H.264 decoder on the Windows system's, copying each picture into a frame.</summary>
/// <remarks>
/// <para>
/// The system's decoder is opened at the first keyframe and held until <see cref="Dispose"/>; a seek keeps it. It decodes on
/// the graphics card where that takes the picture size. Where the card fails more than once or has no memory left, the
/// system's software decoder goes on with the stream; where there is no memory for that either,
/// <see cref="VideoDecoderBusyException"/> is thrown, and the next call tries again.
/// </para>
/// <para>
/// The packets since the last keyframe are kept. When the decoder fails (the graphics device was lost, after standby or a
/// driver update for one), a new one is given them again and the pictures already given are left out. While it catches up
/// <see cref="IsCatchingUp"/> is true. A decoder that fails again and again ends in <see cref="VideoDataException"/>, one
/// that stops answering in <see cref="UnsupportedVideoException"/> for good.
/// </para>
/// <para>
/// Interlaced frames come with both fields woven and <see cref="VideoFrame.FieldOrder"/> set.
/// </para>
/// <para>Like every decoder it is for one thread at a time, but <see cref="Dispose"/> may come from any.</para>
/// </remarks>
public sealed class WindowsVideoDecoder : IVideoDecoder
{
    private const int MaxFailures = 3;
    private const int ReadyLimit = 2;

    // Longest one call spends on packets being decoded again before it returns.
    private static readonly TimeSpan CatchUpSlice = TimeSpan.FromMilliseconds(20);

    // What a packet given to the decoder says of the picture that comes of it.
    private record struct Stamp(long Id, TimeSpan Timestamp, TimeSpan Duration, VideoColorDescription Color, PixelAspectRatio Aspect, bool Shown);

    private readonly Lock _lock = new();
    private readonly WindowsVideoDecoderFactory _factory;
    private readonly VideoDecoderOptions _options;
    private readonly AvcStream _avc;
    private readonly VideoFramePool _pool;
    private readonly Queue<VideoFrame> _ready = new(32);
    private readonly KeptPackets _kept;
    private readonly Stamp[] _stamps = new Stamp[256];
    private readonly Action _open;
    private readonly Action _reset;
    private readonly Action _give;
    private readonly Action _output;
    private readonly Action _copy;
    private readonly Action _drain;
    private Session? _session;
    private byte[] _input = new byte[4096];
    private int _inputLength;
    private long _inputTime;
    private int _codedWidth;
    private int _codedHeight;
    private bool _software; // the graphics card failed this stream
    private bool _hardware; // the decoder last opened used the card
    private byte[] _chroma = [];

    private int _next; // the first kept packet the decoder has not had
    private long _ids;
    private long _settled;
    private AvcSequence? _sequence; // of the decoder's stream; null when it is to be flushed first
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

    internal WindowsVideoDecoder(WindowsVideoDecoderFactory factory, VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        _factory = factory;
        _options = options;
        _avc = new AvcStream(configuration, Check);
        _pool = new VideoFramePool(options.MaxFrameMemory);
        _kept = new KeptPackets(factory.MaxKeptBytes);
        _open = Open;
        _reset = () => _session!.Device!.Flush();
        _give = () => _session!.Accepted = _session.Device!.TryInput(_input.AsSpan(0, _inputLength), _inputTime);
        _output = () => _session!.HasPicture = _session.Device!.TryOutput(out _session.Picture);
        _copy = Copy;
        _drain = () => _session!.Device!.Drain();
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

    // Every sequence parameter set, before anything of it reaches the system.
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
        if (_factory.KnownCaps is { } caps && !caps.Takes(sequence.Width, sequence.Height))
        {
            throw new UnsupportedVideoException($"H.264 at {sequence.Width}x{sequence.Height} in the system's decoder");
        }
    }

    // Gives the decoder the kept packets it has not had, and the end of the stream once draining.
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
        catch (MfException e)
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
        if (unit.Start is { } start)
        {
            _codedWidth = start.CodedWidth;
            _codedHeight = start.CodedHeight;
            if (_sequence is { } old && unit.Idr && start != old)
            {
                // New parameter sets: the pictures still in the decoder come out first, at their own size.
                Call(_drain);
                Collect();
                _sequence = null;
            }

            if (unit.Idr)
            {
                _damaged = false;
            }
        }

        AvcSequence sequence = unit.Start ?? _sequence ?? throw new VideoDataException("The stream does not begin at a keyframe.");
        if (_session is null)
        {
            _factory.Caps();
            _session = new Session(this);
            _session.Thread.Run(_open, _factory.CodecTimeout);
            _sequence = null;
        }

        if (_sequence is null)
        {
            Call(_reset);
            _floor = unit.Idr ? null : timestamp;
        }

        _sequence = sequence;
        _stamps[id % _stamps.Length] = new Stamp(id, timestamp, duration, sequence.Color, sequence.PixelAspectRatio, false);
        while (true)
        {
            Call(_give);
            bool accepted = _session.Accepted;
            int collected = Collect();
            if (accepted)
            {
                return;
            }

            if (collected == 0)
            {
                throw new MfException("the decoder takes no input and gives no picture");
            }
        }
    }

    private void Open()
    {
        bool hardware = !_software && !_factory.SoftwareOnly && _factory.KnownCaps?.HardwareTakes(_codedWidth, _codedHeight) != false;
        _hardware = hardware;
        _session!.Device = _factory.Api.Open(_codedWidth, _codedHeight, hardware);
        _hardware = _session.Device.IsHardware;
    }

    // Takes the pictures the decoder has ready.
    private int Collect()
    {
        int count = 0;
        while (true)
        {
            Call(_output);
            if (!_session!.HasPicture)
            {
                return count;
            }

            if (++count > 64)
            {
                throw new MfException("the decoder gives pictures without end");
            }

            OnPicture(_session.Picture);
        }
    }

    private void End()
    {
        try
        {
            if (_session is not null && _sequence is not null)
            {
                Call(_drain);
                Collect();
                _sequence = null;
            }

            _ended = true;
        }
        catch (MfException e)
        {
            Recover(e, opened: true);
        }
        catch (VideoException)
        {
            Restart();
            throw;
        }
    }

    // One call into the system's decoder, on its thread.
    private void Call(Action call)
    {
        try
        {
            _session!.Thread.Run(call, _factory.CodecTimeout);
        }
        catch (Exception e) when (e is not (MfException or VideoException))
        {
            throw new MfException($"{e.GetType().Name}: {e.Message}", e is OutOfMemoryException);
        }
    }

    // The system's decoder failed. Another is given the kept packets, unless that has been tried often enough.
    private void Recover(MfException error, bool opened)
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
        bool hardware = _hardware && !_software;
        if (hardware && (error.OutOfMemory || _failures > 0))
        {
            // The card has no more to give, or fails this stream: the system's software decoder goes on with it.
            _software = true;
            _failures = 0;
            _factory.Log?.Invoke("H.264: decoding in software from here");
        }
        else if (error.OutOfMemory)
        {
            // The host may free a decoder and call again; what is kept is then decoded from the start.
            if (!_kept.Complete)
            {
                Restart();
            }

            throw new VideoDecoderBusyException($"The system has no decoder or memory to give now: {error.Message}.");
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

    private void OnPicture(in MfPicture picture)
    {
        // What the system says is checked like the stream itself.
        if (picture.Width <= 0 || picture.Height <= 0 || picture.Left < 0 || picture.Top < 0
            || picture.Width > picture.FrameWidth - picture.Left || picture.Height > picture.FrameHeight - picture.Top
            || ((picture.Left | picture.Top | picture.Width | picture.Height) & 1) != 0)
        {
            throw new VideoDataException("The decoder reports a cropping that cannot be.");
        }

        // With cropping at the left or top the software decoder writes the region from the origin instead, and the rest of
        // the picture is lost: better no picture than that one.
        if ((picture.Left | picture.Top) != 0)
        {
            throw new UnsupportedVideoException("H.264 cropped at the left or top, in the system's decoder");
        }

        _options.CheckPictureSize(picture.Width, picture.Height);
        if (!TryTake(picture.Time, out Stamp stamp))
        {
            return;
        }

        int at = _kept.Count > 0 && stamp.Id >= _kept[0].Id && stamp.Id - _kept[0].Id < _kept.Count ? (int)(stamp.Id - _kept[0].Id) : -1;
        bool given = at >= 0 && _kept[at].Done; // being decoded again
        bool skip = given || stamp.Timestamp < _floor || (_skipTo is not null && stamp.Timestamp < _latestSent);
        if (!skip)
        {
            Give(picture, stamp);
        }

        if (at >= 0)
        {
            _kept[at].Done = true;
        }

        _settled = Math.Max(_settled, stamp.Id);
    }

    // The decoder hands back the times it was given, each with the picture it belongs to in presentation order, which need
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

    private void Give(in MfPicture picture, in Stamp stamp)
    {
        int width = picture.Width;
        int height = picture.Height;
        int chromaWidth = width / 2;
        int chromaHeight = height / 2;
        if (_chroma.Length < 2 * chromaWidth * chromaHeight)
        {
            _chroma = new byte[2 * chromaWidth * chromaHeight];
        }

        VideoFrame frame = _pool.Rent(new VideoFrameFormat(width, height), clear: false);
        try
        {
            _session!.Frame = frame;
            Call(_copy);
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
            frame.FieldOrder = !picture.Interlaced ? VideoFieldOrder.Progressive
                : picture.BottomFieldFirst ? VideoFieldOrder.BottomFieldFirst : VideoFieldOrder.TopFieldFirst;
            frame.IsCorrupt = _damaged;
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
            _factory.Log?.Invoke($"H.264: first picture from the system's decoder, {width}x{height}, {(_hardware ? "on the graphics card" : "in software")}");
        }
    }

    // On the decoder's thread.
    private void Copy()
    {
        VideoFrame frame = _session!.Frame!;
        VideoPlaneLayout y = frame.GetLayout(VideoPlane.Y);
        _session.Device!.Copy(frame.GetPlane(VideoPlane.Y)[y.Origin..], y.Stride, _chroma, frame.Visible.Width);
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

    // One decoder of the system's with its thread.
    private sealed class Session
    {
        public Session(WindowsVideoDecoder decoder) =>
            Thread = new DriverThread(() => Device?.Dispose(), decoder._factory.ReportStuck);

        public DriverThread Thread { get; }

        public IMfDevice? Device { get; set; }

        // What the calls made on the thread hand over.
        public bool Accepted { get; set; }

        public bool HasPicture { get; set; }

        public MfPicture Picture;

        public VideoFrame? Frame { get; set; }
    }
}
