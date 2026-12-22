using static RecursiveAI.OneVideo.Av1.Av1Constants;
using T = RecursiveAI.OneVideo.Av1.Av1Tables;

namespace RecursiveAI.OneVideo.Av1;

// residual(), transform_block(), coeffs() and reconstruction (sections 5.11.34 to 5.11.39 and 7.12).
internal sealed partial class TileDecoder
{
    private readonly int[] _quant = new int[1024];
    private readonly byte[] _levels = new byte[36 * 36];
    private readonly int[] _dequant = new int[64 * 64];
    private readonly int[] _residual = new int[64 * 64];
    private readonly int[] _transformScratch = new int[2 * 64];
    private readonly int[] _transformWork = new int[InverseTransform.WorkSize];

    // Of the block's coefficients: the rows they reach, and whether there is none but the first.
    private int _dequantRows;
    private bool _dcOnly;
    private int _planeTxType;
    private int _maxLumaW;
    private int _maxLumaH;

    private int PlaneBlockSize(int size, int plane) => plane == 0 ? size : T.SubsampledSize[(size * 4) + (_ssx * 2) + _ssy];

    private int PlaneTxSize(int plane, int txSz)
    {
        if (plane == 0)
        {
            return txSz;
        }

        int uvTx = T.MaxTxSizeRect[PlaneBlockSize(_miSize, plane)];
        if (T.TxWidth[uvTx] == 64 || T.TxHeight[uvTx] == 64)
        {
            if (T.TxWidth[uvTx] == 16)
            {
                return Tx16x32;
            }

            return T.TxHeight[uvTx] == 16 ? Tx32x16 : Tx32x32;
        }

        return uvTx;
    }

    private void Residual()
    {
        int widthChunks = Math.Max(1, BlockWidth(_miSize) >> 6);
        int heightChunks = Math.Max(1, BlockHeight(_miSize) >> 6);
        int chunkSize = widthChunks > 1 || heightChunks > 1 ? Block64x64 : _miSize;
        for (int chunkY = 0; chunkY < heightChunks; chunkY++)
        {
            for (int chunkX = 0; chunkX < widthChunks; chunkX++)
            {
                int miRowChunk = _miRow + (chunkY << 4);
                int miColChunk = _miCol + (chunkX << 4);
                for (int plane = 0; plane < 1 + (_hasChroma ? 2 : 0); plane++)
                {
                    int txSz = _lossless ? Tx4x4 : PlaneTxSize(plane, _txSize);
                    int stepX = T.TxWidth[txSz] >> 2;
                    int stepY = T.TxHeight[txSz] >> 2;
                    int planeSz = PlaneBlockSize(chunkSize, plane);
                    int num4x4W = T.Num4x4Wide[planeSz];
                    int num4x4H = T.Num4x4High[planeSz];
                    int subX = plane > 0 ? _ssx : 0;
                    int subY = plane > 0 ? _ssy : 0;
                    if (_b.IsInter && !_lossless && plane == 0)
                    {
                        TransformTree((miColChunk >> subX) * 4, (miRowChunk >> subY) * 4, num4x4W * 4, num4x4H * 4);
                        continue;
                    }

                    int baseX = (_miCol >> subX) * 4;
                    int baseY = (_miRow >> subY) * 4;
                    for (int y = 0; y < num4x4H; y += stepY)
                    {
                        for (int x = 0; x < num4x4W; x += stepX)
                        {
                            TransformBlock(plane, baseX, baseY, txSz, x + ((chunkX << 4) >> subX), y + ((chunkY << 4) >> subY));
                        }
                    }
                }
            }
        }
    }

