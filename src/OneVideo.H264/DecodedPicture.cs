using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RecursiveAI.OneVideo.H264;

/// <summary>A motion vector in quarter luma samples.</summary>
internal record struct Mv(short X, short Y);

/// <summary>
/// One frame in the decoded picture buffer: its samples, its motion (for temporal direct prediction and deblocking) and its
/// reference and output state. Instances are recycled.
/// </summary>
internal sealed unsafe class DecodedPicture
{
    public const int Border = 32;

    private int _progress;
    private int _padded;

    public VideoFrame? Frame;

    /// <summary>Holders of this picture, counted on the calling thread only; at zero it is recycled.</summary>
    public int Holders;

    /// <summary>Its decoding is over and the threads have said so; under the threads' lock.</summary>
    public bool Decoded;
    public byte* Y;
    public byte* U;
    public byte* V;
    public int StrideY;
    public int StrideC;
    public int Width;
    public int Height;

    /// <summary>Unique among the pictures a decoder has made; identifies a reference across list reorderings.</summary>
    public int Id;

    public int Poc;
    public int FrameNum;
    public int FrameNumWrap;
    public int LongTermFrameIdx;
    public bool ShortTerm;
    public bool LongTerm;
    public bool NeededForOutput;
    public bool Corrupt;

    // By list: a vector per 4x4 block, and per 8x8 block the reference index and the id of the picture it names.
    public readonly Mv[][] Motion = [[], []];
    public readonly sbyte[][] RefIndex = [[], []];
    public readonly int[][] RefId = [[], []];
    public bool[] Intra = [];

    public bool IsReference => ShortTerm || LongTerm;

    /// <summary>
    /// The luma lines, from the top, whose samples, borders and motion are final, for the pictures predicting from this one;
    /// int.MaxValue once everything is, borders below included.
    /// </summary>
    public int Progress
    {
        get => Volatile.Read(ref _progress);
        set => Volatile.Write(ref _progress, value);
    }

    public void Allocate(int macroblocks)
    {
        if (Intra.Length == macroblocks)
        {
            return;
        }

        for (int list = 0; list < 2; list++)
        {
            Motion[list] = new Mv[macroblocks * 16];
            RefIndex[list] = new sbyte[macroblocks * 4];
            RefId[list] = new int[macroblocks * 4];
        }

        Intra = new bool[macroblocks];
    }

    /// <summary>Takes a frame to hold. Its pixels are pinned, so the plane pointers stay valid as long as it is held.</summary>
    public void Attach(VideoFrame frame)
    {
        Frame = frame;
        Progress = 0;
        _padded = 0;
        Decoded = false;
        Width = frame.Format.Width;
        Height = frame.Format.Height;
        VideoPlaneLayout luma = frame.GetLayout(VideoPlane.Y);
        VideoPlaneLayout chroma = frame.GetLayout(VideoPlane.U);
        StrideY = luma.Stride;
        StrideC = chroma.Stride;
        Y = Pointer(frame.GetPlane(VideoPlane.Y)) + luma.Origin;
        U = Pointer(frame.GetPlane(VideoPlane.U)) + chroma.Origin;
        V = Pointer(frame.GetPlane(VideoPlane.V)) + chroma.Origin;
    }

    private static byte* Pointer(Span<byte> plane) => (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(plane));

    public void Release()
    {
        Frame?.Dispose();
        Frame = null;
        Y = U = V = null;
        ShortTerm = LongTerm = NeededForOutput = Corrupt = false;
    }

    /// <summary>Marks every block intra, as the motion of a picture that was not decoded.</summary>
    public void ClearMotion()
    {
        for (int list = 0; list < 2; list++)
        {
            Array.Clear(Motion[list]);
            Array.Fill(RefIndex[list], (sbyte)-1);
            Array.Fill(RefId[list], -1);
        }

        Array.Fill(Intra, true);
    }

    /// <summary>
    /// Repeats the edge samples into the border, which motion vectors may read (clause 8.4.2.2), for the lines not yet done
    /// up to <paramref name="end"/>, which is even.
    /// </summary>
    public void PadRows(int end)
    {
        if (end > _padded)
        {
            Pad(Y, StrideY, Width, Height, Border, _padded, end);
            Pad(U, StrideC, Width / 2, Height / 2, Border / 2, _padded / 2, end / 2);
            Pad(V, StrideC, Width / 2, Height / 2, Border / 2, _padded / 2, end / 2);
            _padded = end;
        }
    }

    private static void Pad(byte* plane, int stride, int width, int height, int border, int from, int to)
    {
        for (int y = from; y < to; y++)
        {
            byte* row = plane + (y * stride);
            new Span<byte>(row - border, border).Fill(row[0]);
            new Span<byte>(row + width, border).Fill(row[width - 1]);
        }

        int length = width + (2 * border);
        byte* first = plane - border;
        byte* last = first + ((height - 1) * stride);
        for (int y = 1; y <= border; y++)
        {
            if (from == 0)
            {
                Buffer.MemoryCopy(first, first - (y * stride), length, length);
            }

            if (to == height)
            {
                Buffer.MemoryCopy(last, last + (y * stride), length, length);
            }
        }
    }
}
