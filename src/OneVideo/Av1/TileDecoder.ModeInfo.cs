using static RecursiveAI.OneVideo.Av1.Av1Constants;
using T = RecursiveAI.OneVideo.Av1.Av1Tables;

namespace RecursiveAI.OneVideo.Av1;

// mode_info() and the transform size and palette syntax (section 5.11), with their CDF selection (section 8.3.2).
internal sealed partial class TileDecoder
{
    private void ModeInfo()
    {
        if (_header.FrameIsIntra)
        {
            IntraFrameModeInfo();
        }
        else
        {
            InterFrameModeInfo();
        }
    }

    private void IntraFrameModeInfo()
    {
        FrameHeader h = _header;
        if (h.SegIdPreSkip)
        {
            IntraSegmentId();
        }

        ReadSkip();
        if (!h.SegIdPreSkip)
        {
            IntraSegmentId();
        }

        ReadCdef();
        ReadDeltaQIndex();
        ReadDeltaLf();
        _readDeltas = false;
        _b.Ref0 = IntraFrame;
        _b.Ref1 = None;
        if (h.AllowIntrabc)
        {
            _b.UseIntrabc = Read(Av1Cdf.Intrabc, 2) != 0;
        }

        if (_b.UseIntrabc)
        {
            _b.IsInter = true;
            _b.InterpFilter0 = Bilinear;
            _b.InterpFilter1 = Bilinear;
            FindMvStack(false);
            AssignMv(false);
        }
        else
        {
            int above = IntraModeContext[_availU ? At(_miRow - 1, _miCol).YMode : DcPred];
            int left = IntraModeContext[_availL ? At(_miRow, _miCol - 1).YMode : DcPred];
            _b.YMode = (byte)Read(Av1Cdf.IntraFrameYMode + (((above * 5) + left) * 14), 13);
            IntraRemainder();
        }
    }

