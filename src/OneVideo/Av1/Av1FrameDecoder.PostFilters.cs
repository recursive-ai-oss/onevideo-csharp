using RecursiveAI.OneVideo.Av1.PostFilter;
using Grain = RecursiveAI.OneVideo.Av1.PostFilter.FilmGrainParams;

namespace RecursiveAI.OneVideo.Av1;

// The stages after deblocking (sections 7.15 to 7.18): which run, on which frames.
internal sealed partial class Av1FrameDecoder
{
    private readonly FilmGrain _filmGrain = new();
    private bool[] _skips = [];
    private readonly byte[][] _grainPoints = [new byte[16], new byte[16], new byte[16], new byte[16], new byte[16], new byte[16]];
    private readonly byte[][] _grainCoefficients = [new byte[25], new byte[25], new byte[25]];

    // Takes the deblocked frame and returns LrFrame, the one that is kept as a reference and output. Takes over the reference to
    // the input and gives the caller one to the result.
    private VideoFrame PostFilter(VideoFrame current)
    {
        FrameHeader h = Header;
        VideoFrame cdef = current.AddRef();
        VideoFrame? upscaledCurrent = null;
        VideoFrame? upscaledCdef = null;
        try
        {
            if (h.CdefBits != 0 || h.CdefYPriStrength[0] != 0 || h.CdefYSecStrength[0] != 0 || h.CdefUvPriStrength[0] != 0
                || h.CdefUvSecStrength[0] != 0)
            {
                VideoFrame output = _pool.Rent(current.Format, clear: false);
                cdef.Dispose();
                cdef = output;
                ApplyCdef(current, output);
            }

            if (h.UseSuperres)
            {
                SuperresParams superres = new(h.FrameWidth, h.UpscaledWidth, h.FrameHeight);
                VideoFrameFormat format = current.Format with { Width = (h.UpscaledWidth + 127) & ~127 };
                upscaledCdef = _pool.Rent(format, clear: false);
                SuperresUpscaler.Apply(superres, cdef, upscaledCdef);
                if (h.UsesLr)
                {
                    upscaledCurrent = _pool.Rent(format, clear: false);
                    SuperresUpscaler.Apply(superres, current, upscaledCurrent);
                }
            }
            else
            {
                upscaledCdef = cdef.AddRef();
                upscaledCurrent = current.AddRef();
            }

            if (!h.UsesLr)
            {
                return upscaledCdef.AddRef();
            }

            VideoFrame restored = _pool.Rent(upscaledCdef.Format, clear: false);
            LoopRestorationParams restoration = new()
            {
                UpscaledWidth = h.UpscaledWidth,
                FrameHeight = h.FrameHeight,
                Y = RestorationPlane(0),
                U = Sequence.MonoChrome ? default : RestorationPlane(1),
                V = Sequence.MonoChrome ? default : RestorationPlane(2),
            };
            LoopRestoration.Apply(restoration, upscaledCurrent!, upscaledCdef, restored);
            return restored;
        }
        finally
        {
            cdef.Dispose();
            upscaledCurrent?.Dispose();
            upscaledCdef?.Dispose();
            current.Dispose();
        }
    }

    private LoopRestorationPlane RestorationPlane(int plane) => new()
    {
        FrameRestorationType = (LoopRestorationType)Header.FrameRestorationType[plane],
        LoopRestorationSize = Header.LoopRestorationSize[plane],
        Units = Blocks.LrUnits[plane],
        UnitStride = Blocks.LrUnitCols[plane],
    };

    private void ApplyCdef(VideoFrame current, VideoFrame output)
    {
        FrameHeader h = Header;
        int count = h.MiCols * h.MiRows;
        if (_skips.Length < count)
        {
            _skips = new bool[count];
        }

        for (int row = 0; row < h.MiRows; row++)
        {
            for (int col = 0; col < h.MiCols; col++)
            {
                _skips[(row * h.MiCols) + col] = Blocks.At(row, col).Skip;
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
            CdefIdx = Blocks.CdefIdx,
            CdefIdxStride = Blocks.CdefStride,
            Skips = _skips,
            SkipsStride = h.MiCols,
        };
        Cdef.Apply(parameters, current, output);
    }

    // A frame to hand out: the decoded one, or a copy with film grain (section 7.18.3).
    private VideoFrame Present(VideoFrame frame)
    {
        FrameHeader h = Header;
        ref global::RecursiveAI.OneVideo.Av1.FilmGrainParams g = ref h.FilmGrain;
        if (!g.ApplyGrain)
        {
            return frame.ShareBuffer();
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
            MatrixCoefficients = Sequence.MatrixCoefficients,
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
        return grained;
    }
}
