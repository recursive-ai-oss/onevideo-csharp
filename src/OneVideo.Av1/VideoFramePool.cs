using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RecursiveAI.OneVideo;

/// <summary>Pixel storage shared by the frames that view it.</summary>
internal sealed class FrameBuffer
{
    public unsafe FrameBuffer(int capacity)
    {
        // Pinned, so the alignment holds for the array's lifetime and kernels can use pointers freely.
        Data = GC.AllocateArray<byte>(capacity + VideoFramePool.Alignment, pinned: true);
        nint address = (nint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(Data));
        AlignmentOffset = (int)(-address & (VideoFramePool.Alignment - 1));
        Capacity = capacity;
    }

    public byte[] Data { get; }

    public int AlignmentOffset { get; }

    public int Capacity { get; }

    /// <summary>The ranges no decoder may write, when the pool has a <see cref="FrameGuard"/>.</summary>
    public List<(int Start, int Length)>? Guarded { get; set; }

    /// <summary>Number of frames viewing the buffer; guarded by the pool's lock.</summary>
    public int Frames { get; set; }
}

/// <summary>
/// For fuzzing: pools made on a thread while <see cref="ForNewPools"/> is set surround every plane with guard bytes, fill what
/// they hand out with <see cref="Poison"/>, so that a sample nothing wrote shows in the output, and report writes to the guards.
/// </summary>
internal sealed class FrameGuard(byte poison)
{
    public const int Size = 4096;
    private const byte Fence = 0xC7;

    [ThreadStatic]
    public static FrameGuard? ForNewPools;

    private readonly Lock _lock = new();
    private readonly List<FrameBuffer> _buffers = [];
    private string? _violation;

    public byte Poison { get; } = poison;

    // Checks what the buffer's last picture left, then lays it out for the next one.
    public void Prepare(FrameBuffer buffer, in VideoFrameFormat format)
    {
        lock (_lock)
        {
            if (buffer.Guarded is null)
            {
                _buffers.Add(buffer);
            }
            else
            {
                Check(buffer);
            }

            Span<VideoPlaneLayout> planes = stackalloc VideoPlaneLayout[4];
            Span<int> offsets = stackalloc int[4];
            VideoFramePool.ComputeLayout(format, planes, offsets);
            buffer.Guarded ??= [];
            buffer.Guarded.Clear();
            buffer.Data.AsSpan().Fill(Poison);
            int start = 0;
            int added = 0;
            for (int i = 0; i < 4; i++)
            {
                if (!format.HasPlane((VideoPlane)i))
                {
                    continue;
                }

                added += Size;
                int plane = buffer.AlignmentOffset + offsets[i] + added;
                buffer.Guarded.Add((start, plane - start));
                start = plane + (planes[i].Stride * (planes[i].Height + (2 * planes[i].BorderY)) * format.BytesPerSample);
            }

            buffer.Guarded.Add((start, buffer.Data.Length - start));
            foreach ((int from, int length) in buffer.Guarded)
            {
                buffer.Data.AsSpan(from, length).Fill(Fence);
            }
        }
    }

    /// <summary>The first write outside a plane seen so far, or null.</summary>
    public string? Verify()
    {
        lock (_lock)
        {
            foreach (FrameBuffer buffer in _buffers)
            {
                Check(buffer);
            }

            return _violation;
        }
    }

    private void Check(FrameBuffer buffer)
    {
        foreach ((int start, int length) in buffer.Guarded!)
        {
            int at = buffer.Data.AsSpan(start, length).IndexOfAnyExcept(Fence);
            if (at >= 0)
            {
                _violation ??= $"write outside a plane: byte {at} of the {length} guard bytes at {start} of {buffer.Data.Length}";
            }
        }
    }
}

/// <summary>Recycles frames. Thread-safe. Once it has warmed up, renting allocates nothing.</summary>
public sealed class VideoFramePool : IDisposable
{
    internal const int Alignment = 64;

    private const int MaxDimension = 65536;
    private const int MaxBorder = 512;

    private readonly Lock _lock = new();
    private readonly List<FrameBuffer> _buffers = new(32);
    private readonly Stack<VideoFrame> _frames = new(32);
    private readonly long _maxBytes;
    private long _bytes;
    private readonly FrameGuard? _guard = FrameGuard.ForNewPools;
    private bool _disposed;

    /// <param name="maxBytes">Most pixel memory the pool will hold, in use and idle together.</param>
    public VideoFramePool(long maxBytes = long.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        _maxBytes = maxBytes;
    }

    /// <summary>Pixel memory currently allocated.</summary>
    public long AllocatedBytes
    {
        get
        {
            lock (_lock)
            {
                return _bytes;
            }
        }
    }

    /// <summary>A frame with one reference, the whole coded area visible and default properties.</summary>
    /// <param name="format">The storage wanted.</param>
    /// <param name="clear">
    /// True fills every plane, borders included, with black (opaque), so nothing from an earlier picture can show. Pass false only
    /// when every sample of the coded area is written before the frame is output, on error paths too.
    /// </param>
    /// <exception cref="VideoLimitExceededException">The pool's memory limit would be passed.</exception>
    public VideoFrame Rent(in VideoFrameFormat format, bool clear = true)
    {
        int size = Validate(format);
        if (_guard is not null)
        {
            size += 5 * FrameGuard.Size;
        }

        VideoFrame frame;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            FrameBuffer buffer = TakeBuffer(size);
            buffer.Frames = 1;
            _guard?.Prepare(buffer, format);
            frame = _frames.Count > 0 ? _frames.Pop() : new VideoFrame(this);
            frame.Attach(buffer, format);
        }

