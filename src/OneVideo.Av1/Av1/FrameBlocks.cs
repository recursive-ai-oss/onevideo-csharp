using System.Runtime.CompilerServices;
using RecursiveAI.OneVideo.Av1.PostFilter;

namespace RecursiveAI.OneVideo.Av1;

[InlineArray(8)]
internal struct PaletteColors
{
    private ushort _element;
}

[InlineArray(4)]
internal struct LoopFilterDeltas
{
    private sbyte _element;
}

/// <summary>The mode information of one block, kept at the block's top left 4x4 position.</summary>
internal struct BlockInfo
{
    public byte MiSize;
    public byte YMode;
    public byte UvMode;
    public sbyte Ref0;
    public sbyte Ref1;
    public bool IsInter;
    public bool UseIntrabc;
    public bool SkipMode;
    public bool Skip;
    public byte TxSize;
    public byte SegmentId;
    public byte PaletteSizeY;
    public byte PaletteSizeUv;
    public byte CompGroupIdx;
    public byte CompoundIdx;
    public byte InterpFilter0;
    public byte InterpFilter1;
    public Mv Mv0;
    public Mv Mv1;
    public LoopFilterDeltas DeltaLf;
    public PaletteColors PaletteY;
    public PaletteColors PaletteU;
}

/// <summary>What the tiles of the current frame write, per 4x4 block and per restoration unit.</summary>
internal sealed class FrameBlocks
{
    public int Stride;
    public int Rows;

    public BlockInfo[] Blocks = [];

    // Position of the block covering each 4x4 block, or -1 before it is decoded.
    public int[] Grid = [];
    public byte[] InterTxSizes = [];
    public byte[] TxTypes = [];
    public readonly byte[][] LoopfilterTxSizes = [[], [], []];
    public byte[] SegmentIds = [];
    public byte[] PrevSegmentIds = [];

    // cdef_idx, one per 64x64 block; -1 where the block is not filtered.
    public sbyte[] CdefIdx = [];
    public int CdefStride;

    public readonly LoopRestorationUnit[][] LrUnits = [[], [], []];
    public readonly int[] LrUnitRows = new int[3];
    public readonly int[] LrUnitCols = new int[3];

    public void Prepare(int miCols, int miRows)
    {
        // Blocks may reach a superblock past the frame.
        Stride = miCols + 32;
        Rows = miRows + 32;
        int count = Stride * Rows;
        if (Grid.Length < count)
        {
            Blocks = new BlockInfo[count];
            Grid = new int[count];
            InterTxSizes = new byte[count];
            TxTypes = new byte[count];
            for (int i = 0; i < 3; i++)
            {
                LoopfilterTxSizes[i] = new byte[count];
            }

            SegmentIds = new byte[count];
            PrevSegmentIds = new byte[count];
            CdefIdx = new sbyte[((miCols + 47) >> 4) * ((miRows + 47) >> 4)];
        }

        CdefStride = (miCols + 47) >> 4;
        int cdef = CdefStride * ((miRows + 47) >> 4);
        if (CdefIdx.Length < cdef)
        {
            CdefIdx = new sbyte[cdef];
        }

        Array.Fill(CdefIdx, (sbyte)-1, 0, cdef);
    }

    /// <summary>
    /// Marks a region as not yet decoded. Each superblock row of a tile does so before it is parsed, the last of a row or
    /// column taking in what lies beyond the frame.
    /// </summary>
    public void Clear(int row, int rows, int col, int cols)
    {
        for (int y = row; y < row + rows; y++)
        {
            Grid.AsSpan((y * Stride) + col, cols).Fill(-1);
            SegmentIds.AsSpan((y * Stride) + col, cols).Clear();
        }
    }

    public ref BlockInfo At(int row, int col) => ref Blocks[Grid[(row * Stride) + col]];
}
