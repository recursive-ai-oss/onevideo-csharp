namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// Where a macroblock lies, its neighbours (clauses 6.4.8 to 6.4.12) and the reference pictures it sees. In field pictures and
/// MBAFF frames a macroblock may cover every other line, and in MBAFF frames a neighbour may be coded the other way.
/// </summary>
internal sealed unsafe partial class SliceDecoder
{
    private bool _fieldPicture;
    private bool _mbaff;

    // The current macroblock: whether it is a field macroblock, of which parity, and in an MBAFF pair which of the two.
    private bool _field;
    private int _parity;
    private int _bottom;

    // Its samples in the picture, and the distance between its lines.
    private byte* _dstY;
    private byte* _dstU;
    private byte* _dstV;
    private int _strideY;
    private int _strideC;

    // The neighbours left of each row of 4x4 blocks, luma and chroma, and the row of 4x4 blocks within them.
    private readonly int[] _leftMb = new int[4];
    private readonly int[] _leftRow = new int[4];
    private readonly int[] _leftChromaMb = new int[2];
    private readonly int[] _leftChromaRow = new int[2];

    // The rows of 4x4 blocks of D that predicting from above left reads: for the macroblock, and in MBAFF frames for the
    // partitions that start at rows 1 to 3 of the left edge, where it is not simply the block left of the row above.
    private int _rowD;
    private bool _mixedLeft;
    private readonly int[] _diagonalMb = new int[4];
    private readonly int[] _diagonalRow = new int[4];

    // In MBAFF frames, the top macroblocks of the pairs left, above, above right and above left.
    private int _pairA;
    private int _pairB;
    private int _pairC;
    private int _pairD;
    private bool _pairField;

    private bool IsField(int address) => (_state.Info[address].Flags & MbFlags.Field) != 0;

    private int AvailablePair(bool inside, int address) => inside ? Available(address) : -1;

    private void FindPairs(int address)
    {
        int width = _state.WidthInMbs;
        int x = address % width;
        int top = address - (address / width % 2 * width);
        int above = top - (2 * width);
        _pairA = AvailablePair(x > 0, top - 1);
        _pairB = AvailablePair(above >= 0, above);
        _pairC = AvailablePair(above >= 0 && x < width - 1, above + 1);
        _pairD = AvailablePair(above >= 0 && x > 0, above - 1);
    }

    /// <summary>mb_field_decoding_flag of a pair that does not send it (clause 7.4.4).</summary>
    private bool InferField(int address)
    {
        FindPairs(address);
        return _pairA >= 0 ? IsField(_pairA) : _pairB >= 0 && IsField(_pairB);
    }

    /// <summary>
    /// The neighbouring location of Table 6-4 for the current macroblock of an MBAFF frame: the macroblock that holds
    /// (<paramref name="x"/>, <paramref name="y"/>), or -1, and in <paramref name="row"/> the line within it.
    /// </summary>
    private int Locate(int x, int y, int height, out int row)
    {
        int width = _state.WidthInMbs;
        int n = -1;
        int m = y;
        bool top = _bottom == 0;
        if (y < height && !(x >= 16 && y >= 0))
        {
            if (y >= 0)
            {
                if (x >= 0)
                {
                    n = _address;
                }
                else if (_pairA >= 0)
                {
                    bool field = IsField(_pairA);
                    if (!_field)
                    {
                        if (!field)
                        {
                            n = _pairA + (_bottom * width);
                        }
                        else
                        {
                            n = _pairA + ((y & 1) * width);
                            m = (y + (_bottom * height)) >> 1;
                        }
                    }
                    else if (field)
                    {
                        n = _pairA + (_bottom * width);
                    }
                    else
                    {
                        m = (y << 1) + _bottom;
                        n = y < height / 2 ? _pairA : _pairA + width;
                        m -= y < height / 2 ? 0 : height;
                    }
                }
            }
            else if (x >= 0 && x < 16)
            {
                if (!_field)
                {
                    n = !top ? _address - width : _pairB >= 0 ? _pairB + width : -1;
                }
                else if (_pairB >= 0)
                {
                    if (top && IsField(_pairB))
                    {
                        n = _pairB;
                    }
                    else
                    {
                        n = _pairB + width;
                        m = top ? 2 * y : y;
                    }
                }
            }
            else
            {
                int pair = x >= 16 ? _pairC : _pairD;
                if (!_field && !top)
                {
                    // Above left of a bottom frame macroblock is inside the pair to the left; above right is nowhere yet.
                    if (x < 0 && _pairA >= 0)
                    {
                        bool field = IsField(_pairA);
                        n = field ? _pairA + width : _pairA;
                        m = field ? (y + height) >> 1 : y;
                    }
                }
                else if (pair >= 0)
                {
                    if (!_field)
                    {
                        n = pair + width;
                    }
                    else if (top && IsField(pair))
                    {
                        n = pair;
                    }
                    else
                    {
                        n = pair + width;
                        m = top ? 2 * y : y;
                    }
                }
            }
        }

        row = (m + height) % height;
        return n >= 0 && (n == _address || _state.Info[n].Slice == _sliceIndex) ? n : -1;
    }