    private void TransformTree(int startX, int startY, int w, int h)
    {
        if (startX >= _miCols * 4 || startY >= _miRows * 4)
        {
            return;
        }

        int lumaTxSz = _frame.InterTxSizes[((startY >> 2) * _frame.Stride) + (startX >> 2)];
        if (w <= T.TxWidth[lumaTxSz] && h <= T.TxHeight[lumaTxSz])
        {
            TransformBlock(0, startX, startY, FindTxSize(w, h), 0, 0);
        }
        else if (w > h)
        {
            TransformTree(startX, startY, w / 2, h);
            TransformTree(startX + (w / 2), startY, w / 2, h);
        }
        else if (w < h)
        {
            TransformTree(startX, startY, w, h / 2);
            TransformTree(startX, startY + (h / 2), w, h / 2);
        }
        else
        {
            TransformTree(startX, startY, w / 2, h / 2);
            TransformTree(startX + (w / 2), startY, w / 2, h / 2);
            TransformTree(startX, startY + (h / 2), w / 2, h / 2);
            TransformTree(startX + (w / 2), startY + (h / 2), w / 2, h / 2);
        }
    }

    private void TransformBlock(int plane, int baseX, int baseY, int txSz, int x, int y)
    {
        int startX = baseX + (4 * x);
        int startY = baseY + (4 * y);
        int subX = plane > 0 ? _ssx : 0;
        int subY = plane > 0 ? _ssy : 0;
        int row = (startY << subY) >> 2;
        int col = (startX << subX) >> 2;
        int subBlockMiRow = row & _sbMask;
        int subBlockMiCol = col & _sbMask;
        int stepX = T.TxWidth[txSz] >> 2;
        int stepY = T.TxHeight[txSz] >> 2;
        int maxX = (_miCols * 4) >> subX;
        int maxY = (_miRows * 4) >> subY;
        if (startX >= maxX || startY >= maxY)
        {
            return;
        }

        bool[] decoded = _blockDecoded[plane];
        if (!_parsing && !_b.IsInter)
        {
            if (plane == 0 ? _b.PaletteSizeY != 0 : _b.PaletteSizeUv != 0)
            {
                PredictPalette(plane, startX, startY, x, y, txSz);
            }
            else
            {
                bool isCfl = plane > 0 && _b.UvMode == UvCflPred;
                int mode = plane == 0 ? _b.YMode : isCfl ? DcPred : _b.UvMode;
                int blockRow = (subBlockMiRow >> subY) + 1;
                int blockCol = (subBlockMiCol >> subX) + 1;
                PredictIntra(
                    plane,
                    startX,
                    startY,
                    (plane == 0 ? _availL : _availLChroma) || x > 0,
                    (plane == 0 ? _availU : _availUChroma) || y > 0,
                    decoded[((blockRow - 1) * BlockDecodedStride) + blockCol + stepX],
                    decoded[((blockRow + stepY) * BlockDecodedStride) + blockCol - 1],
                    mode,
                    T.TxWidthLog2[txSz],
                    T.TxHeightLog2[txSz]);
                if (isCfl)
                {
                    PredictChromaFromLuma(plane, startX, startY, txSz);
                }
            }

            if (plane == 0)
            {
                _maxLumaW = startX + (stepX * 4);
                _maxLumaH = startY + (stepY * 4);
            }
        }

        if (!_b.Skip)
        {
            if (!_parsing)
            {
                Reconstruct(plane, startX, startY, txSz);
            }
            else if (Coefficients(plane, startX, startY, txSz) == 0)
            {
                _segment.ReserveSpace(_chunks)[_segment.Used++] = -1;
            }
        }

        FrameBlocks frame = _frame;
        if (_parsing)
        {
            byte[] sizes = frame.LoopfilterTxSizes[plane];
            for (int i = 0; i < stepY; i++)
            {
                sizes.AsSpan((((row >> subY) + i) * frame.Stride) + (col >> subX), stepX).Fill((byte)txSz);
            }

            return;
        }

        for (int i = 0; i < stepY; i++)
        {
            int flags = (((subBlockMiRow >> subY) + i + 1) * BlockDecodedStride) + (subBlockMiCol >> subX) + 1;
            decoded.AsSpan(flags, stepX).Fill(true);
        }
    }

