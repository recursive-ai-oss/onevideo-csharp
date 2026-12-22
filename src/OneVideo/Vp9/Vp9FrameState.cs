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
internal readonly struct Vp9Plane
{
    private readonly byte[] _data;

    public Vp9Plane(VideoFrame frame, VideoPlane plane)
    {
        VideoPlaneLayout layout = frame.GetLayout(plane);
        _data = frame.Buffer.Data;
        Stride = layout.Stride;
        ByteOffset = (int)Unsafe.ByteOffset(ref MemoryMarshal.GetArrayDataReference(_data), ref MemoryMarshal.GetReference(frame.PlaneBytes(plane)))
            + (layout.Origin * frame.Format.BytesPerSample);
    }

    public int ByteOffset { get; }

    public int Stride { get; }

    public Span<TPixel> Samples<TPixel>()
        where TPixel : unmanaged => MemoryMarshal.Cast<byte, TPixel>(_data.AsSpan(ByteOffset));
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

/// <summary>What the tiles of the frame being decoded share.</summary>
internal sealed class Vp9FrameState
{
    public const int BitDepth = 8;

    public readonly Vp9FrameHeader Header = new();
    public readonly Vp9Probabilities Probabilities = new();
    public readonly Vp9Plane[] Planes = new Vp9Plane[3];
    public readonly Vp9Reference[] References = [new(), new(), new()];

    public int MiColumns;
    public int MiRows;
    public Vp9ModeInfo[] Info = [];
    public Vp9PreviousMv[] PreviousMvs = [];
    public byte[] PreviousSegmentIds = [];
    public bool UsePreviousMvs;

    // Contexts along the row of blocks above; tile columns use separate parts.
    public readonly byte[][] AboveNonzero = [[], [], []];
    public byte[] AbovePartition = [];
    public byte[] AboveSegmentPredicted = [];

    public void Resize(int miColumns, int miRows)
    {
        MiColumns = miColumns;
        MiRows = miRows;
        int blocks = miColumns * miRows;
        if (Info.Length < blocks)
        {
            Info = new Vp9ModeInfo[blocks];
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
    }

    public void ClearAboveContexts()
    {
        Array.Clear(AboveNonzero[0]);
        Array.Clear(AboveNonzero[1]);
        Array.Clear(AboveNonzero[2]);
        Array.Clear(AbovePartition);
        Array.Clear(AboveSegmentPredicted);
    }
}
