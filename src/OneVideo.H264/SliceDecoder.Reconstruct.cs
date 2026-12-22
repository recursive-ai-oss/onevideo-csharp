namespace RecursiveAI.OneVideo.H264;

/// <summary>Sample construction of a macroblock from its prediction and residual (clauses 8.3 to 8.5).</summary>
internal sealed unsafe partial class SliceDecoder
{
    private void Reconstruct(ref MacroblockInfo info)
    {
        int strideY = _picture.StrideY;
        int strideC = _picture.StrideC;
        byte* luma = _picture.Y + (_mbY * 16 * strideY) + (_mbX * 16);
        int chromaOffset = (_mbY * 8 * strideC) + (_mbX * 8);
        bool intra = (info.Flags & MbFlags.Intra) != 0;
        ReadOnlySpan<byte> counts = _state.NonZero.AsSpan(_address * PictureState.BlocksPerMb, PictureState.BlocksPerMb);
        int qp = info.Qp;
        ReadOnlySpan<int> scale = _levelScale4x4.AsSpan((((intra ? 0 : 3) * 6) + (qp % 6)) * 16, 16);

        bool left = UsableForIntra(_mbA);
        bool top = UsableForIntra(_mbB);
        bool topLeft = UsableForIntra(_mbD);

        if (!intra)
        {
            CompensateMotion();
        }

        if ((info.Flags & MbFlags.Intra16x16) != 0)
        {
            IntraPrediction.Predict16x16(luma, strideY, _intra16Mode, Edges(left, top, topLeft, false));
            Transforms.LumaDc(_lumaDc, scale[0], qp);
            for (int raster = 0; raster < 16; raster++)
            {
                Span<int> block = _coefficients.AsSpan(raster * 16, 16);
                block[0] = _lumaDc[raster];
                if (block[0] != 0 || counts[raster] != 0)
                {
                    Transforms.Add4x4(luma + ((raster >> 2) * 4 * strideY) + ((raster & 3) * 4), strideY, block, scale, qp, hasDc: true);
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
                byte* d = luma + (y * 4 * strideY) + (x * 4);
                IntraPrediction.PredictNxN(d, strideY, 4, _state.IntraModes[(_address * 16) + raster], Edges(
                    x > 0 || left,
                    y > 0 || top,
                    x > 0 ? y > 0 || top : y > 0 ? left : topLeft,
                    right));
                if (counts[raster] != 0)
                {
                    Transforms.Add4x4(d, strideY, _coefficients.AsSpan(raster * 16, 16), scale, qp, hasDc: false);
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
                byte* d = luma + (y * 8 * strideY) + (x * 8);
                if (intra8)
                {
                    bool right = quadrant switch { 0 => top, 1 => topRight, 2 => true, _ => false };
                    IntraPrediction.PredictNxN(d, strideY, 8, _state.IntraModes[(_address * 16) + (y * 8) + (x * 2)], Edges(
                        x > 0 || left,
                        y > 0 || top,
                        x > 0 ? y > 0 || top : y > 0 ? left : topLeft,
                        right));
                }

                if ((info.Cbp & (1 << quadrant)) == 0)
                {
                    continue;
                }

                if (is8x8)
                {
                    Transforms.Add8x8(d, strideY, _coefficients.AsSpan(quadrant * 64, 64), scale8, qp);
                    continue;
                }

                for (int part = 0; part < 4; part++)
                {
                    int raster = QuadrantBlock(quadrant, part);
                    if (counts[raster] != 0)
                    {
                        Transforms.Add4x4(luma + ((raster >> 2) * 4 * strideY) + ((raster & 3) * 4), strideY, _coefficients.AsSpan(raster * 16, 16), scale, qp, hasDc: false);
                    }
                }
            }
        }

        int chroma = info.Cbp >> 4;
        for (int component = 0; component < 2; component++)
        {
            byte* plane = (component == 0 ? _picture.U : _picture.V) + chromaOffset;
            if (intra)
            {
                IntraPrediction.PredictChroma(plane, strideC, info.ChromaMode, Edges(left, top, topLeft, false));
            }

            if (chroma == 0)
            {
                continue;
            }

            int qpc = Tables.ChromaQp(qp, component == 0 ? _chromaQpOffsetCb : _chromaQpOffsetCr);
            ReadOnlySpan<int> chromaScale = _levelScale4x4.AsSpan(((((intra ? 0 : 3) + 1 + component) * 6) + (qpc % 6)) * 16, 16);
            Span<int> dc = _chromaDc.AsSpan(component * 4, 4);
            Transforms.ChromaDc(dc, chromaScale[0], qpc);
            for (int i = 0; i < 4; i++)
            {
                Span<int> block = _coefficients.AsSpan(LumaCoefficients + (((component * 4) + i) * 16), 16);
                block[0] = dc[i];
                if (block[0] != 0 || counts[16 + (component * 4) + i] != 0)
                {
                    Transforms.Add4x4(plane + ((i >> 1) * 4 * strideC) + ((i & 1) * 4), strideC, block, chromaScale, qpc, hasDc: true);
                }
            }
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
    public int CurrentAddress => _address;
}
