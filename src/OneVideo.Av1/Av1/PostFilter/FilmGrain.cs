using RecursiveAI.OneVideo.Av1.Kernels;

namespace RecursiveAI.OneVideo.Av1.PostFilter;

/// <summary>Working memory for one thread applying film grain. It grows to the widest frame seen and is then reused.</summary>
internal sealed class FilmGrainScratch
{
    private short[][] _current = [[], [], []];
    private short[][] _previous = [[], [], []];
    private int[] _noise = [];
    private short[] _blend = [];
    private short[] _scale = [];
    private short[] _average = [];
    private short[] _merged = [];

    /// <summary>noiseStripe[ lumaNum ] of each plane.</summary>
    internal short[][] Current => _current;

    /// <summary>noiseStripe[ lumaNum - 1 ] of each plane.</summary>
    internal short[][] Previous => _previous;

    /// <summary>One row of noiseImage.</summary>
    internal int[] Noise => _noise;

    // Rows the vector kernels work in.
    internal short[] Blend => _blend;

    internal short[] Scale => _scale;

    internal short[] Average => _average;

    internal short[] Merged => _merged;

    internal void Reserve(int stripeLength, int width)
    {
        if (_noise.Length >= width && _current[0].Length >= stripeLength)
        {
            return;
        }

        for (int plane = 0; plane < 3; plane++)
        {
            _current[plane] = new short[stripeLength];
            _previous[plane] = new short[stripeLength];
        }

        _noise = new int[width];
        _blend = new short[width];
        _scale = new short[width];
        _average = new short[width];
        _merged = new short[width];
    }

    internal void Swap() => (_current, _previous) = (_previous, _current);
}

/// <summary>The film grain synthesis process, AV1 section 7.18.3.</summary>
/// <remarks>
/// <para>
/// Grain is added to a copy of the decoded frame: references stay grain free. <see cref="Apply"/> does a whole frame. To
/// share a frame among threads, call <see cref="Prepare"/> once and then <see cref="ApplyStripes"/> for disjoint ranges,
/// each thread with its own <see cref="FilmGrainScratch"/>.
/// </para>
/// <para>An instance holds the grain of one frame at a time and can be reused for every frame.</para>
/// </remarks>
internal sealed partial class FilmGrain
{
    private const int LumaGrainWidth = 82;
    private const int LumaGrainHeight = 73;
    private const int ChromaGrainWidth = 44; // With subsampling_x; without it, as luma.
    private const int ChromaGrainHeight = 38; // With subsampling_y; without it, as luma.
    private const int StripeRows = 34;

    // A stripe's last blocks reach this far past the frame width.
    private const int StripeMargin = 34;

    private readonly short[][] _grain =
    [
        new short[LumaGrainWidth * LumaGrainHeight],
        new short[LumaGrainWidth * LumaGrainHeight],
        new short[LumaGrainWidth * LumaGrainHeight],
    ];

    private readonly byte[][] _scalingLut = [new byte[256], new byte[256], new byte[256]];
    private readonly FilmGrainScratch _scratch = new();
    private FilmGrainParams _params;
    private int _bitDepth;
    private int _numPlanes;

    // subsampling_x and subsampling_y, which are equal in the formats decoded: 1 for 4:2:0, 0 for 4:4:4.
    private int _chromaShiftX;
    private int _chromaShiftY;

    /// <summary>The number of stripes of 32 luma rows: the units <see cref="ApplyStripes"/> takes.</summary>
    public static int StripeCount(int height) => (height + 31) >> 5;

    public void Apply(in FilmGrainParams parameters, VideoFrame inputFrame, VideoFrame outputFrame)
    {
        ArgumentNullException.ThrowIfNull(inputFrame);
        Prepare(parameters, inputFrame.Format.BitDepth, inputFrame.Format.Subsampling);
        ApplyStripes(inputFrame, outputFrame, 0, StripeCount(parameters.Height), _scratch);
    }

