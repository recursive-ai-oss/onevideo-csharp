using System.Runtime.InteropServices;

namespace RecursiveAI.OneVideo;

/// <summary>How the two fields of an interlaced frame follow each other in time. The frame holds them line about.</summary>
public enum VideoFieldOrder
{
    /// <summary>Not interlaced.</summary>
    Progressive,

    /// <summary>The top field, the even lines, comes first.</summary>
    TopFieldFirst,

    /// <summary>The bottom field, the odd lines, comes first.</summary>
    BottomFieldFirst,
}

/// <summary>
/// A reference-counted picture whose pixels come from a <see cref="VideoFramePool"/>.
/// </summary>
/// <remarks>
/// <para>
/// Whoever is handed a frame owns one reference and gives it up with <see cref="Dispose"/>. <see cref="AddRef"/> adds an owner of
/// the same frame; <see cref="ShareBuffer"/> makes a second frame over the same pixels with its own timestamps and other properties.
/// Both, and <see cref="Dispose"/>, are safe from any thread. After the last reference is released the object is recycled and
/// must not be touched again.
/// </para>
/// <para>
/// Once a decoder has output a frame its pixels and properties are read-only: the decoder may still be predicting from them.
/// </para>
/// </remarks>
public sealed class VideoFrame : IDisposable
{
    private readonly VideoFramePool _pool;
    private readonly VideoPlaneLayout[] _planes = new VideoPlaneLayout[4];
    private readonly int[] _offsets = new int[4];
    private FrameBuffer? _buffer;
    private int _references;

    internal VideoFrame(VideoFramePool pool) => _pool = pool;

    public VideoFrameFormat Format { get; private set; }

    /// <summary>The part of the coded picture to show.</summary>
    public VideoRect Visible { get; private set; }

    public PixelAspectRatio PixelAspectRatio { get; set; }

    public VideoColorDescription Color { get; set; }

    /// <summary>Presentation time.</summary>
    public TimeSpan Timestamp { get; set; }

    /// <summary>How long the frame is shown; zero when unknown.</summary>
    public TimeSpan Duration { get; set; }

    /// <summary>Set on a frame that was concealed or predicted from damaged or missing data.</summary>
    public bool IsCorrupt { get; set; }

    /// <summary>Whether the frame is interlaced, and which field then comes first. Decoders do not deinterlace.</summary>
    public VideoFieldOrder FieldOrder { get; set; }

    internal FrameBuffer Buffer => _buffer ?? throw new ObjectDisposedException(nameof(VideoFrame));

    public void SetVisible(VideoRect visible)
    {
        if (visible.X < 0 || visible.Y < 0 || visible.Width <= 0 || visible.Height <= 0
            || visible.Width > Format.Width - visible.X || visible.Height > Format.Height - visible.Y)
        {
            throw new ArgumentOutOfRangeException(nameof(visible));
        }

        Visible = visible;
    }

    public VideoPlaneLayout GetLayout(VideoPlane plane)
    {
        if (!Format.HasPlane(plane))
        {
            throw new ArgumentOutOfRangeException(nameof(plane), $"The frame has no {plane} plane.");
        }

        return _planes[(int)plane];
    }

    /// <summary>
    /// A whole plane of an 8-bit frame, borders included; sample (x, y) is at <c>Origin + y * Stride + x</c>. The memory is
    /// pinned, and the sample at <c>Origin</c> of every row is 64-byte aligned.
    /// </summary>
    public Span<byte> GetPlane(VideoPlane plane)
    {
        if (Format.BytesPerSample != 1)
        {
            throw new InvalidOperationException("The frame has 16-bit samples; use GetPlane16.");
        }

        return PlaneBytes(plane);
    }

    /// <summary>As <see cref="GetPlane"/>, for bit depths above 8.</summary>
    public Span<ushort> GetPlane16(VideoPlane plane)
    {
        if (Format.BytesPerSample != 2)
        {
            throw new InvalidOperationException("The frame has 8-bit samples; use GetPlane.");
        }

        return MemoryMarshal.Cast<byte, ushort>(PlaneBytes(plane));
    }

