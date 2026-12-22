using RecursiveAI.OneVideo.Av1.PostFilter;
using Grain = RecursiveAI.OneVideo.Av1.PostFilter.FilmGrainParams;

namespace RecursiveAI.OneVideo.Av1;

// The loop filter and the stages after it (sections 7.14 to 7.18), a row at a time.
internal sealed partial class Av1FrameDecoder
{
    private readonly FilmGrain _filmGrain = new();
    private readonly byte[][] _grainPoints = [new byte[16], new byte[16], new byte[16], new byte[16], new byte[16], new byte[16]];
    private readonly byte[][] _grainCoefficients = [new byte[25], new byte[25], new byte[25]];

    private static void Deblock(Av1FrameJob job, int band)
    {
        FrameHeader h = job.Header;
        int end = Math.Min(h.MiRows, (band + 1) * 16);
        if (job.Sequence.BitDepth > 8)
        {
            LoopFilter.ApplyRows<ushort>(h, job.Sequence, job.Blocks, job.Current!, Kernels.Av1InterKernels.VectorBits, band * 16, end);
        }
        else
        {
            LoopFilter.ApplyRows<byte>(h, job.Sequence, job.Blocks, job.Current!, Kernels.Av1InterKernels.VectorBits, band * 16, end);
        }
    }

    private static void Enhance(Av1FrameJob job, int band)
    {
        FrameHeader h = job.Header;
        if (job.UseCdef)
        {
            for (int row = band * 16; row < Math.Min(h.MiRows, (band + 1) * 16); row++)
            {
                for (int col = 0; col < h.MiCols; col++)
                {
                    job.Skips[(row * h.MiCols) + col] = job.Blocks.At(row, col).Skip;
                }
            }

            CdefParams parameters = new()
            {
                FrameWidth = h.FrameWidth,
                FrameHeight = h.FrameHeight,
                CdefDamping = h.CdefDamping,
                CdefYPriStrength = h.CdefYPriStrength,
                CdefYSecStrength = h.CdefYSecStrength,
                CdefUvPriStrength = h.CdefUvPriStrength,
                CdefUvSecStrength = h.CdefUvSecStrength,
                CdefIdx = job.Blocks.CdefIdx,
                CdefIdxStride = job.Blocks.CdefStride,
                Skips = job.Skips,
                SkipsStride = h.MiCols,
            };
            Cdef.ApplyRow(parameters, job.Current!, job.Cdef!, band);
        }

        if (h.UseSuperres)
        {
            Upscale(job, job.Cdef!, job.UpscaledCdef!, band);
            if (h.UsesLr)
            {
                Upscale(job, job.Current!, job.UpscaledCurrent!, band);
            }
        }
    }

    private static void Upscale(Av1FrameJob job, VideoFrame input, VideoFrame output, int band)
    {
        FrameHeader h = job.Header;
        SuperresParams superres = new(h.FrameWidth, h.UpscaledWidth, h.FrameHeight);
        for (int plane = 0; plane < job.Sequence.NumPlanes; plane++)
        {
            int height = SuperresUpscaler.PlaneHeight(superres, input, (VideoPlane)plane);
            int rows = 64 >> (plane == 0 ? 0 : job.Sequence.SubsamplingY);
            int first = Math.Min(height, band * rows);
            SuperresUpscaler.ApplyRows(superres, input, output, (VideoPlane)plane, first, Math.Min(rows, height - first));
        }
    }

    private static void Restore(Av1FrameJob job, int stripe)
    {
        FrameHeader h = job.Header;
        LoopRestorationParams restoration = new()
        {
            UpscaledWidth = h.UpscaledWidth,
            FrameHeight = h.FrameHeight,
            Y = RestorationPlane(job, 0),
            U = job.Sequence.MonoChrome ? default : RestorationPlane(job, 1),
            V = job.Sequence.MonoChrome ? default : RestorationPlane(job, 2),
        };
        LoopRestoration.ApplyStripe(restoration, job.UpscaledCurrent!, job.UpscaledCdef!, job.Restored!, stripe);
    }

