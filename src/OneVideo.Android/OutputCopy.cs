using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.Android;

/// <summary>Where the planes of a 4:2:0 output buffer are. All offsets and strides are in bytes.</summary>
internal readonly record struct CopyPlan(
    int Width, int Height, int BytesPerSample, bool SemiPlanar, int YStart, int YStride, int UStart, int VStart, int ChromaStride);

/// <summary>Copies an output buffer into a frame.</summary>
internal static class OutputCopy
{
    // MediaCodecInfo.CodecCapabilities color formats.
    public const int Planar = 19;
    public const int PackedPlanar = 20;
    public const int SemiPlanar = 21;
    public const int PackedSemiPlanar = 39;
    public const int P010 = 54;
    public const int QualcommSemiPlanar = 0x7FA30C04;

    /// <summary>
    /// The plan for a buffer of <paramref name="length"/> bytes, or false when the format is not one of those known, does not
    /// hold the bit depth asked for, or describes more than the buffer holds.
    /// </summary>
    public static bool TryPlan(in OutputLayout layout, int bitDepth, int length, out CopyPlan plan)
    {
        plan = default;
        bool semiPlanar;
        switch (layout.ColorFormat)
        {
            case Planar or PackedPlanar when bitDepth == 8:
                semiPlanar = false;
                break;
            case SemiPlanar or PackedSemiPlanar or QualcommSemiPlanar when bitDepth == 8:
            case P010 when bitDepth == 10:
                semiPlanar = true;
                break;
            default:
                return false;
        }

        const int Largest = 1 << 16;
        int bytes = bitDepth > 8 ? 2 : 1;
        if (layout.CropLeft < 0 || layout.CropTop < 0 || layout.CropRight >= Largest || layout.CropBottom >= Largest
            || layout.CropRight < layout.CropLeft || layout.CropBottom < layout.CropTop
            || layout.Width is <= 0 or > Largest || layout.Height is <= 0 or > Largest
            || layout.Stride > 4 * Largest || layout.SliceHeight > Largest)
        {
            return false;
        }

        long width = layout.CropRight - layout.CropLeft + 1;
        long height = layout.CropBottom - layout.CropTop + 1;
        long stride = layout.Stride > 0 ? layout.Stride : (long)layout.Width * bytes;
        // A slice height that does not reach the picture's last row is not one.
        long slice = layout.SliceHeight > layout.CropBottom ? layout.SliceHeight : Math.Max(layout.Height, layout.CropBottom + 1);
        long left = layout.CropLeft / 2;
        long top = layout.CropTop / 2;
        long chromaWidth = (width + 1) / 2;
        long chromaHeight = (height + 1) / 2;
        long chromaStride = semiPlanar ? stride : (stride + 1) / 2;
        long chromaRow = (left + chromaWidth) * bytes * (semiPlanar ? 2 : 1);
        if ((layout.CropLeft + width) * bytes > stride || chromaRow > chromaStride)
        {
            return false;
        }

        long yStart = (layout.CropTop * stride) + ((long)layout.CropLeft * bytes);
        long uStart = (stride * slice) + (top * chromaStride) + (left * bytes * (semiPlanar ? 2 : 1));
        long vStart = semiPlanar ? uStart : uStart + (chromaStride * ((slice + 1) / 2));
        long end = vStart + ((chromaHeight - 1) * chromaStride) + (chromaWidth * bytes * (semiPlanar ? 2 : 1));
        if (end > length || yStart + ((height - 1) * stride) + (width * bytes) > length)
        {
            return false;
        }

        plan = new CopyPlan(
            (int)width, (int)height, bytes, semiPlanar, (int)yStart, (int)stride, (int)uStart, (int)vStart, (int)chromaStride);
        return true;
    }

