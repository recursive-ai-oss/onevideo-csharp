using System.Runtime.CompilerServices;

namespace RecursiveAI.OneVideo.H264;

/// <summary>Sample construction of a macroblock from its prediction and residual (clauses 8.3 to 8.5).</summary>
internal sealed unsafe partial class SliceDecoder
{
    private void Reconstruct(ref MacroblockInfo info)
    {
        if (_mbaff && (info.Flags & MbFlags.Intra) != 0)
        {
            ReconstructApart(ref info);
            return;
        }

        // One bit per line of the left edge: 16 of luma and 8 of each chroma plane.
        int leftLines = UsableForIntra(_mbA) ? 0xffff : 0;
        Construct(ref info, _dstY, _dstU, _dstV, _strideY, _strideC, leftLines, leftLines & 0xff);
    }

    // The neighbours of an MBAFF macroblock need not lie beside it in the picture: it is predicted on its own. Kept out of
    // the way of everything else, which would otherwise pay for the buffer's place on the stack.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReconstructApart(ref MacroblockInfo info)
    {
        byte* scratch = stackalloc byte[3 * ScratchSize];
        byte* luma = scratch + ScratchOrigin;
        byte* chromaU = luma + ScratchSize;
        byte* chromaV = chromaU + ScratchSize;
        GatherPairNeighbors(luma, _picture.Y, _picture.StrideY, 16, out int leftLines);
        int chromaLines = 0;
        if (!_monochrome)
        {
            GatherPairNeighbors(chromaU, _picture.U, _picture.StrideC, 8, out chromaLines);
            GatherPairNeighbors(chromaV, _picture.V, _picture.StrideC, 8, out chromaLines);
        }

        Construct(ref info, luma, chromaU, chromaV, ScratchStride, ScratchStride, leftLines, chromaLines);
        CopyBlock(luma, _dstY, _strideY, 16 << _wide, 16);
        if (!_monochrome)
        {
            CopyBlock(chromaU, _dstU, _strideC, 8 << _wide, 8);
            CopyBlock(chromaV, _dstV, _strideC, 8 << _wide, 8);
        }
    }

