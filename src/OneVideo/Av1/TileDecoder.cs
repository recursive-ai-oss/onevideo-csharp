using static RecursiveAI.OneVideo.Av1.Av1Constants;
using T = RecursiveAI.OneVideo.Av1.Av1Tables;

namespace RecursiveAI.OneVideo.Av1;

/// <summary>
/// Decodes one tile at a time: decode_tile() and everything below it (section 5.11). It owns the tile's CDFs, contexts and
/// scratch memory, so tiles decoded by different instances share only what each writes into its own part of the frame.
/// </summary>
internal sealed partial class TileDecoder
{
    private SymbolDecoder _symbols;
    private readonly ushort[] _cdfs = new ushort[Av1Cdf.Length];

    private SequenceHeader _seq = null!;
    private FrameHeader _header = null!;
    private FrameBlocks _frame = null!;
    private Av1FrameDecoder _decoder = null!;
    private int _ssx;
    private int _ssy;
    private int _numPlanes;
    private int _bitDepth;
    private int _miRows;
    private int _miCols;
    private int _sbMask;

    private int _miRowStart;
    private int _miRowEnd;
    private int _miColStart;
    private int _miColEnd;

    // The current block.
    private BlockInfo _b;
    private int _miRow;
    private int _miCol;
    private int _miSize;
    private int _bw4;
    private int _bh4;
    private bool _hasChroma;
    private bool _availU;
    private bool _availL;
    private bool _availUChroma;
    private bool _availLChroma;
    private bool _lossless;
    private int _segmentId;
    private int _txSize;
    private int _angleDeltaY;
    private int _angleDeltaUv;
    private bool _useFilterIntra;
    private int _filterIntraMode;
    private int _cflAlphaU;
    private int _cflAlphaV;
    private int _motionMode;
    private bool _interIntra;
    private int _interIntraMode;
    private bool _wedgeInterIntra;
    private int _wedgeIndex;
    private int _wedgeSign;
    private int _maskType;
    private int _compoundType;

    private bool _readDeltas;
    private int _currentQIndex;
    private readonly int[] _deltaLf = new int[FrameLfCount];

    // Contexts, indexed by position in the frame.
    private readonly byte[][] _aboveLevel = [[], [], []];
    private readonly byte[][] _aboveDc = [[], [], []];
    private readonly byte[][] _leftLevel = [[], [], []];
    private readonly byte[][] _leftDc = [[], [], []];
    private byte[] _aboveSegPred = [];
    private byte[] _leftSegPred = [];

    // BlockDecoded[plane][y][x] for y and x from -1 to 32.
    private const int BlockDecodedStride = 34;
    private readonly bool[][] _blockDecoded = [new bool[34 * 34], new bool[34 * 34], new bool[34 * 34]];

    private readonly sbyte[] _refSgrXqd = new sbyte[3 * 2];
    private readonly sbyte[] _refLrWiener = new sbyte[3 * 2 * 3];

    private readonly byte[] _colorMapY = new byte[64 * 64];
    private readonly byte[] _colorMapUv = new byte[64 * 64];
    private readonly ushort[] _paletteV = new ushort[8];

    public ushort[] Cdfs => _cdfs;

    private Span<ushort> Cdf(int offset, int symbols) => _cdfs.AsSpan(offset, symbols + 1);

    private int Read(int offset, int symbols) => _symbols.ReadSymbol(Cdf(offset, symbols));

    public void StartFrame(Av1FrameDecoder decoder)
    {
        _decoder = decoder;
        _seq = decoder.Sequence;
        _header = decoder.Header;
        _frame = decoder.Blocks;
        _ssx = _seq.SubsamplingX;
        _ssy = _seq.SubsamplingY;
        _numPlanes = _seq.NumPlanes;
        _bitDepth = _seq.BitDepth;
        _miRows = _header.MiRows;
        _miCols = _header.MiCols;
        _sbMask = _seq.Use128x128Superblock ? 31 : 15;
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
    }

