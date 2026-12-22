namespace RecursiveAI.OneVideo.Av1.PostFilter;

/// <summary>
/// The film_grain_params syntax elements (AV1 section 5.9.30) of a frame with apply_grain equal to 1, with what else the
/// synthesis process takes. The arrays are only referred to, so they must not change while the parameters are in use.
/// </summary>
internal readonly record struct FilmGrainParams
{
    /// <summary>The specification's w: the upscaled luma width of the frame being output.</summary>
    public required int Width { get; init; }

    /// <summary>The specification's h: the luma height of the frame being output.</summary>
    public required int Height { get; init; }

    public required ushort GrainSeed { get; init; }

    public int NumYPoints { get; init; }

    public ReadOnlyMemory<byte> PointYValue { get; init; }

    public ReadOnlyMemory<byte> PointYScaling { get; init; }

    public bool ChromaScalingFromLuma { get; init; }

    public int NumCbPoints { get; init; }

    public ReadOnlyMemory<byte> PointCbValue { get; init; }

    public ReadOnlyMemory<byte> PointCbScaling { get; init; }

    public int NumCrPoints { get; init; }

    public ReadOnlyMemory<byte> PointCrValue { get; init; }

    public ReadOnlyMemory<byte> PointCrScaling { get; init; }

    /// <summary>grain_scaling_minus_8, 0 to 3.</summary>
    public int GrainScalingMinus8 { get; init; }

    /// <summary>ar_coeff_lag, 0 to 3.</summary>
    public int ArCoeffLag { get; init; }

    /// <summary>ar_coeffs_y_plus_128, as coded: 2 * lag * (lag + 1) values when NumYPoints is not 0.</summary>
    public ReadOnlyMemory<byte> ArCoeffsYPlus128 { get; init; }

    /// <summary>ar_coeffs_cb_plus_128, as coded: one value more than for luma when NumYPoints is not 0.</summary>
    public ReadOnlyMemory<byte> ArCoeffsCbPlus128 { get; init; }

    public ReadOnlyMemory<byte> ArCoeffsCrPlus128 { get; init; }

    /// <summary>ar_coeff_shift_minus_6, 0 to 3.</summary>
    public int ArCoeffShiftMinus6 { get; init; }

    /// <summary>grain_scale_shift, 0 to 3.</summary>
    public int GrainScaleShift { get; init; }

    /// <summary>cb_mult as coded, 0 to 255.</summary>
    public int CbMult { get; init; }

    public int CbLumaMult { get; init; }

    /// <summary>cb_offset as coded, 0 to 511.</summary>
    public int CbOffset { get; init; }

    public int CrMult { get; init; }

    public int CrLumaMult { get; init; }

    public int CrOffset { get; init; }

    public bool OverlapFlag { get; init; }

    public bool ClipToRestrictedRange { get; init; }

    /// <summary>matrix_coefficients of the sequence header; only MC_IDENTITY (0) makes a difference.</summary>
    public int MatrixCoefficients { get; init; }
}