    private int TxSet(int txSz)
    {
        int sqr = T.TxSizeSqr[txSz];
        int sqrUp = T.TxSizeSqrUp[txSz];
        if (sqrUp > Tx32x32)
        {
            return 0;
        }

        if (_b.IsInter)
        {
            return _header.ReducedTxSet || sqrUp == Tx32x32 ? 3 : sqr == Tx16x16 ? 2 : 1;
        }

        return sqrUp == Tx32x32 ? 0 : _header.ReducedTxSet || sqr == Tx16x16 ? 2 : 1;
    }

    private bool IsTxTypeInSet(int txSet, int txType) =>
        _b.IsInter ? T.TxTypeInSetInter[(txSet * 16) + txType] != 0 : T.TxTypeInSetIntra[(txSet * 16) + txType] != 0;

    private int ComputeTxType(int plane, int txSz, int blockX, int blockY)
    {
        if (_lossless || T.TxSizeSqrUp[txSz] > Tx32x32)
        {
            return DctDct;
        }

        int txSet = TxSet(txSz);
        if (plane == 0)
        {
            return _frame.TxTypes[(blockY * _frame.Stride) + blockX];
        }

        int txType;
        if (_b.IsInter)
        {
            int x4 = Math.Max(_miCol, blockX << _ssx);
            int y4 = Math.Max(_miRow, blockY << _ssy);
            txType = _frame.TxTypes[(y4 * _frame.Stride) + x4];
        }
        else
        {
            txType = T.ModeToTxfm[_b.UvMode];
        }

        return IsTxTypeInSet(txSet, txType) ? txType : DctDct;
    }

    private static ReadOnlySpan<byte> TxTypeIntraInvSet1 => [IdTx, DctDct, VDct, HDct, AdstAdst, AdstDct, DctAdst];

    private static ReadOnlySpan<byte> TxTypeIntraInvSet2 => [IdTx, DctDct, AdstAdst, AdstDct, DctAdst];

    private static ReadOnlySpan<byte> TxTypeInterInvSet1 =>
    [
        IdTx, VDct, HDct, VAdst, HAdst, VFlipAdst, HFlipAdst, DctDct, AdstDct, DctAdst, FlipAdstDct, DctFlipAdst, AdstAdst,
        FlipAdstFlipAdst, AdstFlipAdst, FlipAdstAdst,
    ];

    private static ReadOnlySpan<byte> TxTypeInterInvSet2 =>
        [IdTx, VDct, HDct, DctDct, AdstDct, DctAdst, FlipAdstDct, DctFlipAdst, AdstAdst, FlipAdstFlipAdst, AdstFlipAdst, FlipAdstAdst];

    private static ReadOnlySpan<byte> FilterIntraModeToIntraDir => [0, 1, 2, 6, 0];

    private void ReadTransformType(int x4, int y4, int txSz)
    {
        FrameHeader h = _header;
        int set = TxSet(txSz);
        int type = DctDct;
        if (set > 0 && (h.SegmentationEnabled ? h.GetQIndex(true, _segmentId, 0) : h.BaseQIdx) > 0)
        {
            int sqr = T.TxSizeSqr[txSz];
            if (_b.IsInter)
            {
                if (set == 1)
                {
                    type = TxTypeInterInvSet1[Read(Av1Cdf.InterTxTypeSet1 + (sqr * 17), 16)];
                }
                else if (set == 2)
                {
                    type = TxTypeInterInvSet2[Read(Av1Cdf.InterTxTypeSet2, 12)];
                }
                else
                {
                    type = Read(Av1Cdf.InterTxTypeSet3 + (sqr * 3), 2) == 0 ? IdTx : DctDct;
                }
            }
            else
            {
                int dir = _useFilterIntra ? FilterIntraModeToIntraDir[_filterIntraMode] : _b.YMode;
                type = set == 1
                    ? TxTypeIntraInvSet1[Read(Av1Cdf.IntraTxTypeSet1 + (((sqr * 13) + dir) * 8), 7)]
                    : TxTypeIntraInvSet2[Read(Av1Cdf.IntraTxTypeSet2 + (((sqr * 13) + dir) * 6), 5)];
            }
        }

        for (int j = 0; j < T.TxHeight[txSz] >> 2; j++)
        {
            _frame.TxTypes.AsSpan(((y4 + j) * _frame.Stride) + x4, T.TxWidth[txSz] >> 2).Fill((byte)type);
        }
    }

