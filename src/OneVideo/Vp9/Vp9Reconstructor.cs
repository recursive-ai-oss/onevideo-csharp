using System.Numerics;
using static RecursiveAI.OneVideo.Vp9.Vp9Constants;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// Predicts the blocks of parsed superblock rows and adds their residual (VP9 specification 8.5 and 8.6). Holds scratch
/// buffers, so one instance serves one thread.
/// </summary>
internal sealed class Vp9Reconstructor
{
    private readonly Vp9InterPrediction _inter = new();
    private readonly Vp9InverseTransform _transform = new();

    // Dequantized coefficients of one transform block, row by row; all zero between blocks.
    private readonly int[] _coefficients = new int[1024];

    private Vp9FrameJob _job = null!;
    private Vp9Segment _segment = null!;
    private int[] _tokens = [];
    private int _chunk;
    private int _token;

    // The block being reconstructed.
    private Vp9ModeInfo _block;
    private int _miRow;
    private int _miColumn;

    public void ReconstructRow(Vp9FrameJob job, int superblockRow, int tileColumn)
    {
        if (job.Header.BitDepth == 8)
        {
            Row<byte>(job, superblockRow, tileColumn);
        }
        else
        {
            Row<ushort>(job, superblockRow, tileColumn);
        }
    }

    private void Row<TPixel>(Vp9FrameJob job, int superblockRow, int tileColumn)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        _job = job;
        Vp9Segment segment = job.Segment(superblockRow, tileColumn);
        _segment = segment;
        _tokens = [];
        _chunk = 0;
        _token = 0;
        int columnStart = Vp9TileDecoder.TileOffset(tileColumn, job.MiColumns, job.Header.TileColumnsLog2);
        for (int i = 0; i < segment.BlockCount; i++)
        {
            int packed = segment.Blocks[i];
            _miRow = packed & 0x3fff;
            _miColumn = (packed >> 14) & 0x3fff;
            _block = job.Info[(_miRow * job.MiColumns) + _miColumn];
            if (_block.Blank)
            {
                Blank<TPixel>();
            }
            else
            {
                Block<TPixel>((packed & Vp9Segment.Coded) != 0, columnStart);
            }
        }