    /// <summary>Generates the grain (section 7.18.3.3) and the scaling tables (7.18.3.4) of one frame.</summary>
    public void Prepare(in FilmGrainParams parameters, int bitDepth, ChromaSubsampling subsampling)
    {
        bool monochrome = subsampling == ChromaSubsampling.Monochrome;
        Validate(parameters, bitDepth, monochrome);
        _params = parameters;
        _bitDepth = bitDepth;
        _numPlanes = monochrome ? 1 : 3;
        _chromaShiftX = subsampling == ChromaSubsampling.Yuv444 ? 0 : 1;
        _chromaShiftY = subsampling is ChromaSubsampling.Yuv444 or ChromaSubsampling.Yuv422 ? 0 : 1;
        GenerateGrain();
        for (int plane = 0; plane < _numPlanes; plane++)
        {
            InitializeScaling(plane);
            InitializeScaleTable(plane);
        }
    }

    /// <summary>
    /// The add noise synthesis process (section 7.18.3.5) for some stripes of the prepared frame: reads inputFrame and
    /// writes every sample of those rows of outputFrame, in all planes.
    /// </summary>
    public void ApplyStripes(VideoFrame inputFrame, VideoFrame outputFrame, int firstStripe, int stripeCount, FilmGrainScratch scratch)
    {
        ArgumentNullException.ThrowIfNull(scratch);
        PostFilterFrames.Check(inputFrame, outputFrame);
        if (_bitDepth == 0)
        {
            throw new InvalidOperationException("Prepare has not been called.");
        }

        if (inputFrame.Format.BitDepth != _bitDepth || PostFilterFrames.NumPlanes(inputFrame) != _numPlanes
            || (_numPlanes > 1
                && (inputFrame.Format.ChromaShiftX != _chromaShiftX || inputFrame.Format.ChromaShiftY != _chromaShiftY)))
        {
            throw new ArgumentException("The frame is not of the format the grain was prepared for.", nameof(inputFrame));
        }

        PostFilterFrames.CheckRange(firstStripe, 0, StripeCount(_params.Height), nameof(firstStripe));
        PostFilterFrames.CheckRange(stripeCount, 0, StripeCount(_params.Height) - firstStripe, nameof(stripeCount));
        if (_bitDepth == 8)
        {
            Dispatch<byte>(inputFrame, outputFrame, firstStripe, stripeCount, scratch);
        }
        else
        {
            Dispatch<ushort>(inputFrame, outputFrame, firstStripe, stripeCount, scratch);
        }
    }

    private void Dispatch<T>(VideoFrame inputFrame, VideoFrame outputFrame, int firstStripe, int stripeCount, FilmGrainScratch scratch)
        where T : unmanaged
    {
        switch (VectorBits)
        {
            case 512:
                AddNoise<Av1Lanes512, T>(inputFrame, outputFrame, firstStripe, stripeCount, scratch);
                break;
            case 256:
                AddNoise<Av1Lanes256, T>(inputFrame, outputFrame, firstStripe, stripeCount, scratch);
                break;
            default:
                // With 0 bits the lanes are not used: AddNoise takes the scalar code.
                AddNoise<Av1Lanes128, T>(inputFrame, outputFrame, firstStripe, stripeCount, scratch);
                break;
        }
    }

    private static void Validate(in FilmGrainParams p, int bitDepth, bool monochrome)
    {
        if (bitDepth is not (8 or 10))
        {
            throw new UnsupportedVideoException($"AV1 {bitDepth}-bit film grain");
        }

        PostFilterFrames.CheckFrameSize(p.Width, p.Height);
        CheckPoints(p.NumYPoints, p.PointYValue, p.PointYScaling);
        CheckPoints(p.NumCbPoints, p.PointCbValue, p.PointCbScaling);
        CheckPoints(p.NumCrPoints, p.PointCrValue, p.PointCrScaling);
        if ((uint)p.ArCoeffLag > 3 || (uint)p.ArCoeffShiftMinus6 > 3 || (uint)p.GrainScaleShift > 3 || (uint)p.GrainScalingMinus8 > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(p), "A two-bit film grain parameter is out of range.");
        }