    private static int TxClass(int txType) => txType switch
    {
        VDct or VAdst or VFlipAdst => 2,
        HDct or HAdst or HFlipAdst => 1,
        _ => 0,
    };

    private ReadOnlySpan<ushort> ScanOrder(int txSz)
    {
        switch (txSz)
        {
            case Tx16x64:
                return T.DefaultScan16x32;
            case Tx64x16:
                return T.DefaultScan32x16;
            case Tx64x64 or Tx32x64 or Tx64x32:
                return T.DefaultScan32x32;
        }

        int txClass = _planeTxType == IdTx ? 0 : TxClass(_planeTxType);

        // A vertical class transform scans by rows, a horizontal one by columns.
        return txSz switch
        {
            Tx4x4 => txClass == 2 ? T.MrowScan4x4 : txClass == 1 ? T.McolScan4x4 : T.DefaultScan4x4,
            5 => txClass == 2 ? T.MrowScan4x8 : txClass == 1 ? T.McolScan4x8 : T.DefaultScan4x8,
            6 => txClass == 2 ? T.MrowScan8x4 : txClass == 1 ? T.McolScan8x4 : T.DefaultScan8x4,
            Tx8x8 => txClass == 2 ? T.MrowScan8x8 : txClass == 1 ? T.McolScan8x8 : T.DefaultScan8x8,
            7 => txClass == 2 ? T.MrowScan8x16 : txClass == 1 ? T.McolScan8x16 : T.DefaultScan8x16,
            8 => txClass == 2 ? T.MrowScan16x8 : txClass == 1 ? T.McolScan16x8 : T.DefaultScan16x8,
            Tx16x16 => txClass == 2 ? T.MrowScan16x16 : txClass == 1 ? T.McolScan16x16 : T.DefaultScan16x16,
            Tx16x32 => T.DefaultScan16x32,
            Tx32x16 => T.DefaultScan32x16,
            13 => txClass == 2 ? T.MrowScan4x16 : txClass == 1 ? T.McolScan4x16 : T.DefaultScan4x16,
            14 => txClass == 2 ? T.MrowScan16x4 : txClass == 1 ? T.McolScan16x4 : T.DefaultScan16x4,
            15 => T.DefaultScan8x32,
            16 => T.DefaultScan32x8,
            _ => T.DefaultScan32x32,
        };
    }

    private int AllZeroContext(int plane, int txSz, int x4, int y4, int w4, int h4)
    {
        int maxX4 = _miCols;
        int maxY4 = _miRows;
        if (plane > 0)
        {
            maxX4 >>= _ssx;
            maxY4 >>= _ssy;
        }

        int bsize = PlaneBlockSize(_miSize, plane);
        int bw = BlockWidth(bsize);
        int bh = BlockHeight(bsize);
        int w = T.TxWidth[txSz];
        int h = T.TxHeight[txSz];
        if (plane == 0)
        {
            int top = 0;
            int left = 0;
            for (int k = 0; k < w4 && x4 + k < maxX4; k++)
            {
                top = Math.Max(top, _aboveLevel[plane][x4 + k]);
            }

            for (int k = 0; k < h4 && y4 + k < maxY4; k++)
            {
                left = Math.Max(left, _leftLevel[plane][y4 + k]);
            }

            if (bw == w && bh == h)
            {
                return 0;
            }

            if (top == 0 && left == 0)
            {
                return 1;
            }

            if (top == 0 || left == 0)
            {
                return 2 + (Math.Max(top, left) > 3 ? 1 : 0);
            }

            if (Math.Max(top, left) <= 3)
            {
                return 4;
            }

            return Math.Min(top, left) <= 3 ? 5 : 6;
        }

        int above = 0;
        int beside = 0;
        for (int i = 0; i < w4 && x4 + i < maxX4; i++)
        {
            above |= _aboveLevel[plane][x4 + i] | _aboveDc[plane][x4 + i];
        }

        for (int i = 0; i < h4 && y4 + i < maxY4; i++)
        {
            beside |= _leftLevel[plane][y4 + i] | _leftDc[plane][y4 + i];
        }

        int ctx = (above != 0 ? 1 : 0) + (beside != 0 ? 1 : 0) + 7;
        if (bw * bh > w * h)
        {
            ctx += 3;
        }

        return ctx;
    }

