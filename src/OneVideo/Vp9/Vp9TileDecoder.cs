using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// Parses one tile column: the block syntax of VP9 specification 6.4 with the probability contexts of 9.3. What
/// reconstruction needs goes into the job's mode information and segments. One instance per concurrently parsed tile column.
/// </summary>
internal sealed partial class Vp9TileDecoder(Vp9ParseState state, Vp9TokenPool tokens)
{
    private readonly Vp9ParseState _state = state;
    private readonly Vp9TokenPool _tokenPool = tokens;
    private Vp9FrameJob _frame = null!;
    private Vp9FrameHeader _header = null!;
    private Vp9Segment _segment = null!;
    private Vp9BoolDecoder _bools;
    private int _tileColumn;
    private int _superblockRow;
    private int _columnStart;
    private int _columnEnd;

    private readonly byte[][] _leftNonzero = [new byte[16], new byte[8], new byte[8]];
    private readonly byte[] _leftPartition = new byte[8];
    private readonly byte[] _leftSegmentPredicted = new byte[8];

    // The block being decoded.
    private Vp9ModeInfo _block;
    private int _miRow;
    private int _miColumn;
    private int _size;
    private bool _availableAbove;
    private bool _availableLeft;
    private bool _isInter;
    private bool _coded;
    private bool _hasCoefficients;

    public Vp9Counts Counts { get; } = new();

    /// <summary>Gets ready to parse a tile column of a frame.</summary>
    public void Start(Vp9FrameJob job, int tileColumn)
    {
        _frame = job;
        _header = job.Header;
        _tileColumn = tileColumn;
        _columnStart = TileOffset(tileColumn, job.MiColumns, job.Header.TileColumnsLog2);
        _columnEnd = TileOffset(tileColumn + 1, job.MiColumns, job.Header.TileColumnsLog2);
        Counts.Clear();
    }

    public static int TileOffset(int tile, int blocks, int log2) => Math.Min(((tile * ((blocks + 7) >> 3)) >> log2) << 3, blocks);

    /// <summary>Parses one superblock row. Rows are parsed in order.</summary>
    public void ParseRow(int superblockRow)
    {
        int row = superblockRow * 8;
        _superblockRow = superblockRow;
        _segment = _frame.Segment(superblockRow, _tileColumn);
        _segment.Clear(_tokenPool);
        int tileRowsLog2 = _header.TileRowsLog2;
        for (int tileRow = 0; tileRow < 1 << tileRowsLog2; tileRow++)
        {
            if (row == TileOffset(tileRow, _frame.MiRows, tileRowsLog2) && row < TileOffset(tileRow + 1, _frame.MiRows, tileRowsLog2))
            {
                int tile = (tileRow * _frame.TileColumns) + _tileColumn;
                _bools = new Vp9BoolDecoder(_frame.Data, _frame.TileStarts[tile], _frame.TileSizes[tile]);
            }
        }

        Array.Clear(_leftNonzero[0]);
        Array.Clear(_leftNonzero[1]);
        Array.Clear(_leftNonzero[2]);
        Array.Clear(_leftPartition);
        Array.Clear(_leftSegmentPredicted);
        for (int column = _columnStart; column < _columnEnd; column += 8)
        {
            DecodePartition(row, column, Block64x64);
        }
    }

    /// <summary>For a row that cannot be parsed: blank blocks, so that reconstruction and the loop filter leave no old samples.</summary>
    public void BlankRow(int superblockRow)
    {
        int row = superblockRow * 8;
        Vp9Segment segment = _frame.Segment(superblockRow, _tileColumn);
        segment.Clear(_tokenPool);
        Vp9ModeInfo blank = new() { Size = Block64x64, Skip = true, Blank = true, Ref0 = IntraFrame, Ref1 = NoFrame };
        for (int column = _columnStart; column < _columnEnd; column += 8)
        {
            int width = Math.Min(8, _frame.MiColumns - column);
            for (int y = row; y < Math.Min(row + 8, _frame.MiRows); y++)
            {
                _frame.Info.AsSpan((y * _frame.MiColumns) + column, width).Fill(blank);
            }

            segment.AddBlock(row | (column << 14));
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
            _state.AbovePartition.AsSpan(column, blocks).Fill((byte)(15 >> Vp9Tables.BWidthLog2[subSize]));
            _leftPartition.AsSpan(row & 7, blocks).Fill((byte)(15 >> Vp9Tables.BHeightLog2[subSize]));
        }
    }

    private int ReadPartition(int row, int column, int size, bool hasRows, bool hasColumns)
    {
        int log2 = Vp9Tables.MiWidthLog2[size];
        int above = 0;
        int left = 0;
        for (int i = 0; i < Vp9Tables.Num8x8Wide[size]; i++)
        {
            above |= _state.AbovePartition[column + i];
            left |= _leftPartition[(row & 7) + i];
        }

        int bit = 1 << (3 - log2);
        int context = (log2 * 4) + ((left & bit) != 0 ? 2 : 0) + ((above & bit) != 0 ? 1 : 0);
        ReadOnlySpan<byte> probabilities = _header.FrameIsIntra
            ? Vp9Tables.KfPartitionProbs.Slice(context * 3, 3)
            : _state.Probabilities.Data.AsSpan(Vp9Probabilities.Partition + (context * 3), 3);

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

        if (_isInter)
        {
            NoteReferences();
        }

        _coded = !_block.Skip;
        _segment.AddBlock(row | (column << 14) | (_coded ? Vp9Segment.Coded : 0));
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

    // Checks the references of an inter block, and notes how far down in each the block reads.
    private void NoteReferences()
    {
        int lists = _block.Ref1 > IntraFrame ? 2 : 1;
        for (int list = 0; list < lists; list++)
        {
            int index = (list == 0 ? _block.Ref0 : _block.Ref1) - LastFrame;
            Vp9Reference reference = _frame.References[index];
            if (!reference.Usable)
            {
                throw new VideoDataException("A reference picture of another bit depth, or too different in size to predict from.");
            }

            Vp9SubMvs mvs = list == 0 ? _block.Mvs0 : _block.Mvs1;
            int down = Math.Max(0, Math.Max(Math.Max((int)mvs[0].Row, mvs[1].Row), Math.Max((int)mvs[2].Row, mvs[3].Row)));

            // A bound, with the filter taps and rounding: waiting a little longer than needed costs nothing.
            long bottom = (_miRow * 8) + Math.Max(8, Vp9Tables.Num8x8High[_size] * 8) + (down >> 3) + 16;
            bottom = ((bottom * reference.YScale) >> 14) + 16;
            int rows = bottom >= reference.Height ? (reference.Height + 63) >> 6 : (int)((bottom + 16) >> 6) + 1;
            rows = Math.Min(rows, (reference.Height + 63) >> 6);
            ref int noted = ref _frame.ReferenceRow(_superblockRow, _tileColumn, index);
            noted = Math.Max(noted, rows);
        }
    }

    private ref readonly Vp9ModeInfo Above => ref _frame.Info[((_miRow - 1) * _frame.MiColumns) + _miColumn];

    private ref readonly Vp9ModeInfo Left => ref _frame.Info[(_miRow * _frame.MiColumns) + _miColumn - 1];
}
