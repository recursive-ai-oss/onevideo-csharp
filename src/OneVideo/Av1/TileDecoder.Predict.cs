using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RecursiveAI.OneVideo.Av1.Kernels;
using static RecursiveAI.OneVideo.Av1.Av1Constants;
using T = RecursiveAI.OneVideo.Av1.Av1Tables;

namespace RecursiveAI.OneVideo.Av1;

// compute_prediction() and the prediction processes that need the block's state (sections 5.11.33 and 7.11).
internal sealed partial class TileDecoder
{
    private readonly int[] _above = new int[600];
    private readonly int[] _left = new int[600];
    private readonly short[] _preds0 = new short[128 * 128];
    private readonly short[] _preds1 = new short[128 * 128];
    private readonly short[] _obmcPred = new short[128 * 128];
    private readonly InterScratch _scratch = new();
    private readonly byte[] _mask = new byte[128 * 128];

    // A mask made for this block or plane from _mask, or for overlapped motion, rows apart by the prediction's stride.
    private readonly byte[] _blockMask = new byte[128 * 128];
    private readonly int _vectorBits = Av1InterKernels.VectorBits;
    private readonly int[] _cflLuma = new int[32 * 32];
    private readonly int[] _localWarpParams = new int[6];
    private bool _localValid;

    private static Span<TPixel> Samples<TPixel>(VideoFrame frame, int plane, out int stride)
        where TPixel : unmanaged
    {
        stride = frame.GetLayout((VideoPlane)plane).Stride;
        return MemoryMarshal.Cast<byte, TPixel>(frame.PlaneBytes((VideoPlane)plane));
    }

    private bool Wide => _bitDepth > 8;

    private void ComputePrediction()
    {
        int subBlockMiRow = _miRow & _sbMask;
        int subBlockMiCol = _miCol & _sbMask;
        bool isInterIntra = _b.IsInter && _b.Ref1 == IntraFrame && !_b.UseIntrabc;
        for (int plane = 0; plane < 1 + (_hasChroma ? 2 : 0); plane++)
        {
            int planeSz = PlaneBlockSize(_miSize, plane);
            int num4x4W = T.Num4x4Wide[planeSz];
            int num4x4H = T.Num4x4High[planeSz];
            int subX = plane > 0 ? _ssx : 0;
            int subY = plane > 0 ? _ssy : 0;
            int baseX = (_miCol >> subX) * 4;
            int baseY = (_miRow >> subY) * 4;
            int candRow = (_miRow >> subY) << subY;
            int candCol = (_miCol >> subX) << subX;
            if (isInterIntra)
            {
                int mode = _interIntraMode switch { 0 => DcPred, 1 => VPred, 2 => HPred, _ => SmoothPred };
                bool[] decoded = _blockDecoded[plane];
                int blockRow = (subBlockMiRow >> subY) + 1;
                int blockCol = (subBlockMiCol >> subX) + 1;
                PredictIntra(
                    plane,
                    baseX,
                    baseY,
                    plane == 0 ? _availL : _availLChroma,
                    plane == 0 ? _availU : _availUChroma,
                    decoded[((blockRow - 1) * BlockDecodedStride) + blockCol + num4x4W],
                    decoded[((blockRow + num4x4H) * BlockDecodedStride) + blockCol - 1],
                    mode,
                    2 + T.MiWidthLog2[planeSz],
                    2 + T.MiHeightLog2[planeSz]);
            }

            if (!_b.IsInter)
            {
                continue;
            }

            int predW = BlockWidth(_miSize) >> subX;
            int predH = BlockHeight(_miSize) >> subY;
            bool someUseIntra = false;
            for (int r = 0; r < (num4x4H << subY); r++)
            {
                for (int c = 0; c < (num4x4W << subX); c++)
                {
                    if (At(candRow + r, candCol + c).Ref0 <= IntraFrame)
                    {
                        someUseIntra = true;
                    }
                }
            }

            if (someUseIntra)
            {
                predW = num4x4W * 4;
                predH = num4x4H * 4;
                candRow = _miRow;
                candCol = _miCol;
            }

            int row = 0;
            for (int y = 0; y < num4x4H * 4; y += predH)
            {
                int col = 0;
                for (int x = 0; x < num4x4W * 4; x += predW)
                {
                    if (Wide)
                    {
                        PredictInter<ushort>(plane, baseX + x, baseY + y, predW, predH, candRow + row, candCol + col);
                    }
                    else
                    {
                        PredictInter<byte>(plane, baseX + x, baseY + y, predW, predH, candRow + row, candCol + col);
                    }

                    col++;
                }

                row++;
            }
        }
    }

