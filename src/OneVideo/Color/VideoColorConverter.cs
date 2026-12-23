using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo;

/// <summary>Byte order of a converted pixel in memory.</summary>
public enum VideoPixelOrder
{
    Rgba,
    Bgra,
}

/// <summary>Settings of a <see cref="VideoColorConverter"/>.</summary>
public sealed record VideoColorConverterOptions
{
    public VideoPixelOrder PixelOrder { get; init; }

    /// <summary>Multiplies the colour channels by alpha. Frames without an alpha plane are opaque either way.</summary>
    public bool PremultiplyAlpha { get; init; }

    /// <summary>
    /// Peak luminance of PQ content, in cd/m²: the content's mastering display or maximum light level when the container gives one.
    /// Brighter pixels keep their hue and come out at peak. From 203 to 10000; HLG ignores it.
    /// </summary>
    public double HdrPeakNits { get; init; } = 1000;
}

internal enum ColorSimdPath
{
    Scalar,
    Vector128,
    Vector256,
    Vector512,
}

/// <summary>
/// Converts frames to 8-bit RGBA or BGRA for display in sRGB (SDR) on a BT.709 gamut.
/// </summary>
/// <remarks>
/// <para>
/// The output is the frame's visible rectangle, unscaled: <c>Visible.Width</c> by <c>Visible.Height</c> pixels of four bytes.
/// Chroma is interpolated bilinearly at the signalled sample position.
/// </para>
/// <para>
/// Unspecified values are filled in from the rest of the description, then from the visible size: the matrix is BT.2020 for
/// PQ, HLG or BT.2020 primaries, otherwise BT.709 when the picture is at least 1280 wide or more than 576 high and BT.601 when
/// smaller; chroma sits top-left for PQ and HLG and left otherwise.
/// </para>
/// <para>
/// SDR pictures are matrixed without touching their transfer curve, except that BT.2020 and Display P3 primaries are mapped to
/// BT.709. PQ and HLG (ITU-R BT.2100) are tone-mapped with the maxRGB form of the EETF in ITU-R BT.2408 Annex 5, which scales
/// the three linear channels together and so keeps their ratios.
/// </para>
/// <para>
/// Calls are thread-safe, and threads may convert different rows of one frame at once. After the first frame of a format
/// nothing is allocated. Use one converter per stream: it caches the tables of the last format only.
/// </para>
/// </remarks>
public sealed class VideoColorConverter
{
    private readonly VideoColorConverterOptions _options;
    private ColorPlan? _plan;
    private long _vectorPixels;