    // Prediction and residual, at the given place; inter macroblocks are only ever built in the picture itself.
    private void Construct(ref MacroblockInfo info, byte* luma, byte* chromaU, byte* chromaV, int strideY, int strideC, int leftLines, int chromaLines)
    {
        int wide = _wide;
        bool intra = (info.Flags & MbFlags.Intra) != 0;
        ReadOnlySpan<byte> counts = _state.NonZero.AsSpan(_address * PictureState.BlocksPerMb, PictureState.BlocksPerMb);
        int qp = info.Qp;
        ReadOnlySpan<int> scale = _levelScale4x4.AsSpan((((intra ? 0 : 3) * 6) + (qp % 6)) * 16, 16);

        bool top = UsableForIntra(_mbB);
        bool topLeft = UsableForIntra(_mbD);
        bool left = leftLines == 0xffff;

        if (!intra)
        {
            CompensateMotion();
        }

        if ((info.Flags & MbFlags.Intra16x16) != 0)
        {
            Predict16x16(luma, strideY, _intra16Mode, Edges(left, top, topLeft, false));
            Transforms.LumaDc(_lumaDc, scale[0], qp);
            for (int raster = 0; raster < 16; raster++)
            {
                Span<int> block = _coefficients.AsSpan(raster * 16, 16);
                block[0] = _lumaDc[raster];
                if (block[0] != 0 || counts[raster] != 0)
                {
                    Transforms.Add4x4(luma + ((raster >> 2) * 4 * strideY) + (((raster & 3) * 4) << wide), strideY, block, scale, qp, hasDc: true, _max);
                }
            }
        }
        else if ((info.Flags & MbFlags.Intra4x4) != 0)
        {
            bool topRight = UsableForIntra(_mbC);
            for (int index = 0; index < 16; index++)
            {
                int raster = Tables.BlockRaster[index];
                int x = raster & 3;
                int y = raster >> 2;

                // The block above to the right is usable if it has been decoded: BlockRaster is its own inverse.
                bool right = y == 0 ? (x < 3 ? top : topRight) : x < 3 && Tables.BlockRaster[raster - 3] < index;
                byte* d = luma + (y * 4 * strideY) + ((x * 4) << wide);
                PredictNxN(d, strideY, 4, _state.IntraModes[(_address * 16) + raster], Edges(
                    x > 0 || ((leftLines >> (4 * y)) & 15) == 15,
                    y > 0 || top,
                    x > 0 ? y > 0 || top : y > 0 ? (leftLines & (1 << ((4 * y) - 1))) != 0 : topLeft,
                    right));
                if (counts[raster] != 0)
                {
                    Transforms.Add4x4(d, strideY, _coefficients.AsSpan(raster * 16, 16), scale, qp, hasDc: false, _max);
                }
            }
        }
        else
        {
            bool is8x8 = (info.Flags & MbFlags.Transform8x8) != 0;
            ReadOnlySpan<int> scale8 = _levelScale8x8.AsSpan((((intra ? 0 : 1) * 6) + (qp % 6)) * 64, 64);
            bool intra8 = (info.Flags & MbFlags.Intra8x8) != 0;
            bool topRight = intra8 && UsableForIntra(_mbC);
            for (int quadrant = 0; quadrant < 4; quadrant++)
            {
                int x = quadrant & 1;
                int y = quadrant >> 1;
                byte* d = luma + (y * 8 * strideY) + ((x * 8) << wide);
                if (intra8)
                {
                    bool right = quadrant switch { 0 => top, 1 => topRight, 2 => true, _ => false };
                    PredictNxN(d, strideY, 8, _state.IntraModes[(_address * 16) + (y * 8) + (x * 2)], Edges(
                        x > 0 || ((leftLines >> (8 * y)) & 255) == 255,
                        y > 0 || top,
                        x > 0 ? y > 0 || top : y > 0 ? (leftLines & (1 << 7)) != 0 : topLeft,
                        right));
                }

                if ((info.Cbp & (1 << quadrant)) == 0)
                {
                    continue;
                }

                if (is8x8)
                {
                    Transforms.Add8x8(d, strideY, _coefficients.AsSpan(quadrant * 64, 64), scale8, qp, _max);
                    continue;
                }

                for (int part = 0; part < 4; part++)
                {
                    int raster = QuadrantBlock(quadrant, part);
                    if (counts[raster] != 0)
                    {
                        Transforms.Add4x4(luma + ((raster >> 2) * 4 * strideY) + (((raster & 3) * 4) << wide), strideY, _coefficients.AsSpan(raster * 16, 16), scale, qp, hasDc: false, _max);
                    }
                }
            }
        }

        int chroma = info.Cbp >> 4;
        for (int component = 0; component < (_monochrome ? 0 : 2); component++)
        {
            byte* plane = component == 0 ? chromaU : chromaV;
            if (intra)
            {
                IntraPrediction.Neighbors edges = Edges(chromaLines == 0xff, top, topLeft, false)
                    | ((chromaLines & 0x0f) == 0x0f ? IntraPrediction.Neighbors.LeftUpper : 0)
                    | ((chromaLines & 0xf0) == 0xf0 ? IntraPrediction.Neighbors.LeftLower : 0);
                PredictChroma(plane, strideC, info.ChromaMode, edges);
            }

            if (chroma == 0)
            {
                continue;
            }

            int qpc = Tables.ChromaQp(qp - _qpOffset, component == 0 ? _chromaQpOffsetCb : _chromaQpOffsetCr, _qpOffset) + _qpOffset;
            ReadOnlySpan<int> chromaScale = _levelScale4x4.AsSpan(((((intra ? 0 : 3) + 1 + component) * 6) + (qpc % 6)) * 16, 16);
            Span<int> dc = _chromaDc.AsSpan(component * 4, 4);
            Transforms.ChromaDc(dc, chromaScale[0], qpc);
            for (int i = 0; i < 4; i++)
            {
                Span<int> block = _coefficients.AsSpan(LumaCoefficients + (((component * 4) + i) * 16), 16);
                block[0] = dc[i];
                if (block[0] != 0 || counts[16 + (component * 4) + i] != 0)
                {
                    Transforms.Add4x4(plane + ((i >> 1) * 4 * strideC) + (((i & 1) * 4) << wide), strideC, block, chromaScale, qpc, hasDc: true, _max);
                }
            }
        }
    }

