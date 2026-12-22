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
    /// <summary>In bytes, as are the plane pointers' offsets.</summary>
    public int StrideY;
    public int StrideC;

    /// <summary>Bits per sample of both luma and chroma; above 8 each takes 16, and <see cref="Shift"/> is 1.</summary>
    public int BitDepth = 8;

    public int Shift;

    public int Width;
    public int Height;

    /// <summary>Unique among the pictures a decoder has made; identifies a reference across list reorderings.</summary>
    public int Id;

    public int Poc;
    public int FrameNum;
    public int FrameNumWrap;
    public int LongTermFrameIdx;

    /// <summary>The fields marked as short-term and long-term references: 1 the top, 2 the bottom, 3 the frame.</summary>
    public int ShortFields;
    public int LongFields;

    /// <summary>The fields a slice has been started for.</summary>
    public int Fields;

    /// <summary>The order counts of the two fields. <see cref="Poc"/> is that of the frame or of the only field.</summary>
    public int TopPoc;
    public int BottomPoc;

    /// <summary>Whether the sequence allows fields (frame_mbs_only_flag is 0).</summary>
    public bool Interlaced;

    /// <summary>Whether the frame was coded as two field pictures.</summary>
    public bool CodedFields;
    public bool NeededForOutput;
    public bool Corrupt;

    // By list: a vector per 4x4 block, and per 8x8 block the reference index and the id of the picture it names.
    public readonly Mv[][] Motion = [[], []];
    public readonly sbyte[][] RefIndex = [[], []];
    public readonly int[][] RefId = [[], []];
    public bool[] Intra = [];

    /// <summary>Whether each macroblock of an MBAFF frame is a field macroblock. Motion, and this, are stored by the
    /// macroblock's place in a grid as wide as the frame, where a macroblock pair or the two fields' macroblocks at one place
    /// take two rows: the top first.</summary>
    public bool[] FieldMb = [];

    public bool IsReference => (ShortFields | LongFields) != 0;

    /// <summary>Both fields are short-term references, as decoding a frame needs.</summary>
    public bool ShortTerm => ShortFields == 3;

    public bool LongTerm => LongFields == 3;

    /// <summary>PicOrderCnt of a frame or complementary field pair from the order counts of the fields it has.</summary>
    public int FieldsPoc(int fields) => fields == 1 ? TopPoc : fields == 2 ? BottomPoc : Math.Min(TopPoc, BottomPoc);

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
        FieldMb = new bool[macroblocks];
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
        BitDepth = frame.Format.BitDepth;
        Shift = BitDepth > 8 ? 1 : 0;
        StrideY = luma.Stride << Shift;
        Y = Pointer(frame, VideoPlane.Y) + (luma.Origin << Shift);
        StrideC = 0;
        U = V = null;
        if (frame.Format.Subsampling != ChromaSubsampling.Monochrome)
        {
            VideoPlaneLayout chroma = frame.GetLayout(VideoPlane.U);
            StrideC = chroma.Stride << Shift;
            U = Pointer(frame, VideoPlane.U) + (chroma.Origin << Shift);
            V = Pointer(frame, VideoPlane.V) + (chroma.Origin << Shift);
        }
    }

    private static byte* Pointer(VideoFrame frame, VideoPlane plane) => (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(
        frame.Format.BytesPerSample == 1 ? frame.GetPlane(plane) : MemoryMarshal.AsBytes(frame.GetPlane16(plane))));

    public void Release()
    {
        Frame?.Dispose();
        Frame = null;
        Y = U = V = null;
        NeededForOutput = Corrupt = CodedFields = false;
        ShortFields = LongFields = Fields = 0;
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
        Array.Clear(FieldMb);
    }

    /// <summary>Marks one macroblock intra.</summary>
    public void ClearMotion(int address)
    {
        for (int list = 0; list < 2; list++)
        {
            Motion[list].AsSpan(address * 16, 16).Clear();
            RefIndex[list].AsSpan(address * 4, 4).Fill(-1);
            RefId[list].AsSpan(address * 4, 4).Fill(-1);
        }

        Intra[address] = true;
        FieldMb[address] = false;
    }

    /// <summary>
    /// Repeats the edge samples into the border, which motion vectors may read (clause 8.4.2.2), for the lines not yet done
    /// up to <paramref name="end"/>, which is even.
    /// </summary>
    public void PadRows(int end)
    {
        if (end > _padded)
        {
            Pad(Y, StrideY, Width, Height, Border, Shift, _padded, end);
            if (U != null)
            {
                Pad(U, StrideC, Width / 2, Height / 2, Border / 2, Shift, _padded / 2, end / 2);
                Pad(V, StrideC, Width / 2, Height / 2, Border / 2, Shift, _padded / 2, end / 2);
            }

            _padded = end;
        }
    }

    /// <summary>The left and right borders of one field's lines, so that the other field can predict from it.</summary>
    public void PadFieldSides(int parity)
    {
        PadSides(Y + (parity * StrideY), 2 * StrideY, Width, Height / 2, Border, Shift);
        if (U != null)
        {
            PadSides(U + (parity * StrideC), 2 * StrideC, Width / 2, Height / 4, Border / 2, Shift);
            PadSides(V + (parity * StrideC), 2 * StrideC, Width / 2, Height / 4, Border / 2, Shift);
        }
    }

    // Strides are in bytes, widths and borders in samples.
    private static void PadSides(byte* plane, int stride, int width, int height, int border, int shift)
    {
        for (int y = 0; y < height; y++)
        {
            PadLine(plane + (y * stride), width, border, shift);
        }
    }

    private static void PadLine(byte* row, int width, int border, int shift)
    {
        if (shift == 0)
        {
            new Span<byte>(row - border, border).Fill(row[0]);
            new Span<byte>(row + width, border).Fill(row[width - 1]);
        }
        else
        {
            ushort* samples = (ushort*)row;
            new Span<ushort>(samples - border, border).Fill(samples[0]);
            new Span<ushort>(samples + width, border).Fill(samples[width - 1]);
        }
    }

    private static void Pad(byte* plane, int stride, int width, int height, int border, int shift, int from, int to)
    {
        for (int y = from; y < to; y++)
        {
            PadLine(plane + (y * stride), width, border, shift);
        }

        int length = (width + (2 * border)) << shift;
        byte* first = plane - (border << shift);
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
