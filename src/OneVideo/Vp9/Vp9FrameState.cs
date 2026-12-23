using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>A motion vector in eighths of a luma sample.</summary>
internal readonly record struct Vp9Mv(short Row, short Col);

[InlineArray(4)]
internal struct Vp9SubModes
{
    private byte _first;
}

[InlineArray(4)]
internal struct Vp9SubMvs
{
    private Vp9Mv _first;
}

/// <summary>What later parsing, motion vector prediction and the loop filter need to know about an 8x8 block.</summary>
internal struct Vp9ModeInfo
{
    public byte Size;
    public bool Skip;
    public byte TxSize;
    public byte SegmentId;
    public byte YMode;
    public byte InterpFilter;
    public byte UvMode;

    /// <summary>Part of a damaged frame that was never decoded: predicted as grey and left alone by the loop filter.</summary>
    public bool Blank;
    public sbyte Ref0;
    public sbyte Ref1;
    public Vp9SubModes SubModes;
    public Vp9SubMvs Mvs0;
    public Vp9SubMvs Mvs1;
}

/// <summary>The motion of an 8x8 block of the previous frame.</summary>
internal struct Vp9PreviousMv
{
    public Vp9Mv Mv0;
    public Vp9Mv Mv1;
    public sbyte Ref0;
    public sbyte Ref1;
}

/// <summary>One plane of a frame: sample (x, y) is <c>(y * Stride) + x</c> samples from <see cref="ByteOffset"/>.</summary>
internal readonly unsafe struct Vp9Plane
{
    // A frame's memory is pinned, and the decoder holds the frame for as long as its planes are in use.
    private readonly byte* _origin;
    private readonly int _length;

    public Vp9Plane(VideoFrame frame, VideoPlane plane)
    {
        VideoPlaneLayout layout = frame.GetLayout(plane);
        int bytes = frame.Format.BytesPerSample;
        Span<byte> whole = bytes == 1 ? frame.GetPlane(plane) : MemoryMarshal.AsBytes(frame.GetPlane16(plane));
        Span<byte> samples = whole[(layout.Origin * bytes)..];
        _origin = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(samples));
        _length = samples.Length;
        Stride = layout.Stride;
    }

    public int Stride { get; }

    public Span<TPixel> Samples<TPixel>()
        where TPixel : unmanaged => MemoryMarshal.Cast<byte, TPixel>(new Span<byte>(_origin, _length));
}

/// <summary>A reference picture as one frame uses it.</summary>
internal sealed class Vp9Reference
{
    public readonly Vp9Plane[] Planes = new Vp9Plane[3];
    public int Width;
    public int Height;
    public int XScale;
    public int YScale;

    /// <summary>Whether the picture's size is within the range that prediction can scale from.</summary>
    public bool Usable;
}

/// <summary>What the parsing of one frame hands to the next, and the contexts it keeps while parsing.</summary>
internal sealed class Vp9ParseState
{
    public readonly Vp9Probabilities Probabilities = new();
    public Vp9PreviousMv[] PreviousMvs = [];
    public byte[] PreviousSegmentIds = [];

    // Contexts along the row of blocks above; tile columns use separate parts.
    public readonly byte[][] AboveNonzero = [[], [], []];
    public byte[] AbovePartition = [];
    public byte[] AboveSegmentPredicted = [];

    /// <summary>
    /// Drops what frames leave for later ones, for a flush. A blanked column writes none of it, so the next frame would read
    /// whatever the frames before the flush left, and how many of those were parsed depends on the threads.
    /// </summary>
    public void Forget()
    {
        Array.Clear(PreviousMvs);
        Array.Clear(PreviousSegmentIds);
    }

    /// <summary>Sizes the state for a frame and clears the contexts above.</summary>
    public void Start(int miColumns, int miRows)
    {
        int blocks = miColumns * miRows;
        if (PreviousMvs.Length < blocks)
        {
            PreviousMvs = new Vp9PreviousMv[blocks];
            PreviousSegmentIds = new byte[blocks];
        }

        int width = (miColumns + 7) & ~7;
        if (AbovePartition.Length < width)
        {
            for (int plane = 0; plane < 3; plane++)
            {
                AboveNonzero[plane] = new byte[width * 2];
            }

            AbovePartition = new byte[width];
            AboveSegmentPredicted = new byte[width];
        }

        Array.Clear(AboveNonzero[0]);
        Array.Clear(AboveNonzero[1]);
        Array.Clear(AboveNonzero[2]);
        Array.Clear(AbovePartition);
        Array.Clear(AboveSegmentPredicted);
    }
}
