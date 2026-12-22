using System.Runtime.InteropServices;
using static RecursiveAI.OneVideo.Av1.Av1Constants;
using T = RecursiveAI.OneVideo.Av1.Av1Tables;

namespace RecursiveAI.OneVideo.Av1;

// The two passes over a superblock row, and the record that joins them.
internal sealed partial class TileDecoder
{
    private bool _parsing;
    private Av1Segment _segment = null!;
    private Av1SegmentReader _reader;
    private Av1ChunkPool _chunks = null!;
    private int _tileRows;

    // Where parsing notes the reference rows the superblock row reads.
    private int _referenceRows;

    private void Attach(Av1FrameJob job)
    {
        _job = job;
        _seq = job.Sequence;
        _header = job.Header;
        _frame = job.Blocks;
        _ssx = _seq.SubsamplingX;
        _ssy = _seq.SubsamplingY;
        _numPlanes = _seq.NumPlanes;
        _bitDepth = _seq.BitDepth;
        _miRows = _header.MiRows;
        _miCols = _header.MiCols;
        _sbMask = _seq.Use128x128Superblock ? 31 : 15;
    }

    private void SetTile(int tile)
    {
        FrameHeader h = _header;
        int row = tile / h.TileCols;
        int col = tile % h.TileCols;
        _miRowStart = h.MiRowStarts[row];
        _miRowEnd = h.MiRowStarts[row + 1];
        _miColStart = h.MiColStarts[col];
        _miColEnd = h.MiColStarts[col + 1];
    }

