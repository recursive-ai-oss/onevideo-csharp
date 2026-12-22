using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

// Calls into the prediction and reconstruction kernels: VP9 specification 8.5 and 8.6.
internal sealed partial class Vp9TileDecoder
{
    private readonly Vp9InterPrediction _inter = new();
    private readonly Vp9InverseTransform _transform = new();

    private void PredictIntra(int plane, int x, int y, bool haveLeft, bool haveAbove, bool notOnRight, int txSize, int blockIndex)
    {
        int mode = plane > 0 ? _uvMode : _size >= Block8x8 ? _block.YMode : _block.SubModes[blockIndex];
        int shift = plane > 0 ? 1 : 0;
        ref readonly Vp9Plane target = ref _frame.Planes[plane];
        Vp9IntraPrediction.Predict(
            target.Samples<byte>(),
            target.Stride,
            x,
            y,
            txSize + 2,
            mode,
            haveLeft,
            haveAbove,
            notOnRight,
            ((_frame.MiColumns * 8) >> shift) - 1,
            ((_frame.MiRows * 8) >> shift) - 1,
            Vp9FrameState.BitDepth);
    }

    private void PredictInter(int plane, int x, int y, int width, int height, int blockIndex)
    {
        ref readonly Vp9Plane target = ref _frame.Planes[plane];
        Span<byte> destination = target.Samples<byte>()[((y * target.Stride) + x)..];
        int lists = _block.Ref1 > IntraFrame ? 2 : 1;
        for (int list = 0; list < lists; list++)
        {
            Vp9Reference reference = _frame.References[(list == 0 ? _block.Ref0 : _block.Ref1) - LastFrame];
            if (!reference.Usable)
            {
                throw new VideoDataException("A reference picture too different in size to predict from.");
            }

            (int row, int column) = ClampForPrediction(SelectMv(plane, list, blockIndex), plane);

            // Motion vector scaling (8.5.2.3).
            int shift = plane > 0 ? 1 : 0;
            long xScale = reference.XScale;
            long yScale = reference.YScale;
            int fractionX = (int)((16 * (x << shift) * xScale) >> 14) & 15;
            int fractionY = (int)((16 * (y << shift) * yScale) >> 14) & 15;
            int startX = (int)((((x * xScale) >> 14) << 4) + ((column * xScale) >> 14) + fractionX);
            int startY = (int)((((y * yScale) >> 14) << 4) + ((row * yScale) >> 14) + fractionY);

            ref readonly Vp9Plane source = ref reference.Planes[plane];
            _inter.Predict(
                source.Samples<byte>(),
                source.Stride,
                ((reference.Width + shift) >> shift) - 1,
                ((reference.Height + shift) >> shift) - 1,
                startX,
                startY,
                (int)((16 * xScale) >> 14),
                (int)((16 * yScale) >> 14),
                width,
                height,
                _block.InterpFilter,
                Vp9FrameState.BitDepth,
                destination,
                target.Stride,
                average: list == 1);
        }
    }

    // Motion vector selection (8.5.2.1): a 4:2:0 chroma block of a sub8x8 block takes the average of the four.
    private Vp9Mv SelectMv(int plane, int list, int blockIndex)
    {
        Span<Vp9Mv> mvs = _block.Mvs0;
        if (list == 1)
        {
            mvs = _block.Mvs1;
        }

        if (plane == 0 || _size >= Block8x8)
        {
            return mvs[blockIndex];
        }

        return new Vp9Mv(
            (short)RoundQuarter(mvs[0].Row + mvs[1].Row + mvs[2].Row + mvs[3].Row),
            (short)RoundQuarter(mvs[0].Col + mvs[1].Col + mvs[2].Col + mvs[3].Col));

        static int RoundQuarter(int value) => (value < 0 ? value - 2 : value + 2) / 4;
    }

    // Motion vector clamping (8.5.2.2): into sixteenths of a sample of the plane, not too far outside the frame.
    private (int Row, int Column) ClampForPrediction(Vp9Mv mv, int plane)
    {
        int shift = plane > 0 ? 1 : 0;
        int high = Vp9Tables.Num8x8High[_size];
        int wide = Vp9Tables.Num8x8Wide[_size];
        int toTop = -(_miRow * 8 * 16) >> shift;
        int toBottom = ((_frame.MiRows - high - _miRow) * 8 * 16) >> shift;
        int toLeft = -(_miColumn * 8 * 16) >> shift;
        int toRight = ((_frame.MiColumns - wide - _miColumn) * 8 * 16) >> shift;
        int spelLeft = (4 + ((wide * 8) >> shift)) << 4;
        int spelTop = (4 + ((high * 8) >> shift)) << 4;
        return (
            Math.Clamp((2 * mv.Row) >> shift, toTop - spelTop, toBottom + spelTop - 16),
            Math.Clamp((2 * mv.Col) >> shift, toLeft - spelLeft, toRight + spelLeft - 16));
    }

    private void Reconstruct(int plane, int x, int y, int txSize)
    {
        ref readonly Vp9Plane target = ref _frame.Planes[plane];
        _transform.Reconstruct(
            _coefficients,
            _nonzeroRows,
            txSize + 2,
            _transformType,
            _header.Lossless,
            target.Samples<byte>()[((y * target.Stride) + x)..],
            target.Stride,
            Vp9FrameState.BitDepth);
    }
}