    /// <summary>One row of the visible area of a plane, as bytes: two per sample, native endian, for bit depths above 8.</summary>
    public ReadOnlySpan<byte> GetVisibleRow(VideoPlane plane, int row)
    {
        VideoRect area = GetVisible(plane);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)row, (uint)area.Height, nameof(row));
        VideoPlaneLayout layout = GetLayout(plane);
        int start = layout.Origin + ((area.Y + row) * layout.Stride) + area.X;
        return PlaneBytes(plane).Slice(start * Format.BytesPerSample, area.Width * Format.BytesPerSample);
    }

    /// <summary>The visible rectangle in the samples of one plane.</summary>
    public VideoRect GetVisible(VideoPlane plane)
    {
        if (plane is VideoPlane.Y or VideoPlane.Alpha)
        {
            return Visible;
        }

        int sx = Format.ChromaShiftX;
        int sy = Format.ChromaShiftY;
        // Every chroma sample that a visible luma sample falls on, also when the rectangle starts at an odd position.
        int x = Visible.X >> sx;
        int y = Visible.Y >> sy;
        return new VideoRect(x, y, ((Visible.X + Visible.Width + sx) >> sx) - x, ((Visible.Y + Visible.Height + sy) >> sy) - y);
    }

    public VideoFrame AddRef()
    {
        int seen = Volatile.Read(ref _references);
        while (true)
        {
            ObjectDisposedException.ThrowIf(seen <= 0, this);

            int previous = Interlocked.CompareExchange(ref _references, seen + 1, seen);
            if (previous == seen)
            {
                return this;
            }

            seen = previous;
        }
    }

    /// <summary>A new frame over the same pixels, starting with a copy of this frame's properties.</summary>
    public VideoFrame ShareBuffer() => _pool.Share(this);

    /// <summary>Releases one reference.</summary>
    public void Dispose()
    {
        int left = Interlocked.Decrement(ref _references);
        if (left == 0)
        {
            FrameBuffer buffer = _buffer!;
            _buffer = null;
            _pool.Return(this, buffer);
        }
        else if (left < 0)
        {
            Interlocked.Increment(ref _references);
            throw new ObjectDisposedException(nameof(VideoFrame), "The frame was released more often than it was referenced.");
        }
    }

    internal void Attach(FrameBuffer buffer, in VideoFrameFormat format)
    {
        _buffer = buffer;
        _references = 1;
        Format = format;
        Visible = new VideoRect(0, 0, format.Width, format.Height);
        PixelAspectRatio = PixelAspectRatio.Square;
        Color = VideoColorDescription.Unspecified;
        Timestamp = default;
        Duration = default;
        IsCorrupt = false;
        FieldOrder = VideoFieldOrder.Progressive;
        VideoFramePool.ComputeLayout(format, _planes, _offsets);
        if (_pool.Guarded)
        {
            for (int i = 0, guards = 0; i < 4; i++)
            {
                if (format.HasPlane((VideoPlane)i))
                {
                    _offsets[i] += ++guards * FrameGuard.Size;
                }
            }
        }
    }

    internal void CopyPropertiesFrom(VideoFrame other)
    {
        Visible = other.Visible;
        PixelAspectRatio = other.PixelAspectRatio;
        Color = other.Color;
        Timestamp = other.Timestamp;
        Duration = other.Duration;
        IsCorrupt = other.IsCorrupt;
        FieldOrder = other.FieldOrder;
    }

    internal Span<byte> PlaneBytes(VideoPlane plane)
    {
        VideoPlaneLayout layout = GetLayout(plane);
        FrameBuffer buffer = Buffer;
        int length = layout.Stride * (layout.Height + (2 * layout.BorderY)) * Format.BytesPerSample;
        return buffer.Data.AsSpan(buffer.AlignmentOffset + _offsets[(int)plane], length);
    }
}
