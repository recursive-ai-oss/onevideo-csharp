using RecursiveAI.OneVideo.Av1.PostFilter;

namespace RecursiveAI.OneVideo.Tests.Av1.PostFilter;

/// <summary>Frames for the post-filter tests, addressed one sample at a time.</summary>
internal sealed class TestFrames : IDisposable
{
    private readonly VideoFramePool _pool = new();

    public VideoFrame Rent(int width, int height, int depth = 8, bool mono = false, int border = 16, ChromaSubsampling chroma = ChromaSubsampling.Yuv420) =>
        _pool.Rent(new VideoFrameFormat(
            width, height, mono ? ChromaSubsampling.Monochrome : chroma, depth, border));

    public void Dispose() => _pool.Dispose();

    /// <summary>One of the three chroma formats, by turns.</summary>
    public static ChromaSubsampling Chroma(int trial) => (trial % 3) switch
    {
        0 => ChromaSubsampling.Yuv420,
        1 => ChromaSubsampling.Yuv444,
        _ => ChromaSubsampling.Yuv422,
    };

    public static int Planes(VideoFrame frame) => frame.Format.Subsampling == ChromaSubsampling.Monochrome ? 1 : 3;

    public static int Get(VideoFrame frame, int plane, int x, int y)
    {
        VideoPlaneLayout layout = frame.GetLayout((VideoPlane)plane);
        int at = layout.Origin + (y * layout.Stride) + x;
        return frame.Format.BytesPerSample == 1 ? frame.GetPlane((VideoPlane)plane)[at] : frame.GetPlane16((VideoPlane)plane)[at];
    }

    public static void Set(VideoFrame frame, int plane, int x, int y, int value)
    {
        VideoPlaneLayout layout = frame.GetLayout((VideoPlane)plane);
        int at = layout.Origin + (y * layout.Stride) + x;
        if (frame.Format.BytesPerSample == 1)
        {
            frame.GetPlane((VideoPlane)plane)[at] = (byte)value;
        }
        else
        {
            frame.GetPlane16((VideoPlane)plane)[at] = (ushort)value;
        }
    }

    /// <summary>Sets every sample of every plane, borders included, to valid samples of the bit depth.</summary>
    public static void Fill(VideoFrame frame, Func<int, int, int, int> value)
    {
        for (int plane = 0; plane < Planes(frame); plane++)
        {
            VideoPlaneLayout layout = frame.GetLayout((VideoPlane)plane);
            for (int y = -layout.BorderY; y < layout.Height + layout.BorderY; y++)
            {
                for (int x = -layout.BorderX; x < layout.Stride - layout.BorderX; x++)
                {
                    Set(frame, plane, x, y, value(plane, x, y));
                }
            }
        }
    }

    public static void Randomize(VideoFrame frame, Random random)
    {
        int max = (1 << frame.Format.BitDepth) - 1;

        // Mostly extremes or mostly noise, so that clipping is exercised.
        bool extremes = random.Next(2) == 0;
        Fill(frame, (_, _, _) => extremes ? random.Next(2) * max : random.Next(max + 1));
    }

    /// <summary>Asserts that two frames agree on the first width x height luma samples and the chroma under them.</summary>
    public static void AssertSame(VideoFrame expected, VideoFrame actual, int width, int height)
    {
        for (int plane = 0; plane < Planes(expected); plane++)
        {
            int subX = plane == 0 ? 0 : expected.Format.ChromaShiftX;
            int subY = plane == 0 ? 0 : expected.Format.ChromaShiftY;
            for (int y = 0; y < (height + subY) >> subY; y++)
            {
                for (int x = 0; x < (width + subX) >> subX; x++)
                {
                    int want = Get(expected, plane, x, y);
                    int got = Get(actual, plane, x, y);
                    if (want != got)
                    {
                        Assert.Fail($"Plane {plane} at ({x}, {y}): expected {want}, got {got}.");
                    }
                }
            }
        }
    }