    public VideoColorConverter(VideoColorConverterOptions? options = null)
    {
        _options = options ?? new VideoColorConverterOptions();
        if (!(_options.HdrPeakNits >= ColorMath.SdrWhiteNits && _options.HdrPeakNits <= 10000))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "HdrPeakNits must be from 203 to 10000.");
        }

        if (_options.PixelOrder is not (VideoPixelOrder.Rgba or VideoPixelOrder.Bgra))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Unknown pixel order.");
        }

        Path = Vector512.IsHardwareAccelerated ? ColorSimdPath.Vector512
            : Vector256.IsHardwareAccelerated ? ColorSimdPath.Vector256
            : Vector128.IsHardwareAccelerated ? ColorSimdPath.Vector128
            : ColorSimdPath.Scalar;
    }

    /// <summary>The kernels to use; tests override it.</summary>
    internal ColorSimdPath Path { get; set; }

    /// <summary>Pixels converted by vector kernels so far.</summary>
    internal long VectorPixels => Interlocked.Read(ref _vectorPixels);

    /// <summary>Converts the whole visible picture.</summary>
    /// <param name="frame">The picture. The caller keeps its reference.</param>
    /// <param name="destination">At least <c>(height - 1) * stride + width * 4</c> bytes.</param>
    /// <param name="stride">Bytes from one output row to the next; at least <c>width * 4</c>.</param>
    /// <exception cref="UnsupportedVideoException">The frame's bit depth or matrix cannot be converted.</exception>
    public void Convert(VideoFrame frame, Span<byte> destination, int stride)
    {
        ArgumentNullException.ThrowIfNull(frame);
        Convert(frame, destination, stride, 0, frame.Visible.Height);
    }

    /// <summary>Converts some rows of the visible picture, so that callers can split a frame across threads.</summary>
    /// <param name="frame">The picture. The caller keeps its reference.</param>
    /// <param name="destination">The buffer of the whole picture, starting at row 0.</param>
    /// <param name="stride">Bytes from one output row to the next; at least <c>width * 4</c>.</param>
    /// <param name="firstRow">First visible row to convert.</param>
    /// <param name="rowCount">How many rows to convert.</param>
    /// <exception cref="UnsupportedVideoException">The frame's bit depth or matrix cannot be converted.</exception>
    public unsafe void Convert(VideoFrame frame, Span<byte> destination, int stride, int firstRow, int rowCount)
    {
        ArgumentNullException.ThrowIfNull(frame);
        VideoRect visible = frame.Visible;
        ArgumentOutOfRangeException.ThrowIfLessThan(stride / 4, visible.Width, nameof(stride));
        if (destination.Length < ((long)stride * (visible.Height - 1)) + (visible.Width * 4L))
        {
            throw new ArgumentException("The destination is too small for the picture.", nameof(destination));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(firstRow);
        ArgumentOutOfRangeException.ThrowIfNegative(rowCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rowCount, visible.Height - firstRow);

        ColorPlan plan = GetPlan(frame);
        ushort[] scratch = ArrayPool<ushort>.Shared.Rent((visible.Width + 2) * 2);
        try
        {
            // The planes are views of pinned memory, so these pointers stay valid.
            VideoFrameFormat format = frame.Format;
            FramePlanes planes = new()
            {
                Y = Plane(frame, VideoPlane.Y),
                U = format.HasPlane(VideoPlane.U) ? Plane(frame, VideoPlane.U) : default,
                V = format.HasPlane(VideoPlane.V) ? Plane(frame, VideoPlane.V) : default,
                Alpha = format.HasAlpha ? Plane(frame, VideoPlane.Alpha) : default,
                Visible = visible,
                ShiftX = format.ChromaShiftX,
                ShiftY = format.ChromaShiftY,
            };

            fixed (byte* output = destination)
            fixed (ushort* rows = scratch)
            {
                long vectorPixels = 0;
                for (int row = firstRow; row < firstRow + rowCount; row++)
                {
                    uint* pixels = (uint*)(output + ((long)row * stride));
                    vectorPixels += format.BytesPerSample == 1
                        ? ConvertRow<byte>(plan, planes, row, pixels, rows, rows + visible.Width + 2)
                        : ConvertRow<ushort>(plan, planes, row, pixels, rows, rows + visible.Width + 2);
                }

                Interlocked.Add(ref _vectorPixels, vectorPixels);
            }
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(scratch);
        }
    }

    private static unsafe PlanePointer Plane(VideoFrame frame, VideoPlane plane)
    {
        VideoPlaneLayout layout = frame.GetLayout(plane);
        int bytes = frame.Format.BytesPerSample;
        byte* start = (byte*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref MemoryMarshal.GetReference(
            bytes == 1 ? frame.GetPlane(plane) : MemoryMarshal.AsBytes(frame.GetPlane16(plane))));
        return new PlanePointer(start + ((long)layout.Origin * bytes), (long)layout.Stride * bytes);
    }

    private unsafe int ConvertRow<T>(ColorPlan plan, in FramePlanes planes, int row, uint* pixels, ushort* u, ushort* v)
        where T : unmanaged
    {
        int done = Path switch
        {
            ColorSimdPath.Vector512 => VectorConversion.Row<Lanes512, T>(plan, planes, row, pixels, u, v),
            ColorSimdPath.Vector256 => VectorConversion.Row<Lanes256, T>(plan, planes, row, pixels, u, v),
            ColorSimdPath.Vector128 => VectorConversion.Row<Lanes128, T>(plan, planes, row, pixels, u, v),
            _ => 0,
        };

        ScalarConversion.Row<T>(plan, planes, row, pixels, done);
        if (planes.Alpha.Origin != null)
        {
            ScalarConversion.ApplyAlpha<T>(plan, planes, row, pixels, _options.PremultiplyAlpha);
        }

        return done;
    }

    private ColorPlan GetPlan(VideoFrame frame)
    {
        ColorKey key = ColorKey.Resolve(frame);
        ColorPlan? plan = Volatile.Read(ref _plan);
        if (plan is null || plan.Key != key)
        {
            plan = new ColorPlan(key, _options);
            Volatile.Write(ref _plan, plan);
        }

        return plan;
    }
}

/// <summary>Sample (0, 0) of a plane and the distance between its rows, in bytes.</summary>
internal readonly unsafe struct PlanePointer(byte* origin, long stride)
{
    public byte* Origin { get; } = origin;

    public T* Row<T>(int row)
        where T : unmanaged => (T*)(Origin + (row * stride));
}

internal struct FramePlanes
{
    public PlanePointer Y;
    public PlanePointer U;
    public PlanePointer V;
    public PlanePointer Alpha;
    public VideoRect Visible;
    public int ShiftX;
    public int ShiftY;
}
