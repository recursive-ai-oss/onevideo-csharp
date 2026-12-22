using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

// Mode information: VP9 specification 6.4.5 to 6.4.20.
internal sealed partial class Vp9TileDecoder
{
    private void ReadIntraFrameModeInfo()
    {
        _block.SegmentId = (byte)(_header.SegmentationEnabled && _header.SegmentationUpdateMap ? ReadSegmentId() : 0);
        ReadSkip();
        ReadTxSize(true);
        _block.Ref0 = IntraFrame;
        _block.Ref1 = NoFrame;
        _isInter = false;

        if (_size >= Block8x8)
        {
            int mode = ReadKeyFrameMode(0, 0);
            _block.YMode = (byte)mode;
            ((Span<byte>)_block.SubModes).Fill((byte)mode);
        }
        else
        {
            int wide = Vp9Tables.Num4x4Wide[_size];
            int high = Vp9Tables.Num4x4High[_size];
            for (int y = 0; y < 2; y += high)
            {
                for (int x = 0; x < 2; x += wide)
                {
                    int mode = ReadKeyFrameMode(x, y);
                    SetSubModes(x, y, wide, high, mode);
                    _block.YMode = (byte)mode;
                }
            }
        }

        _block.UvMode = (byte)_bools.ReadTree(IntraModeTree, Vp9Tables.KfUvModeProbs.Slice(_block.YMode * 9, 9));
    }

    private void SetSubModes(int x, int y, int wide, int high, int mode)
    {
        for (int j = 0; j < high; j++)
        {
            for (int i = 0; i < wide; i++)
            {
                _block.SubModes[((y + j) * 2) + x + i] = (byte)mode;
            }
        }
    }

    // default_intra_mode: the context is the modes of the neighbouring blocks, of which (x, y) is a 4x4 position.
    private int ReadKeyFrameMode(int x, int y)
    {
        int above;
        int left;
        if (_size >= Block8x8)
        {
            above = _availableAbove ? Above.SubModes[2] : DcPred;
            left = _availableLeft ? Left.SubModes[1] : DcPred;
        }
        else
        {
            above = y != 0 ? _block.SubModes[x] : _availableAbove ? Above.SubModes[2 + x] : DcPred;
            left = x != 0 ? _block.SubModes[y * 2] : _availableLeft ? Left.SubModes[1 + (y * 2)] : DcPred;
        }

        return _bools.ReadTree(IntraModeTree, Vp9Tables.KfYModeProbs.Slice(((above * 10) + left) * 9, 9));
    }

    private int ReadSegmentId() => _bools.ReadTree(SegmentTree, _header.SegmentTreeProbs);

    private void ReadSkip()
    {
        if (_header.SegmentFeatureActive(_block.SegmentId, SegLevelSkip))
        {
            _block.Skip = true;
            return;
        }

        int context = (_availableAbove && Above.Skip ? 1 : 0) + (_availableLeft && Left.Skip ? 1 : 0);
        bool skip = _bools.Read(_state.Probabilities.Data[Vp9Probabilities.Skip + context]);
        Counts.Data[Vp9Counts.Skip + (context * 2) + (skip ? 1 : 0)]++;
        _block.Skip = skip;
    }

    private void ReadTxSize(bool allowSelect)
    {
        int maxSize = Vp9Tables.MaxTxSize[_size];
        if (!allowSelect || _header.TxMode != TxModeSelect || _size < Block8x8)
        {
            _block.TxSize = (byte)Math.Min(maxSize, Vp9Tables.TxModeToBiggestTxSize[_header.TxMode]);
            return;
        }

        int above = maxSize;
        int left = maxSize;
        if (_availableAbove && !Above.Skip)
        {
            above = Above.TxSize;
        }

        if (_availableLeft && !Left.Skip)
        {
            left = Left.TxSize;
        }

        if (!_availableLeft)
        {
            left = above;
        }

        if (!_availableAbove)
        {
            above = left;
        }

        int context = above + left > maxSize ? 1 : 0;
        ReadOnlySpan<sbyte> tree = maxSize == Tx32x32 ? TxSize32Tree : maxSize == Tx16x16 ? TxSize16Tree : TxSize8Tree;
        int row = (maxSize * 2) + context;
        int size = _bools.ReadTree(tree, _state.Probabilities.Data.AsSpan(Vp9Probabilities.Tx + (row * 3), 3));
        Counts.Data[Vp9Counts.Tx + (row * 4) + size]++;
        _block.TxSize = (byte)size;
    }