    private int DcSignContext(int plane, int x4, int y4, int w4, int h4)
    {
        int maxX4 = _miCols;
        int maxY4 = _miRows;
        if (plane > 0)
        {
            maxX4 >>= _ssx;
            maxY4 >>= _ssy;
        }

        int sum = 0;
        for (int k = 0; k < w4 && x4 + k < maxX4; k++)
        {
            int sign = _aboveDc[plane][x4 + k];
            sum += sign == 1 ? -1 : sign == 2 ? 1 : 0;
        }

        for (int k = 0; k < h4 && y4 + k < maxY4; k++)
        {
            int sign = _leftDc[plane][y4 + k];
            sum += sign == 1 ? -1 : sign == 2 ? 1 : 0;
        }

        return sum < 0 ? 1 : sum > 0 ? 2 : 0;
    }

    private int Coefficients(int plane, int startX, int startY, int txSz)
    {
        int x4 = startX >> 2;
        int y4 = startY >> 2;
        int w4 = T.TxWidth[txSz] >> 2;
        int h4 = T.TxHeight[txSz] >> 2;
        int txSzCtx = (T.TxSizeSqr[txSz] + T.TxSizeSqrUp[txSz] + 1) >> 1;
        int ptype = plane > 0 ? 1 : 0;
        int eob = 0;
        int culLevel = 0;
        int dcCategory = 0;
        int zeroCtx = AllZeroContext(plane, txSz, x4, y4, w4, h4);
        if (Read(Av1Cdf.TxbSkip + (((txSzCtx * 13) + zeroCtx) * 3), 2) != 0)
        {
            if (plane == 0)
            {
                for (int j = 0; j < h4; j++)
                {
                    _frame.TxTypes.AsSpan(((y4 + j) * _frame.Stride) + x4, w4).Clear();
                }
            }
        }
        else
        {
            if (plane == 0)
            {
                ReadTransformType(x4, y4, txSz);
            }

            _planeTxType = ComputeTxType(plane, txSz, x4, y4);
            int txClass = TxClass(_planeTxType);
            ReadOnlySpan<ushort> scan = ScanOrder(txSz);
            int eobMultisize = Math.Min((int)T.TxWidthLog2[txSz], 5) + Math.Min((int)T.TxHeightLog2[txSz], 5) - 4;
            int classCtx = txClass == 0 ? 0 : 1;
            int eobPt = 1 + eobMultisize switch
            {
                0 => Read(Av1Cdf.EobPt16 + (((ptype * 2) + classCtx) * 6), 5),
                1 => Read(Av1Cdf.EobPt32 + (((ptype * 2) + classCtx) * 7), 6),
                2 => Read(Av1Cdf.EobPt64 + (((ptype * 2) + classCtx) * 8), 7),
                3 => Read(Av1Cdf.EobPt128 + (((ptype * 2) + classCtx) * 9), 8),
                4 => Read(Av1Cdf.EobPt256 + (((ptype * 2) + classCtx) * 10), 9),
                5 => Read(Av1Cdf.EobPt512 + (ptype * 11), 10),
                _ => Read(Av1Cdf.EobPt1024 + (ptype * 12), 11),
            };
            eob = eobPt < 2 ? eobPt : (1 << (eobPt - 2)) + 1;
            int eobShift = eobPt - 3;
            if (eobShift >= 0)
            {
                if (Read(Av1Cdf.EobExtra + (((((txSzCtx * 2) + ptype) * 9) + eobPt - 3) * 3), 2) != 0)
                {
                    eob += 1 << eobShift;
                }

                for (int i = 1; i < eobPt - 2; i++)
                {
                    if (_symbols.ReadLiteral(1) != 0)
                    {
                        eob += 1 << (eobPt - 3 - i);
                    }
                }
            }

            if (eob > scan.Length)
            {
                throw new VideoDataException("AV1 transform block has too many coefficients.");
            }

            ReadLevels(scan, eob, txSz, txSzCtx, ptype, txClass);

            int[] quant = _quant;
            for (int c = 0; c < eob; c++)
            {
                int pos = scan[c];
                int level = quant[pos];
                bool negative = false;
                if (level != 0)
                {
                    negative = c == 0
                        ? Read(Av1Cdf.DcSign + (((ptype * 3) + DcSignContext(plane, x4, y4, w4, h4)) * 3), 2) != 0
                        : _symbols.ReadLiteral(1) != 0;
                }

                if (level > 14)
                {
                    int length = 0;
                    do
                    {
                        length++;
                        if (length > 21)
                        {
                            throw new VideoDataException("Invalid AV1 coefficient.");
                        }
                    }
                    while (_symbols.ReadLiteral(1) == 0);

                    int x = 1;
                    for (int i = length - 2; i >= 0; i--)
                    {
                        x = (x << 1) | _symbols.ReadLiteral(1);
                    }

                    level = x + 14;
                }

                if (pos == 0 && level > 0)
                {
                    dcCategory = negative ? 1 : 2;
                }

                level &= 0xFFFFF;
                culLevel += level;
                if (culLevel > 63)
                {
                    culLevel = 63;
                }

                quant[pos] = negative ? -level : level;
            }
        }

        _aboveLevel[plane].AsSpan(x4, w4).Fill((byte)culLevel);
        _aboveDc[plane].AsSpan(x4, w4).Fill((byte)dcCategory);
        _leftLevel[plane].AsSpan(y4, h4).Fill((byte)culLevel);
        _leftDc[plane].AsSpan(y4, h4).Fill((byte)dcCategory);
        if (eob > 0)
        {
            Dequantize(plane, txSz, ScanOrder(txSz), eob);
        }

        return eob;
    }