    /// <summary>Places the current macroblock and finds its neighbours, as a frame or a field macroblock.</summary>
    private void SetupNeighbors(int address, bool field)
    {
        int width = _state.WidthInMbs;
        int x = address % width;
        int gridY = address / width;
        _address = address;
        _mbX = x;
        _field = field;
        _bottom = _mbaff ? gridY & 1 : 0;
        _parity = field ? gridY & 1 : 0;
        _mbY = field ? gridY >> 1 : gridY;

        int lumaStride = _picture.StrideY;
        int chromaStride = _picture.StrideC;
        _strideY = field ? 2 * lumaStride : lumaStride;
        _strideC = field ? 2 * chromaStride : chromaStride;
        int line = (_mbY * 16 * _strideY) + (_parity * lumaStride);
        int chromaLine = (_mbY * 8 * _strideC) + (_parity * chromaStride) + ((x * 8) << _wide);
        _dstY = _picture.Y + line + ((x * 16) << _wide);
        _dstU = _picture.U + chromaLine;
        _dstV = _picture.V + chromaLine;

        if (_mbaff)
        {
            SetupPairNeighbors(address);
        }
        else
        {
            int step = _fieldPicture ? 2 * width : width;
            _mbA = x > 0 ? Available(address - 1) : -1;
            _mbB = _mbY > 0 ? Available(address - step) : -1;
            _mbC = _mbY > 0 && x < width - 1 ? Available(address - step + 1) : -1;
            _mbD = _mbY > 0 && x > 0 ? Available(address - step - 1) : -1;
            _leftMb.AsSpan().Fill(_mbA);
            _leftChromaMb.AsSpan().Fill(_mbA);
            _rowD = 3;
            _mixedLeft = false;
            for (int row = 0; row < 4; row++)
            {
                _leftRow[row] = row;
            }

            _leftChromaRow[0] = 0;
            _leftChromaRow[1] = 1;
        }
    }

    private void SetupPairNeighbors(int address)
    {
        FindPairs(address);
        _mbA = Locate(-1, 0, 16, out _);
        _mbB = Locate(0, -1, 16, out _);
        _mbC = Locate(16, -1, 16, out _);
        _mbD = Locate(-1, -1, 16, out int row);
        _rowD = row >> 2;
        _mixedLeft = _pairA >= 0 && IsField(_pairA) != _field;
        for (int i = 0; i < 4; i++)
        {
            _leftMb[i] = Locate(-1, 4 * i, 16, out row);
            _leftRow[i] = row >> 2;
            if (i > 0)
            {
                _diagonalMb[i] = Locate(-1, (4 * i) - 1, 16, out row);
                _diagonalRow[i] = row >> 2;
            }
        }

        for (int i = 0; i < 2; i++)
        {
            _leftChromaMb[i] = Locate(-1, 4 * i, 8, out row);
            _leftChromaRow[i] = row >> 2;
        }
    }
}
