namespace RecursiveAI.OneVideo.Tests.Color;

/// <summary>Frames and conversions for the colour tests.</summary>
internal static class ColorFrames
{
    public static VideoColorDescription Describe(
        MatrixCoefficients matrix = MatrixCoefficients.Unspecified,
        bool fullRange = false,
        TransferCharacteristics transfer = TransferCharacteristics.Unspecified,
        ColorPrimaries primaries = ColorPrimaries.Unspecified,
        ChromaLocation location = ChromaLocation.Unspecified)
        => new(primaries, transfer, matrix, fullRange, location);

    /// <summary>A frame of one colour.</summary>
    public static VideoFrame Flat(
        VideoFramePool pool, VideoColorDescription color, int y, int u, int v, int depth = 8, int width = 64, int height = 2)
    {
        VideoFrame frame = pool.Rent(new VideoFrameFormat(width, height, BitDepth: depth));
        Fill(frame, VideoPlane.Y, (_, _) => y);
        Fill(frame, VideoPlane.U, (_, _) => u);
        Fill(frame, VideoPlane.V, (_, _) => v);
        frame.Color = color;
        return frame;
    }

    /// <summary>Sets every coded sample of a plane.</summary>
    public static void Fill(VideoFrame frame, VideoPlane plane, Func<int, int, int> value)
    {
        VideoPlaneLayout layout = frame.GetLayout(plane);
        for (int y = 0; y < layout.Height; y++)
        {
            for (int x = 0; x < layout.Width; x++)
            {
                int index = layout.Origin + (y * layout.Stride) + x;
                if (frame.Format.BytesPerSample == 1)
                {
                    frame.GetPlane(plane)[index] = (byte)value(x, y);
                }
                else
                {
                    frame.GetPlane16(plane)[index] = (ushort)value(x, y);
                }
            }
        }
    }

    public static byte[] Convert(VideoColorConverter converter, VideoFrame frame)
    {
        byte[] output = new byte[frame.Visible.Width * 4 * frame.Visible.Height];
        converter.Convert(frame, output, frame.Visible.Width * 4);
        return output;
    }

    /// <summary>The first pixel of a flat frame, converted to RGBA.</summary>
    public static (int R, int G, int B) Rgb(
        VideoColorDescription color, int y, int u, int v, int depth = 8, int width = 64, VideoColorConverterOptions? options = null)
    {
        using VideoFramePool pool = new();
        using VideoFrame frame = Flat(pool, color, y, u, v, depth, width);
        byte[] output = Convert(new VideoColorConverter(options), frame);
        Assert.Equal(255, output[3]);
        return (output[0], output[1], output[2]);
    }
}