    // The base levels and their ranges, from the last coefficient to the first.
    private void ReadLevels(ReadOnlySpan<ushort> scan, int eob, int txSz, int txSzCtx, int ptype, int txClass)
    {
        int adjTxSz = T.AdjustedTxSize[txSz];
        int bwl = T.TxWidthLog2[adjTxSz];
        int width = 1 << bwl;
        int height = T.TxHeight[adjTxSz];
        int[] quant = _quant;

        // The levels again, in rows with four zeros after them and four rows of zeros below, so that a neighbour needs no test.
        int stride = width + 4;
        byte[] levels = _levels;
        ReadOnlySpan<byte> offsets = T.CoeffBaseCtxOffset.Slice(txSz * 25, 25);
        int baseEobCdf = Av1Cdf.CoeffBaseEob + (((txSzCtx * 2) + ptype) * 4 * 4);
        int baseCdf = Av1Cdf.CoeffBase + (((txSzCtx * 2) + ptype) * 42 * 5);
        int brCdf = Av1Cdf.CoeffBr + (((Math.Min(txSzCtx, Tx32x32) * 2) + ptype) * 21 * 5);
        for (int c = eob - 1; c >= 0; c--)
        {
            int pos = scan[c];
            int row = pos >> bwl;
            int col = pos - (row << bwl);
            int level;
            if (c == eob - 1)
            {
                int ctx = c == 0 ? 0 : c <= (height << bwl) / 8 ? 1 : c <= (height << bwl) / 4 ? 2 : 3;
                level = Read(baseEobCdf + (ctx * 4), 3) + 1;
            }
            else
            {
                // Sig_Ref_Diff_Offset: two neighbours right and below for every class, three that depend on it.
                int at = (row * stride) + col;
                int mag = Math.Min((int)levels[at + 1], 3) + Math.Min((int)levels[at + stride], 3);
                if (txClass == 0)
                {
                    mag += Math.Min((int)levels[at + stride + 1], 3) + Math.Min((int)levels[at + 2], 3)
                        + Math.Min((int)levels[at + (2 * stride)], 3);
                }
                else if (txClass == 2)
                {
                    mag += Math.Min((int)levels[at + (2 * stride)], 3) + Math.Min((int)levels[at + (3 * stride)], 3)
                        + Math.Min((int)levels[at + (4 * stride)], 3);
                }
                else
                {
                    mag += Math.Min((int)levels[at + 2], 3) + Math.Min((int)levels[at + 3], 3)
                        + Math.Min((int)levels[at + 4], 3);
                }

                int ctx = Math.Min((mag + 1) >> 1, 4);
                if (txClass == 0)
                {
                    ctx = pos == 0 ? 0 : ctx + offsets[(Math.Min(row, 4) * 5) + Math.Min(col, 4)];
                }
                else
                {
                    int idx = txClass == 2 ? row : col;
                    ctx += 26 + (5 * Math.Min(idx, 2));
                }

                level = Read(baseCdf + (ctx * 5), 4);
            }

            if (level > 2)
            {
                int at = (row * stride) + col;
                int mag = Math.Min((int)levels[at + 1], 15) + Math.Min((int)levels[at + stride], 15)
                    + (txClass == 0 ? Math.Min((int)levels[at + stride + 1], 15)
                        : txClass == 1 ? Math.Min((int)levels[at + 2], 15)
                        : Math.Min((int)levels[at + (2 * stride)], 15));
                int ctx = Math.Min((mag + 1) >> 1, 6);
                if (pos != 0)
                {
                    bool near = txClass == 0 ? row < 2 && col < 2 : txClass == 1 ? col == 0 : row == 0;
                    ctx += near ? 7 : 14;
                }

                int offset = brCdf + (ctx * 5);
                for (int idx = 0; idx < 4; idx++)
                {
                    int br = Read(offset, 4);
                    level += br;
                    if (br < 3)
                    {
                        break;
                    }
                }
            }

            quant[pos] = level;
            levels[(row * stride) + col] = (byte)level;
        }

        for (int c = 0; c < eob; c++)
        {
            int pos = scan[c];
            int row = pos >> bwl;
            levels[(row * stride) + pos - (row << bwl)] = 0;
        }
    }