    private static ReadOnlySpan<byte> IntraModeContext => [0, 1, 2, 3, 4, 4, 4, 4, 3, 0, 1, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    // What follows the luma mode in an intra block, in intra and inter frames alike.
    private void IntraRemainder()
    {
        int miSize = _miSize;
        _angleDeltaY = 0;
        if (miSize >= Block8x8 && _b.YMode >= VPred && _b.YMode <= D67Pred)
        {
            _angleDeltaY = Read(Av1Cdf.AngleDelta + ((_b.YMode - VPred) * 8), 7) - 3;
        }

        if (_hasChroma)
        {
            bool cflAllowed = _lossless
                ? T.SubsampledSize[(miSize * 4) + (_ssx * 2) + _ssy] == Block4x4
                : Math.Max(BlockWidth(miSize), BlockHeight(miSize)) <= 32;
            _b.UvMode = (byte)(cflAllowed
                ? Read(Av1Cdf.UvModeCflAllowed + (_b.YMode * 15), 14)
                : Read(Av1Cdf.UvModeCflNotAllowed + (_b.YMode * 14), 13));
            if (_b.UvMode == UvCflPred)
            {
                ReadCflAlphas();
            }

            _angleDeltaUv = 0;
            if (miSize >= Block8x8 && _b.UvMode >= VPred && _b.UvMode <= D67Pred)
            {
                _angleDeltaUv = Read(Av1Cdf.AngleDelta + ((_b.UvMode - VPred) * 8), 7) - 3;
            }
        }

        if (miSize >= Block8x8 && BlockWidth(miSize) <= 64 && BlockHeight(miSize) <= 64 && _header.AllowScreenContentTools)
        {
            PaletteModeInfo();
        }

        if (_seq.EnableFilterIntra && _b.YMode == DcPred && _b.PaletteSizeY == 0 && Math.Max(BlockWidth(miSize), BlockHeight(miSize)) <= 32)
        {
            _useFilterIntra = Read(Av1Cdf.FilterIntra + (miSize * 3), 2) != 0;
            if (_useFilterIntra)
            {
                _filterIntraMode = Read(Av1Cdf.FilterIntraMode, 5);
            }
        }
    }

    private static int BlockWidth(int size) => 4 * T.Num4x4Wide[size];

    private static int BlockHeight(int size) => 4 * T.Num4x4High[size];

    private void ReadCflAlphas()
    {
        int signs = Read(Av1Cdf.CflSign, 8);
        int signU = (signs + 1) / 3;
        int signV = (signs + 1) % 3;
        _cflAlphaU = 0;
        _cflAlphaV = 0;
        if (signU != 0)
        {
            _cflAlphaU = 1 + Read(Av1Cdf.CflAlpha + ((((signU - 1) * 3) + signV) * 17), 16);
            if (signU == 1)
            {
                _cflAlphaU = -_cflAlphaU;
            }
        }

        if (signV != 0)
        {
            _cflAlphaV = 1 + Read(Av1Cdf.CflAlpha + ((((signV - 1) * 3) + signU) * 17), 16);
            if (signV == 1)
            {
                _cflAlphaV = -_cflAlphaV;
            }
        }
    }

    private void IntraSegmentId()
    {
        _segmentId = 0;
        if (_header.SegmentationEnabled)
        {
            ReadSegmentId();
        }

        _lossless = _header.LosslessArray[_segmentId];
    }

    private void ReadSegmentId()
    {
        byte[] ids = _frame.SegmentIds;
        int position = (_miRow * _frame.Stride) + _miCol;
        int prevUL = _availU && _availL ? ids[position - _frame.Stride - 1] : -1;
        int prevU = _availU ? ids[position - _frame.Stride] : -1;
        int prevL = _availL ? ids[position - 1] : -1;
        int pred;
        if (prevU == -1)
        {
            pred = prevL == -1 ? 0 : prevL;
        }
        else if (prevL == -1)
        {
            pred = prevU;
        }
        else
        {
            pred = prevUL == prevU ? prevU : prevL;
        }

        if (_b.Skip)
        {
            _segmentId = pred;
            return;
        }

        int ctx = 0;
        if (prevUL >= 0)
        {
            if (prevUL == prevU && prevUL == prevL)
            {
                ctx = 2;
            }
            else if (prevUL == prevU || prevUL == prevL || prevU == prevL)
            {
                ctx = 1;
            }
        }

        int coded = Read(Av1Cdf.SegmentId + (ctx * 9), 8);
        _segmentId = Math.Clamp(NegDeinterleave(coded, pred, _header.LastActiveSegId + 1), 0, 7);
    }

    private static int NegDeinterleave(int diff, int reference, int max)
    {
        if (reference == 0)
        {
            return diff;
        }

        if (reference >= max - 1)
        {
            return max - diff - 1;
        }

        int near = 2 * reference < max ? reference : max - reference - 1;
        if (diff <= 2 * near)
        {
            return (diff & 1) != 0 ? reference + ((diff + 1) >> 1) : reference - (diff >> 1);
        }

        return 2 * reference < max ? diff : max - (diff + 1);
    }

    private void ReadSkip()
    {
        if (_header.SegIdPreSkip && _header.SegFeatureActive(_segmentId, 6))
        {
            _b.Skip = true;
            return;
        }

        int ctx = 0;
        if (_availU && At(_miRow - 1, _miCol).Skip)
        {
            ctx++;
        }

        if (_availL && At(_miRow, _miCol - 1).Skip)
        {
            ctx++;
        }

        _b.Skip = Read(Av1Cdf.Skip + (ctx * 3), 2) != 0;
    }

    private void ReadCdef()
    {
        if (_b.Skip || _header.CodedLossless || !_seq.EnableCdef || _header.AllowIntrabc)
        {
            return;
        }

        int r = _miRow >> 4;
        int c = _miCol >> 4;
        int stride = _frame.CdefStride;
        sbyte[] cdef = _frame.CdefIdx;
        if (cdef[(r * stride) + c] == -1)
        {
            sbyte value = (sbyte)_symbols.ReadLiteral(_header.CdefBits);
            for (int i = r; i <= (_miRow + _bh4 - 1) >> 4; i++)
            {
                for (int j = c; j <= (_miCol + _bw4 - 1) >> 4; j++)
                {
                    cdef[(i * stride) + j] = value;
                }
            }
        }
    }

    private void ReadDeltaQIndex()
    {
        int sbSize = _seq.Use128x128Superblock ? Block128x128 : Block64x64;
        if ((_miSize == sbSize && _b.Skip) || !_readDeltas)
        {
            return;
        }

        int abs = Read(Av1Cdf.DeltaQ, 4);
        if (abs == 3)
        {
            int bits = _symbols.ReadLiteral(3) + 1;
            abs = _symbols.ReadLiteral(bits) + (1 << bits) + 1;
        }

        if (abs != 0)
        {
            int reduced = _symbols.ReadLiteral(1) != 0 ? -abs : abs;
            _currentQIndex = Math.Clamp(_currentQIndex + (reduced << _header.DeltaQRes), 1, 255);
        }
    }

    private void ReadDeltaLf()
    {
        FrameHeader h = _header;
        int sbSize = _seq.Use128x128Superblock ? Block128x128 : Block64x64;
        if ((_miSize == sbSize && _b.Skip) || !_readDeltas || !h.DeltaLfPresent)
        {
            return;
        }

        int count = 1;
        if (h.DeltaLfMulti)
        {
            count = _numPlanes > 1 ? FrameLfCount : FrameLfCount - 2;
        }

        for (int i = 0; i < count; i++)
        {
            int abs = Read(h.DeltaLfMulti ? Av1Cdf.DeltaLfMulti + (i * 5) : Av1Cdf.DeltaLf, 4);
            if (abs == 3)
            {
                int n = _symbols.ReadLiteral(3) + 1;
                abs = _symbols.ReadLiteral(n) + (1 << n) + 1;
            }

            if (abs != 0)
            {
                int reduced = _symbols.ReadLiteral(1) != 0 ? -abs : abs;
                _deltaLf[i] = Math.Clamp(_deltaLf[i] + (reduced << h.DeltaLfRes), -MaxLoopFilter, MaxLoopFilter);
            }
        }
    }

    private void ReadTxSize(bool allowSelect)
    {
        if (_lossless)
        {
            _txSize = Tx4x4;
            return;
        }

        int maxRectTxSize = T.MaxTxSizeRect[_miSize];
        int maxTxDepth = T.MaxTxDepth[_miSize];
        _txSize = maxRectTxSize;
        if (_miSize > Block4x4 && allowSelect && _header.TxMode == TxModeSelect)
        {
            int maxTxWidth = T.TxWidth[maxRectTxSize];
            int maxTxHeight = T.TxHeight[maxRectTxSize];
            int aboveW = 0;
            if (_availU)
            {
                ref BlockInfo above = ref At(_miRow - 1, _miCol);
                aboveW = above.IsInter ? BlockWidth(above.MiSize) : AboveTxWidth(_miRow, _miCol);
            }

            int leftH = 0;
            if (_availL)
            {
                ref BlockInfo left = ref At(_miRow, _miCol - 1);
                leftH = left.IsInter ? BlockHeight(left.MiSize) : LeftTxHeight(_miRow, _miCol);
            }

            int ctx = (aboveW >= maxTxWidth ? 1 : 0) + (leftH >= maxTxHeight ? 1 : 0);
            int depth = maxTxDepth switch
            {
                4 => Read(Av1Cdf.Tx64x64 + (ctx * 4), 3),
                3 => Read(Av1Cdf.Tx32x32 + (ctx * 4), 3),
                2 => Read(Av1Cdf.Tx16x16 + (ctx * 4), 3),
                _ => Read(Av1Cdf.Tx8x8 + (ctx * 3), 2),
            };
            for (int i = 0; i < depth; i++)
            {
                _txSize = T.SplitTxSize[_txSize];
            }
        }
    }

    private void ReadBlockTxSize()
    {
        if (_header.TxMode == TxModeSelect && _miSize > Block4x4 && _b.IsInter && !_b.Skip && !_lossless)
        {
            int maxTxSz = T.MaxTxSizeRect[_miSize];
            int txW4 = T.TxWidth[maxTxSz] / 4;
            int txH4 = T.TxHeight[maxTxSz] / 4;
            for (int row = _miRow; row < _miRow + _bh4; row += txH4)
            {
                for (int col = _miCol; col < _miCol + _bw4; col += txW4)
                {
                    ReadVarTxSize(row, col, maxTxSz, 0);
                }
            }
        }
        else
        {
            ReadTxSize(!_b.Skip || !_b.IsInter);
            for (int row = _miRow; row < _miRow + _bh4; row++)
            {
                _frame.InterTxSizes.AsSpan((row * _frame.Stride) + _miCol, _bw4).Fill((byte)_txSize);
            }
        }
    }

    private int AboveTxWidth(int row, int col)
    {
        if (row == _miRow)
        {
            if (!_availU)
            {
                return 64;
            }

            ref BlockInfo above = ref At(row - 1, col);
            if (above.Skip && above.IsInter)
            {
                return BlockWidth(above.MiSize);
            }
        }

        return T.TxWidth[_frame.InterTxSizes[((row - 1) * _frame.Stride) + col]];
    }

    private int LeftTxHeight(int row, int col)
    {
        if (col == _miCol)
        {
            if (!_availL)
            {
                return 64;
            }

            ref BlockInfo left = ref At(row, col - 1);
            if (left.Skip && left.IsInter)
            {
                return BlockHeight(left.MiSize);
            }
        }

        return T.TxHeight[_frame.InterTxSizes[(row * _frame.Stride) + col - 1]];
    }

    private void ReadVarTxSize(int row, int col, int txSz, int depth)
    {
        if (row >= _miRows || col >= _miCols)
        {
            return;
        }

        bool split = false;
        if (txSz != Tx4x4 && depth != 2)
        {
            int above = AboveTxWidth(row, col) < T.TxWidth[txSz] ? 1 : 0;
            int left = LeftTxHeight(row, col) < T.TxHeight[txSz] ? 1 : 0;
            int size = Math.Min(64, Math.Max(BlockWidth(_miSize), BlockHeight(_miSize)));
            int maxTxSz = FindTxSize(size, size);
            int ctx = ((T.TxSizeSqrUp[txSz] != maxTxSz ? 1 : 0) * 3) + ((4 - maxTxSz) * 6) + above + left;
            split = Read(Av1Cdf.TxfmSplit + (ctx * 3), 2) != 0;
        }

        int w4 = T.TxWidth[txSz] / 4;
        int h4 = T.TxHeight[txSz] / 4;
        if (split)
        {
            int subTxSz = T.SplitTxSize[txSz];
            int stepW = T.TxWidth[subTxSz] / 4;
            int stepH = T.TxHeight[subTxSz] / 4;
            for (int i = 0; i < h4; i += stepH)
            {
                for (int j = 0; j < w4; j += stepW)
                {
                    ReadVarTxSize(row + i, col + j, subTxSz, depth + 1);
                }
            }
        }
        else
        {
            for (int i = 0; i < h4; i++)
            {
                _frame.InterTxSizes.AsSpan(((row + i) * _frame.Stride) + col, w4).Fill((byte)txSz);
            }

            _txSize = txSz;
        }
    }

    private static int FindTxSize(int w, int h)
    {
        int txSz = 0;
        while (txSz < 19 && (T.TxWidth[txSz] != w || T.TxHeight[txSz] != h))
        {
            txSz++;
        }

        return txSz;
    }

    private void PaletteModeInfo()
    {
        int bsizeCtx = T.MiWidthLog2[_miSize] + T.MiHeightLog2[_miSize] - 2;
        Span<ushort> cache = stackalloc ushort[16];
        if (_b.YMode == DcPred)
        {
            int ctx = 0;
            if (_availU && At(_miRow - 1, _miCol).PaletteSizeY > 0)
            {
                ctx++;
            }

            if (_availL && At(_miRow, _miCol - 1).PaletteSizeY > 0)
            {
                ctx++;
            }

            if (Read(Av1Cdf.PaletteYMode + (((bsizeCtx * 3) + ctx) * 3), 2) != 0)
            {
                int size = Read(Av1Cdf.PaletteYSize + (bsizeCtx * 8), 7) + 2;
                _b.PaletteSizeY = (byte)size;
                ReadPaletteColors(_b.PaletteY, size, 0, cache, 1);
            }
        }

        if (_hasChroma && _b.UvMode == DcPred)
        {
            int ctx = _b.PaletteSizeY > 0 ? 1 : 0;
            if (Read(Av1Cdf.PaletteUvMode + (ctx * 3), 2) == 0)
            {
                return;
            }

            int size = Read(Av1Cdf.PaletteUvSize + (bsizeCtx * 8), 7) + 2;
            _b.PaletteSizeUv = (byte)size;
            ReadPaletteColors(_b.PaletteU, size, 1, cache, 0);

            int maxVal = 1 << _bitDepth;
            if (_symbols.ReadLiteral(1) != 0)
            {
                int bits = _bitDepth - 4 + _symbols.ReadLiteral(2);
                _paletteV[0] = (ushort)_symbols.ReadLiteral(_bitDepth);
                for (int i = 1; i < size; i++)
                {
                    int delta = _symbols.ReadLiteral(bits);
                    if (delta != 0 && _symbols.ReadLiteral(1) != 0)
                    {
                        delta = -delta;
                    }

                    int value = _paletteV[i - 1] + delta;
                    if (value < 0)
                    {
                        value += maxVal;
                    }

                    if (value >= maxVal)
                    {
                        value -= maxVal;
                    }

                    _paletteV[i] = (ushort)Math.Clamp(value, 0, maxVal - 1);
                }
            }
            else
            {
                for (int i = 0; i < size; i++)
                {
                    _paletteV[i] = (ushort)_symbols.ReadLiteral(_bitDepth);
                }
            }
        }
    }

    // The colours of the Y or U palette: some taken from the neighbours' cache, the rest coded as increasing values.
    private void ReadPaletteColors(Span<ushort> colors, int size, int plane, Span<ushort> cache, int minimumStep)
    {
        int cacheN = PaletteCache(plane, cache);
        int idx = 0;
        for (int i = 0; i < cacheN && idx < size; i++)
        {
            if (_symbols.ReadLiteral(1) != 0)
            {
                colors[idx++] = cache[i];
            }
        }

        if (idx < size)
        {
            colors[idx++] = (ushort)_symbols.ReadLiteral(_bitDepth);
        }

        int max = (1 << _bitDepth) - 1;
        if (idx < size)
        {
            int bits = _bitDepth - 3 + _symbols.ReadLiteral(2);
            while (idx < size)
            {
                int delta = _symbols.ReadLiteral(bits) + minimumStep;
                colors[idx] = (ushort)Math.Min(colors[idx - 1] + delta, max);
                int range = max + 1 - colors[idx] - minimumStep;
                bits = Math.Min(bits, CeilLog2(range));
                idx++;
            }
        }

        colors[..size].Sort();
    }

    private static int CeilLog2(int x) => x < 2 ? 0 : 32 - int.LeadingZeroCount(x - 1);

    // get_palette_cache(): the sorted union of the above and left palettes.
    private int PaletteCache(int plane, Span<ushort> cache)
    {
        int count = 0;
        if ((_miRow * 4) % 64 != 0)
        {
            ref BlockInfo above = ref At(_miRow - 1, _miCol);
            int n = plane == 0 ? above.PaletteSizeY : above.PaletteSizeUv;
            for (int i = 0; i < n; i++)
            {
                cache[count++] = plane == 0 ? above.PaletteY[i] : above.PaletteU[i];
            }
        }

        if (_availL)
        {
            ref BlockInfo left = ref At(_miRow, _miCol - 1);
            int n = plane == 0 ? left.PaletteSizeY : left.PaletteSizeUv;
            for (int i = 0; i < n; i++)
            {
                cache[count++] = plane == 0 ? left.PaletteY[i] : left.PaletteU[i];
            }
        }

        cache[..count].Sort();
        int unique = 0;
        for (int i = 0; i < count; i++)
        {
            if (unique == 0 || cache[i] != cache[unique - 1])
            {
                cache[unique++] = cache[i];
            }
        }

        return unique;
    }

    private void PaletteTokens()
    {
        int blockWidth = BlockWidth(_miSize);
        int blockHeight = BlockHeight(_miSize);
        int onscreenHeight = Math.Min(blockHeight, (_miRows - _miRow) * 4);
        int onscreenWidth = Math.Min(blockWidth, (_miCols - _miCol) * 4);
        if (_b.PaletteSizeY != 0)
        {
            ColorMap(_colorMapY, blockWidth, blockHeight, onscreenWidth, onscreenHeight, _b.PaletteSizeY, Av1Cdf.PaletteSize2YColor);
        }

        if (_b.PaletteSizeUv != 0)
        {
            blockHeight >>= _ssy;
            blockWidth >>= _ssx;
            onscreenHeight >>= _ssy;
            onscreenWidth >>= _ssx;
            if (blockWidth < 4)
            {
                blockWidth += 2;
                onscreenWidth += 2;
            }

            if (blockHeight < 4)
            {
                blockHeight += 2;
                onscreenHeight += 2;
            }

            ColorMap(_colorMapUv, blockWidth, blockHeight, onscreenWidth, onscreenHeight, _b.PaletteSizeUv, Av1Cdf.PaletteSize2UvColor);
        }
    }

    // The colour map is stored 64 wide.
    private void ColorMap(byte[] map, int blockWidth, int blockHeight, int onscreenWidth, int onscreenHeight, int n, int firstCdf)
    {
        map[0] = (byte)ReadNsBool(n);

        // The CDF sets of sizes 2 to 8 are laid out in turn, luma and chroma alternating, five contexts each.
        int offset = firstCdf;
        for (int size = 2; size < n; size++)
        {
            offset += 2 * 5 * (size + 1);
        }

        if (firstCdf == Av1Cdf.PaletteSize2UvColor)
        {
            // The luma set between consecutive chroma sets belongs to the next size, one symbol longer.
            offset += 5 * (n - 2);
        }

        Span<int> scores = stackalloc int[8];
        Span<byte> order = stackalloc byte[8];
        for (int i = 1; i < onscreenHeight + onscreenWidth - 1; i++)
        {
            for (int j = Math.Min(i, onscreenWidth - 1); j >= Math.Max(0, i - onscreenHeight + 1); j--)
            {
                int r = i - j;
                int c = j;
                for (int k = 0; k < 8; k++)
                {
                    scores[k] = 0;
                    order[k] = (byte)k;
                }

                if (c > 0)
                {
                    scores[map[(r * 64) + c - 1]] += 2;
                }

                if (r > 0 && c > 0)
                {
                    scores[map[((r - 1) * 64) + c - 1]] += 1;
                }

                if (r > 0)
                {
                    scores[map[((r - 1) * 64) + c]] += 2;
                }

                int hash = 0;
                for (int a = 0; a < 3; a++)
                {
                    int maxScore = scores[a];
                    int maxIdx = a;
                    for (int b = a + 1; b < n; b++)
                    {
                        if (scores[b] > maxScore)
                        {
                            maxScore = scores[b];
                            maxIdx = b;
                        }
                    }

                    if (maxIdx != a)
                    {
                        byte maxColor = order[maxIdx];
                        for (int k = maxIdx; k > a; k--)
                        {
                            scores[k] = scores[k - 1];
                            order[k] = order[k - 1];
                        }

                        scores[a] = maxScore;
                        order[a] = maxColor;
                    }

                    hash += scores[a] * (a == 0 ? 1 : 2);
                }

                int ctx = Math.Max((int)T.PaletteColorContext[hash], 0);
                map[(r * 64) + c] = order[Read(offset + (ctx * (n + 1)), n)];
            }
        }

        for (int i = 0; i < onscreenHeight; i++)
        {
            map.AsSpan((i * 64) + onscreenWidth, blockWidth - onscreenWidth).Fill(map[(i * 64) + onscreenWidth - 1]);
        }

        for (int i = onscreenHeight; i < blockHeight; i++)
        {
            map.AsSpan((onscreenHeight - 1) * 64, blockWidth).CopyTo(map.AsSpan(i * 64));
        }
    }
}
