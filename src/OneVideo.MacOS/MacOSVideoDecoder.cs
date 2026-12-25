using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.MacOS;

/// <summary>An H.264 decoder on the macOS system's, copying each picture into a frame.</summary>
/// <remarks>
/// <para>
/// The system's decoder is opened at the first keyframe and held until <see cref="Dispose"/>; a seek keeps it. The system
/// gives pictures as it decodes them, so they are held here until their turn in presentation order. Where the system has no
/// decoder to give or no memory left, <see cref="VideoDecoderBusyException"/> is thrown, and the next call tries again.
/// </para>
/// <para>
/// The packets since the last keyframe are kept. When the decoder fails (the system's video service restarted, for one), a
/// new one is given them again and the pictures already given are left out. While it catches up
/// <see cref="IsCatchingUp"/> is true. A decoder that fails again and again ends in <see cref="VideoDataException"/>, one
/// that stops answering in <see cref="UnsupportedVideoException"/> for good.
/// </para>
/// <para>
/// A picture the system refuses as damaged is left out, and those after it are marked <see cref="VideoFrame.IsCorrupt"/>
/// up to the next IDR picture; a refused keyframe is a <see cref="VideoDataException"/>.
/// </para>
/// <para>
/// Interlaced frames come with both fields woven and <see cref="VideoFrame.FieldOrder"/> set.
/// </para>
/// <para>Like every decoder it is for one thread at a time, but <see cref="Dispose"/> may come from any.</para>
/// </remarks>
public sealed class MacOSVideoDecoder : IVideoDecoder
{
    private const int MaxFailures = 3;
    private const int ReadyLimit = 2;

    // What a packet says of the picture that comes of it.
    private record struct Stamp(long Id, TimeSpan Timestamp, TimeSpan Duration, VideoColorDescription Color, PixelAspectRatio Aspect);

    // A decoded picture that waits for its turn.
    private record struct Pending(nint Picture, int Order, AvcGeometry Geometry, VideoFieldOrder FieldOrder, bool Corrupt, Stamp Stamp);

    private readonly Lock _lock = new();
    private readonly MacOSVideoDecoderFactory _factory;
    private readonly VideoDecoderOptions _options;
    private readonly AvcStream _avc;
    private readonly AvcPictures _pictures = new();
    private readonly VideoFramePool _pool;
    private readonly Queue<VideoFrame> _ready = new(32);
    private readonly List<Pending> _pending = new(20);
    private readonly KeptPackets _kept;
    private readonly Action _open;
    private readonly Action _configure;
    private readonly Action _decode;
    private readonly Action _copy;
    private Session? _session;
    private byte[] _chroma = [];

    // The first field of a pair, held in the sample until the second comes.
    private AvcPictureInfo _half;
    private Stamp _halfStamp;

    private int _next; // the first kept packet the decoder has not had
    private long _ids;
    private long _settled;
    private AvcSequence? _sequence; // of the stream being decoded; null before its start
    private (int SpsId, int Version) _configured;
    private TimeSpan? _floor; // after a start that is not an IDR picture, earlier pictures lack their references
    private bool _waiting = true; // for a keyframe
    private bool _damaged; // a picture was left out since the last IDR picture
    private bool _draining;
    private bool _ended;
    private bool _produced;
    private bool _disposed;
    private int _failures;
    private Exception? _broken;
    private TimeSpan? _skipTo;
    private TimeSpan _latestSent; // of the packets not later than _skipTo

    internal MacOSVideoDecoder(MacOSVideoDecoderFactory factory, VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        _factory = factory;
        _options = options;
        _avc = new AvcStream(configuration, Check);
        _pool = new VideoFramePool(options.MaxFrameMemory);
        _kept = new KeptPackets(factory.MaxKeptBytes);
        _open = () => _session!.Device = _factory.Api.Open(!_factory.SoftwareOnly);
        _configure = () => _session!.Device!.Configure(_session.Sets!, _session.FullRange, _session.Fresh);
        _decode = DecodeSample;
        _copy = Copy;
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
            DropPictures();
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
        DropPictures();
    }

