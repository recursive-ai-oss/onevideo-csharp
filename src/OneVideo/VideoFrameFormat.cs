namespace RecursiveAI.OneVideo;

public enum ChromaSubsampling
{
    Monochrome,
    Yuv420,
    Yuv422,
    Yuv444,
}

/// <summary>Planes of a frame. The values are the plane indices.</summary>
public enum VideoPlane
{
    Y = 0,
    U = 1,
    V = 2,
    Alpha = 3,
}

/// <summary>A rectangle in luma samples.</summary>
public readonly record struct VideoRect(int X, int Y, int Width, int Height);

/// <summary>The storage of a frame.</summary>
/// <param name="Width">Coded luma width: what the decoder writes, which may exceed the visible width.</param>
/// <param name="Height">Coded luma height.</param>
/// <param name="Subsampling">Chroma layout.</param>
/// <param name="BitDepth">8 to 16. Depths above 8 are stored in 16-bit samples, in the low bits.</param>
/// <param name="Border">Luma samples of padding required on every side; chroma planes get it divided by their subsampling.</param>
/// <param name="HasAlpha">Whether there is a full-resolution alpha plane.</param>
public readonly record struct VideoFrameFormat(
    int Width,
    int Height,
    ChromaSubsampling Subsampling = ChromaSubsampling.Yuv420,
    int BitDepth = 8,
    int Border = 0,
    bool HasAlpha = false)
{
    public int BytesPerSample => BitDepth > 8 ? 2 : 1;

    public int ChromaShiftX => Subsampling is ChromaSubsampling.Yuv420 or ChromaSubsampling.Yuv422 ? 1 : 0;

    public int ChromaShiftY => Subsampling == ChromaSubsampling.Yuv420 ? 1 : 0;

    public bool HasPlane(VideoPlane plane) => plane switch
    {
        VideoPlane.Y => true,
        VideoPlane.U or VideoPlane.V => Subsampling != ChromaSubsampling.Monochrome,
        VideoPlane.Alpha => HasAlpha,
        _ => false,
    };
}

/// <summary>Where one plane lies in its buffer. All values are in samples.</summary>
/// <param name="Width">Coded width.</param>
/// <param name="Height">Coded height.</param>
/// <param name="Stride">Distance between vertically adjacent samples.</param>
/// <param name="BorderX">Samples left of column 0; at least as many follow the last column.</param>
/// <param name="BorderY">Rows above row 0 and below the last row.</param>
public readonly record struct VideoPlaneLayout(int Width, int Height, int Stride, int BorderX, int BorderY)
{
    /// <summary>Index of the sample at (0, 0) within the plane buffer.</summary>
    public int Origin => (BorderY * Stride) + BorderX;
}