    /// <param name="source">The buffer the plan was made for.</param>
    /// <param name="frame">A 4:2:0 frame of the plan's size and bit depth.</param>
    public static void Copy(ReadOnlySpan<byte> source, in CopyPlan plan, VideoFrame frame)
    {
        int chromaWidth = (plan.Width + 1) / 2;
        int chromaHeight = (plan.Height + 1) / 2;
        VideoPlaneLayout y = frame.GetLayout(VideoPlane.Y);
        VideoPlaneLayout u = frame.GetLayout(VideoPlane.U);
        VideoPlaneLayout v = frame.GetLayout(VideoPlane.V);
        if (plan.BytesPerSample == 1)
        {
            Span<byte> yTo = frame.GetPlane(VideoPlane.Y);
            Span<byte> uTo = frame.GetPlane(VideoPlane.U);
            Span<byte> vTo = frame.GetPlane(VideoPlane.V);
            for (int row = 0; row < plan.Height; row++)
            {
                source.Slice(plan.YStart + (row * plan.YStride), plan.Width).CopyTo(yTo[(y.Origin + (row * y.Stride))..]);
            }

            for (int row = 0; row < chromaHeight; row++)
            {
                Span<byte> uRow = uTo.Slice(u.Origin + (row * u.Stride), chromaWidth);
                Span<byte> vRow = vTo.Slice(v.Origin + (row * v.Stride), chromaWidth);
                int at = row * plan.ChromaStride;
                if (plan.SemiPlanar)
                {
                    Split(source.Slice(plan.UStart + at, chromaWidth * 2), uRow, vRow);
                }
                else
                {
                    source.Slice(plan.UStart + at, chromaWidth).CopyTo(uRow);
                    source.Slice(plan.VStart + at, chromaWidth).CopyTo(vRow);
                }
            }
        }
        else
        {
            // P010 keeps a sample in the high ten bits of each pair of bytes, little-endian.
            Span<ushort> yTo = frame.GetPlane16(VideoPlane.Y);
            Span<ushort> uTo = frame.GetPlane16(VideoPlane.U);
            Span<ushort> vTo = frame.GetPlane16(VideoPlane.V);
            for (int row = 0; row < plan.Height; row++)
            {
                Narrow10(
                    MemoryMarshal.Cast<byte, ushort>(source.Slice(plan.YStart + (row * plan.YStride), plan.Width * 2)),
                    yTo.Slice(y.Origin + (row * y.Stride), plan.Width));
            }

            for (int row = 0; row < chromaHeight; row++)
            {
                Split10(
                    MemoryMarshal.Cast<byte, ushort>(source.Slice(plan.UStart + (row * plan.ChromaStride), chromaWidth * 4)),
                    uTo.Slice(u.Origin + (row * u.Stride), chromaWidth),
                    vTo.Slice(v.Origin + (row * v.Stride), chromaWidth));
            }
        }
    }

    /// <summary>Takes interleaved samples apart. <paramref name="source"/> holds twice as many as each destination.</summary>
    internal static void Split(ReadOnlySpan<byte> source, Span<byte> first, Span<byte> second)
    {
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            for (; i <= first.Length - 16; i += 16)
            {
                Vector128<ushort> a = Vector128.Create(source.Slice(2 * i, 16)).AsUInt16();
                Vector128<ushort> b = Vector128.Create(source.Slice((2 * i) + 16, 16)).AsUInt16();
                Vector128.Narrow(a, b).CopyTo(first[i..]);
                Vector128.Narrow(a >> 8, b >> 8).CopyTo(second[i..]);
            }
        }

        for (; i < first.Length; i++)
        {
            first[i] = source[2 * i];
            second[i] = source[(2 * i) + 1];
        }
    }

    internal static void Narrow10(ReadOnlySpan<ushort> source, Span<ushort> to)
    {
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            for (; i <= to.Length - 8; i += 8)
            {
                (Vector128.Create(source.Slice(i, 8)) >> 6).CopyTo(to[i..]);
            }
        }

        for (; i < to.Length; i++)
        {
            to[i] = (ushort)(source[i] >> 6);
        }
    }

    internal static void Split10(ReadOnlySpan<ushort> source, Span<ushort> first, Span<ushort> second)
    {
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            for (; i <= first.Length - 8; i += 8)
            {
                Vector128<uint> a = Vector128.Create(source.Slice(2 * i, 8)).AsUInt32();
                Vector128<uint> b = Vector128.Create(source.Slice((2 * i) + 8, 8)).AsUInt32();
                (Vector128.Narrow(a, b) >> 6).CopyTo(first[i..]);
                (Vector128.Narrow(a >> 16, b >> 16) >> 6).CopyTo(second[i..]);
            }
        }

        for (; i < first.Length; i++)
        {
            first[i] = (ushort)(source[2 * i] >> 6);
            second[i] = (ushort)(source[(2 * i) + 1] >> 6);
        }
    }
}