    /// <summary>init_symbol( tileSize ), decode_tile( ) and exit_symbol( ).</summary>
    public void Decode(int tileRow, int tileCol, byte[] data, int offset, int size)
    {
        FrameHeader h = _header;
        _miRowStart = h.MiRowStarts[tileRow];
        _miRowEnd = h.MiRowStarts[tileRow + 1];
        _miColStart = h.MiColStarts[tileCol];
        _miColEnd = h.MiColStarts[tileCol + 1];
        _currentQIndex = h.BaseQIdx;
        _decoder.FrameCdfs.CopyTo(_cdfs, 0);
        Av1Cdf.DefaultNonCoefficient[..Av1Cdf.YMode].CopyTo(_cdfs);
        _symbols.Init(data, offset, size, h.DisableCdfUpdate);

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

        int sbSize = _seq.Use128x128Superblock ? Block128x128 : Block64x64;
        int sbSize4 = T.Num4x4Wide[sbSize];
        for (int r = _miRowStart; r < _miRowEnd; r += sbSize4)
        {
            for (int i = 0; i < 3; i++)
            {
                Array.Clear(_leftLevel[i]);
                Array.Clear(_leftDc[i]);
            }

            Array.Clear(_leftSegPred);
            for (int c = _miColStart; c < _miColEnd; c += sbSize4)
            {
                _readDeltas = h.DeltaQPresent;
                ClearBlockDecodedFlags(r, c, sbSize4);
                ReadLr(r, c, sbSize);
                DecodePartition(r, c, sbSize);
            }
        }
    }

    private bool IsInside(int r, int c) => c >= _miColStart && c < _miColEnd && r >= _miRowStart && r < _miRowEnd;

    private ref BlockInfo At(int r, int c) => ref _frame.At(r, c);

    private void ClearBlockDecodedFlags(int r, int c, int sbSize4)
    {
        for (int plane = 0; plane < _numPlanes; plane++)
        {
            int subX = plane > 0 ? _ssx : 0;
            int subY = plane > 0 ? _ssy : 0;
            int sbWidth4 = (_miColEnd - c) >> subX;
            int sbHeight4 = (_miRowEnd - r) >> subY;
            bool[] flags = _blockDecoded[plane];
            for (int y = -1; y <= (sbSize4 >> subY); y++)
            {
                for (int x = -1; x <= (sbSize4 >> subX); x++)
                {
                    flags[((y + 1) * BlockDecodedStride) + x + 1] = (y < 0 && x < sbWidth4) || (x < 0 && y < sbHeight4);
                }
            }

            flags[(((sbSize4 >> subY) + 1) * BlockDecodedStride) + 0] = false;
        }
    }

