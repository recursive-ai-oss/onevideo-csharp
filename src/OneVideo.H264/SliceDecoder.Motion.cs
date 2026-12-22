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

    // The reference lists of the slice, with what the decoded picture buffer may change while the slice is being decoded.
    private readonly DecodedPicture[][] _lists = [new DecodedPicture[32], new DecodedPicture[32]];
    private readonly int[][] _pocs = [new int[32], new int[32]];
    private readonly bool[][] _longTerm = [new bool[32], new bool[32]];
    private readonly int[] _listCount = new int[2];
    private readonly uint[] _usedEntries = new uint[2];
    private bool _referencesComplete;
    private int _currentPoc;

    private static int CacheIndex(int x, int y) => ((y + 1) * CacheStride) + x + 1;

    /// <summary>
    /// The reference picture lists of the next slice: RefPicList0 and RefPicList1 with their active lengths, every entry a
    /// picture, and the order count of the current frame.
    /// </summary>
    public void SetReferences(SliceRecord record, int currentPoc)
    {
        _listCount[0] = record.Header.NumRefIdxL0;
        _listCount[1] = record.Header.NumRefIdxL1;
        record.List0.AsSpan(0, _listCount[0]).CopyTo(_lists[0]);
        record.List1.AsSpan(0, _listCount[1]).CopyTo(_lists[1]);
        record.Poc0.AsSpan(0, _listCount[0]).CopyTo(_pocs[0]);
        record.Poc1.AsSpan(0, _listCount[1]).CopyTo(_pocs[1]);
        record.LongTerm0.AsSpan(0, _listCount[0]).CopyTo(_longTerm[0]);
        record.LongTerm1.AsSpan(0, _listCount[1]).CopyTo(_longTerm[1]);
        _currentPoc = currentPoc;
        _usedEntries[0] = _usedEntries[1] = 0;
        _referencesComplete = true;
        for (int list = 0; list < 2; list++)
        {
            for (int i = 0; i < _listCount[list]; i++)
            {
                _referencesComplete &= _lists[list][i].Progress == int.MaxValue;
            }
        }
    }

    /// <summary>Adds the pictures the slice predicted from.</summary>
    public void CollectUsed(HashSet<DecodedPicture> used)
    {
        for (int list = 0; list < 2; list++)
        {
            for (uint left = _usedEntries[list]; left != 0; left &= left - 1)
            {
                used.Add(_lists[list][BitOperations.TrailingZeroCount(left)]);
            }

            _usedEntries[list] = 0;
        }
    }

    /// <summary>Whether RefPicList1[0] has the motion of a macroblock row, which direct prediction may read.</summary>
    private bool ColocatedReady(int row)
    {
        if (_referencesComplete || _header.Type != SliceType.B)
        {
            return true;
        }

        return Ready(_lists[1][0], (row * 16) + 12);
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

                    DecodedPicture picture = _lists[list][reference];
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
            Load(references, motion, indices, vectors, CacheIndex(-1, -1), _mbD, 15);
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
        }

        if (_mbA >= 0)
        {
            for (int y = 0; y < 4; y++)
            {
                Load(references, motion, indices, vectors, CacheIndex(-1, y), _mbA, (y * 4) + 3);
            }
        }
    }

    private static void Load(Span<sbyte> references, Span<Mv> motion, sbyte[] indices, Mv[] vectors, int cell, int macroblock, int block)
    {
        references[cell] = indices[(macroblock * 4) + ((block >> 3) * 2) + ((block & 3) >> 1)];
        motion[cell] = vectors[(macroblock * 16) + block];
    }

    /// <summary>The four neighbours that predicting a 16x16 partition reads: left, above, above right and above left.</summary>
    private void LoadCornerNeighbors()
    {
        Span<sbyte> references = _referenceCache.AsSpan(0, CacheSize);
        Span<Mv> motion = _motionCache.AsSpan(0, CacheSize);
        sbyte[] indices = _picture.RefIndex[0];
        Mv[] vectors = _picture.Motion[0];
        Neighbor(references, motion, indices, vectors, CacheIndex(-1, 0), _mbA, 3);
        Neighbor(references, motion, indices, vectors, CacheIndex(0, -1), _mbB, 12);
        Neighbor(references, motion, indices, vectors, CacheIndex(4, -1), _mbC, 12);
        Neighbor(references, motion, indices, vectors, CacheIndex(-1, -1), _mbD, 15);

        static void Neighbor(Span<sbyte> references, Span<Mv> motion, sbyte[] indices, Mv[] vectors, int cell, int macroblock, int block)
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

    /// <summary>An entry the macroblock predicts from, noted so that damage travels with it.</summary>
    private DecodedPicture Reference(int list, int index)
    {
        _usedEntries[list] |= 1u << index;
        return _lists[list][index];
    }

    /// <summary>The motion of the block of RefPicList1[0] that direct prediction takes its cue from (clause 8.4.1.2.1).</summary>
    private void Colocated(int block, out Mv mv, out int reference, out int referenceId)
    {
        DecodedPicture picture = Reference(1, 0);
        mv = default;
        reference = -1;
        referenceId = -1;
        if (picture.Intra[_address])
        {
            return;
        }

        int quadrant = ((block >> 3) * 2) + ((block & 3) >> 1);
        for (int list = 0; list < 2; list++)
        {
            int index = picture.RefIndex[list][(_address * 4) + quadrant];
            if (index >= 0)
            {
                reference = index;
                referenceId = picture.RefId[list][(_address * 4) + quadrant];
                mv = picture.Motion[list][(_address * 16) + block];
                return;
            }
        }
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
        Reference(1, 0);
        bool shortTerm = !_longTerm[1][0];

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
        Reference(1, 0);
        int size = _sps.Direct8x8Inference ? 2 : 1;
        for (int part = 0; part < 4; part += size * size)
        {
            int block = QuadrantBlock(quadrant, part);
            Colocated(size == 2 ? CornerBlock(quadrant) : block, out Mv col, out int colReference, out int colId);
            int reference = 0;
            if (colReference >= 0)
            {
                while (reference < _listCount[0] && _lists[0][reference].Id != colId)
                {
                    reference++;
                }

                if (reference == _listCount[0])
                {
                    _picture.Corrupt = true;
                    reference = 0;
                }
            }

            Reference(0, reference);
            Mv mv0 = col;
            Mv mv1 = default;
            int td = Math.Clamp(_pocs[1][0] - _pocs[0][reference], -128, 127);
            if (!_longTerm[0][reference] && td != 0)
            {
                int scale = DistanceScale(_pocs[0][reference], td);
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
        int strideY = _picture.StrideY;
        int strideC = _picture.StrideC;
        byte* luma = _picture.Y + (((_mbY * 16) + (y * 4)) * strideY) + (_mbX * 16) + (x * 4);
        int chromaOffset = (((_mbY * 8) + (y * 2)) * strideC) + (_mbX * 8) + (x * 2);
        byte* u = _picture.U + chromaOffset;
        byte* v = _picture.V + chromaOffset;
        int lumaWidth = width * 4;
        int lumaHeight = height * 4;
        int chromaWidth = width * 2;
        int chromaHeight = height * 2;

        byte* other = stackalloc byte[256 + 64 + 64];
        byte* otherU = other + 256;
        byte* otherV = otherU + 64;

        bool both = reference0 >= 0 && reference1 >= 0;
        if (reference0 >= 0)
        {
            Predict(Reference(0, reference0), _motionCache[at], x, y, lumaWidth, lumaHeight, luma, strideY, u, v, strideC);
        }

        if (reference1 >= 0)
        {
            DecodedPicture picture = Reference(1, reference1);
            Mv mv = _motionCache[CacheSize + at];
            if (both)
            {
                Predict(picture, mv, x, y, lumaWidth, lumaHeight, other, 16, otherU, otherV, 8);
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
            if (both)
            {
                int w0 = reference0 * 3;
                int w1 = (32 + reference1) * 3;
                InterPrediction.WeightBoth(luma, strideY, other, 16, lumaWidth, lumaHeight, h.LumaLog2Denom, h.Weights[w0], h.Weights[w1], (h.Offsets[w0] + h.Offsets[w1] + 1) >> 1);
                InterPrediction.WeightBoth(u, strideC, otherU, 8, chromaWidth, chromaHeight, h.ChromaLog2Denom, h.Weights[w0 + 1], h.Weights[w1 + 1], (h.Offsets[w0 + 1] + h.Offsets[w1 + 1] + 1) >> 1);
                InterPrediction.WeightBoth(v, strideC, otherV, 8, chromaWidth, chromaHeight, h.ChromaLog2Denom, h.Weights[w0 + 2], h.Weights[w1 + 2], (h.Offsets[w0 + 2] + h.Offsets[w1 + 2] + 1) >> 1);
            }
            else
            {
                int w = (reference0 >= 0 ? reference0 : 32 + reference1) * 3;
                InterPrediction.Weight(luma, strideY, lumaWidth, lumaHeight, h.LumaLog2Denom, h.Weights[w], h.Offsets[w]);
                InterPrediction.Weight(u, strideC, chromaWidth, chromaHeight, h.ChromaLog2Denom, h.Weights[w + 1], h.Offsets[w + 1]);
                InterPrediction.Weight(v, strideC, chromaWidth, chromaHeight, h.ChromaLog2Denom, h.Weights[w + 2], h.Offsets[w + 2]);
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
            int first = _pocs[0][reference0];
            int td = Math.Clamp(_pocs[1][reference1] - first, -128, 127);
            if (td != 0 && !_longTerm[0][reference0] && !_longTerm[1][reference1])
            {
                int weight1 = DistanceScale(first, td) >> 2;
                if (weight1 is >= -64 and <= 128 && weight1 != 32)
                {
                    InterPrediction.WeightBoth(luma, strideY, other, 16, lumaWidth, lumaHeight, 5, 64 - weight1, weight1, 0);
                    InterPrediction.WeightBoth(u, strideC, otherU, 8, chromaWidth, chromaHeight, 5, 64 - weight1, weight1, 0);
                    InterPrediction.WeightBoth(v, strideC, otherV, 8, chromaWidth, chromaHeight, 5, 64 - weight1, weight1, 0);
                    return;
                }
            }
        }

        InterPrediction.Average(luma, strideY, other, 16, lumaWidth, lumaHeight);
        InterPrediction.Average(u, strideC, otherU, 8, chromaWidth, chromaHeight);
        InterPrediction.Average(v, strideC, otherV, 8, chromaWidth, chromaHeight);
    }

    private void Predict(DecodedPicture reference, Mv mv, int x, int y, int width, int height, byte* luma, int lumaStride, byte* u, byte* v, int chromaStride)
    {
        byte* edges = stackalloc byte[21 * 21];

        int left = (_mbX * 16) + (x * 4) + (mv.X >> 2);
        int top = (_mbY * 16) + (y * 4) + (mv.Y >> 2);
        const int Border = DecodedPicture.Border;
        int stride = reference.StrideY;
        byte* source;
        if (left - 2 >= -Border && left + width + 3 <= reference.Width + Border
            && top - 2 >= -Border && top + height + 3 <= reference.Height + Border)
        {
            source = reference.Y + (top * stride) + left;
        }
        else
        {
            Extend(reference.Y, stride, reference.Width, reference.Height, left - 2, top - 2, width + 5, height + 5, edges, 21);
            source = edges + (2 * 21) + 2;
            stride = 21;
        }

        InterPrediction.Luma(source, stride, luma, lumaStride, width, height, mv.X & 3, mv.Y & 3);

        // In 4:2:0 frames the chroma vector equals the luma vector, in eighths of a chroma sample.
        int chromaLeft = (_mbX * 8) + (x * 2) + (mv.X >> 3);
        int chromaTop = (_mbY * 8) + (y * 2) + (mv.Y >> 3);
        int chromaWidth = width / 2;
        int chromaHeight = height / 2;
        bool inside = chromaLeft >= -Border / 2 && chromaLeft + chromaWidth + 1 <= (reference.Width + Border) / 2
            && chromaTop >= -Border / 2 && chromaTop + chromaHeight + 1 <= (reference.Height + Border) / 2;
        for (int plane = 0; plane < 2; plane++)
        {
            byte* samples = plane == 0 ? reference.U : reference.V;
            stride = reference.StrideC;
            if (inside)
            {
                source = samples + (chromaTop * stride) + chromaLeft;
            }
            else
            {
                Extend(samples, stride, reference.Width / 2, reference.Height / 2, chromaLeft, chromaTop, chromaWidth + 1, chromaHeight + 1, edges, 21);
                source = edges;
                stride = 21;
            }

            InterPrediction.Chroma(source, stride, plane == 0 ? u : v, chromaStride, chromaWidth, chromaHeight, mv.X & 7, mv.Y & 7);
        }
    }

    /// <summary>Copies a rectangle that may lie partly or wholly outside a plane, repeating the plane's edges.</summary>
    internal static void Extend(byte* plane, int stride, int width, int height, int left, int top, int columns, int rows, byte* to, int toStride)
    {
        // Each row is the first sample repeated, a run copied from the plane, then the last sample repeated.
        int before = Math.Clamp(-left, 0, columns);
        int inside = Math.Clamp(width - left, before, columns) - before;
        for (int y = 0; y < rows; y++, to += toStride)
        {
            byte* from = plane + (Math.Clamp(top + y, 0, height - 1) * stride);
            new Span<byte>(to, before).Fill(from[0]);
            if (inside > 0)
            {
                new ReadOnlySpan<byte>(from + left + before, inside).CopyTo(new Span<byte>(to + before, inside));
            }

            new Span<byte>(to + before + inside, columns - before - inside).Fill(from[width - 1]);
        }
    }
}
