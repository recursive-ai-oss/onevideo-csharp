using System.Runtime.ExceptionServices;
using RecursiveAI.OneVideo.Av1.PostFilter;
using Grain = RecursiveAI.OneVideo.Av1.PostFilter.FilmGrainParams;

namespace RecursiveAI.OneVideo.Av1;

/// <summary>
/// The film grain (section 7.18.3) of one shown frame: a copy of a decoded picture with noise added, so that reference
/// pictures stay free of it. The calling thread fills it; the progress fields are guarded by the decoder's lock. Jobs are
/// reused.
/// </summary>
internal sealed class Av1GrainJob
{
    /// <summary>The luma rows of one unit, in stripes of 32.</summary>
    public const int StripesPerUnit = 2;

    public readonly FilmGrain Filter = new();
    public readonly byte[][] Points = [new byte[16], new byte[16], new byte[16], new byte[16], new byte[16], new byte[16]];
    public readonly byte[][] Coefficients = [new byte[25], new byte[25], new byte[25]];
    public Grain Parameters;
    public RefPicture Picture = null!;

    /// <summary>The decoded frame, which the output owns.</summary>
    public VideoFrame Source = null!;

    /// <summary>The frame with grain, until it is handed out.</summary>
    public VideoFrame? Target;

    public bool PrepareTaken;
    public bool Prepared;
    public int Stripes;
    public int NextStripe;
    public int DoneStripes;
    public int Running;
    public Exception? Fault;
}

// Film grain runs on the decoding threads: one unit prepares the grain and then stripes are added in any order, each as soon
// as the rows of the picture it reads are final.
internal sealed partial class Av1FrameDecoder
{
    // Shown frames whose grain is not finished, oldest first.
    private readonly List<Av1GrainJob> _grainJobs = new(32);
    private readonly Stack<Av1GrainJob> _freeGrainJobs = new(32);
    private FilmGrainScratch?[] _grainScratch = [];

    // Takes the frame for the grain here, so that running out of frame memory is the calling thread's error.
    private void StartGrain(Av1Output output)
    {
        VideoFrame frame = output.Frame!;
        ref FilmGrainParams g = ref output.Grain;
        Av1GrainJob job = _freeGrainJobs.Count > 0 ? _freeGrainJobs.Pop() : new Av1GrainJob();
        ((ReadOnlySpan<byte>)g.PointYValue).CopyTo(job.Points[0]);
        ((ReadOnlySpan<byte>)g.PointYScaling).CopyTo(job.Points[1]);
        ((ReadOnlySpan<byte>)g.PointCbValue).CopyTo(job.Points[2]);
        ((ReadOnlySpan<byte>)g.PointCbScaling).CopyTo(job.Points[3]);
        ((ReadOnlySpan<byte>)g.PointCrValue).CopyTo(job.Points[4]);
        ((ReadOnlySpan<byte>)g.PointCrScaling).CopyTo(job.Points[5]);
        ((ReadOnlySpan<byte>)g.ArCoeffsYPlus128).CopyTo(job.Coefficients[0]);
        ((ReadOnlySpan<byte>)g.ArCoeffsCbPlus128).CopyTo(job.Coefficients[1]);
        ((ReadOnlySpan<byte>)g.ArCoeffsCrPlus128).CopyTo(job.Coefficients[2]);
        job.Parameters = new()
        {
            Width = frame.Visible.Width,
            Height = frame.Visible.Height,
            GrainSeed = (ushort)g.GrainSeed,
            NumYPoints = g.NumYPoints,
            PointYValue = job.Points[0],
            PointYScaling = job.Points[1],
            ChromaScalingFromLuma = g.ChromaScalingFromLuma,
            NumCbPoints = g.NumCbPoints,
            PointCbValue = job.Points[2],
            PointCbScaling = job.Points[3],
            NumCrPoints = g.NumCrPoints,
            PointCrValue = job.Points[4],
            PointCrScaling = job.Points[5],
            GrainScalingMinus8 = g.GrainScalingMinus8,
            ArCoeffLag = g.ArCoeffLag,
            ArCoeffsYPlus128 = job.Coefficients[0],
            ArCoeffsCbPlus128 = job.Coefficients[1],
            ArCoeffsCrPlus128 = job.Coefficients[2],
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
        job.Picture = output.Picture;
        job.Source = frame;
        job.Target = _pool.Rent(frame.Format, clear: false);
        job.PrepareTaken = job.Prepared = false;
        job.Stripes = FilmGrain.StripeCount(frame.Visible.Height);
        job.NextStripe = job.DoneStripes = job.Running = 0;
        job.Fault = null;
        output.GrainJob = job;
        if (_grainScratch.Length == 0)
        {
            _grainScratch = new FilmGrainScratch?[_threads.Count];
        }

        lock (_threads.Sync)
        {
            _grainJobs.Add(job);
        }
    }

    // Whether everything a queued output waits for has happened. Under the lock.
    private static bool IsReady(Av1Output output) =>
        output.Picture.Job is null && (output.GrainJob is not { } grain || grain.DoneStripes == grain.Stripes);

    // Under the lock.
    private bool TryTakeGrain(out Av1Unit unit)
    {
        foreach (Av1GrainJob job in _grainJobs)
        {
            if (!job.PrepareTaken)
            {
                job.PrepareTaken = true;
                job.Running++;
                unit = new Av1Unit(Av1Stage.PrepareGrain, null!, 0, 0, job);
                return true;
            }

            int stripe = job.NextStripe;
            if (job.Prepared && stripe < job.Stripes
                && job.Picture.FinalRows >= Math.Min((stripe + Av1GrainJob.StripesPerUnit) * 32, job.Parameters.Height))
            {
                job.NextStripe = Math.Min(job.Stripes, stripe + Av1GrainJob.StripesPerUnit);
                job.Running++;
                unit = new Av1Unit(Av1Stage.AddGrain, null!, stripe, 0, job);
                return true;
            }
        }

        unit = default;
        return false;
    }

    private void RunGrain(in Av1Unit unit, int worker)
    {
        Av1GrainJob job = unit.Grain!;
        try
        {
            if (unit.Stage == Av1Stage.PrepareGrain)
            {
                job.Filter.Prepare(job.Parameters, job.Source.Format.BitDepth, job.Source.Format.Subsampling == ChromaSubsampling.Monochrome);
            }
            else
            {
                job.Filter.ApplyStripes(
                    job.Source,
                    job.Target!,
                    unit.Row,
                    Math.Min(Av1GrainJob.StripesPerUnit, job.Stripes - unit.Row),
                    _grainScratch[worker] ??= new FilmGrainScratch());
            }
        }
#pragma warning disable CA1031 // A worker must not die with its unit unfinished: the error goes to the caller with the picture.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            Exception fault = exception is IndexOutOfRangeException or ArgumentException
                ? new VideoDataException("Invalid AV1 film grain.")
                : exception;
            Interlocked.CompareExchange(ref job.Fault, fault, null);
        }
    }

