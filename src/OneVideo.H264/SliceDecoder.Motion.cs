using System.Runtime.CompilerServices;
using System.Numerics;

namespace RecursiveAI.OneVideo.H264;

/// <summary>Motion vector and reference index prediction (clause 8.4.1) and motion compensation.</summary>
internal sealed unsafe partial class SliceDecoder
{
    // The neighbourhood of the current macroblock in 4x4 blocks: columns -1 to 4 of rows -1 to 3, eight to a row.
    private const int CacheStride = 8;
    private const int CacheSize = 5 * CacheStride;
    private const int NotAvailable = -2;

    private readonly Mv[] _motionCache = new Mv[2 * CacheSize];
    private readonly sbyte[] _referenceCache = new sbyte[2 * CacheSize];

    private static int CacheIndex(int x, int y) => ((y + 1) * CacheStride) + x + 1;

    /// <summary>Whether RefPicList1[0] has the motion of a macroblock row, which direct prediction may read.</summary>
    private bool ColocatedReady(int row)
    {
        if (_referencesComplete || _header.Type != SliceType.B)
        {
            return true;
        }

        return Ready(_lists[1][0].Picture, (row * 16) + 12);
    }

    private bool Ready(DecodedPicture picture, int lines)
    {
        if (picture.Progress >= lines)
        {
            return true;
        }

        WaitOn = picture;
        WaitFor = lines;
        return false;
    }