        if ((uint)p.CbMult > 255 || (uint)p.CbLumaMult > 255 || (uint)p.CbOffset > 511
            || (uint)p.CrMult > 255 || (uint)p.CrLumaMult > 255 || (uint)p.CrOffset > 511)
        {
            throw new ArgumentOutOfRangeException(nameof(p), "A chroma multiplier or offset is out of range.");
        }

        int numPosLuma = 2 * p.ArCoeffLag * (p.ArCoeffLag + 1);
        int numPosChroma = p.NumYPoints != 0 ? numPosLuma + 1 : numPosLuma;
        if ((p.NumYPoints != 0 && p.ArCoeffsYPlus128.Length < numPosLuma)
            || (!monochrome && (p.ChromaScalingFromLuma || p.NumCbPoints != 0) && p.ArCoeffsCbPlus128.Length < numPosChroma)
            || (!monochrome && (p.ChromaScalingFromLuma || p.NumCrPoints != 0) && p.ArCoeffsCrPlus128.Length < numPosChroma))
        {
            throw new ArgumentException("Too few auto-regressive coefficients for ar_coeff_lag.", nameof(p));
        }
    }

    private static void CheckPoints(int count, ReadOnlyMemory<byte> values, ReadOnlyMemory<byte> scalings)
    {
        // The syntax can code up to 15, although conformance stops at 14 (luma) and 10 (chroma).
        if ((uint)count > 15 || values.Length < count || scalings.Length < count)
        {
            throw new ArgumentException("A film grain scaling function has an impossible number of points.");
        }
    }

    private static int Round2(int value, int shift) => shift == 0 ? value : (value + (1 << (shift - 1))) >> shift;

    /// <summary>The random number process, section 7.18.3.2.</summary>
    private static int RandomNumber(ref int randomRegister, int bits)
    {
        int r = randomRegister;
        int bit = (r ^ (r >> 1) ^ (r >> 3) ^ (r >> 12)) & 1;
        r = (r >> 1) | (bit << 15);
        randomRegister = r;
        return (r >> (16 - bits)) & ((1 << bits) - 1);
    }

    private void WhiteNoise(Span<short> grain, int seed, bool present)
    {
        if (!present)
        {
            grain.Clear();
            return;
        }

        int shift = 12 - _bitDepth + _params.GrainScaleShift;
        int randomRegister = seed;
        for (int i = 0; i < grain.Length; i++)
        {
            grain[i] = (short)Round2(GaussianSequence[RandomNumber(ref randomRegister, 11)], shift);
        }
    }

    private void GenerateGrain()
    {
        ref readonly FilmGrainParams p = ref _params;
        int grainCenter = 128 << (_bitDepth - 8);
        int grainMin = -grainCenter;
        int grainMax = (256 << (_bitDepth - 8)) - 1 - grainCenter;
        int shift = p.ArCoeffShiftMinus6 + 6;
        int lag = p.ArCoeffLag;

        short[] luma = _grain[0];
        WhiteNoise(luma, p.GrainSeed, p.NumYPoints > 0);
        if (p.NumYPoints > 0)
        {
            ReadOnlySpan<byte> coeffs = p.ArCoeffsYPlus128.Span;
            for (int y = 3; y < LumaGrainHeight; y++)
            {
                for (int x = 3; x < LumaGrainWidth - 3; x++)
                {
                    int s = 0;
                    int pos = 0;
                    for (int deltaRow = -lag; deltaRow <= 0; deltaRow++)
                    {
                        for (int deltaCol = -lag; deltaCol <= lag; deltaCol++)
                        {
                            if (deltaRow == 0 && deltaCol == 0)
                            {
                                break;
                            }

                            s += luma[((y + deltaRow) * LumaGrainWidth) + x + deltaCol] * (coeffs[pos] - 128);
                            pos++;
                        }
                    }

                    int at = (y * LumaGrainWidth) + x;
                    luma[at] = (short)Math.Clamp(luma[at] + Round2(s, shift), grainMin, grainMax);
                }
            }
        }

        if (_numPlanes == 1)
        {
            return;
        }

        int subX = _chromaShiftX;
        int subY = _chromaShiftY;
        int width = subX != 0 ? ChromaGrainWidth : LumaGrainWidth;
        int height = subY != 0 ? ChromaGrainHeight : LumaGrainHeight;
        for (int plane = 1; plane < 3; plane++)
        {
            bool present = p.ChromaScalingFromLuma || (plane == 1 ? p.NumCbPoints : p.NumCrPoints) > 0;
            short[] chroma = _grain[plane];
            WhiteNoise(chroma.AsSpan(0, width * height), p.GrainSeed ^ (plane == 1 ? 0xb524 : 0x49d8), present);
            if (!present)
            {
                continue;
            }

            ReadOnlySpan<byte> coeffs = (plane == 1 ? p.ArCoeffsCbPlus128 : p.ArCoeffsCrPlus128).Span;
            for (int y = 3; y < height; y++)
            {
                for (int x = 3; x < width - 3; x++)
                {
                    int s = 0;
                    int pos = 0;
                    for (int deltaRow = -lag; deltaRow <= 0; deltaRow++)
                    {
                        for (int deltaCol = -lag; deltaCol <= lag; deltaCol++)
                        {
                            if (deltaRow == 0 && deltaCol == 0)
                            {
                                if (p.NumYPoints > 0)
                                {
                                    // The luma grain under this chroma position: the average of one, two or four samples.
                                    int lumaAt = ((((y - 3) << subY) + 3) * LumaGrainWidth) + ((x - 3) << subX) + 3;
                                    int sum = 0;
                                    for (int i = 0; i <= subY; i++)
                                    {
                                        for (int j = 0; j <= subX; j++)
                                        {
                                            sum += luma[lumaAt + (i * LumaGrainWidth) + j];
                                        }
                                    }

                                    int average = subX + subY == 0 ? sum : Round2(sum, subX + subY);
                                    s += average * (coeffs[pos] - 128);
                                }

                                break;
                            }

                            s += chroma[((y + deltaRow) * width) + x + deltaCol] * (coeffs[pos] - 128);
                            pos++;
                        }
                    }

                    int at = (y * width) + x;
                    chroma[at] = (short)Math.Clamp(chroma[at] + Round2(s, shift), grainMin, grainMax);
                }
            }
        }
    }

    /// <summary>The scaling lookup initialization process, section 7.18.3.4.</summary>
    private void InitializeScaling(int plane)
    {
        ref readonly FilmGrainParams p = ref _params;
        bool useLuma = plane == 0 || p.ChromaScalingFromLuma;
        int numPoints = useLuma ? p.NumYPoints : plane == 1 ? p.NumCbPoints : p.NumCrPoints;
        ReadOnlySpan<byte> xs = (useLuma ? p.PointYValue : plane == 1 ? p.PointCbValue : p.PointCrValue).Span;
        ReadOnlySpan<byte> ys = (useLuma ? p.PointYScaling : plane == 1 ? p.PointCbScaling : p.PointCrScaling).Span;

        Span<byte> lut = _scalingLut[plane];
        if (numPoints == 0)
        {
            lut.Clear();
            return;
        }

        lut[..xs[0]].Fill(ys[0]);
        for (int i = 0; i < numPoints - 1; i++)
        {
            int deltaY = ys[i + 1] - ys[i];
            int deltaX = xs[i + 1] - xs[i];
            if (deltaX <= 0)
            {
                // Points out of order break a conformance requirement; the segment is empty.
                continue;
            }

            int delta = deltaY * ((65536 + (deltaX >> 1)) / deltaX);
            for (int x = 0; x < deltaX; x++)
            {
                lut[xs[i] + x] = (byte)(ys[i] + (((x * delta) + 32768) >> 16));
            }
        }

        lut[xs[numPoints - 1]..].Fill(ys[numPoints - 1]);
    }

    /// <summary>scale_lut: the scaling function at a sample value of the stream's bit depth.</summary>
    private int ScaleLut(byte[] lut, int index)
    {
        int shift = _bitDepth - 8;
        int x = index >> shift;
        int rem = index - (x << shift);
        if (shift == 0 || x == 255)
        {
            return lut[x];
        }

        return lut[x] + Round2((lut[x + 1] - lut[x]) * rem, shift);
    }

    /// <summary>One stripe of noiseStripe, for every plane: grain blocks side by side, blended where they overlap.</summary>
    private void BuildStripe(int lumaNum, short[][] stripe, int stripeStride)
    {
        int grainCenter = 128 << (_bitDepth - 8);
        int grainMin = -grainCenter;
        int grainMax = (256 << (_bitDepth - 8)) - 1 - grainCenter;
        int randomRegister = _params.GrainSeed;
        randomRegister ^= (((lumaNum * 37) + 178) & 255) << 8;
        randomRegister ^= ((lumaNum * 173) + 105) & 255;
        for (int x = 0; x < (_params.Width + 1) / 2; x += 16)
        {
            int rand = RandomNumber(ref randomRegister, 8);
            int offsetX = rand >> 4;
            int offsetY = rand & 15;
            for (int plane = 0; plane < _numPlanes; plane++)
            {
                int subX = plane > 0 ? _chromaShiftX : 0;
                int subY = plane > 0 ? _chromaShiftY : 0;
                int planeOffsetX = subX != 0 ? 6 + offsetX : 9 + (offsetX * 2);
                int planeOffsetY = subY != 0 ? 6 + offsetY : 9 + (offsetY * 2);
                int grainStride = subX != 0 ? ChromaGrainWidth : LumaGrainWidth;
                short[] grain = _grain[plane];
                short[] noise = stripe[plane];
                int left = subX != 0 ? x : x * 2;
                for (int i = 0; i < StripeRows >> subY; i++)
                {
                    int overlapped = _params.OverlapFlag && x > 0 ? 2 >> subX : 0;
                    int from = ((planeOffsetY + i) * grainStride) + planeOffsetX;
                    int to = (i * stripeStride) + left;
                    for (int j = 0; j < overlapped; j++)
                    {
                        int g = grain[from + j];
                        int old = noise[to + j];
                        if (subX != 0)
                        {
                            g = (old * 23) + (g * 22);
                        }
                        else
                        {
                            g = j == 0 ? (old * 27) + (g * 17) : (old * 17) + (g * 27);
                        }

                        noise[to + j] = (short)Math.Clamp(Round2(g, 5), grainMin, grainMax);
                    }

                    int rest = (StripeRows >> subX) - overlapped;
                    grain.AsSpan(from + overlapped, rest).CopyTo(noise.AsSpan(to + overlapped, rest));
                }
            }
        }
    }

    /// <summary>One row of noiseImage: the stripe's row, blended with the stripe above where they overlap.</summary>
    private void NoiseRow(FilmGrainScratch scratch, int plane, int lumaNum, int i, int stripeStride, Span<int> row)
    {
        int subY = plane > 0 ? _chromaShiftY : 0;
        ReadOnlySpan<short> current = scratch.Current[plane].AsSpan(i * stripeStride, row.Length);
        if (_params.OverlapFlag && lumaNum > 0 && i < (subY != 0 ? 1 : 2))
        {
            int grainCenter = 128 << (_bitDepth - 8);
            int grainMin = -grainCenter;
            int grainMax = (256 << (_bitDepth - 8)) - 1 - grainCenter;
            ReadOnlySpan<short> above = scratch.Previous[plane].AsSpan((i + (32 >> subY)) * stripeStride, row.Length);
            int oldWeight = subY != 0 ? 23 : (i == 0 ? 27 : 17);
            int newWeight = subY != 0 ? 22 : (i == 0 ? 17 : 27);
            for (int x = 0; x < row.Length; x++)
            {
                row[x] = Math.Clamp(Round2((above[x] * oldWeight) + (current[x] * newWeight), 5), grainMin, grainMax);
            }
        }
        else
        {
            for (int x = 0; x < row.Length; x++)
            {
                row[x] = current[x];
            }
        }
    }

    private void AddNoise<TLanes, T>(VideoFrame inputFrame, VideoFrame outputFrame, int firstStripe, int stripeCount, FilmGrainScratch scratch)
        where TLanes : struct, IAv1Lanes<TLanes>
        where T : unmanaged
    {
        ref readonly FilmGrainParams p = ref _params;
        int w = p.Width;
        int h = p.Height;
        int subX = _chromaShiftX;
        int subY = _chromaShiftY;
        int chromaWidth = (w + subX) >> subX;
        int chromaHeight = (h + subY) >> subY;
        int stripeStride = w + StripeMargin;
        scratch.Reserve(StripeRows * stripeStride, w);

        int minValue;
        int maxLuma;
        int maxChroma;
        if (p.ClipToRestrictedRange)
        {
            minValue = 16 << (_bitDepth - 8);
            maxLuma = 235 << (_bitDepth - 8);
            maxChroma = p.MatrixCoefficients == 0 ? maxLuma : 240 << (_bitDepth - 8);
        }
        else
        {
            minValue = 0;
            maxLuma = (256 << (_bitDepth - 8)) - 1;
            maxChroma = maxLuma;
        }

        int scalingShift = p.GrainScalingMinus8 + 8;
        PlaneView<T> inputY = new(inputFrame, VideoPlane.Y, w, h);
        PlaneView<T> outputY = new(outputFrame, VideoPlane.Y, w, h);
        PlaneView<T> inputU = default, outputU = default, inputV = default, outputV = default;
        if (_numPlanes > 1)
        {
            inputU = new(inputFrame, VideoPlane.U, chromaWidth, chromaHeight);
            outputU = new(outputFrame, VideoPlane.U, chromaWidth, chromaHeight);
            inputV = new(inputFrame, VideoPlane.V, chromaWidth, chromaHeight);
            outputV = new(outputFrame, VideoPlane.V, chromaWidth, chromaHeight);
        }

        for (int lumaNum = firstStripe; lumaNum < firstStripe + stripeCount; lumaNum++)
        {
            // The stripe above is needed where the two overlap; after the first it is the one just built.
            if (lumaNum == firstStripe)
            {
                if (p.OverlapFlag && lumaNum > 0)
                {
                    BuildStripe(lumaNum - 1, scratch.Previous, stripeStride);
                }
            }
            else
            {
                scratch.Swap();
            }

            BuildStripe(lumaNum, scratch.Current, stripeStride);

            // Chroma takes the luma of the input, not of the output with its noise.
            for (int plane = 1; plane < _numPlanes; plane++)
            {
                PlaneView<T> input = plane == 1 ? inputU : inputV;
                PlaneView<T> output = plane == 1 ? outputU : outputV;
                int numPoints = plane == 1 ? p.NumCbPoints : p.NumCrPoints;
                int mult = (plane == 1 ? p.CbMult : p.CrMult) - 128;
                int lumaMult = (plane == 1 ? p.CbLumaMult : p.CrLumaMult) - 128;
                int offset = ((plane == 1 ? p.CbOffset : p.CrOffset) - 256) << (_bitDepth - 8);
                byte[] lut = _scalingLut[plane];
                Span<int> noise = scratch.Noise.AsSpan(0, chromaWidth);
                int end = Math.Min(chromaHeight, (lumaNum + 1) * (32 >> subY));
                for (int y = lumaNum * (32 >> subY); y < end; y++)
                {
                    Span<T> source = input.Row(y);
                    Span<T> destination = output.Row(y);
                    if (numPoints == 0 && !p.ChromaScalingFromLuma)
                    {
                        source.CopyTo(destination);
                        continue;
                    }

                    Span<T> luma = inputY.Row(y << subY);
                    if (VectorBits != 0)
                    {
                        ReadOnlySpan<short> grain = NoiseRow<TLanes>(scratch, plane, lumaNum, y - (lumaNum * (32 >> subY)), stripeStride, chromaWidth);
                        Span<short> index = scratch.Average.AsSpan(0, chromaWidth);
                        if (subX != 0)
                            {
                                AverageLuma<TLanes, T>(luma, index);
                            }
                            else
                            {
                                Cdef.Widen(luma, index);
                            }

                        if (!p.ChromaScalingFromLuma)
                        {
                            Span<short> merged = scratch.Merged.AsSpan(0, chromaWidth);
                            Merge<TLanes, T>(index, source, merged, lumaMult, mult, offset, (256 << (_bitDepth - 8)) - 1);
                            index = merged;
                        }

                        Lookup<short>(index, _scale[plane], scratch.Scale);
                        AddRow<TLanes, T>(source, grain, scratch.Scale, destination, minValue, maxChroma);
                        continue;
                    }

                    NoiseRow(scratch, plane, lumaNum, y - (lumaNum * (32 >> subY)), stripeStride, noise);
                    for (int x = 0; x < chromaWidth; x++)
                    {
                        int lumaX = x << subX;
                        int lumaNextX = Math.Min(lumaX + subX, w - 1);
                        int averageLuma = Round2(Sample.Load(luma[lumaX]) + Sample.Load(luma[lumaNextX]), 1);
                        int orig = Sample.Load(source[x]);
                        int merged = averageLuma;
                        if (!p.ChromaScalingFromLuma)
                        {
                            int combined = (averageLuma * lumaMult) + (orig * mult);
                            merged = Math.Clamp((combined >> 6) + offset, 0, (256 << (_bitDepth - 8)) - 1);
                        }

                        int scaled = Round2(ScaleLut(lut, merged) * noise[x], scalingShift);
                        destination[x] = Sample.Store<T>(Math.Clamp(orig + scaled, minValue, maxChroma));
                    }
                }
            }

            Span<int> lumaNoise = scratch.Noise.AsSpan(0, w);
            int lumaEnd = Math.Min(h, (lumaNum + 1) * 32);
            for (int y = lumaNum * 32; y < lumaEnd; y++)
            {
                Span<T> source = inputY.Row(y);
                Span<T> destination = outputY.Row(y);
                if (p.NumYPoints == 0)
                {
                    source.CopyTo(destination);
                    continue;
                }

                if (VectorBits != 0)
                {
                    ReadOnlySpan<short> grain = NoiseRow<TLanes>(scratch, 0, lumaNum, y - (lumaNum * 32), stripeStride, w);
                    Lookup<T>(source, _scale[0], scratch.Scale);
                    AddRow<TLanes, T>(source, grain, scratch.Scale, destination, minValue, maxLuma);
                    continue;
                }

                NoiseRow(scratch, 0, lumaNum, y - (lumaNum * 32), stripeStride, lumaNoise);
                for (int x = 0; x < w; x++)
                {
                    int orig = Sample.Load(source[x]);
                    int scaled = Round2(ScaleLut(_scalingLut[0], orig) * lumaNoise[x], scalingShift);
                    destination[x] = Sample.Store<T>(Math.Clamp(orig + scaled, minValue, maxLuma));
                }
            }
        }
    }
}