    private void DecodePartition(int r, int c, int bSize)
    {
        if (r >= _miRows || c >= _miCols)
        {
            return;
        }

        bool availU = IsInside(r - 1, c);
        bool availL = IsInside(r, c - 1);
        int num4x4 = T.Num4x4Wide[bSize];
        int half = num4x4 >> 1;
        int quarter = half >> 1;
        bool hasRows = r + half < _miRows;
        bool hasCols = c + half < _miCols;
        int partition;
        if (bSize < Block8x8)
        {
            partition = 0;
        }
        else
        {
            int bsl = T.MiWidthLog2[bSize];
            int above = availU && T.MiWidthLog2[At(r - 1, c).MiSize] < bsl ? 1 : 0;
            int left = availL && T.MiHeightLog2[At(r, c - 1).MiSize] < bsl ? 1 : 0;
            int ctx = (left * 2) + above;
            (int offset, int symbols) = bsl switch
            {
                1 => (Av1Cdf.PartitionW8 + (ctx * 5), 4),
                2 => (Av1Cdf.PartitionW16 + (ctx * 11), 10),
                3 => (Av1Cdf.PartitionW32 + (ctx * 11), 10),
                4 => (Av1Cdf.PartitionW64 + (ctx * 11), 10),
                _ => (Av1Cdf.PartitionW128 + (ctx * 9), 8),
            };
            if (hasRows && hasCols)
            {
                partition = Read(offset, symbols);
            }
            else if (hasCols)
            {
                partition = ReadSplitOr(Cdf(offset, symbols), bSize, [2, 3, 4, 6, 7, 9]) ? 3 : 1;
            }
            else if (hasRows)
            {
                partition = ReadSplitOr(Cdf(offset, symbols), bSize, [1, 3, 4, 5, 6, 8]) ? 3 : 2;
            }
            else
            {
                partition = 3;
            }
        }

        int subSize = T.PartitionSubsize[(partition * 22) + bSize];
        int splitSize = T.PartitionSubsize[(3 * 22) + bSize];
        if (subSize >= 22 || (_hasSubsampling && T.SubsampledSize[(subSize * 4) + (_ssx * 2) + _ssy] >= 22))
        {
            throw new VideoDataException("Invalid AV1 block size.");
        }

        switch (partition)
        {
            case 0:
                DecodeBlock(r, c, subSize);
                break;
            case 1: // PARTITION_HORZ
                DecodeBlock(r, c, subSize);
                if (hasRows)
                {
                    DecodeBlock(r + half, c, subSize);
                }

                break;
            case 2: // PARTITION_VERT
                DecodeBlock(r, c, subSize);
                if (hasCols)
                {
                    DecodeBlock(r, c + half, subSize);
                }

                break;
            case 3: // PARTITION_SPLIT
                DecodePartition(r, c, subSize);
                DecodePartition(r, c + half, subSize);
                DecodePartition(r + half, c, subSize);
                DecodePartition(r + half, c + half, subSize);
                break;
            case 4: // PARTITION_HORZ_A
                DecodeBlock(r, c, splitSize);
                DecodeBlock(r, c + half, splitSize);
                DecodeBlock(r + half, c, subSize);
                break;
            case 5: // PARTITION_HORZ_B
                DecodeBlock(r, c, subSize);
                DecodeBlock(r + half, c, splitSize);
                DecodeBlock(r + half, c + half, splitSize);
                break;
            case 6: // PARTITION_VERT_A
                DecodeBlock(r, c, splitSize);
                DecodeBlock(r + half, c, splitSize);
                DecodeBlock(r, c + half, subSize);
                break;
            case 7: // PARTITION_VERT_B
                DecodeBlock(r, c, subSize);
                DecodeBlock(r, c + half, splitSize);
                DecodeBlock(r + half, c + half, splitSize);
                break;
            case 8: // PARTITION_HORZ_4
                for (int i = 0; i < 4; i++)
                {
                    if (i < 3 || r + (quarter * 3) < _miRows)
                    {
                        DecodeBlock(r + (quarter * i), c, subSize);
                    }
                }

                break;
            default: // PARTITION_VERT_4
                for (int i = 0; i < 4; i++)
                {
                    if (i < 3 || c + (quarter * 3) < _miCols)
                    {
                        DecodeBlock(r, c + (quarter * i), subSize);
                    }
                }

                break;
        }
    }

    private bool _hasSubsampling => _numPlanes > 1;

    // split_or_horz and split_or_vert: a two symbol CDF summed from the partition CDF, which is not adapted by it.
    private bool ReadSplitOr(Span<ushort> partitionCdf, int bSize, ReadOnlySpan<int> symbols)
    {
        int count = bSize == Block128x128 ? 5 : 6;
        int sum = 0;
        for (int i = 0; i < count; i++)
        {
            int s = symbols[i];
            sum += partitionCdf[s] - partitionCdf[s - 1];
        }

        Span<ushort> cdf = [(ushort)(32768 - sum), 32768, 0];
        return _symbols.ReadSymbol(cdf) != 0;
    }

