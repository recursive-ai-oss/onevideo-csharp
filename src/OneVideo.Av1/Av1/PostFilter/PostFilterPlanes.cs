using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RecursiveAI.OneVideo.Av1.PostFilter;

/// <summary>
/// Conversion of an 8 or 16 bit sample, for code shared by both. Generic math would do, but boxes until the JIT has
/// optimised the method.
/// </summary>
internal static class Sample
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Load<T>(T value)
        where T : unmanaged =>
        Unsafe.SizeOf<T>() == 1 ? Unsafe.As<T, byte>(ref value) : Unsafe.As<T, ushort>(ref value);

    /// <summary>Keeps the low bits of a value that has already been clipped.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Store<T>(int value)
        where T : unmanaged
    {
        if (Unsafe.SizeOf<T>() == 1)
        {
            byte narrow = (byte)value;
            return Unsafe.As<byte, T>(ref narrow);
        }

        ushort wide = (ushort)value;
        return Unsafe.As<ushort, T>(ref wide);
    }
}

/// <summary>Rows of one plane, limited to the area a stage works on.</summary>
internal readonly ref struct PlaneView<T>
    where T : unmanaged
{
    private readonly Span<T> _samples;
    private readonly int _origin;
    private readonly int _stride;

    public PlaneView(VideoFrame frame, VideoPlane plane, int width, int height)
    {
        VideoPlaneLayout layout = frame.GetLayout(plane);

        // The area may reach past the coded size, into what follows each row and the rows below the last.
        if (width > layout.Stride - layout.BorderX || height > layout.Height + layout.BorderY)
        {
            throw new ArgumentException(
                $"The {plane} plane is {layout.Width}x{layout.Height} with a stride of {layout.Stride} and a border of {layout.BorderY} rows; {width}x{height} is needed.",
                nameof(frame));
        }

        _samples = MemoryMarshal.Cast<byte, T>(frame.PlaneBytes(plane));
        _origin = layout.Origin;
        _stride = layout.Stride;
        Width = width;
        Height = height;
    }

    public int Width { get; }

    public int Height { get; }

    public int Stride => _stride;

    public Span<T> Row(int y)
    {
        PostFilterFrames.CheckRange(y, 0, Height - 1, nameof(y));
        return _samples.Slice(_origin + (y * _stride), Width);
    }
}

internal static class PostFilterFrames
{
    /// <summary>Checks that two frames of a stage have the same sample format and do not share pixels.</summary>
    public static void Check(VideoFrame input, VideoFrame output)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        VideoFrameFormat format = input.Format;
        if (format.BitDepth is not (8 or 10))
        {
            throw new UnsupportedVideoException($"AV1 {format.BitDepth}-bit post-filtering");
        }

        if (format.Subsampling is not (ChromaSubsampling.Yuv420 or ChromaSubsampling.Yuv422 or ChromaSubsampling.Yuv444 or ChromaSubsampling.Monochrome))
        {
            throw new UnsupportedVideoException($"AV1 {format.Subsampling} post-filtering");
        }

        if (output.Format.BitDepth != format.BitDepth || output.Format.Subsampling != format.Subsampling)
        {
            throw new ArgumentException("The frames differ in bit depth or subsampling.", nameof(output));
        }

        if (input.PlaneBytes(VideoPlane.Y).Overlaps(output.PlaneBytes(VideoPlane.Y)))
        {
            throw new ArgumentException("The stage cannot filter in place.", nameof(output));
        }
    }

    public static int NumPlanes(VideoFrame frame) => frame.Format.Subsampling == ChromaSubsampling.Monochrome ? 1 : 3;

    /// <summary>The spec's Round2( value, shift ) for the plane sizes, where the value is not negative.</summary>
    public static int Subsampled(int value, int shift) => (value + shift) >> shift;

    /// <summary>
    /// Throws unless value is from min to max. The framework's generic helpers box until the JIT has optimised their caller,
    /// and the stages are not to allocate.
    /// </summary>
    public static void CheckRange(int value, int min, int max, string name)
    {
        if (value < min || value > max)
        {
            throw new ArgumentOutOfRangeException(name);
        }
    }

    public static void CheckFrameSize(int width, int height)
    {
        CheckRange(width, 1, 65536, nameof(width));
        CheckRange(height, 1, 65536, nameof(height));
    }
}