    // Step 1 of section 7.12.3, for the coefficients that were read; it also clears them.
    private void Dequantize(int plane, int txSz, ReadOnlySpan<ushort> scan, int eob)
    {
        FrameHeader h = _header;
        int dqDenom = txSz is Tx32x32 or Tx16x32 or Tx32x16 or Tx16x64 or Tx64x16 ? 2 : txSz is Tx64x64 or Tx32x64 or Tx64x32 ? 4 : 1;
        int log2Tw = Math.Min((int)T.TxWidthLog2[txSz], 5);
        int qindex = h.GetQIndex(false, _segmentId, _currentQIndex);
        int depth = (_bitDepth - 8) >> 1;
        int dcDelta = plane == 0 ? h.DeltaQYDc : plane == 1 ? h.DeltaQUDc : h.DeltaQVDc;
        int acDelta = plane == 0 ? 0 : plane == 1 ? h.DeltaQUAc : h.DeltaQVAc;
        int dcQ = T.DcQlookup[(depth * 256) + Math.Clamp(qindex + dcDelta, 0, 255)];
        int acQ = T.AcQlookup[(depth * 256) + Math.Clamp(qindex + acDelta, 0, 255)];
        int matrix = -1;
        if (h.UsingQmatrix && _planeTxType < IdTx)
        {
            int level = h.SegQmLevel[(plane * 8) + _segmentId];
            if (level < 15)
            {
                matrix = (((level * 2) + (plane > 0 ? 1 : 0)) * 3344) + T.QmOffset[txSz];
            }
        }

        long limit = 1L << (7 + _bitDepth);
        int[] quant = _quant;
        int[] chunk = _segment.ReserveSpace(_chunks);
        int header = _segment.Used;
        int at = header + 1;
        int last = 0;
        for (int c = 0; c < eob; c++)
        {
            int pos = scan[c];
            int value = quant[pos];
            if (value == 0)
            {
                continue;
            }

            quant[pos] = 0;
            last = Math.Max(last, pos);
            int q = pos == 0 ? dcQ : acQ;
            if (matrix >= 0)
            {
                q = ((q * T.QuantizerMatrix[matrix + pos]) + 16) >> 5;
            }

            long dq = (long)value * q;
            long magnitude = (Math.Abs(dq) & 0xFFFFFF) / dqDenom;
            long dq2 = Math.Clamp(dq < 0 ? -magnitude : magnitude, -limit, limit - 1);

            // The place in the 64 wide block in the low 12 bits, the value, of at most 20, above it.
            chunk[at++] = ((int)dq2 << 12) | (((pos >> log2Tw) << 6) + (pos & ((1 << log2Tw) - 1)));
        }

        chunk[header] = (at - header - 1) | (_planeTxType << 11) | (((last >> log2Tw) + 1) << 15) | (last == 0 ? 1 << 22 : 0);
        _segment.Used = at;
    }