        _job = null!;
        _segment = null!;
    }

    private void Blank<TPixel>()
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        for (int plane = 0; plane < 3; plane++)
        {
            int shift = plane > 0 ? 1 : 0;
            ref readonly Vp9Plane target = ref _job.Planes[plane];
            Span<TPixel> samples = target.Samples<TPixel>();
            for (int y = 0; y < 64 >> shift; y++)
            {
                samples.Slice(((((_miRow * 8) >> shift) + y) * target.Stride) + ((_miColumn * 8) >> shift), 64 >> shift).Fill(TPixel.CreateTruncating(1 << (_job.Header.BitDepth - 1)));
            }
        }
    }

    private void Block<TPixel>(bool coded, int columnStart)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        bool isInter = _block.Ref0 > IntraFrame;
        int blockSize = _block.Size;
        int size = Math.Max(blockSize, Block8x8);
        for (int plane = 0; plane < 3; plane++)
        {
            int shift = plane > 0 ? 1 : 0;
            int planeSize = plane > 0 ? Vp9Tables.SubsampledSize[(size * 4) + 3] : size;
            int wide = Vp9Tables.Num4x4Wide[planeSize];
            int high = Vp9Tables.Num4x4High[planeSize];
            int baseX = (_miColumn * 8) >> shift;
            int baseY = (_miRow * 8) >> shift;

            if (isInter)
            {
                if (blockSize < Block8x8)
                {
                    for (int y = 0; y < high; y++)
                    {
                        for (int x = 0; x < wide; x++)
                        {
                            PredictInter<TPixel>(plane, baseX + (4 * x), baseY + (4 * y), 4, 4, (y * wide) + x);
                        }
                    }
                }
                else
                {
                    PredictInter<TPixel>(plane, baseX, baseY, wide * 4, high * 4, 0);
                }

                if (!coded)
                {
                    continue;
                }
            }

            int txSize = plane > 0 ? Vp9TileDecoder.UvTxSize(blockSize, _block.TxSize) : _block.TxSize;
            int step = 1 << txSize;
            int maxX = (_job.MiColumns * 8) >> shift;
            int maxY = (_job.MiRows * 8) >> shift;
            int blockIndex = 0;
            for (int y = 0; y < high; y += step)
            {
                for (int x = 0; x < wide; x += step, blockIndex++)
                {
                    int startX = baseX + (4 * x);
                    int startY = baseY + (4 * y);
                    if (startX >= maxX || startY >= maxY)
                    {
                        continue;
                    }

                    if (!isInter)
                    {
                        bool haveLeft = _miColumn > columnStart || x > 0;
                        PredictIntra<TPixel>(plane, startX, startY, haveLeft, _miRow > 0 || y > 0, x + step < wide, txSize, blockIndex);
                    }

                    if (coded)
                    {
                        Residual<TPixel>(plane, startX, startY, txSize, blockIndex);
                    }
                }
            }
        }
    }

    private void PredictIntra<TPixel>(int plane, int x, int y, bool haveLeft, bool haveAbove, bool notOnRight, int txSize, int blockIndex)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        int mode = plane > 0 ? _block.UvMode : _block.Size >= Block8x8 ? _block.YMode : _block.SubModes[blockIndex];
        int shift = plane > 0 ? 1 : 0;
        ref readonly Vp9Plane target = ref _job.Planes[plane];
        Vp9IntraPrediction.Predict(
            target.Samples<TPixel>(),
            target.Stride,
            x,
            y,
            txSize + 2,
            mode,
            haveLeft,
            haveAbove,
            notOnRight,
            ((_job.MiColumns * 8) >> shift) - 1,
            ((_job.MiRows * 8) >> shift) - 1,
            _job.Header.BitDepth);
    }

    private void Residual<TPixel>(int plane, int x, int y, int txSize, int blockIndex)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        // The parser's rule for going to the next chunk.
        if (_tokens.Length - _token < Vp9TokenPool.Reserve)
        {
            _tokens = _segment.Chunks[_chunk++];
            _token = 0;
        }

        int[] tokens = _tokens;
        int count = tokens[_token++];
        if (count == 0)
        {
            return;
        }

        Vp9FrameHeader header = _job.Header;
        int qIndex = header.BaseQIndex;
        if (header.SegmentFeatureActive(_block.SegmentId, SegLevelAltQ))
        {
            int data = header.SegmentFeature(_block.SegmentId, SegLevelAltQ);
            qIndex = Math.Clamp(header.SegmentationAbsoluteValues ? data : header.BaseQIndex + data, 0, 255);
        }

        int depth = ((header.BitDepth - 8) >> 1) * 256;
        int dcQ = Vp9Tables.DcQLookup[depth + Math.Clamp(qIndex + (plane == 0 ? header.DeltaYDc : header.DeltaUvDc), 0, 255)];
        int acQ = Vp9Tables.AcQLookup[depth + Math.Clamp(qIndex + (plane == 0 ? 0 : header.DeltaUvAc), 0, 255)];
        int denominator = txSize == Tx32x32 ? 2 : 1;
        int log2 = txSize + 2;
        int transformType = Vp9TileDecoder.TransformType(_block, plane, txSize, blockIndex, header.Lossless);

        int last = 0;
        foreach (int token in tokens.AsSpan(_token, count))
        {
            int position = token & 1023;
            _coefficients[position] = (int)((long)(token >> 10) * (position == 0 ? dcQ : acQ) / denominator);
            last = Math.Max(last, position);
        }

        _token += count;
        ref readonly Vp9Plane target = ref _job.Planes[plane];
        _transform.Reconstruct(
            _coefficients,
            (last >> log2) + 1,
            last == 0,
            log2,
            transformType,
            header.Lossless,
            target.Samples<TPixel>()[((y * target.Stride) + x)..],
            target.Stride,
            header.BitDepth);
    }

    private void PredictInter<TPixel>(int plane, int x, int y, int width, int height, int blockIndex)
        where TPixel : unmanaged, IBinaryInteger<TPixel>
    {
        ref readonly Vp9Plane target = ref _job.Planes[plane];
        Span<TPixel> destination = target.Samples<TPixel>()[((y * target.Stride) + x)..];
        int lists = _block.Ref1 > IntraFrame ? 2 : 1;
        for (int list = 0; list < lists; list++)
        {
            Vp9Reference reference = _job.References[(list == 0 ? _block.Ref0 : _block.Ref1) - LastFrame];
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
                source.Samples<TPixel>(),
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
                _job.Header.BitDepth,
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

        if (plane == 0 || _block.Size >= Block8x8)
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
        int high = Vp9Tables.Num8x8High[_block.Size];
        int wide = Vp9Tables.Num8x8Wide[_block.Size];
        int toTop = -(_miRow * 8 * 16) >> shift;
        int toBottom = ((_job.MiRows - high - _miRow) * 8 * 16) >> shift;
        int toLeft = -(_miColumn * 8 * 16) >> shift;
        int toRight = ((_job.MiColumns - wide - _miColumn) * 8 * 16) >> shift;
        int spelLeft = (4 + ((wide * 8) >> shift)) << 4;
        int spelTop = (4 + ((high * 8) >> shift)) << 4;
        return (
            Math.Clamp((2 * mv.Row) >> shift, toTop - spelTop, toBottom + spelTop - 16),
            Math.Clamp((2 * mv.Col) >> shift, toLeft - spelLeft, toRight + spelLeft - 16));
    }
}