    /// <summary>init_symbol( tileSize ) and the start of decode_tile( ).</summary>
    public void StartTile(Av1FrameJob job, int tile)
    {
        Attach(job);
        _parsing = true;
        _tileRows = 0;
        int cols = _miCols + 32;
        int rows = _miRows + 32;
        if (_aboveSegPred.Length < cols)
        {
            for (int i = 0; i < 3; i++)
            {
                _aboveLevel[i] = new byte[cols];
                _aboveDc[i] = new byte[cols];
            }

            _aboveSegPred = new byte[cols];
        }

        if (_leftSegPred.Length < rows)
        {
            for (int i = 0; i < 3; i++)
            {
                _leftLevel[i] = new byte[rows];
                _leftDc[i] = new byte[rows];
            }

            _leftSegPred = new byte[rows];
        }

        FrameHeader h = _header;
        SetTile(tile);
        _currentQIndex = h.BaseQIdx;
        job.FrameCdfs.CopyTo(_cdfs, 0);
        Av1Cdf.DefaultNonCoefficient[..Av1Cdf.YMode].CopyTo(_cdfs);
        _symbols.Init(job.Data, job.TileOffsets[tile], job.TileSizes[tile], h.DisableCdfUpdate);

        // A tile abandoned on invalid data can have left levels behind.
        Array.Clear(_quant);

        for (int i = 0; i < 3; i++)
        {
            Array.Clear(_aboveLevel[i]);
            Array.Clear(_aboveDc[i]);
        }

        Array.Clear(_aboveSegPred);
        Array.Clear(_deltaLf);
        for (int plane = 0; plane < _numPlanes; plane++)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                _refSgrXqd[(plane * 2) + pass] = (sbyte)(pass == 0 ? -32 : 31);
                _refLrWiener[(plane * 6) + (pass * 3)] = 3;
                _refLrWiener[(plane * 6) + (pass * 3) + 1] = -7;
                _refLrWiener[(plane * 6) + (pass * 3) + 2] = 15;
            }
        }
    }

    /// <summary>Parses the tile's next superblock row.</summary>
    public void ParseRow(int tile, Av1ChunkPool chunks)
    {
        _chunks = chunks;
        int sbSize = _seq.Use128x128Superblock ? Block128x128 : Block64x64;
        int sbSize4 = T.Num4x4Wide[sbSize];
        int r = _miRowStart + (_tileRows++ * sbSize4);
        int row = r / sbSize4;
        int column = tile % _header.TileCols;
        _segment = _job.Segment(row, column);
        _referenceRows = ((row * _header.TileCols) + column) * 7;
        for (int i = 0; i < 3; i++)
        {
            Array.Clear(_leftLevel[i]);
            Array.Clear(_leftDc[i]);
        }

        Array.Clear(_leftSegPred);
        for (int c = _miColStart; c < _miColEnd; c += sbSize4)
        {
            _readDeltas = _header.DeltaQPresent;
            ReadLr(r, c, sbSize);
            DecodePartition(r, c, sbSize);
        }
    }

    /// <summary>Predicts and reconstructs a superblock row of a tile from what parsing recorded.</summary>
    public void ReconstructRow(Av1FrameJob job, int tile, int row)
    {
        Attach(job);
        _parsing = false;
        SetTile(tile);
        Av1Segment segment = job.Segment(row, tile % job.Columns);
        _reader = new Av1SegmentReader(segment);
        int sbSize4 = _sbMask + 1;
        int stride = _frame.Stride;
        for (int i = 0; i < segment.BlockCount; i++)
        {
            Av1BlockRecord record = _reader.ReadRecord();
            int r = record.MiRow;
            int c = record.MiCol;
            if (((r | c) & _sbMask) == 0)
            {
                ClearBlockDecodedFlags(r, c, sbSize4);
            }

            SetBlock(r, c, record.MiSize);
            _b = _frame.Blocks[(r * stride) + c];
            _segmentId = record.SegmentId;
            _txSize = record.TxSize;
            _lossless = record.Lossless;
            _motionMode = record.MotionMode;
            _compoundType = record.CompoundType;
            _maskType = record.MaskType;
            _interIntra = record.InterIntra;
            _interIntraMode = record.InterIntraMode;
            _wedgeInterIntra = record.WedgeInterIntra;
            _wedgeIndex = record.WedgeIndex;
            _wedgeSign = record.WedgeSign;
            _angleDeltaY = record.AngleDeltaY;
            _angleDeltaUv = record.AngleDeltaUv;
            _useFilterIntra = record.UseFilterIntra;
            _filterIntraMode = record.FilterIntraMode;
            _cflAlphaU = record.CflAlphaU;
            _cflAlphaV = record.CflAlphaV;
            _localValid = record.LocalValid;
            ((ReadOnlySpan<int>)record.Warp).CopyTo(_localWarpParams);
            if (_b.PaletteSizeY != 0)
            {
                ReadColorMap(_colorMapY);
            }

            if (_b.PaletteSizeUv != 0)
            {
                ReadColorMap(_colorMapUv);
                int[] chunk = _reader.ReserveSpace();
                for (int k = 0; k < 8; k++)
                {
                    _paletteV[k] = (ushort)chunk[_reader.Position++];
                }
            }

            ComputePrediction();
            Residual();
        }
    }

    // The block just parsed, as reconstruction will need it.
    private void RecordBlock()
    {
        _localValid = _motionMode == LocalWarp
            && WarpMotion.Estimate(_candList, _numSamples, _miRow, _miCol, _bw4, _bh4, _b.Mv0, _localWarpParams)
            && WarpMotion.SetupShear(_localWarpParams, out _, out _, out _, out _);
        Av1BlockRecord record = default;
        record.MiRow = (ushort)_miRow;
        record.MiCol = (ushort)_miCol;
        record.MiSize = (byte)_miSize;
        record.SegmentId = (byte)_segmentId;
        record.TxSize = (byte)_txSize;
        record.Lossless = _lossless;
        record.MotionMode = (byte)_motionMode;
        record.CompoundType = (byte)_compoundType;
        record.MaskType = (byte)_maskType;
        record.InterIntra = _interIntra;
        record.InterIntraMode = (byte)_interIntraMode;
        record.WedgeInterIntra = _wedgeInterIntra;
        record.WedgeIndex = (byte)_wedgeIndex;
        record.WedgeSign = (byte)_wedgeSign;
        record.AngleDeltaY = (sbyte)_angleDeltaY;
        record.AngleDeltaUv = (sbyte)_angleDeltaUv;
        record.UseFilterIntra = _useFilterIntra;
        record.FilterIntraMode = (byte)_filterIntraMode;
        record.CflAlphaU = (short)_cflAlphaU;
        record.CflAlphaV = (short)_cflAlphaV;
        record.LocalValid = _localValid;
        _localWarpParams.CopyTo((Span<int>)record.Warp);
        _segment.Add(record, _chunks);
        if (_b.PaletteSizeY != 0)
        {
            WriteColorMap(_colorMapY);
        }

        if (_b.PaletteSizeUv != 0)
        {
            WriteColorMap(_colorMapUv);
            int[] chunk = _segment.ReserveSpace(_chunks);
            for (int k = 0; k < 8; k++)
            {
                chunk[_segment.Used++] = _paletteV[k];
            }
        }

        if (_b.IsInter && !_b.UseIntrabc)
        {
            NoteReferenceRows();
        }
    }

    // The rows of the 64 wide colour map that the block covers.
    private void WriteColorMap(byte[] map)
    {
        int[] chunk = _segment.ReserveSpace(_chunks);
        int length = BlockHeight(_miSize) * 64;
        map.AsSpan(0, length).CopyTo(MemoryMarshal.AsBytes(chunk.AsSpan(_segment.Used)));
        _segment.Used += length / 4;
    }

    private void ReadColorMap(byte[] map)
    {
        int[] chunk = _reader.ReserveSpace();
        int length = BlockHeight(_miSize) * 64;
        MemoryMarshal.AsBytes(chunk.AsSpan(_reader.Position, length / 4)).CopyTo(map);
        _reader.Position += length / 4;
    }

    // Which rows of each reference this block's prediction can reach. Too many only delays reconstruction; too few would
    // let it read samples that are still changing.
    private void NoteReferenceRows()
    {
        int bottom = (_miRow + _bh4) * 4;
        NoteReference(_b.Ref0, _b.Mv0, bottom);
        if (_b.Ref1 > IntraFrame)
        {
            NoteReference(_b.Ref1, _b.Mv1, bottom);
        }

        // The chroma of a block under 8x8 is predicted with the vectors of the blocks above and beside it.
        if (_hasChroma && (_bw4 == 1 || _bh4 == 1))
        {
            for (int r = _miRow - (_bh4 == 1 ? _ssy : 0); r <= _miRow; r++)
            {
                for (int c = _miCol - (_bw4 == 1 ? _ssx : 0); c <= _miCol; c++)
                {
                    ref BlockInfo other = ref At(r, c);
                    if (other.Ref0 > IntraFrame)
                    {
                        NoteReference(other.Ref0, other.Mv0, bottom);
                    }
                }
            }
        }

        if (_motionMode == Obmc)
        {
            // The neighbours whose predictions overlap this one, as OverlappedMotion walks them.
            if (_availU)
            {
                for (int x4 = _miCol; x4 < Math.Min(_miCols, _miCol + _bw4);)
                {
                    ref BlockInfo above = ref At(_miRow - 1, x4 | 1);
                    if (above.Ref0 > IntraFrame)
                    {
                        NoteReference(above.Ref0, above.Mv0, bottom);
                    }

                    x4 += Math.Clamp((int)T.Num4x4Wide[above.MiSize], 2, 16);
                }
            }

            if (_availL)
            {
                for (int y4 = _miRow; y4 < Math.Min(_miRows, _miRow + _bh4);)
                {
                    ref BlockInfo left = ref At(y4 | 1, _miCol - 1);
                    if (left.Ref0 > IntraFrame)
                    {
                        NoteReference(left.Ref0, left.Mv0, bottom);
                    }

                    y4 += Math.Clamp((int)T.Num4x4High[left.MiSize], 2, 16);
                }
            }
        }
    }

    private void NoteReference(int refFrame, Mv mv, int bottom)
    {
        RefPicture picture = _job.Reference(refFrame);

        // Below the block: the vector, the filter's taps and the rounding of chroma positions.
        long row = bottom + (mv.Row >> 3) + 9;
        if (picture.FrameHeight != _header.FrameHeight || picture.UpscaledWidth != _header.FrameWidth)
        {
            row = (Math.Max(row, 0) * picture.FrameHeight / _header.FrameHeight) + 16;
        }

        if (_localValid)
        {
            row = Math.Max(row, WarpedRow(_localWarpParams, bottom));
        }

        if (_b.YMode is GlobalMv or GlobalGlobalMv && _header.GmType[refFrame] > Translation)
        {
            row = Math.Max(row, WarpedRow(_header.GmParams.AsSpan(refFrame * 6, 6), bottom));
        }

        ref int needed = ref _job.ReferenceRows[_referenceRows + refFrame - LastFrame];
        needed = Math.Max(needed, (int)Math.Clamp(row, 1, picture.FrameHeight));
    }

    // The lowest of the block's corners under a warp, with room for the 8x8 pieces the filter works in.
    private long WarpedRow(ReadOnlySpan<int> parameters, int bottom)
    {
        long left = _miCol * 4;
        long right = (_miCol + _bw4) * 4;
        long top = _miRow * 4;
        long x = Math.Max(parameters[4] * left, parameters[4] * right);
        long y = Math.Max(parameters[5] * top, (long)parameters[5] * bottom);
        return ((x + y + parameters[1]) >> 16) + 32;
    }
}