    private void PredictNxN(byte* d, int stride, int n, int mode, IntraPrediction.Neighbors available)
    {
        if (_wide == 0)
        {
            IntraPrediction.PredictNxN(d, stride, n, mode, available);
        }
        else
        {
            IntraPrediction.PredictNxN((ushort*)d, stride >> 1, n, mode, available, _bitDepth);
        }
    }

    private void Predict16x16(byte* d, int stride, int mode, IntraPrediction.Neighbors available)
    {
        if (_wide == 0)
        {
            IntraPrediction.Predict16x16(d, stride, mode, available);
        }
        else
        {
            IntraPrediction.Predict16x16((ushort*)d, stride >> 1, mode, available, _bitDepth);
        }
    }

    private void PredictChroma(byte* d, int stride, int mode, IntraPrediction.Neighbors available)
    {
        if (_wide == 0)
        {
            IntraPrediction.PredictChroma(d, stride, mode, available);
        }
        else
        {
            IntraPrediction.PredictChroma((ushort*)d, stride >> 1, mode, available, _bitDepth);
        }
    }

    // Bytes; a line has room for 8 samples before a block and 24 from its start, at either sample size.
    private const int ScratchStride = 64;
    private const int ScratchOrigin = ScratchStride + 16;
    private const int ScratchSize = 18 * ScratchStride;

    // The first line of a macroblock in a plane, and the step from one of its lines to the next.
    private byte* MacroblockLines(byte* plane, int stride, int size, int address, out int step)
    {
        int width = _state.WidthInMbs;
        int gridY = address / width;
        bool field = IsField(address);
        step = field ? 2 * stride : stride;
        int line = field ? ((gridY >> 1) * 2 * size) + (gridY & 1) : gridY * size;
        return plane + (line * stride) + ((address % width * size) << _wide);
    }

    // Copies the samples of Table 6-4 around a block of one plane of the current MBAFF macroblock.
    private void GatherPairNeighbors(byte* to, byte* plane, int stride, int size, out int leftLines)
    {
        leftLines = 0;
        int bytes = 1 << _wide;
        for (int y = -1; y < size; y++)
        {
            int mb = Locate(-1, y, size, out int row);
            if (UsableForIntra(mb))
            {
                byte* from = MacroblockLines(plane, stride, size, mb, out int step);
                new ReadOnlySpan<byte>(from + (row * step) + ((size - 1) << _wide), bytes).CopyTo(new Span<byte>(to + (y * ScratchStride) - bytes, bytes));
                leftLines |= y < 0 ? 0 : 1 << y;
            }
        }

        // Above, and above right: the latter only luma prediction reads.
        for (int x = 0; x < (size == 16 ? 24 : size); x += 8)
        {
            int mb = Locate(x, -1, size, out int row);
            if (UsableForIntra(mb))
            {
                byte* from = MacroblockLines(plane, stride, size, mb, out int step);
                new ReadOnlySpan<byte>(from + (row * step) + ((x % size) << _wide), 8 << _wide).CopyTo(new Span<byte>(to - ScratchStride + (x << _wide), 8 << _wide));
            }
        }
    }

    private static void CopyBlock(byte* from, byte* to, int stride, int width, int height)
    {
        for (int y = 0; y < height; y++, from += ScratchStride, to += stride)
        {
            new ReadOnlySpan<byte>(from, width).CopyTo(new Span<byte>(to, width));
        }
    }

    private static IntraPrediction.Neighbors Edges(bool left, bool top, bool topLeft, bool topRight) =>
        (left ? IntraPrediction.Neighbors.Left : 0)
        | (top ? IntraPrediction.Neighbors.Top : 0)
        | (topLeft ? IntraPrediction.Neighbors.TopLeft : 0)
        | (topRight ? IntraPrediction.Neighbors.TopRight : 0);

    /// <summary>
    /// Clears the residual buffers, which a macroblock that failed part way leaves dirty.
    /// </summary>
    public void ClearResidual() => _coefficients.AsSpan().Clear();

    /// <summary>The macroblock being decoded, for concealment after an error.</summary>
    public int CurrentAddress => _started;
}