    private void DecodeBlock(int r, int c, int subSize)
    {
        _miRow = r;
        _miCol = c;
        _miSize = subSize;
        _bw4 = T.Num4x4Wide[subSize];
        _bh4 = T.Num4x4High[subSize];
        int bw4 = _bw4;
        int bh4 = _bh4;
        if (bh4 == 1 && _ssy != 0 && (r & 1) == 0)
        {
            _hasChroma = false;
        }
        else if (bw4 == 1 && _ssx != 0 && (c & 1) == 0)
        {
            _hasChroma = false;
        }
        else
        {
            _hasChroma = _numPlanes > 1;
        }

        _availU = IsInside(r - 1, c);
        _availL = IsInside(r, c - 1);
        _availUChroma = _availU;
        _availLChroma = _availL;
        if (_hasChroma)
        {
            if (_ssy != 0 && bh4 == 1)
            {
                _availUChroma = IsInside(r - 2, c);
            }

            if (_ssx != 0 && bw4 == 1)
            {
                _availLChroma = IsInside(r, c - 2);
            }
        }
        else
        {
            _availUChroma = false;
            _availLChroma = false;
        }

        _b = default;
        _b.MiSize = (byte)subSize;
        _useFilterIntra = false;
        _interIntra = false;
        _motionMode = Simple;
        _compoundType = CompoundAverage;
        _angleDeltaY = 0;
        _angleDeltaUv = 0;
        ModeInfo();
        _b.SegmentId = (byte)_segmentId;
        for (int i = 0; i < FrameLfCount; i++)
        {
            _b.DeltaLf[i] = (sbyte)_deltaLf[i];
        }

        PaletteTokens();
        ReadBlockTxSize();
        if (_b.Skip)
        {
            ResetBlockContext(bw4, bh4);
        }

        _b.TxSize = (byte)_txSize;
        FrameBlocks frame = _frame;
        int stride = frame.Stride;
        int position = (r * stride) + c;
        frame.Blocks[position] = _b;
        for (int y = 0; y < bh4; y++)
        {
            int row = position + (y * stride);
            frame.Grid.AsSpan(row, bw4).Fill(position);
            frame.SegmentIds.AsSpan(row, bw4).Fill((byte)_segmentId);
        }

        ComputePrediction();
        Residual();
    }

    private void ResetBlockContext(int bw4, int bh4)
    {
        for (int plane = 0; plane < 1 + (_hasChroma ? 2 : 0); plane++)
        {
            int subX = plane > 0 ? _ssx : 0;
            int subY = plane > 0 ? _ssy : 0;
            int x = _miCol >> subX;
            int y = _miRow >> subY;
            int w = ((_miCol + bw4) >> subX) - x;
            int h = ((_miRow + bh4) >> subY) - y;
            _aboveLevel[plane].AsSpan(x, w).Clear();
            _aboveDc[plane].AsSpan(x, w).Clear();
            _leftLevel[plane].AsSpan(y, h).Clear();
            _leftDc[plane].AsSpan(y, h).Clear();
        }
    }

    // Loop restoration coefficients (sections 5.11.57 and 5.11.58).
    private void ReadLr(int r, int c, int bSize)
    {
        FrameHeader h = _header;
        if (h.AllowIntrabc)
        {
            return;
        }

        int w = T.Num4x4Wide[bSize];
        for (int plane = 0; plane < _numPlanes; plane++)
        {
            if (h.FrameRestorationType[plane] == RestoreNone)
            {
                continue;
            }

            int subX = plane == 0 ? 0 : _ssx;
            int subY = plane == 0 ? 0 : _ssy;
            int unitSize = h.LoopRestorationSize[plane];
            int unitRows = _frame.LrUnitRows[plane];
            int unitCols = _frame.LrUnitCols[plane];
            int unitRowStart = ((r * (4 >> subY)) + unitSize - 1) / unitSize;
            int unitRowEnd = Math.Min(unitRows, (((r + w) * (4 >> subY)) + unitSize - 1) / unitSize);
            int numerator = 4 >> subX;
            int denominator = unitSize;
            if (h.UseSuperres)
            {
                numerator *= h.SuperresDenom;
                denominator *= 8;
            }

            int unitColStart = ((c * numerator) + denominator - 1) / denominator;
            int unitColEnd = Math.Min(unitCols, (((c + w) * numerator) + denominator - 1) / denominator);
            for (int unitRow = unitRowStart; unitRow < unitRowEnd; unitRow++)
            {
                for (int unitCol = unitColStart; unitCol < unitColEnd; unitCol++)
                {
                    ReadLrUnit(plane, ref _frame.LrUnits[plane][(unitRow * unitCols) + unitCol]);
                }
            }
        }
    }

