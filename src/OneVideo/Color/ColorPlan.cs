namespace RecursiveAI.OneVideo;

/// <summary>A frame's colour description with every unspecified value filled in.</summary>
internal readonly record struct ColorKey(
    MatrixCoefficients Matrix,
    ColorPrimaries Primaries,
    TransferCharacteristics Transfer,
    bool FullRange,
    ChromaLocation ChromaLocation,
    int BitDepth,
    bool Monochrome)
{
    public static ColorKey Resolve(VideoFrame frame)
    {
        VideoColorDescription color = frame.Color;
        VideoFrameFormat format = frame.Format;
        if (format.BitDepth > 12)
        {
            throw new UnsupportedVideoException($"colour conversion of {format.BitDepth}-bit frames");
        }

        TransferCharacteristics transfer = color.Transfer is TransferCharacteristics.Pq or TransferCharacteristics.Hlg
            ? color.Transfer
            : TransferCharacteristics.Bt709;
        bool hdr = transfer != TransferCharacteristics.Bt709;
        bool monochrome = format.Subsampling == ChromaSubsampling.Monochrome;

        MatrixCoefficients matrix = color.Matrix;

        // 3 is reserved; treat it like an unspecified value.
        if (matrix == MatrixCoefficients.Unspecified || (int)matrix == 3)
        {
            bool large = frame.Visible.Width >= 1280 || frame.Visible.Height > 576;
            matrix = hdr || color.Primaries == ColorPrimaries.Bt2020 ? MatrixCoefficients.Bt2020NonConstant
                : large ? MatrixCoefficients.Bt709
                : MatrixCoefficients.Smpte170M;
        }

        if (!monochrome && matrix is not (MatrixCoefficients.Identity or MatrixCoefficients.Bt709 or MatrixCoefficients.Fcc
            or MatrixCoefficients.Bt470Bg or MatrixCoefficients.Smpte170M or MatrixCoefficients.Smpte240M or MatrixCoefficients.YCgCo
            or MatrixCoefficients.Bt2020NonConstant))
        {
            throw new UnsupportedVideoException($"matrix coefficients {(int)matrix}");
        }

        // Only the wide gamuts are converted; the SDR gamuts near BT.709 are shown as they are.
        ColorPrimaries primaries = color.Primaries switch
        {
            ColorPrimaries.Bt2020 or ColorPrimaries.Smpte432 => color.Primaries,
            ColorPrimaries.Unspecified when hdr || matrix == MatrixCoefficients.Bt2020NonConstant => ColorPrimaries.Bt2020,
            _ => ColorPrimaries.Bt709,
        };

        ChromaLocation location = color.ChromaLocation is ChromaLocation.Left or ChromaLocation.Center or ChromaLocation.TopLeft
            ? color.ChromaLocation
            : hdr ? ChromaLocation.TopLeft : ChromaLocation.Left;

        return new ColorKey(matrix, primaries, transfer, color.FullRange, location, format.BitDepth, monochrome);
    }
}

/// <summary>Everything the kernels need for one format. Immutable once built.</summary>
internal sealed class ColorPlan
{
    // Float tables are indexed by the top bits of the value's IEEE 754 representation, which spaces the entries
    // logarithmically: 2^k entries per octave when the low 23 - k bits are dropped.
    public const int ToneBase = (127 - 16) << 23;
    public const int ToneShift = 23 - 7;
    public const int ToneLength = 24 * 128;
    public const int EncodeBase = (127 - 24) << 23;
    public const int EncodeShift = 23 - 8;
    public const int EncodeLength = (24 * 256) + 1;
    public const int OotfBase = (127 - 24) << 23;
    public const int OotfShift = 23 - 7;
    public const int OotfLength = (24 * 128) + 1;

    private const int CodeMax = 4095;

