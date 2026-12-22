using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// Decodes tiles: the block syntax of VP9 specification 6.4 with the probability contexts of 9.3, reconstructing each block as
/// it is read. One instance per concurrently decoded tile.
/// </summary>
internal sealed partial class Vp9TileDecoder(Vp9FrameState frame)
{
    private readonly Vp9FrameState _frame = frame;
    private readonly Vp9FrameHeader _header = frame.Header;
    private Vp9BoolDecoder _bools;
    private int _columnStart;
    private int _columnEnd;

    private byte[][] _leftNonzero = [[], [], []];
    private byte[] _leftPartition = [];
    private byte[] _leftSegmentPredicted = [];

    // The block being decoded.
    private Vp9ModeInfo _block;
    private int _miRow;
    private int _miColumn;
    private int _size;
    private bool _availableAbove;
    private bool _availableLeft;
    private bool _isInter;
    private int _uvMode;
    private bool _hasCoefficients;

    public Vp9Counts Counts { get; } = new();

    public void Decode(byte[] data, int start, int length, int rowStart, int rowEnd, int columnStart, int columnEnd)
    {
        _bools = new Vp9BoolDecoder(data, start, length);
        _columnStart = columnStart;
        _columnEnd = columnEnd;
        int rows = (_frame.MiRows + 7) & ~7;
        if (_leftPartition.Length < rows)
        {
            _leftNonzero = [new byte[rows * 2], new byte[rows * 2], new byte[rows * 2]];
            _leftPartition = new byte[rows];
            _leftSegmentPredicted = new byte[rows];
        }

        for (int row = rowStart; row < rowEnd; row += 8)
        {
            Array.Clear(_leftNonzero[0]);
            Array.Clear(_leftNonzero[1]);
            Array.Clear(_leftNonzero[2]);
            Array.Clear(_leftPartition);
            Array.Clear(_leftSegmentPredicted);
            for (int column = columnStart; column < columnEnd; column += 8)
            {
                DecodePartition(row, column, Block64x64);
            }
        }
    }

    private void DecodePartition(int row, int column, int size)
    {
        if (row >= _frame.MiRows || column >= _frame.MiColumns)
        {
            return;
        }

        int blocks = Vp9Tables.Num8x8Wide[size];
        int half = blocks >> 1;
        bool hasRows = row + half < _frame.MiRows;
        bool hasColumns = column + half < _frame.MiColumns;
        int partition = ReadPartition(row, column, size, hasRows, hasColumns);
        int subSize = Vp9Tables.SubsizeLookup[(partition * 13) + size];

        if (subSize < Block8x8 || partition == PartitionNone)
        {
            DecodeBlock(row, column, subSize);
        }
        else if (partition == PartitionHorizontal)
        {
            DecodeBlock(row, column, subSize);
            if (hasRows)
            {
                DecodeBlock(row + half, column, subSize);
            }
        }
        else if (partition == PartitionVertical)
        {
            DecodeBlock(row, column, subSize);
            if (hasColumns)
            {
                DecodeBlock(row, column + half, subSize);
            }
        }
        else
        {
            DecodePartition(row, column, subSize);
            DecodePartition(row, column + half, subSize);
            DecodePartition(row + half, column, subSize);
            DecodePartition(row + half, column + half, subSize);
        }

        if (size == Block8x8 || partition != PartitionSplit)
        {
            _frame.AbovePartition.AsSpan(column, blocks).Fill((byte)(15 >> Vp9Tables.BWidthLog2[subSize]));
            _leftPartition.AsSpan(row, blocks).Fill((byte)(15 >> Vp9Tables.BHeightLog2[subSize]));
        }
    }

    private int ReadPartition(int row, int column, int size, bool hasRows, bool hasColumns)
    {
        int log2 = Vp9Tables.MiWidthLog2[size];
        int above = 0;
        int left = 0;
        for (int i = 0; i < Vp9Tables.Num8x8Wide[size]; i++)
        {
            above |= _frame.AbovePartition[column + i];
            left |= _leftPartition[row + i];
        }

        int bit = 1 << (3 - log2);
        int context = (log2 * 4) + ((left & bit) != 0 ? 2 : 0) + ((above & bit) != 0 ? 1 : 0);
        ReadOnlySpan<byte> probabilities = _header.FrameIsIntra
            ? Vp9Tables.KfPartitionProbs.Slice(context * 3, 3)
            : _frame.Probabilities.Data.AsSpan(Vp9Probabilities.Partition + (context * 3), 3);

        int partition = hasRows && hasColumns ? _bools.ReadTree(PartitionTree, probabilities)
            : hasColumns ? (_bools.Read(probabilities[1]) ? PartitionSplit : PartitionHorizontal)
            : hasRows ? (_bools.Read(probabilities[2]) ? PartitionSplit : PartitionVertical)
            : PartitionSplit;
        Counts.Data[Vp9Counts.Partition + (context * 4) + partition]++;
        return partition;
    }

    private void DecodeBlock(int row, int column, int size)
    {
        _miRow = row;
        _miColumn = column;
        _size = size;
        _availableAbove = row > 0;
        _availableLeft = column > _columnStart;
        _block = default;
        _block.Size = (byte)size;
        _hasCoefficients = false;

        if (_header.FrameIsIntra)
        {
            ReadIntraFrameModeInfo();
        }
        else
        {
            ReadInterFrameModeInfo();
        }

        Residual();
        if (_isInter && size >= Block8x8 && !_hasCoefficients)
        {
            _block.Skip = true;
        }

        int width = Math.Min(Vp9Tables.Num8x8Wide[size], _frame.MiColumns - column);
        int height = Math.Min(Vp9Tables.Num8x8High[size], _frame.MiRows - row);
        for (int y = 0; y < height; y++)
        {
            _frame.Info.AsSpan(((row + y) * _frame.MiColumns) + column, width).Fill(_block);
        }
    }

    private ref readonly Vp9ModeInfo Above => ref _frame.Info[((_miRow - 1) * _frame.MiColumns) + _miColumn];

    private ref readonly Vp9ModeInfo Left => ref _frame.Info[(_miRow * _frame.MiColumns) + _miColumn - 1];
}