    /// <summary>Whether every line the macroblock predicts from has been published.</summary>
    private bool MotionReady()
    {
        for (int list = 0; list < 2; list++)
        {
            for (int y = 0; y < 4; y++)
            {
                int at = (list * CacheSize) + CacheIndex(0, y);

                // A block of 4x4 reads at most three lines below its own, chroma included.
                int bottom = (_mbY * 16) + (y * 4) + 4 + 3;
                for (int x = 0; x < 4; x++, at++)
                {
                    int reference = _referenceCache[at];
                    if (reference < 0)
                    {
                        continue;
                    }

                    DecodedPicture picture = _lists[list][reference].Picture;
                    int lines = bottom + (_motionCache[at].Y >> 2);

                    // Below the picture lies the border, which is written last.
                    if (!Ready(picture, lines > picture.Height ? int.MaxValue : Math.Max(lines, 1)))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private void PrepareSliceMotion()
    {
        _referenceCache.AsSpan().Fill(NotAvailable);
        _motionCache.AsSpan().Clear();
    }

    private void LoadMotionNeighbors(int list)
    {
        Span<sbyte> references = _referenceCache.AsSpan(list * CacheSize, CacheSize);
        Span<Mv> motion = _motionCache.AsSpan(list * CacheSize, CacheSize);
        references.Fill(NotAvailable);
        motion.Clear();
        sbyte[] indices = _picture.RefIndex[list];
        Mv[] vectors = _picture.Motion[list];

        // Vectors of blocks that do not use the list are stored as zero, as the cache wants them.
        if (_mbD >= 0)
        {
            Load(references, motion, indices, vectors, CacheIndex(-1, -1), _mbD, (_rowD * 4) + 3);
        }

        if (_mbC >= 0)
        {
            Load(references, motion, indices, vectors, CacheIndex(4, -1), _mbC, 12);
        }

        if (_mbB >= 0)
        {
            vectors.AsSpan((_mbB * 16) + 12, 4).CopyTo(motion[CacheIndex(0, -1)..]);
            references[CacheIndex(0, -1)] = references[CacheIndex(1, -1)] = indices[(_mbB * 4) + 2];
            references[CacheIndex(2, -1)] = references[CacheIndex(3, -1)] = indices[(_mbB * 4) + 3];
            if (_mbaff && IsField(_mbB) != _field)
            {
                for (int x = 0; x < 4; x++)
                {
                    Convert(ref references[CacheIndex(x, -1)], ref motion[CacheIndex(x, -1)]);
                }
            }
        }

        for (int y = 0; y < 4; y++)
        {
            if (_leftMb[y] >= 0)
            {
                Load(references, motion, indices, vectors, CacheIndex(-1, y), _leftMb[y], (_leftRow[y] * 4) + 3);
            }
        }
    }

    private void Load(Span<sbyte> references, Span<Mv> motion, sbyte[] indices, Mv[] vectors, int cell, int macroblock, int block)
    {
        references[cell] = indices[(macroblock * 4) + ((block >> 3) * 2) + ((block & 3) >> 1)];
        motion[cell] = vectors[(macroblock * 16) + block];
        if (_mbaff && IsField(macroblock) != _field)
        {
            Convert(ref references[cell], ref motion[cell]);
        }
    }

    // A neighbour coded the other way counts in the units of the current macroblock (clause 8.4.1.3.1).
    private void Convert(ref sbyte reference, ref Mv mv)
    {
        if (_field)
        {
            mv.Y = (short)(mv.Y / 2);
            reference = (sbyte)(reference >= 0 ? reference * 2 : reference);
        }
        else
        {
            mv.Y = (short)(mv.Y * 2);
            reference = (sbyte)(reference >= 0 ? reference >> 1 : reference);
        }
    }

    /// <summary>The four neighbours that predicting a 16x16 partition reads: left, above, above right and above left.</summary>
    private void LoadCornerNeighbors()
    {
        Span<sbyte> references = _referenceCache.AsSpan(0, CacheSize);
        Span<Mv> motion = _motionCache.AsSpan(0, CacheSize);
        sbyte[] indices = _picture.RefIndex[0];
        Mv[] vectors = _picture.Motion[0];
        Neighbor(references, motion, indices, vectors, CacheIndex(-1, 0), _leftMb[0], (_leftRow[0] * 4) + 3);
        Neighbor(references, motion, indices, vectors, CacheIndex(0, -1), _mbB, 12);
        Neighbor(references, motion, indices, vectors, CacheIndex(4, -1), _mbC, 12);
        Neighbor(references, motion, indices, vectors, CacheIndex(-1, -1), _mbD, (_rowD * 4) + 3);

        void Neighbor(Span<sbyte> references, Span<Mv> motion, sbyte[] indices, Mv[] vectors, int cell, int macroblock, int block)
        {
            if (macroblock >= 0)
            {
                Load(references, motion, indices, vectors, cell, macroblock, block);
            }
            else
            {
                references[cell] = NotAvailable;
                motion[cell] = default;
            }
        }
    }

    private void Fill(int list, int x, int y, int width, int height, int reference, Mv mv)
    {
        sbyte[] references = _referenceCache;
        Mv[] motion = _motionCache;
        int at = (list * CacheSize) + CacheIndex(x, y);
        for (int row = 0; row < height; row++, at += CacheStride)
        {
            for (int column = 0; column < width; column++)
            {
                references[at + column] = (sbyte)reference;
                motion[at + column] = mv;
            }
        }
    }

    private static int Median(int a, int b, int c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));

    /// <summary>mvpLX (clause 8.4.1.3).</summary>
    private Mv PredictMotion(int list, int x, int y, int width, int reference, Partitioning partitioning)
    {
        int at = (list * CacheSize) + CacheIndex(x, y);
        int left = at - 1;
        int above = at - CacheStride;
        int diagonal = above + width;
        if (_referenceCache[diagonal] == NotAvailable)
        {
            diagonal = above - 1;
            if (_mixedLeft && x == 0 && y > 0)
            {
                diagonal = LoadDiagonal(list, y);
            }
        }

        int a = _referenceCache[left];
        int b = _referenceCache[above];
        int c = _referenceCache[diagonal];

        if (partitioning == Partitioning.P16x8)
        {
            if (y == 0 ? b == reference : a == reference)
            {
                return _motionCache[y == 0 ? above : left];
            }
        }
        else if (partitioning == Partitioning.P8x16)
        {
            if (x == 0 ? a == reference : c == reference)
            {
                return _motionCache[x == 0 ? left : diagonal];
            }
        }

        if (b == NotAvailable && c == NotAvailable && a != NotAvailable)
        {
            return _motionCache[left];
        }

        Mv mvA = _motionCache[left];
        Mv mvB = _motionCache[above];
        Mv mvC = _motionCache[diagonal];
        if ((a == reference ? 1 : 0) + (b == reference ? 1 : 0) + (c == reference ? 1 : 0) == 1)
        {
            return a == reference ? mvA : b == reference ? mvB : mvC;
        }

        return new Mv((short)Median(mvA.X, mvB.X, mvC.X), (short)Median(mvA.Y, mvB.Y, mvC.Y));
    }

    // Above left of a partition on the left edge, where the left pair is coded the other way, goes into an unused cell.
    private int LoadDiagonal(int list, int y)
    {
        const int Spare = CacheStride - 1;
        int at = (list * CacheSize) + Spare;
        _referenceCache[at] = NotAvailable;
        _motionCache[at] = default;
        if (_diagonalMb[y] >= 0)
        {
            Load(_referenceCache, _motionCache, _picture.RefIndex[list], _picture.Motion[list], at, _diagonalMb[y], (_diagonalRow[y] * 4) + 3);
        }

        return at;
    }

    private void DerivePSkipMotion()
    {
        LoadCornerNeighbors();
        Mv mv = default;
        if (_mbA >= 0 && _mbB >= 0)
        {
            int a = CacheIndex(-1, 0);
            int b = CacheIndex(0, -1);
            if (!(_referenceCache[a] == 0 && _motionCache[a] == default) && !(_referenceCache[b] == 0 && _motionCache[b] == default))
            {
                mv = PredictMotion(0, 0, 0, 4, 0, Partitioning.P16x16);
            }
        }

        _references[0] = 0;
        _partitioning = Partitioning.P16x16;
        _direction[0] = L0;
        _subShape.AsSpan().Clear();
        Fill(0, 0, 0, 4, 4, 0, mv);
        Fill(1, 0, 0, 4, 4, -1, default);
        StoreMotion();
    }

    private void DeriveMotion()
    {
        bool isB = _header.Type == SliceType.B;
        LoadMotionNeighbors(0);
        if (isB)
        {
            LoadMotionNeighbors(1);
        }
        else
        {
            _referenceCache.AsSpan(CacheSize, CacheSize).Fill(-1);
            _motionCache.AsSpan(CacheSize, CacheSize).Clear();
        }

        int parts = PartitionCount;
        if (isB && _state.Info[_address].Direct8x8 != 0)
        {
            FindColocated();
        }

        int spatialReference0 = -1;
        int spatialReference1 = -1;
        Mv spatial0 = default;
        Mv spatial1 = default;
        if (isB && _header.DirectSpatial && (_state.Info[_address].Direct8x8 != 0))
        {
            PredictSpatialDirect(out spatialReference0, out spatial0, out spatialReference1, out spatial1);
        }

        for (int i = 0; i < parts; i++)
        {
            if (_direction[i] == DirectPrediction)
            {
                if (_header.DirectSpatial)
                {
                    ApplySpatialDirect(i, spatialReference0, spatial0, spatialReference1, spatial1);
                }
                else
                {
                    ApplyTemporalDirect(i);
                }

                continue;
            }

            (int x, int y, int w, int h) = PartitionRectangle(i);
            int subParts = SubPartitionCount(i);
            for (int list = 0; list < (isB ? 2 : 1); list++)
            {
                if ((_direction[i] & (1 << list)) == 0)
                {
                    Fill(list, x, y, w, h, -1, default);
                    continue;
                }

                int reference = _references[(list * 4) + i];
                for (int j = 0; j < subParts; j++)
                {
                    (int sx, int sy, int sw, int sh) = SubRectangle(i, j, x, y, w, h);
                    Mv predicted = PredictMotion(list, sx, sy, sw, reference, _partitioning);
                    Mv difference = _differences[(list * 16) + (i * 4) + j];
                    Fill(list, sx, sy, sw, sh, reference, new Mv((short)(predicted.X + difference.X), (short)(predicted.Y + difference.Y)));
                }
            }
        }

        StoreMotion();
    }

    private void StoreMotion()
    {
        for (int list = 0; list < 2; list++)
        {
            Span<Mv> vectors = _picture.Motion[list].AsSpan(_address * 16, 16);
            ReadOnlySpan<Mv> cache = _motionCache.AsSpan((list * CacheSize) + CacheIndex(0, 0), (3 * CacheStride) + 4);
            cache[..4].CopyTo(vectors);
            cache.Slice(CacheStride, 4).CopyTo(vectors[4..]);
            cache.Slice(2 * CacheStride, 4).CopyTo(vectors[8..]);
            cache.Slice(3 * CacheStride, 4).CopyTo(vectors[12..]);

            Span<sbyte> indices = _picture.RefIndex[list].AsSpan(_address * 4, 4);
            Span<int> ids = _picture.RefId[list].AsSpan(_address * 4, 4);
            int previous = -1;
            int id = -1;
            for (int quadrant = 0; quadrant < 4; quadrant++)
            {
                int reference = _referenceCache[(list * CacheSize) + CacheIndex((quadrant & 1) * 2, (quadrant >> 1) * 2)];
                if (reference != previous)
                {
                    previous = reference;
                    id = reference >= 0 ? Reference(list, reference).Id : -1;
                }

                indices[quadrant] = (sbyte)reference;
                ids[quadrant] = id;
            }
        }

        _picture.Intra[_address] = false;
    }

    private void StoreIntraMotion()
    {
        for (int list = 0; list < 2; list++)
        {
            _picture.Motion[list].AsSpan(_address * 16, 16).Clear();
            _picture.RefIndex[list].AsSpan(_address * 4, 4).Fill(-1);
            _picture.RefId[list].AsSpan(_address * 4, 4).Fill(-1);
            if (_isCabac)
            {
                _state.Mvd[list].AsSpan(_address * 32, 32).Clear();
            }
        }

        _picture.Intra[_address] = true;
    }

    private static int MinPositive(int a, int b) => a >= 0 && b >= 0 ? Math.Min(a, b) : Math.Max(a, b);

    private void PredictSpatialDirect(out int reference0, out Mv mv0, out int reference1, out Mv mv1)
    {
        Span<int> references = stackalloc int[2];
        Span<Mv> vectors = stackalloc Mv[2];
        for (int list = 0; list < 2; list++)
        {
            int at = (list * CacheSize) + CacheIndex(0, 0);
            int c = at - CacheStride + 4;
            if (_referenceCache[c] == NotAvailable)
            {
                c = at - CacheStride - 1;
            }

            references[list] = MinPositive(_referenceCache[at - 1], MinPositive(_referenceCache[at - CacheStride], _referenceCache[c]));
            vectors[list] = default;
            if (references[list] >= 0)
            {
                vectors[list] = PredictMotion(list, 0, 0, 4, references[list], Partitioning.P16x16);
            }
            else
            {
                references[list] = -1;
            }
        }

        if (references[0] < 0 && references[1] < 0)
        {
            references[0] = references[1] = 0;
        }

        reference0 = references[0];
        reference1 = references[1];
        mv0 = vectors[0];
        mv1 = vectors[1];
    }

    private static int CornerBlock(int quadrant) => ((quadrant >> 1) * 12) + ((quadrant & 1) * 3);

    private static int QuadrantBlock(int quadrant, int part) => ((quadrant >> 1) * 8) + ((quadrant & 1) * 2) + ((part >> 1) * 4) + (part & 1);

    private void ApplySpatialDirect(int quadrant, int reference0, Mv mv0, int reference1, Mv mv1)
    {
        bool shortTerm = !_lists[1][0].LongTerm;

        // With direct_8x8_inference_flag one corner block speaks for the whole quadrant.
        int size = _sps.Direct8x8Inference ? 2 : 1;
        for (int part = 0; part < 4; part += size * size)
        {
            int block = QuadrantBlock(quadrant, part);
            Colocated(size == 2 ? CornerBlock(quadrant) : block, out Mv col, out int colReference, out _);
            bool still = shortTerm && colReference == 0 && Math.Abs((int)col.X) <= 1 && Math.Abs((int)col.Y) <= 1;
            Fill(0, block & 3, block >> 2, size, size, reference0, still && reference0 == 0 ? default : mv0);
            Fill(1, block & 3, block >> 2, size, size, reference1, still && reference1 == 0 ? default : mv1);
        }
    }

    private void ApplyTemporalDirect(int quadrant)
    {
        int size = _sps.Direct8x8Inference ? 2 : 1;
        for (int part = 0; part < 4; part += size * size)
        {
            int block = QuadrantBlock(quadrant, part);
            Colocated(size == 2 ? CornerBlock(quadrant) : block, out Mv col, out int colReference, out int colId);
            int reference = colReference >= 0 ? MapColocated(colId) : 0;
            ref readonly RefPlanes first = ref Reference(0, reference);
            if (_colScale != VerticalScale.OneToOne)
            {
                col.Y = (short)(_colScale == VerticalScale.FrameToField ? col.Y / 2 : col.Y * 2);
            }

            Mv mv0 = col;
            Mv mv1 = default;
            int td = Math.Clamp(_lists[1][0].Poc - first.Poc, -128, 127);
            if (!first.LongTerm && td != 0)
            {
                int scale = DistanceScale(first.Poc, td);
                mv0 = new Mv((short)(((scale * col.X) + 128) >> 8), (short)(((scale * col.Y) + 128) >> 8));
                mv1 = new Mv((short)(mv0.X - col.X), (short)(mv0.Y - col.Y));
            }

            Fill(0, block & 3, block >> 2, size, size, reference, mv0);
            Fill(1, block & 3, block >> 2, size, size, 0, mv1);
        }
    }

    /// <summary>DistScaleFactor (clause 8.4.1.2.3).</summary>
    private int DistanceScale(int earlierPoc, int td)
    {
        int tb = Math.Clamp(_currentPoc - earlierPoc, -128, 127);
        int tx = (16384 + Math.Abs(td / 2)) / td;
        return Math.Clamp(((tb * tx) + 32) >> 6, -1024, 1023);
    }

    private void CompensateMotion()
    {
        int parts = PartitionCount;
        if (parts == 4 && _sps.Direct8x8Inference && QuadrantsMoveAlike())
        {
            // One block of 16x16 predicts the same samples as its four quadrants, in a quarter of the calls.
            CompensateBlock(0, 0, 4, 4);
            return;
        }

        for (int i = 0; i < parts; i++)
        {
            (int x, int y, int w, int h) = PartitionRectangle(i);
            if (_direction[i] == DirectPrediction)
            {
                if (_sps.Direct8x8Inference)
                {
                    CompensateBlock(x, y, w, h);
                }
                else
                {
                    for (int part = 0; part < 4; part++)
                    {
                        CompensateBlock(x + (part & 1), y + (part >> 1), 1, 1);
                    }
                }

                continue;
            }

            int subParts = SubPartitionCount(i);
            for (int j = 0; j < subParts; j++)
            {
                (int sx, int sy, int sw, int sh) = SubRectangle(i, j, x, y, w, h);
                CompensateBlock(sx, sy, sw, sh);
            }
        }
    }

    /// <summary>Whether the four 8x8 quadrants are all direct and share references and vectors.</summary>
    private bool QuadrantsMoveAlike()
    {
        for (int i = 0; i < 4; i++)
        {
            if (_direction[i] != DirectPrediction)
            {
                return false;
            }
        }

        for (int list = 0; list < 2; list++)
        {
            int first = (list * CacheSize) + CacheIndex(0, 0);
            for (int quadrant = 1; quadrant < 4; quadrant++)
            {
                int at = (list * CacheSize) + CacheIndex((quadrant & 1) * 2, (quadrant >> 1) * 2);
                if (_referenceCache[at] != _referenceCache[first] || (_referenceCache[at] >= 0 && _motionCache[at] != _motionCache[first]))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Predicts a rectangle of 4x4 blocks that share their motion.</summary>
    private void CompensateBlock(int x, int y, int width, int height)
    {
        int at = CacheIndex(x, y);
        int reference0 = _referenceCache[at];
        int reference1 = _referenceCache[CacheSize + at];
        int strideY = _strideY;
        int strideC = _strideC;
        int wide = _wide;
        byte* luma = _dstY + (y * 4 * strideY) + ((x * 4) << wide);
        int chromaOffset = (y * 2 * strideC) + ((x * 2) << wide);
        byte* u = _dstU + chromaOffset;
        byte* v = _dstV + chromaOffset;
        int lumaWidth = width * 4;
        int lumaHeight = height * 4;
        int chromaWidth = width * 2;
        int chromaHeight = height * 2;

        // The second prediction, packed: 16 luma samples a line and 8 of each chroma plane.
        byte* other = stackalloc byte[2 * (256 + 64 + 64)];
        byte* otherU = other + (256 << wide);
        byte* otherV = otherU + (64 << wide);
        int otherY = 16 << wide;
        int otherC = 8 << wide;

        bool both = reference0 >= 0 && reference1 >= 0;
        if (reference0 >= 0)
        {
            Predict(Reference(0, reference0), _motionCache[at], x, y, lumaWidth, lumaHeight, luma, strideY, u, v, strideC);
        }

        if (reference1 >= 0)
        {
            ref readonly RefPlanes picture = ref Reference(1, reference1);
            Mv mv = _motionCache[CacheSize + at];
            if (both)
            {
                Predict(picture, mv, x, y, lumaWidth, lumaHeight, other, otherY, otherU, otherV, otherC);
            }
            else
            {
                Predict(picture, mv, x, y, lumaWidth, lumaHeight, luma, strideY, u, v, strideC);
            }
        }

        bool isExplicit = _header.Type == SliceType.P ? _pps.WeightedPred : _pps.WeightedBipredIdc == 1;
        if (isExplicit)
        {
            SliceHeader h = _header;
            int up = _bitDepth - 8; // offsets are in units of 8-bit samples (equations 8-291 to 8-297)

            // Field macroblocks of MBAFF frames use the weights of the frame each field is part of.
            int shift = _mbaff && _field ? 1 : 0;
            if (both)
            {
                int w0 = (reference0 >> shift) * 3;
                int w1 = (32 + (reference1 >> shift)) * 3;
                WeightBoth(luma, strideY, other, otherY, lumaWidth, lumaHeight, h.LumaLog2Denom, h.Weights[w0], h.Weights[w1], (((h.Offsets[w0] + h.Offsets[w1]) << up) + 1) >> 1);
                if (_monochrome)
                {
                    return;
                }

                WeightBoth(u, strideC, otherU, otherC, chromaWidth, chromaHeight, h.ChromaLog2Denom, h.Weights[w0 + 1], h.Weights[w1 + 1], (((h.Offsets[w0 + 1] + h.Offsets[w1 + 1]) << up) + 1) >> 1);
                WeightBoth(v, strideC, otherV, otherC, chromaWidth, chromaHeight, h.ChromaLog2Denom, h.Weights[w0 + 2], h.Weights[w1 + 2], (((h.Offsets[w0 + 2] + h.Offsets[w1 + 2]) << up) + 1) >> 1);
            }
            else
            {
                int w = (reference0 >= 0 ? reference0 >> shift : 32 + (reference1 >> shift)) * 3;
                Weight(luma, strideY, lumaWidth, lumaHeight, h.LumaLog2Denom, h.Weights[w], h.Offsets[w] << up);
                if (_monochrome)
                {
                    return;
                }

                Weight(u, strideC, chromaWidth, chromaHeight, h.ChromaLog2Denom, h.Weights[w + 1], h.Offsets[w + 1] << up);
                Weight(v, strideC, chromaWidth, chromaHeight, h.ChromaLog2Denom, h.Weights[w + 2], h.Offsets[w + 2] << up);
            }

            return;
        }

        if (!both)
        {
            return;
        }

        if (_pps.WeightedBipredIdc == 2 && _header.Type == SliceType.B)
        {
            // Implicit weights by temporal distance (clause 8.4.3).
            int first = _lists[0][reference0].Poc;
            int td = Math.Clamp(_lists[1][reference1].Poc - first, -128, 127);
            if (td != 0 && !_lists[0][reference0].LongTerm && !_lists[1][reference1].LongTerm)
            {
                int weight1 = DistanceScale(first, td) >> 2;
                if (weight1 is >= -64 and <= 128 && weight1 != 32)
                {
                    WeightBoth(luma, strideY, other, otherY, lumaWidth, lumaHeight, 5, 64 - weight1, weight1, 0);
                    if (_monochrome)
                    {
                        return;
                    }

                    WeightBoth(u, strideC, otherU, otherC, chromaWidth, chromaHeight, 5, 64 - weight1, weight1, 0);
                    WeightBoth(v, strideC, otherV, otherC, chromaWidth, chromaHeight, 5, 64 - weight1, weight1, 0);
                    return;
                }
            }
        }

        Average(luma, strideY, other, otherY, lumaWidth, lumaHeight);
        if (_monochrome)
        {
            return;
        }

        Average(u, strideC, otherU, otherC, chromaWidth, chromaHeight);
        Average(v, strideC, otherV, otherC, chromaWidth, chromaHeight);
    }

    // The three ways two predictions are combined or weighted; strides in bytes.
    private void Average(byte* d, int stride, byte* other, int otherStride, int width, int height)
    {
        if (_wide == 0)
        {
            InterPrediction.Average(d, stride, other, otherStride, width, height);
        }
        else
        {
            InterHigh.Average((ushort*)d, stride >> 1, (ushort*)other, otherStride >> 1, width, height);
        }
    }

    private void Weight(byte* d, int stride, int width, int height, int logDenominator, int weight, int offset)
    {
        if (_wide == 0)
        {
            InterPrediction.Weight(d, stride, width, height, logDenominator, weight, offset);
        }
        else
        {
            InterHigh.Weight((ushort*)d, stride >> 1, width, height, logDenominator, weight, offset, _max);
        }
    }

    private void WeightBoth(byte* d, int stride, byte* other, int otherStride, int width, int height, int logDenominator, int weight0, int weight1, int offset)
    {
        if (_wide == 0)
        {
            InterPrediction.WeightBoth(d, stride, other, otherStride, width, height, logDenominator, weight0, weight1, offset);
        }
        else
        {
            InterHigh.WeightBoth((ushort*)d, stride >> 1, (ushort*)other, otherStride >> 1, width, height, logDenominator, weight0, weight1, offset, _max);
        }
    }

    [SkipLocalsInit]
    private void Predict(in RefPlanes reference, Mv mv, int x, int y, int width, int height, byte* luma, int lumaStride, byte* u, byte* v, int chromaStride)
    {
        // Room for the samples around a block, at 16 bits, when they lie outside the picture.
        byte* edges = stackalloc byte[2 * 21 * 21];
        int wide = _wide;

        int left = (_mbX * 16) + (x * 4) + (mv.X >> 2);
        int top = (_mbY * 16) + (y * 4) + (mv.Y >> 2);
        const int Border = DecodedPicture.Border;
        int stride = reference.StrideY;
        byte* source;
        int referenceWidth = reference.Picture.Width;
        if (left - 2 >= -Border && left + width + 3 <= referenceWidth + Border
            && top - 2 >= -reference.BorderY && top + height + 3 <= reference.Height + reference.BorderY)
        {
            source = reference.Y + (top * stride) + (left << wide);
        }
        else
        {
            Extend(reference.Y, stride, referenceWidth, reference.Height, left - 2, top - 2, width + 5, height + 5, edges);
            source = edges + (((2 * 21) + 2) << wide);
            stride = 21 << wide;
        }

        if (wide == 0)
        {
            InterPrediction.Luma(source, stride, luma, lumaStride, width, height, mv.X & 3, mv.Y & 3);
        }
        else
        {
            InterHigh.Luma((ushort*)source, stride >> 1, (ushort*)luma, lumaStride >> 1, width, height, mv.X & 3, mv.Y & 3, _max);
        }

        if (_monochrome)
        {
            return;
        }

        // In 4:2:0 the chroma vector equals the luma vector, in eighths of a chroma sample. From one field to the other it
        // moves a quarter of a sample to make up for where their chroma lines lie (Table 8-10).
        int chromaY = mv.Y + (_field && reference.Field != 0 ? 2 * (_parity - (reference.Field - 1)) : 0);
        int chromaLeft = (_mbX * 8) + (x * 2) + (mv.X >> 3);
        int chromaTop = (_mbY * 8) + (y * 2) + (chromaY >> 3);
        int chromaWidth = width / 2;
        int chromaHeight = height / 2;
        bool inside = chromaLeft >= -Border / 2 && chromaLeft + chromaWidth + 1 <= (referenceWidth + Border) / 2
            && chromaTop >= -reference.BorderY / 2 && chromaTop + chromaHeight + 1 <= (reference.Height + reference.BorderY) / 2;
        for (int plane = 0; plane < 2; plane++)
        {
            byte* samples = plane == 0 ? reference.U : reference.V;
            stride = reference.StrideC;
            if (inside)
            {
                source = samples + (chromaTop * stride) + (chromaLeft << wide);
            }
            else
            {
                Extend(samples, stride, referenceWidth / 2, reference.Height / 2, chromaLeft, chromaTop, chromaWidth + 1, chromaHeight + 1, edges);
                source = edges;
                stride = 21 << wide;
            }

            byte* to = plane == 0 ? u : v;
            if (wide == 0)
            {
                InterPrediction.Chroma(source, stride, to, chromaStride, chromaWidth, chromaHeight, mv.X & 7, chromaY & 7);
            }
            else
            {
                InterHigh.Chroma((ushort*)source, stride >> 1, (ushort*)to, chromaStride >> 1, chromaWidth, chromaHeight, mv.X & 7, chromaY & 7);
            }
        }
    }

    // Extend at the picture's sample size, into lines of 21 samples; the plane's stride is in bytes.
    private void Extend(byte* plane, int stride, int width, int height, int left, int top, int columns, int rows, byte* to)
    {
        if (_wide == 0)
        {
            Extend(plane, stride, width, height, left, top, columns, rows, to, 21);
        }
        else
        {
            Extend((ushort*)plane, stride >> 1, width, height, left, top, columns, rows, (ushort*)to, 21);
        }
    }

    /// <summary>Copies a rectangle that may lie partly or wholly outside a plane, repeating the plane's edges.</summary>
    internal static void Extend<T>(T* plane, int stride, int width, int height, int left, int top, int columns, int rows, T* to, int toStride)
        where T : unmanaged
    {
        // Each row is the first sample repeated, a run copied from the plane, then the last sample repeated.
        int before = Math.Clamp(-left, 0, columns);
        int inside = Math.Clamp(width - left, before, columns) - before;
        for (int y = 0; y < rows; y++, to += toStride)
        {
            T* from = plane + (Math.Clamp(top + y, 0, height - 1) * stride);
            new Span<T>(to, before).Fill(from[0]);
            if (inside > 0)
            {
                new ReadOnlySpan<T>(from + left + before, inside).CopyTo(new Span<T>(to + before, inside));
            }

            new Span<T>(to + before + inside, columns - before - inside).Fill(from[width - 1]);
        }
    }
}