        if (clear)
        {
            Clear(frame);
        }

        return frame;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _buffers.Clear();
            _frames.Clear();
            _bytes = 0;
        }
    }

    internal bool Guarded => _guard is not null;

    internal VideoFrame Share(VideoFrame source)
    {
        lock (_lock)
        {
            FrameBuffer buffer = source.Buffer;
            buffer.Frames++;
            VideoFrame frame = _frames.Count > 0 ? _frames.Pop() : new VideoFrame(this);
            frame.Attach(buffer, source.Format);
            frame.CopyPropertiesFrom(source);
            return frame;
        }
    }

    internal void Return(VideoFrame frame, FrameBuffer buffer)
    {
        lock (_lock)
        {
            bool idle = --buffer.Frames == 0;
            if (_disposed)
            {
                return;
            }

            _frames.Push(frame);
            if (idle)
            {
                _buffers.Add(buffer);
            }
        }
    }

    /// <summary>Fills in the plane layouts and byte offsets and returns the total size in bytes.</summary>
    internal static long ComputeLayout(in VideoFrameFormat format, Span<VideoPlaneLayout> planes, Span<int> offsets)
    {
        int bytes = format.BytesPerSample;
        long total = 0;
        for (int i = 0; i < 4; i++)
        {
            VideoPlane plane = (VideoPlane)i;
            if (!format.HasPlane(plane))
            {
                continue;
            }

            bool chroma = plane is VideoPlane.U or VideoPlane.V;
            int sx = chroma ? format.ChromaShiftX : 0;
            int sy = chroma ? format.ChromaShiftY : 0;
            int width = (format.Width + sx) >> sx;
            int height = (format.Height + sy) >> sy;
            int borderY = (format.Border + sy) >> sy;

            // The left border is rounded up so that column 0 is aligned; the right one is at least as wide.
            long left = Align((long)((format.Border + sx) >> sx) * bytes);
            long stride = Align(left + ((long)width * bytes) + left);
            planes[i] = new VideoPlaneLayout(width, height, (int)(stride / bytes), (int)(left / bytes), borderY);
            offsets[i] = (int)total;
            total += stride * (height + (2L * borderY));
        }

        return total;
    }

    private static long Align(long value) => (value + Alignment - 1) & ~(long)(Alignment - 1);

    private static int Validate(in VideoFrameFormat format)
    {
        if (format.Width is <= 0 or > MaxDimension || format.Height is <= 0 or > MaxDimension
            || format.Border is < 0 or > MaxBorder || format.BitDepth is < 8 or > 16
            || format.Subsampling is < ChromaSubsampling.Monochrome or > ChromaSubsampling.Yuv444)
        {
            throw new ArgumentOutOfRangeException(nameof(format), format.ToString());
        }

        Span<VideoPlaneLayout> planes = stackalloc VideoPlaneLayout[4];
        Span<int> offsets = stackalloc int[4];
        long size = ComputeLayout(format, planes, offsets);
        if (size > int.MaxValue - (2 * Alignment))
        {
            throw new VideoLimitExceededException($"A {format.Width}x{format.Height} frame is too large.");
        }

        return (int)size;
    }

    private static void Clear(VideoFrame frame)
    {
        VideoFrameFormat format = frame.Format;
        for (VideoPlane plane = VideoPlane.Y; plane <= VideoPlane.Alpha; plane++)
        {
            if (!format.HasPlane(plane))
            {
                continue;
            }

            int value = plane switch
            {
                VideoPlane.Y => 0,
                VideoPlane.Alpha => (1 << format.BitDepth) - 1,
                _ => 1 << (format.BitDepth - 1),
            };

            if (format.BytesPerSample == 1)
            {
                frame.GetPlane(plane).Fill((byte)value);
            }
            else
            {
                frame.GetPlane16(plane).Fill((ushort)value);
            }
        }
    }

    // Called with the lock held.
    private FrameBuffer TakeBuffer(int size)
    {
        for (int i = _buffers.Count - 1; i >= 0; i--)
        {
            if (Fits(_buffers[i], size))
            {
                FrameBuffer found = _buffers[i];
                _buffers.RemoveAt(i);
                return found;
            }
        }

        // The picture size has changed or more frames are in flight: idle buffers of other sizes are of no further use.
        for (int i = _buffers.Count - 1; i >= 0; i--)
        {
            _bytes -= _buffers[i].Capacity;
            _buffers.RemoveAt(i);
        }

        if (size > _maxBytes - _bytes)
        {
            throw new VideoLimitExceededException($"Decoding needs more than the {_maxBytes} bytes of frame memory allowed.");
        }

        FrameBuffer buffer = new(size);
        _bytes += size;
        return buffer;
    }

    private static bool Fits(FrameBuffer buffer, int size) => buffer.Capacity >= size && buffer.Capacity / 2 <= size;
}