    // Under the lock.
    private void CompleteGrain(in Av1Unit unit)
    {
        Av1GrainJob job = unit.Grain!;
        job.Running--;
        if (unit.Stage == Av1Stage.PrepareGrain)
        {
            job.Prepared = true;
        }
        else
        {
            job.DoneStripes += Math.Min(Av1GrainJob.StripesPerUnit, job.Stripes - unit.Row);
        }

        if (job.Fault is not null)
        {
            // No more stripes; the frame is ready, to fail, once those running are done.
            job.NextStripe = job.Stripes;
            job.DoneStripes = job.Running == 0 ? job.Stripes : 0;
        }

        if (job.DoneStripes == job.Stripes)
        {
            _grainJobs.Remove(job);
        }
    }

    // Stops the grain of an output that is going away, finished or not.
    private void ReleaseGrain(Av1Output output)
    {
        if (output.GrainJob is not { } job)
        {
            return;
        }

        lock (_threads.Sync)
        {
            _grainJobs.Remove(job);
        }

        _threads.WaitUntil(job, static job => job.Running == 0);
        job.Target?.Dispose();
        job.Target = null;
        job.Source = null!;
        job.Picture = null!;
        output.GrainJob = null;
        _freeGrainJobs.Push(job);
    }

    // A frame to hand out: the decoded one, or the copy with film grain.
    private static VideoFrame Present(Av1Output output)
    {
        VideoFrame source = output.Frame!;
        VideoFrame frame;
        if (output.GrainJob is { } job)
        {
            if (job.Fault is { } fault)
            {
                ExceptionDispatchInfo.Throw(fault);
            }

            frame = job.Target!;
            job.Target = null;
            frame.SetVisible(source.Visible);
            frame.Color = source.Color;
            frame.PixelAspectRatio = source.PixelAspectRatio;
        }
        else
        {
            frame = source;
            output.Frame = null;
        }

        frame.Timestamp = output.Timestamp;
        frame.Duration = output.Duration;
        return frame;
    }
}