    public ColorPlan(ColorKey key, VideoColorConverterOptions options)
    {
        Key = key;
        Bgra = options.PixelOrder == VideoPixelOrder.Bgra;
        bool hdr = key.Transfer is TransferCharacteristics.Pq or TransferCharacteristics.Hlg;
        Mapped = hdr || key.Primaries != ColorPrimaries.Bt709;

        // The integer matrix produces display codes, or 12-bit non-linear R'G'B' for the mapped pipeline.
        OutputMax = Mapped ? CodeMax : 255;
        Shift = Mapped ? 17 : 20;
        BuildMatrix(key);

        if (!Mapped)
        {
            return;
        }

        Hlg = key.Transfer == TransferCharacteristics.Hlg;
        Decode = new int[CodeMax + 1];
        for (int i = 0; i <= CodeMax; i++)
        {
            double signal = i / (double)CodeMax;
            double linear = key.Transfer switch
            {
                TransferCharacteristics.Pq => ColorMath.PqToNits(signal) / ColorMath.SdrWhiteNits,
                TransferCharacteristics.Hlg => ColorMath.HlgToScene(signal),
                _ => Math.Pow(signal, ColorMath.DisplayGamma),
            };
            Decode[i] = Bits(linear);
        }

        double[,] gamut = ColorMath.ToBt709(key.Primaries);
        for (int i = 0; i < 9; i++)
        {
            Gamut[i] = (float)gamut[i / 3, i % 3];
        }

        // HLG is rendered for its 1000 cd/m² reference display before tone mapping.
        double peak = (Hlg ? 1000 : hdr ? options.HdrPeakNits : ColorMath.SdrWhiteNits) / ColorMath.SdrWhiteNits;
        Tone = new int[ToneLength];
        for (int i = 0; i < ToneLength; i++)
        {
            double value = Midpoint(ToneBase, ToneShift, i);
            Tone[i] = Bits(ColorMath.ToneMap(value, peak) / value);
        }

        Encode = new int[EncodeLength];
        for (int i = 0; i < EncodeLength; i++)
        {
            double value = Math.Min(Midpoint(EncodeBase, EncodeShift, i), 1);
            double signal = hdr ? ColorMath.SrgbFromLinear(value) : Math.Pow(value, 1 / ColorMath.DisplayGamma);
            Encode[i] = (int)Math.Round(255 * signal);
        }

        if (Hlg)
        {
            // BT.2100 Table 5: display light is Lw * Ys^(gamma - 1) * E, with gamma 1.2 at Lw = 1000.
            Ootf = new int[OotfLength];
            for (int i = 0; i < OotfLength; i++)
            {
                Ootf[i] = Bits(1000 / ColorMath.SdrWhiteNits * Math.Pow(Math.Min(Midpoint(OotfBase, OotfShift, i), 1), 0.2));
            }
        }
    }

    public ColorKey Key { get; }

    public bool Bgra { get; }

    /// <summary>True when pixels go through linear light: HDR, or a gamut wider than BT.709.</summary>
    public bool Mapped { get; }

    public bool Hlg { get; }

    public int OutputMax { get; }

    public int Shift { get; }

    public int SampleMask { get; private set; }

    public int LumaOffset { get; private set; }

    /// <summary>The value subtracted from chroma, which arrives scaled by 16.</summary>
    public int ChromaOffset { get; private set; }

    /// <summary>Weights of (Y, Cb, Cr) for R, then G, then B, in units of 2^-Shift.</summary>
    public int[] Matrix { get; } = new int[9];

    public float[] Gamut { get; } = new float[9];

    public int[] Decode { get; } = [];

    public int[] Tone { get; } = [];

    public int[] Encode { get; } = [];

    public int[] Ootf { get; } = [];

    private static int Bits(double value) => BitConverter.SingleToInt32Bits((float)value);

    private static double Midpoint(int baseBits, int shift, int index)
        => BitConverter.Int32BitsToSingle(baseBits + (index << shift) + (1 << (shift - 1)));

    private void BuildMatrix(ColorKey key)
    {
        int depth = key.BitDepth;
        int max = (1 << depth) - 1;
        int unit = 1 << (depth - 8);
        SampleMask = max;

        // H.273 8.3: quantisation of luma and chroma in limited ("narrow") and full range.
        LumaOffset = key.FullRange ? 0 : 16 * unit;
        double lumaScale = key.FullRange ? max : 219 * unit;
        double chromaScale = key.FullRange ? max : 224 * unit;
        bool identity = key.Matrix == MatrixCoefficients.Identity && !key.Monochrome;
        ChromaOffset = 16 * (identity ? LumaOffset : 128 * unit);
        if (identity)
        {
            chromaScale = lumaScale;
        }

        double[,] m = ColorMath.YuvToRgb(key.Monochrome ? MatrixCoefficients.Bt709 : key.Matrix);
        for (int i = 0; i < 9; i++)
        {
            double scale = i % 3 == 0 ? lumaScale : chromaScale * 16;
            Matrix[i] = (int)Math.Round(m[i / 3, i % 3] * OutputMax / scale * (1 << Shift));
        }
    }
}