    private void ReadInterFrameModeInfo()
    {
        ReadInterSegmentId();
        ReadSkip();
        ReadIsInter();
        ReadTxSize(!_block.Skip || !_isInter);
        if (_isInter)
        {
            ReadInterBlockModeInfo();
        }
        else
        {
            ReadIntraBlockModeInfo();
        }
    }

    private void ReadInterSegmentId()
    {
        if (!_header.SegmentationEnabled)
        {
            return;
        }

        if (_header.SegmentationUpdateMap && !_header.SegmentationTemporalUpdate)
        {
            _block.SegmentId = (byte)ReadSegmentId();
            return;
        }

        // get_segment_id: the smallest previous value over the part of the block on screen.
        int width = Math.Min(Vp9Tables.Num8x8Wide[_size], _frame.MiColumns - _miColumn);
        int height = Math.Min(Vp9Tables.Num8x8High[_size], _frame.MiRows - _miRow);
        int predicted = 7;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                predicted = Math.Min(predicted, _state.PreviousSegmentIds[((_miRow + y) * _frame.MiColumns) + _miColumn + x]);
            }
        }

        if (!_header.SegmentationUpdateMap)
        {
            _block.SegmentId = (byte)predicted;
            return;
        }

        int context = _leftSegmentPredicted[_miRow & 7] + _state.AboveSegmentPredicted[_miColumn];
        bool usePrediction = _bools.Read(_header.SegmentPredictionProbs[context]);
        _block.SegmentId = (byte)(usePrediction ? predicted : ReadSegmentId());
        byte flag = usePrediction ? (byte)1 : (byte)0;
        _state.AboveSegmentPredicted.AsSpan(_miColumn, Vp9Tables.Num8x8Wide[_size]).Fill(flag);
        _leftSegmentPredicted.AsSpan(_miRow & 7, Vp9Tables.Num8x8High[_size]).Fill(flag);
    }

    private void ReadIsInter()
    {
        if (_header.SegmentFeatureActive(_block.SegmentId, SegLevelReferenceFrame))
        {
            _isInter = _header.SegmentFeature(_block.SegmentId, SegLevelReferenceFrame) != IntraFrame;
            return;
        }

        bool aboveIntra = _availableAbove && Above.Ref0 <= IntraFrame;
        bool leftIntra = _availableLeft && Left.Ref0 <= IntraFrame;
        int context = _availableAbove && _availableLeft ? (leftIntra && aboveIntra ? 3 : leftIntra || aboveIntra ? 1 : 0)
            : _availableAbove || _availableLeft ? 2 * (aboveIntra || leftIntra ? 1 : 0)
            : 0;
        _isInter = _bools.Read(_state.Probabilities.Data[Vp9Probabilities.IsInter + context]);
        Counts.Data[Vp9Counts.IsInter + (context * 2) + (_isInter ? 1 : 0)]++;
    }

    private void ReadIntraBlockModeInfo()
    {
        _block.Ref0 = IntraFrame;
        _block.Ref1 = NoFrame;
        if (_size >= Block8x8)
        {
            int mode = ReadIntraMode(Vp9Tables.SizeGroup[_size]);
            _block.YMode = (byte)mode;
            ((Span<byte>)_block.SubModes).Fill((byte)mode);
        }
        else
        {
            int wide = Vp9Tables.Num4x4Wide[_size];
            int high = Vp9Tables.Num4x4High[_size];
            for (int y = 0; y < 2; y += high)
            {
                for (int x = 0; x < 2; x += wide)
                {
                    int mode = ReadIntraMode(0);
                    SetSubModes(x, y, wide, high, mode);
                    _block.YMode = (byte)mode;
                }
            }
        }

        int context = _block.YMode;
        _block.UvMode = (byte)_bools.ReadTree(IntraModeTree, _state.Probabilities.Data.AsSpan(Vp9Probabilities.UvMode + (context * 9), 9));
        Counts.Data[Vp9Counts.UvMode + (context * 10) + _block.UvMode]++;
    }

    private int ReadIntraMode(int context)
    {
        int mode = _bools.ReadTree(IntraModeTree, _state.Probabilities.Data.AsSpan(Vp9Probabilities.YMode + (context * 9), 9));
        Counts.Data[Vp9Counts.YMode + (context * 10) + mode]++;
        return mode;
    }
}