    public static CdefParams Cdef(int width, int height, Random random)
    {
        int miCols = 2 * ((width + 7) >> 3);
        int miRows = 2 * ((height + 7) >> 3);
        int cols64 = (width + 63) >> 6;
        int rows64 = (height + 63) >> 6;
        int[] Strengths(int count, int range) => [.. Enumerable.Range(0, count).Select(_ => random.Next(range))];
        int[] Secondary(int count) => [.. Strengths(count, 4).Select(s => s == 3 ? 4 : s)];
        return new CdefParams
        {
            FrameWidth = width,
            FrameHeight = height,
            CdefDamping = 3 + random.Next(4),
            CdefYPriStrength = Strengths(8, 16),
            CdefYSecStrength = Secondary(8),
            CdefUvPriStrength = Strengths(8, 16),
            CdefUvSecStrength = Secondary(8),
            CdefIdx = Enumerable.Range(0, rows64 * cols64).Select(_ => (sbyte)(random.Next(9) - 1)).ToArray(),
            CdefIdxStride = cols64,
            Skips = Enumerable.Range(0, miRows * miCols).Select(_ => random.Next(3) == 0).ToArray(),
            SkipsStride = miCols,
        };
    }

    public static LoopRestorationParams Restoration(
        int width, int height, Random random, Func<int, LoopRestorationUnit>? unit = null, int? unitSize = null)
    {
        LoopRestorationPlane Plane(int plane)
        {
            int sub = plane == 0 ? 0 : 1;
            int size = unitSize ?? (plane == 0 ? 64 : 32) << random.Next(3);
            int rows = LoopRestoration.CountUnitsInFrame(size, (height + sub) >> sub);
            int cols = LoopRestoration.CountUnitsInFrame(size, (width + sub) >> sub);
            return new LoopRestorationPlane
            {
                FrameRestorationType = LoopRestorationType.Switchable,
                LoopRestorationSize = size,
                Units = Enumerable.Range(0, rows * cols).Select(_ => unit?.Invoke(plane) ?? RandomUnit(random, plane)).ToArray(),
                UnitStride = cols,
            };
        }

        return new LoopRestorationParams
        {
            UpscaledWidth = width,
            FrameHeight = height,
            Y = Plane(0),
            U = Plane(1),
            V = Plane(2),
        };
    }

    /// <summary>Any unit the syntax can produce, extremes more often than not.</summary>
    public static LoopRestorationUnit RandomUnit(Random random, int plane)
    {
        sbyte Pick(int min, int max) => (sbyte)(random.Next(4) switch { 0 => min, 1 => max, _ => random.Next(min, max + 1) });
        (sbyte, sbyte, sbyte) Taps() => (plane == 0 ? Pick(-5, 10) : (sbyte)0, Pick(-23, 8), Pick(-17, 46));
        return new LoopRestorationUnit
        {
            Type = (LoopRestorationType)random.Next(3),
            Vertical = Taps(),
            Horizontal = Taps(),
            SgrSet = (byte)random.Next(16),
            SgrXqd0 = Pick(-96, 31),
            SgrXqd1 = Pick(-32, 95),
        };
    }

    public static FilmGrainParams Grain(int width, int height, Random random)
    {
        byte[] Bytes(int count) => [.. Enumerable.Range(0, count).Select(_ => (byte)random.Next(256))];

        // Distinct and ascending, as conformance requires.
        byte[] Xs(int count) => [.. Enumerable.Range(0, 256).OrderBy(_ => random.Next()).Take(count).Order().Select(x => (byte)x)];
        int numY = random.Next(16);
        int numCb = random.Next(16);
        int numCr = random.Next(16);
        return new FilmGrainParams
        {
            Width = width,
            Height = height,
            GrainSeed = (ushort)random.Next(65536),
            NumYPoints = numY,
            PointYValue = Xs(numY),
            PointYScaling = Bytes(numY),
            ChromaScalingFromLuma = random.Next(4) == 0,
            NumCbPoints = numCb,
            PointCbValue = Xs(numCb),
            PointCbScaling = Bytes(numCb),
            NumCrPoints = numCr,
            PointCrValue = Xs(numCr),
            PointCrScaling = Bytes(numCr),
            GrainScalingMinus8 = random.Next(4),
            ArCoeffLag = random.Next(4),
            ArCoeffsYPlus128 = Bytes(24),
            ArCoeffsCbPlus128 = Bytes(25),
            ArCoeffsCrPlus128 = Bytes(25),
            ArCoeffShiftMinus6 = random.Next(4),
            GrainScaleShift = random.Next(4),
            CbMult = random.Next(256),
            CbLumaMult = random.Next(256),
            CbOffset = random.Next(512),
            CrMult = random.Next(256),
            CrLumaMult = random.Next(256),
            CrOffset = random.Next(512),
            OverlapFlag = random.Next(2) == 0,
            ClipToRestrictedRange = random.Next(2) == 0,
            MatrixCoefficients = random.Next(2),
        };
    }
}