    private void PredictIntra(
        int plane, int x, int y, bool haveLeft, bool haveAbove, bool haveAboveRight, bool haveBelowLeft, int mode, int log2W, int log2H)
    {
        if (Wide)
        {
            PredictIntra<ushort>(plane, x, y, haveLeft, haveAbove, haveAboveRight, haveBelowLeft, mode, log2W, log2H);
        }
        else
        {
            PredictIntra<byte>(plane, x, y, haveLeft, haveAbove, haveAboveRight, haveBelowLeft, mode, log2W, log2H);
        }
    }

    private void PredictIntra<TPixel>(
        int plane, int x, int y, bool haveLeft, bool haveAbove, bool haveAboveRight, bool haveBelowLeft, int mode, int log2W, int log2H)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int w = 1 << log2W;
        int h = 1 << log2H;
        int maxX = (_miCols * 4) - 1;
        int maxY = (_miRows * 4) - 1;
        if (plane > 0)
        {
            maxX = ((_miCols * 4) >> _ssx) - 1;
            maxY = ((_miRows * 4) >> _ssy) - 1;
        }

        Span<TPixel> frame = Samples<TPixel>(_decoder.Current, plane, out int stride);

        // Index -2 and up is used.
        Span<int> above = _above.AsSpan(16);
        Span<int> left = _left.AsSpan(16);
        int half = 1 << (_bitDepth - 1);
        if (!haveAbove && haveLeft)
        {
            above[..(w + h)].Fill(int.CreateTruncating(frame[(y * stride) + x - 1]));
        }
        else if (!haveAbove)
        {
            above[..(w + h)].Fill(half - 1);
        }
        else
        {
            int limit = Math.Min(maxX, x + (haveAboveRight ? 2 * w : w) - 1);
            for (int i = 0; i < w + h; i++)
            {
                above[i] = int.CreateTruncating(frame[((y - 1) * stride) + Math.Min(limit, x + i)]);
            }
        }

        if (!haveLeft && haveAbove)
        {
            left[..(w + h)].Fill(int.CreateTruncating(frame[((y - 1) * stride) + x]));
        }
        else if (!haveLeft)
        {
            left[..(w + h)].Fill(half + 1);
        }
        else
        {
            int limit = Math.Min(maxY, y + (haveBelowLeft ? 2 * h : h) - 1);
            for (int i = 0; i < w + h; i++)
            {
                left[i] = int.CreateTruncating(frame[(Math.Min(limit, y + i) * stride) + x - 1]);
            }
        }

        int corner;
        if (haveAbove && haveLeft)
        {
            corner = int.CreateTruncating(frame[((y - 1) * stride) + x - 1]);
        }
        else if (haveAbove)
        {
            corner = int.CreateTruncating(frame[((y - 1) * stride) + x]);
        }
        else if (haveLeft)
        {
            corner = int.CreateTruncating(frame[(y * stride) + x - 1]);
        }
        else
        {
            corner = half;
        }

        _above[15] = corner;
        _left[15] = corner;