    // Lets go of the pictures not yet given out.
    private void DropPictures()
    {
        foreach (Pending pending in _pending)
        {
            _factory.Api.Release(pending.Picture);
        }

        _pending.Clear();
        _half = default;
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
        if (!MacOSVideoDecoderFactory.Takes(sequence.CodedWidth, sequence.CodedHeight))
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
            if (_next < _kept.Count && Stopwatch.GetElapsedTime(start) >= _factory.CatchUpSlice)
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
        catch (VtException e)
        {
            Recover(e);
        }
        catch (VideoDataException)
        {
            _damaged = true;
            throw;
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
        if (_sequence is null)
        {
            _sequence = unit.Start ?? throw new VideoDataException("The stream does not begin at a keyframe.");
            _floor = unit.Idr ? null : timestamp;
            _pictures.Reset();
            _half = default;
        }

        if (unit.Start is { } start)
        {
            _sequence = start;
            if (unit.Idr)
            {
                _damaged = false;
            }
        }

        var stamp = new Stamp(id, timestamp, duration, _sequence.Color, _sequence.PixelAspectRatio);
        if (!_half.HasSlice)
        {
            _pictures.Begin();
        }

        int held = _pictures.Length;
        AvcPictureInfo picture = _pictures.Read(unit.Data);
        if (!picture.HasSlice)
        {
            return;
        }

        if (_half.HasSlice)
        {
            AvcPictureInfo first = _half;
            _half = default;
            if (picture.Field && picture.Bottom != first.Bottom && picture.FrameNumber == first.FrameNumber && !picture.Idr)
            {
                // The system takes the two fields of a frame as one sample.
                first.Order = Math.Min(first.Order, picture.Order);
                first.Version = picture.Version;
                Decode(0, _pictures.Length, first, _halfStamp);
                return;
            }

            Decode(0, held, first, _halfStamp); // a field without its pair
            Decode(held, _pictures.Length - held, picture, stamp, hold: picture.Field);
            return;
        }

        Decode(held, _pictures.Length - held, picture, stamp, hold: picture.Field);
    }

    // Decodes the picture that lies there in the sample, and gives out those whose turn has come.
    private void Decode(int from, int length, in AvcPictureInfo picture, in Stamp stamp, bool hold = false)
    {
        if (hold)
        {
            // To the front of the sample, where the second field joins it.
            _pictures.Keep(from);
            _half = picture;
            _halfStamp = stamp;
            return;
        }

        if (_session is null)
        {
            _factory.Caps();
            _session = new Session(this);
            _session.Thread.Run(_open, _factory.CodecTimeout);
            _configured = default;
        }

        if (picture.Resets)
        {
            OutputAll();
        }

        Session session = _session;
        try
        {
            if (_configured != (picture.SpsId, picture.Version))
            {
                session.Sets = _pictures.Sets(picture.SpsId);
                session.FullRange = _pictures.FullRange(picture.SpsId);
                session.Fresh = picture.Idr;
                Call(_configure);
                _configured = (picture.SpsId, picture.Version);
            }

            session.From = from;
            session.Length = length;
            Call(_decode);
        }
        catch (VtException e) when (e.Failure == VtFailure.Data)
        {
            _damaged = true;
            _factory.Log?.Invoke($"H.264: {e.Message}");
            if (picture.Idr)
            {
                Restart();
                throw new VideoDataException($"The system's decoder refuses a keyframe: {e.Message}.");
            }

            return;
        }

        nint decoded = session.Picture;
        session.Picture = 0;
        if (decoded != 0)
        {
            _pending.Add(new Pending(decoded, picture.Order, picture.Geometry, picture.FieldOrder, _damaged, stamp));
        }

        while (_pending.Count > picture.Reorder)
        {
            OutputNext();
        }
    }

    private void End()
    {
        try
        {
            if (_half.HasSlice)
            {
                AvcPictureInfo first = _half;
                _half = default;
                Decode(0, _pictures.Length, first, _halfStamp);
            }

            OutputAll();
            _sequence = null;
            _ended = true;
        }
        catch (VtException e)
        {
            Recover(e);
        }
        catch (VideoException)
        {
            Restart();
            throw;
        }
    }

    private void OutputAll()
    {
        while (_pending.Count > 0)
        {
            OutputNext();
        }
    }

    // The waiting picture that comes first in presentation order.
    private void OutputNext()
    {
        int first = 0;
        for (int i = 1; i < _pending.Count; i++)
        {
            if (_pending[i].Order < _pending[first].Order)
            {
                first = i;
            }
        }

        Pending pending = _pending[first];
        _pending.RemoveAt(first);
        try
        {
            long id = pending.Stamp.Id;
            int at = _kept.Count > 0 && id >= _kept[0].Id && id - _kept[0].Id < _kept.Count ? (int)(id - _kept[0].Id) : -1;
            bool given = at >= 0 && _kept[at].Done; // being decoded again
            bool skip = given || pending.Stamp.Timestamp < _floor || (_skipTo is not null && pending.Stamp.Timestamp < _latestSent);
            if (!skip)
            {
                Give(pending);
            }

            if (at >= 0)
            {
                _kept[at].Done = true;
            }

            _settled = Math.Max(_settled, id);
        }
        finally
        {
            _factory.Api.Release(pending.Picture);
        }
    }

    private void Give(in Pending pending)
    {
        Session session = _session!;
        session.Pending = pending.Picture;
        session.Geometry = pending.Geometry;
        Call(_copy);
        VideoFrame frame = session.Frame!;
        session.Frame = null;
        frame.Timestamp = pending.Stamp.Timestamp;
        frame.Duration = pending.Stamp.Duration;
        frame.Color = pending.Stamp.Color;
        frame.PixelAspectRatio = pending.Stamp.Aspect;
        frame.FieldOrder = pending.FieldOrder;
        frame.IsCorrupt = pending.Corrupt;
        _ready.Enqueue(frame);
        _failures = 0;
        if (!_produced)
        {
            _produced = true;
            _factory.Log?.Invoke($"H.264: first picture from the system's decoder, {frame.Visible.Width}x{frame.Visible.Height}, "
                + (session.Device!.IsHardware ? "on the media engine" : "in software"));
        }
    }

    // On the decoder's thread.
    private void DecodeSample()
    {
        Session session = _session!;
        nint picture = session.Device!.Decode(_pictures.Sample.Slice(session.From, session.Length));
        if (session.Thread.IsAbandoned)
        {
            _factory.Api.Release(picture); // it came back after it was given up on
            return;
        }

        session.Picture = picture;
    }

    // On the decoder's thread.
    private void Copy()
    {
        Session session = _session!;
        IVtDevice device = session.Device!;
        VtPicture buffer = device.Describe(session.Pending);
        (int left, int top, int width, int height) = session.Geometry.Region(buffer.Width, buffer.Height);
        _options.CheckPictureSize(width, height);
        int chromaWidth = (width + 1) / 2;
        int chromaHeight = (height + 1) / 2;
        if (_chroma.Length < 2 * chromaWidth * chromaHeight)
        {
            _chroma = new byte[2 * chromaWidth * chromaHeight];
        }

        VideoFrame frame = _pool.Rent(new VideoFrameFormat(width, height), clear: false);
        try
        {
            VideoPlaneLayout y = frame.GetLayout(VideoPlane.Y);
            device.Copy(session.Pending, left, top, width, height, frame.GetPlane(VideoPlane.Y)[y.Origin..], y.Stride, _chroma, 2 * chromaWidth);
            VideoPlaneLayout u = frame.GetLayout(VideoPlane.U);
            VideoPlaneLayout v = frame.GetLayout(VideoPlane.V);
            Span<byte> us = frame.GetPlane(VideoPlane.U)[u.Origin..];
            Span<byte> vs = frame.GetPlane(VideoPlane.V)[v.Origin..];
            for (int row = 0; row < chromaHeight; row++)
            {
                Deinterleave(_chroma.AsSpan(2 * chromaWidth * row, 2 * chromaWidth), us.Slice(row * u.Stride, chromaWidth), vs.Slice(row * v.Stride, chromaWidth));
            }
        }
        catch
        {
            frame.Dispose();
            throw;
        }

        if (session.Thread.IsAbandoned)
        {
            frame.Dispose(); // the copy came back after it was given up on
            return;
        }

        session.Frame = frame;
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

    // One call into the system, on the decoder's thread.
    private void Call(Action call)
    {
        try
        {
            _session!.Thread.Run(call, _factory.CodecTimeout);
        }
        catch (Exception e) when (e is not (VtException or VideoException))
        {
            throw new VtException($"{e.GetType().Name}: {e.Message}", e is OutOfMemoryException ? VtFailure.Busy : VtFailure.Decoder);
        }
    }

    // The system's decoder failed. Another is given the kept packets, unless that has been tried often enough.
    private void Recover(VtException error)
    {
        bool opened = _session?.Device is not null;
        DropPictures();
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
        if (error.Failure == VtFailure.Unsupported)
        {
            Restart();
            throw new UnsupportedVideoException($"H.264 in the system's decoder ({error.Message})");
        }

        if (error.Failure == VtFailure.Busy)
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
        public Session(MacOSVideoDecoder decoder) =>
            Thread = new DriverThread(() => Device?.Dispose(), decoder._factory.ReportStuck);

        public DriverThread Thread { get; }

        public IVtDevice? Device { get; set; }

        // What the calls made on the thread take and give.
        public List<byte[]>? Sets { get; set; }

        public bool FullRange { get; set; }

        public bool Fresh { get; set; }

        public int From { get; set; }

        public int Length { get; set; }

        public nint Picture { get; set; }

        public nint Pending { get; set; }

        public AvcGeometry Geometry { get; set; }

        public VideoFrame? Frame { get; set; }
    }
}