    private void ReadLrUnit(int plane, ref RestorationUnit unit)
    {
        int frameType = _header.FrameRestorationType[plane];
        int type;
        if (frameType == RestoreWiener)
        {
            type = Read(Av1Cdf.UseWiener, 2) != 0 ? RestoreWiener : RestoreNone;
        }
        else if (frameType == RestoreSgrproj)
        {
            type = Read(Av1Cdf.UseSgrproj, 2) != 0 ? RestoreSgrproj : RestoreNone;
        }
        else
        {
            type = Read(Av1Cdf.RestorationType, 3);
        }

        unit = default;
        unit.Type = (byte)type;
        if (type == RestoreWiener)
        {
            Span<sbyte> taps = stackalloc sbyte[6];
            ReadOnlySpan<sbyte> min = [-5, -23, -17];
            ReadOnlySpan<sbyte> max = [10, 8, 46];
            for (int pass = 0; pass < 2; pass++)
            {
                for (int j = plane != 0 ? 1 : 0; j < 3; j++)
                {
                    int reference = (plane * 6) + (pass * 3) + j;
                    int v = DecodeSignedSubexpBool(min[j], max[j] + 1, j + 1, _refLrWiener[reference]);
                    taps[(pass * 3) + j] = (sbyte)v;
                    _refLrWiener[reference] = (sbyte)v;
                }
            }

            unit.Wiener00 = taps[0];
            unit.Wiener01 = taps[1];
            unit.Wiener02 = taps[2];
            unit.Wiener10 = taps[3];
            unit.Wiener11 = taps[4];
            unit.Wiener12 = taps[5];
        }
        else if (type == RestoreSgrproj)
        {
            int set = _symbols.ReadLiteral(4);
            unit.SgrSet = (byte)set;
            Span<sbyte> xqd = stackalloc sbyte[2];
            for (int i = 0; i < 2; i++)
            {
                // The radius of pass i in Sgr_Params (section 7.17.3) is zero for these sets.
                bool radius = i == 0 ? set < 10 || set > 13 : set < 14;
                int min = i == 0 ? -96 : -32;
                int max = i == 0 ? 31 : 95;
                int reference = (plane * 2) + i;
                int v = 0;
                if (radius)
                {
                    v = DecodeSignedSubexpBool(min, max + 1, 4, _refSgrXqd[reference]);
                }
                else if (i == 1)
                {
                    v = Math.Clamp((1 << 7) - _refSgrXqd[plane * 2], min, max);
                }

                xqd[i] = (sbyte)v;
                _refSgrXqd[reference] = (sbyte)v;
            }

            unit.SgrXqd0 = xqd[0];
            unit.SgrXqd1 = xqd[1];
        }
    }

    private int DecodeSignedSubexpBool(int low, int high, int k, int reference)
    {
        int count = high - low;
        int centre = reference - low;
        int v;
        int i = 0;
        int mk = 0;
        while (true)
        {
            int b2 = i != 0 ? k + i - 1 : k;
            int a = 1 << b2;
            if (count <= mk + (3 * a))
            {
                v = ReadNsBool(count - mk) + mk;
                break;
            }

            if (_symbols.ReadLiteral(1) == 0)
            {
                v = _symbols.ReadLiteral(b2) + mk;
                break;
            }

            i++;
            mk += a;
        }

        int x = (centre << 1) <= count ? InverseRecenter(centre, v) : count - 1 - InverseRecenter(count - 1 - centre, v);
        return x + low;
    }

    private static int InverseRecenter(int reference, int v)
    {
        if (v > 2 * reference)
        {
            return v;
        }

        return (v & 1) != 0 ? reference - ((v + 1) >> 1) : reference + (v >> 1);
    }

    private int ReadNsBool(int n)
    {
        int w = 32 - int.LeadingZeroCount(n);
        int m = (1 << w) - n;
        int v = _symbols.ReadLiteral(w - 1);
        return v < m ? v : (v << 1) - m + _symbols.ReadLiteral(1);
    }
}