        Span<TPixel> dst = frame[((y * stride) + x)..];
        if (plane == 0 && _useFilterIntra)
        {
            IntraPrediction.Recursive(dst, stride, _above, _left, w, h, _filterIntraMode, _bitDepth);
        }
        else if (mode >= VPred && mode <= D67Pred)
        {
            int delta = plane == 0 ? _angleDeltaY : _angleDeltaUv;
            int angle = T.ModeToAngle[mode] + (delta * 3);
            int filterType = 0;
            if (_seq.EnableIntraEdgeFilter && angle != 90 && angle != 180)
            {
                filterType = IntraFilterType(plane);
            }

            IntraPrediction.Directional(
                dst, stride, _above, _left, w, h, angle, haveLeft, haveAbove, _seq.EnableIntraEdgeFilter, filterType, maxX - x + 1, maxY - y + 1, _bitDepth);
        }
        else if (mode == SmoothPred || mode == SmoothVPred || mode == SmoothHPred)
        {
            IntraPrediction.Smooth(dst, stride, above, left, mode, log2W, log2H);
        }
        else if (mode == DcPred)
        {
            IntraPrediction.Dc(dst, stride, above, left, haveLeft, haveAbove, w, h, _bitDepth);
        }
        else
        {
            IntraPrediction.Paeth(dst, stride, above, left, corner, w, h);
        }
    }

    private bool IsSmooth(int r, int c, int plane)
    {
        ref BlockInfo block = ref At(r, c);
        int mode;
        if (plane == 0)
        {
            mode = block.YMode;
        }
        else
        {
            if (block.Ref0 > IntraFrame)
            {
                return false;
            }

            mode = block.UvMode;
        }

        return mode is SmoothPred or SmoothVPred or SmoothHPred;
    }

    private int IntraFilterType(int plane)
    {
        bool smooth = false;
        if (plane == 0 ? _availU : _availUChroma)
        {
            int r = _miRow - 1;
            int c = _miCol;
            if (plane > 0)
            {
                if (_ssx != 0 && (_miCol & 1) == 0)
                {
                    c++;
                }

                if (_ssy != 0 && (_miRow & 1) != 0)
                {
                    r--;
                }
            }

            smooth = IsSmooth(r, c, plane);
        }

        if (plane == 0 ? _availL : _availLChroma)
        {
            int r = _miRow;
            int c = _miCol - 1;
            if (plane > 0)
            {
                if (_ssx != 0 && (_miCol & 1) != 0)
                {
                    c--;
                }

                if (_ssy != 0 && (_miRow & 1) == 0)
                {
                    r++;
                }
            }

            smooth |= IsSmooth(r, c, plane);
        }

        return smooth ? 1 : 0;
    }

    private void PredictPalette(int plane, int startX, int startY, int x, int y, int txSz)
    {
        if (Wide)
        {
            PredictPalette<ushort>(plane, startX, startY, x, y, txSz);
        }
        else
        {
            PredictPalette<byte>(plane, startX, startY, x, y, txSz);
        }
    }

    private void PredictPalette<TPixel>(int plane, int startX, int startY, int x, int y, int txSz)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int w = T.TxWidth[txSz];
        int h = T.TxHeight[txSz];
        ReadOnlySpan<ushort> palette = plane == 0 ? _b.PaletteY : plane == 1 ? _b.PaletteU : _paletteV;
        byte[] map = plane == 0 ? _colorMapY : _colorMapUv;
        Span<TPixel> frame = Samples<TPixel>(_decoder.Current, plane, out int stride);
        for (int i = 0; i < h; i++)
        {
            for (int j = 0; j < w; j++)
            {
                frame[((startY + i) * stride) + startX + j] = TPixel.CreateTruncating(palette[map[(((y * 4) + i) * 64) + (x * 4) + j]]);
            }
        }
    }

    private void PredictChromaFromLuma(int plane, int startX, int startY, int txSz)
    {
        if (Wide)
        {
            PredictChromaFromLuma<ushort>(plane, startX, startY, txSz);
        }
        else
        {
            PredictChromaFromLuma<byte>(plane, startX, startY, txSz);
        }
    }

    private void PredictChromaFromLuma<TPixel>(int plane, int startX, int startY, int txSz)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int w = T.TxWidth[txSz];
        int h = T.TxHeight[txSz];
        int subX = _ssx;
        int subY = _ssy;
        int alpha = plane == 1 ? _cflAlphaU : _cflAlphaV;
        Span<TPixel> luma = Samples<TPixel>(_decoder.Current, 0, out int lumaStride);
        int[] l = _cflLuma;
        int average = 0;
        for (int i = 0; i < h; i++)
        {
            int lumaY = Math.Min((startY + i) << subY, _maxLumaH - (1 << subY));
            for (int j = 0; j < w; j++)
            {
                int lumaX = Math.Min((startX + j) << subX, _maxLumaW - (1 << subX));
                int t = 0;
                for (int dy = 0; dy <= subY; dy++)
                {
                    for (int dx = 0; dx <= subX; dx++)
                    {
                        t += int.CreateTruncating(luma[((lumaY + dy) * lumaStride) + lumaX + dx]);
                    }
                }

                int v = t << (3 - subX - subY);
                l[(i * w) + j] = v;
                average += v;
            }
        }

        int shift = T.TxWidthLog2[txSz] + T.TxHeightLog2[txSz];
        average = (average + (1 << (shift - 1))) >> shift;
        Span<TPixel> frame = Samples<TPixel>(_decoder.Current, plane, out int stride);
        int max = (1 << _bitDepth) - 1;
        for (int i = 0; i < h; i++)
        {
            Span<TPixel> row = frame.Slice(((startY + i) * stride) + startX, w);
            for (int j = 0; j < w; j++)
            {
                int scaled = alpha * (l[(i * w) + j] - average);
                scaled = scaled >= 0 ? (scaled + 32) >> 6 : -((-scaled + 32) >> 6);
                row[j] = TPixel.CreateTruncating(Math.Clamp(int.CreateTruncating(row[j]) + scaled, 0, max));
            }
        }
    }

    private void AddResidual(int plane, int x, int y, int w, int h, bool flipLr, bool flipUd)
    {
        if (Wide)
        {
            AddResidual<ushort>(plane, x, y, w, h, flipLr, flipUd);
        }
        else
        {
            AddResidual<byte>(plane, x, y, w, h, flipLr, flipUd);
        }
    }

    private void AddResidual<TPixel>(int plane, int x, int y, int w, int h, bool flipLr, bool flipUd)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        Span<TPixel> frame = Samples<TPixel>(_decoder.Current, plane, out int stride);
        int max = (1 << _bitDepth) - 1;
        for (int i = 0; i < h; i++)
        {
            Span<TPixel> row = frame.Slice(((y + (flipUd ? h - i - 1 : i)) * stride) + x, w);
            ReadOnlySpan<int> residual = _residual.AsSpan(i * w, w);
            for (int j = 0; j < w; j++)
            {
                int xx = flipLr ? w - j - 1 : j;
                row[xx] = TPixel.CreateTruncating(Math.Clamp(int.CreateTruncating(row[xx]) + residual[j], 0, max));
            }
        }
    }

    private void PredictInter<TPixel>(int plane, int x, int y, int w, int h, int candRow, int candCol)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        FrameHeader header = _header;

        // A copy: the block may be the current one.
        BlockInfo cand = At(candRow, candCol);
        bool isCompound = cand.Ref1 > IntraFrame;
        int interRound1 = isCompound ? Av1InterKernels.CompoundRound1 : 11;
        int interPostRound = 14 - (Av1InterKernels.Round0 + interRound1);
        bool isInterIntra = _b.Ref1 == IntraFrame && !_b.UseIntrabc;
        int predStride = Av1InterKernels.PredictionStride(w);
        int bits = _vectorBits;
        int max = (1 << _bitDepth) - 1;
        Span<TPixel> frame = Samples<TPixel>(_decoder.Current, plane, out int frameStride);
        if (plane == 0 && _motionMode == LocalWarp)
        {
            _localValid = WarpMotion.Estimate(_candList, _numSamples, _miRow, _miCol, _bw4, _bh4, _b.Mv0, _localWarpParams)
                && WarpMotion.SetupShear(_localWarpParams, out _, out _, out _, out _);
        }

        for (int refList = 0; refList < (isCompound ? 2 : 1); refList++)
        {
            int refFrame = refList == 0 ? cand.Ref0 : cand.Ref1;
            short[] preds = refList == 0 ? _preds0 : _preds1;
            bool globalMode = _b.YMode is GlobalMv or GlobalGlobalMv && refFrame > IntraFrame && header.GmType[refFrame] > Translation;
            int useWarp = 0;
            if (w >= 8 && h >= 8 && !header.ForceIntegerMv)
            {
                if (_motionMode == LocalWarp && _localValid)
                {
                    useWarp = 1;
                }
                else if (globalMode && !IsScaled(refFrame)
                    && WarpMotion.SetupShear(header.GmParams.AsSpan(refFrame * 6, 6), out _, out _, out _, out _))
                {
                    useWarp = 2;
                }
            }

            Mv mv = refList == 0 ? cand.Mv0 : cand.Mv1;
            VideoFrame reference;
            int refWidth;
            int refHeight;
            int limitWidth;
            int limitHeight;
            if (!_b.UseIntrabc)
            {
                RefPicture picture = _decoder.Reference(refFrame);
                reference = picture.Frame!;
                refWidth = picture.UpscaledWidth;
                refHeight = picture.FrameHeight;
                limitWidth = refWidth;
                limitHeight = refHeight;
            }
            else
            {
                reference = _decoder.Current;
                refWidth = header.FrameWidth;
                refHeight = header.FrameHeight;
                limitWidth = header.MiCols * 4;
                limitHeight = header.MiRows * 4;
            }

            int subX = plane > 0 ? _ssx : 0;
            int subY = plane > 0 ? _ssy : 0;
            Span<TPixel> source = Samples<TPixel>(reference, plane, out int stride);
            int lastX = ((limitWidth + subX) >> subX) - 1;
            int lastY = ((limitHeight + subY) >> subY) - 1;
            if (useWarp != 0)
            {
                ReadOnlySpan<int> parameters = useWarp == 1 ? _localWarpParams : header.GmParams.AsSpan(refFrame * 6, 6);
                for (int i8 = 0; i8 <= (h - 1) >> 3; i8++)
                {
                    for (int j8 = 0; j8 <= (w - 1) >> 3; j8++)
                    {
                        WarpMotion.Predict<TPixel>(
                            source, stride, lastX, lastY, parameters, subX, subY, x, y, i8, j8, w, h, interRound1, _scratch, preds, bits);
                    }
                }
            }
            else
            {
                InterPrediction.Scale(x, y, mv, subX, subY, refWidth, refHeight, header.FrameWidth, header.FrameHeight, out int startX, out int startY, out int stepX, out int stepY);
                // A whole-sample position of an unscaled reference, nothing to blend: the prediction is the samples themselves.
                if (bits != 0 && !isCompound && !isInterIntra && !_b.UseIntrabc && stepX == 1 << 10 && stepY == 1 << 10
                    && ((startX | startY) & 0x3C0) == 0)
                {
                    ReadOnlySpan<TPixel> window = InterPrediction.Window<TPixel>(
                        source, stride, lastX, lastY, startX >> 10, startY >> 10, w, h, _scratch, out int windowStride);
                    for (int i = 0; i < h; i++)
                    {
                        window.Slice(i * windowStride, w).CopyTo(frame.Slice(((y + i) * frameStride) + x, w));
                    }

                    if (_motionMode == Obmc)
                    {
                        OverlappedMotion<TPixel>(plane, w, h);
                    }

                    return;
                }

                InterPrediction.Predict<TPixel>(
                    source, stride, lastX, lastY, startX, startY, stepX, stepY, w, h, cand.InterpFilter1, cand.InterpFilter0, interRound1, _scratch, preds, bits);
            }
        }

        if (_compoundType == CompoundWedge && plane == 0)
        {
            Masks.Wedge(_miSize, _wedgeSign, _wedgeIndex, w, h, _mask);
        }
        else if (_compoundType == CompoundIntra)
        {
            Masks.InterIntra(_interIntraMode, w, h, _mask);
        }
        else if (_compoundType == CompoundDiffWtd && plane == 0)
        {
            Av1InterKernels.DifferenceMask(
                ref _preds0[0], ref _preds1[0], ref _mask[0], w, h, _maskType != 0, _bitDepth - 8 + interPostRound, bits);
        }

        // The block inside the plane, checked here for the kernels.
        ref TPixel destination = ref MemoryMarshal.GetReference(frame.Slice((y * frameStride) + x, ((h - 1) * frameStride) + w));
        if (!isCompound && !isInterIntra)
        {
            Av1InterKernels.Store(ref _preds0[0], ref destination, frameStride, w, h, max, bits);
        }
        else if (_compoundType == CompoundAverage || _compoundType == CompoundDistance)
        {
            int weight0 = 1;
            int weight1 = 1;
            int shift = 1 + interPostRound;
            if (_compoundType == CompoundDistance)
            {
                DistanceWeights(cand.Ref0, cand.Ref1, out weight0, out weight1);
                shift = 4 + interPostRound;
            }

            Av1InterKernels.Compound(
                ref _preds0[0], ref _preds1[0], ref Unsafe.NullRef<byte>(), 0, weight0, weight1, shift,
                ref destination, frameStride, w, h, max, bits);
        }
        else
        {
            byte[] mask = BlockMask(plane, w, h, isInterIntra, out int maskStride);
            if (isInterIntra)
            {
                Av1InterKernels.BlendOver(
                    ref _preds0[0], predStride, interPostRound, ref mask[0], maskStride, ref destination, frameStride, w, h, max, bits);
            }
            else
            {
                Av1InterKernels.Compound(
                    ref _preds0[0], ref _preds1[0], ref mask[0], maskStride, 0, 0, 6 + interPostRound,
                    ref destination, frameStride, w, h, max, bits);
            }
        }

        if (_motionMode == Obmc)
        {
            OverlappedMotion<TPixel>(plane, w, h);
        }
    }

    // The mask for one plane of the block: _mask itself, or its average over the luma samples of each chroma one.
    private byte[] BlockMask(int plane, int w, int h, bool interIntra, out int maskStride)
    {
        int subX = plane > 0 ? _ssx : 0;
        int subY = plane > 0 ? _ssy : 0;

        // Masks are stored with the luma width of the block they were made for.
        if ((subX == 0 && subY == 0) || (interIntra && !_wedgeInterIntra))
        {
            maskStride = w;
            return _mask;
        }

        maskStride = Av1InterKernels.PredictionStride(w);
        int lumaStride = w << subX;
        for (int y = 0; y < h; y++)
        {
            Span<byte> to = _blockMask.AsSpan(y * maskStride, w);
            ReadOnlySpan<byte> first = _mask.AsSpan((y << subY) * lumaStride, lumaStride);
            ReadOnlySpan<byte> second = subY == 0 ? first : _mask.AsSpan(((y << 1) + 1) * lumaStride, lumaStride);
            for (int x = 0; x < w; x++)
            {
                to[x] = (byte)(subY == 0
                    ? (first[2 * x] + first[(2 * x) + 1] + 1) >> 1
                    : (first[2 * x] + first[(2 * x) + 1] + second[2 * x] + second[(2 * x) + 1] + 2) >> 2);
            }
        }

        return _blockMask;
    }

    // Section 7.11.3.15.
    private void DistanceWeights(int ref0, int ref1, out int forward, out int backward)
    {
        int dist0 = Math.Clamp(Math.Abs(_decoder.RelativeDistanceTo(ref0)), 0, 31);
        int dist1 = Math.Clamp(Math.Abs(_decoder.RelativeDistanceTo(ref1)), 0, 31);
        int d0 = dist1;
        int d1 = dist0;
        int order = d0 <= d1 ? 1 : 0;
        ReadOnlySpan<byte> weight = [2, 3, 2, 5, 2, 7, 1, 31];
        ReadOnlySpan<byte> lookup = [9, 7, 11, 5, 12, 4, 13, 3];
        int i = 3;
        if (d0 != 0 && d1 != 0)
        {
            for (i = 0; i < 3; i++)
            {
                int c0 = weight[(i * 2) + order];
                int c1 = weight[(i * 2) + 1 - order];
                if (order != 0 ? d0 * c0 > d1 * c1 : d0 * c0 < d1 * c1)
                {
                    break;
                }
            }
        }

        forward = lookup[(i * 2) + order];
        backward = lookup[(i * 2) + 1 - order];
    }

    private static ReadOnlySpan<byte> ObmcMasks =>
    [
        45, 64,
        39, 50, 59, 64,
        36, 42, 48, 53, 57, 61, 64, 64,
        34, 37, 40, 43, 46, 49, 52, 54, 56, 58, 60, 61, 64, 64, 64, 64,
        33, 35, 36, 38, 40, 41, 43, 44, 45, 47, 48, 50, 51, 52, 53, 55, 56, 57, 58, 59, 60, 60, 61, 62, 64, 64, 64, 64, 64, 64, 64, 64,
    ];

    // Section 7.11.3.9.
    private void OverlappedMotion<TPixel>(int plane, int w, int h)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int subX = plane > 0 ? _ssx : 0;
        int subY = plane > 0 ? _ssy : 0;
        if (_availU && PlaneBlockSize(_miSize, plane) >= Block8x8)
        {
            int x4 = _miCol;
            int count = 0;
            int limit = Math.Min(4, (int)T.MiWidthLog2[_miSize]);
            while (count < limit && x4 < Math.Min(_miCols, _miCol + _bw4))
            {
                BlockInfo cand = At(_miRow - 1, x4 | 1);
                int step = Math.Clamp((int)T.Num4x4Wide[cand.MiSize], 2, 16);
                if (cand.Ref0 > IntraFrame)
                {
                    count++;
                    int predW = Math.Min(w, (step * 4) >> subX);
                    int predH = Math.Min(h >> 1, 32 >> subY);
                    PredictOverlap<TPixel>(plane, ref cand, (x4 * 4) >> subX, (_miRow * 4) >> subY, predW, predH, false);
                }

                x4 += step;
            }
        }

        if (_availL)
        {
            int y4 = _miRow;
            int count = 0;
            int limit = Math.Min(4, (int)T.MiHeightLog2[_miSize]);
            while (count < limit && y4 < Math.Min(_miRows, _miRow + _bh4))
            {
                BlockInfo cand = At(y4 | 1, _miCol - 1);
                int step = Math.Clamp((int)T.Num4x4High[cand.MiSize], 2, 16);
                if (cand.Ref0 > IntraFrame)
                {
                    count++;
                    int predW = Math.Min(w >> 1, 32 >> subX);
                    int predH = Math.Min(h, (step * 4) >> subY);
                    PredictOverlap<TPixel>(plane, ref cand, (_miCol * 4) >> subX, (y4 * 4) >> subY, predW, predH, true);
                }

                y4 += step;
            }
        }
    }

    private void PredictOverlap<TPixel>(int plane, ref BlockInfo cand, int predX, int predY, int predW, int predH, bool fromLeft)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int subX = plane > 0 ? _ssx : 0;
        int subY = plane > 0 ? _ssy : 0;
        RefPicture picture = _decoder.Reference(cand.Ref0);
        Span<TPixel> source = Samples<TPixel>(picture.Frame!, plane, out int stride);
        int lastX = ((picture.UpscaledWidth + subX) >> subX) - 1;
        int lastY = ((picture.FrameHeight + subY) >> subY) - 1;
        InterPrediction.Scale(
            predX, predY, cand.Mv0, subX, subY, picture.UpscaledWidth, picture.FrameHeight, _header.FrameWidth, _header.FrameHeight,
            out int startX, out int startY, out int stepX, out int stepY);
        InterPrediction.Predict<TPixel>(
            source, stride, lastX, lastY, startX, startY, stepX, stepY, predW, predH, cand.InterpFilter1, cand.InterpFilter0, 11, _scratch, _obmcPred, _vectorBits);

        int length = fromLeft ? predW : predH;
        ReadOnlySpan<byte> weights = ObmcMasks.Slice(length - 2, length);
        int maskStride = Av1InterKernels.PredictionStride(predW);
        for (int i = 0; i < predH; i++)
        {
            Span<byte> row = _blockMask.AsSpan(i * maskStride, predW);
            if (fromLeft)
            {
                weights[..predW].CopyTo(row);
            }
            else
            {
                row.Fill(weights[i]);
            }
        }

        Span<TPixel> frame = Samples<TPixel>(_decoder.Current, plane, out int frameStride);
        Av1InterKernels.BlendOver(
            ref _obmcPred[0], maskStride, 0, ref _blockMask[0], maskStride,
            ref MemoryMarshal.GetReference(frame.Slice((predY * frameStride) + predX, ((predH - 1) * frameStride) + predW)),
            frameStride, predW, predH, (1 << _bitDepth) - 1, _vectorBits);
    }
}