    private static LoopRestorationPlane RestorationPlane(Av1FrameJob job, int plane) => new()
    {
        FrameRestorationType = (LoopRestorationType)job.Header.FrameRestorationType[plane],
        LoopRestorationSize = job.Header.LoopRestorationSize[plane],
        Units = job.Blocks.LrUnits[plane],
        UnitStride = job.Blocks.LrUnitCols[plane],
    };

    // A frame to hand out: the decoded one, or a copy with film grain (section 7.18.3).
    private VideoFrame Present(Av1Output output)
    {
        VideoFrame frame = output.Frame!;
        ref global::RecursiveAI.OneVideo.Av1.FilmGrainParams g = ref output.Grain;
        if (!g.ApplyGrain)
        {
            output.Frame = null;
            frame.Timestamp = output.Timestamp;
            frame.Duration = output.Duration;
            return frame;
        }

        ((ReadOnlySpan<byte>)g.PointYValue).CopyTo(_grainPoints[0]);
        ((ReadOnlySpan<byte>)g.PointYScaling).CopyTo(_grainPoints[1]);
        ((ReadOnlySpan<byte>)g.PointCbValue).CopyTo(_grainPoints[2]);
        ((ReadOnlySpan<byte>)g.PointCbScaling).CopyTo(_grainPoints[3]);
        ((ReadOnlySpan<byte>)g.PointCrValue).CopyTo(_grainPoints[4]);
        ((ReadOnlySpan<byte>)g.PointCrScaling).CopyTo(_grainPoints[5]);
        ((ReadOnlySpan<byte>)g.ArCoeffsYPlus128).CopyTo(_grainCoefficients[0]);
        ((ReadOnlySpan<byte>)g.ArCoeffsCbPlus128).CopyTo(_grainCoefficients[1]);
        ((ReadOnlySpan<byte>)g.ArCoeffsCrPlus128).CopyTo(_grainCoefficients[2]);
        Grain parameters = new()
        {
            Width = frame.Visible.Width,
            Height = frame.Visible.Height,
            GrainSeed = (ushort)g.GrainSeed,
            NumYPoints = g.NumYPoints,
            PointYValue = _grainPoints[0],
            PointYScaling = _grainPoints[1],
            ChromaScalingFromLuma = g.ChromaScalingFromLuma,
            NumCbPoints = g.NumCbPoints,
            PointCbValue = _grainPoints[2],
            PointCbScaling = _grainPoints[3],
            NumCrPoints = g.NumCrPoints,
            PointCrValue = _grainPoints[4],
            PointCrScaling = _grainPoints[5],
            GrainScalingMinus8 = g.GrainScalingMinus8,
            ArCoeffLag = g.ArCoeffLag,
            ArCoeffsYPlus128 = _grainCoefficients[0],
            ArCoeffsCbPlus128 = _grainCoefficients[1],
            ArCoeffsCrPlus128 = _grainCoefficients[2],
            ArCoeffShiftMinus6 = g.ArCoeffShiftMinus6,
            GrainScaleShift = g.GrainScaleShift,
            CbMult = g.CbMult,
            CbLumaMult = g.CbLumaMult,
            CbOffset = g.CbOffset,
            CrMult = g.CrMult,
            CrLumaMult = g.CrLumaMult,
            CrOffset = g.CrOffset,
            OverlapFlag = g.OverlapFlag,
            ClipToRestrictedRange = g.ClipToRestrictedRange,
            MatrixCoefficients = output.Matrix,
        };
        VideoFrame grained = _pool.Rent(frame.Format, clear: false);
        try
        {
            _filmGrain.Apply(parameters, frame, grained);
        }
        catch
        {
            grained.Dispose();
            throw;
        }

        grained.SetVisible(frame.Visible);
        grained.Color = frame.Color;
        grained.PixelAspectRatio = frame.PixelAspectRatio;
        grained.Timestamp = output.Timestamp;
        grained.Duration = output.Duration;
        return grained;
    }
}