    // The next transform block's coefficients, as parsing left them.
    private void Reconstruct(int plane, int x, int y, int txSz)
    {
        int[] chunk = _reader.ReserveSpace();
        int header = chunk[_reader.Position++];
        if (header < 0)
        {
            return;
        }

        for (int i = 0; i < (header & 0x7FF); i++)
        {
            int coefficient = chunk[_reader.Position++];
            _dequant[coefficient & 0xFFF] = coefficient >> 12;
        }

        _planeTxType = (header >> 11) & 15;
        _dequantRows = (header >> 15) & 127;
        _dcOnly = (header >> 22) != 0;
        int log2W = T.TxWidthLog2[txSz];
        int log2H = T.TxHeightLog2[txSz];
        int w = 1 << log2W;
        int h = 1 << log2H;
        if (_vectorBits != 0 && !_lossless)
        {
            if (Wide)
            {
                AddVector<ushort>(plane, x, y, log2W, log2H, T.TransformRowShift[txSz]);
            }
            else
            {
                AddVector<byte>(plane, x, y, log2W, log2H, T.TransformRowShift[txSz]);
            }
        }
        else
        {
            InverseTransform.Transform(_dequant, _residual, _transformScratch, log2W, log2H, T.TransformRowShift[txSz], _planeTxType, _lossless, _bitDepth);
            bool flipUd = _planeTxType is FlipAdstDct or FlipAdstAdst or VFlipAdst or FlipAdstFlipAdst;
            bool flipLr = _planeTxType is DctFlipAdst or AdstFlipAdst or HFlipAdst or FlipAdstFlipAdst;
            AddResidual(plane, x, y, w, h, flipLr, flipUd);
        }

        for (int i = 0; i < Math.Min(h, 32); i++)
        {
            _dequant.AsSpan(i * 64, Math.Min(w, 32)).Clear();
        }
    }

    private void AddVector<TPixel>(int plane, int x, int y, int log2W, int log2H, int rowShift)
        where TPixel : unmanaged
    {
        Span<TPixel> frame = Samples<TPixel>(_job.Current!, plane, out int stride);
        InverseTransform.AddVector(
            _dequant, _dequantRows, _dcOnly, _transformWork, log2W, log2H, rowShift, _planeTxType,
            frame[((y * stride) + x)..], stride, _bitDepth, _vectorBits);
    }
}
