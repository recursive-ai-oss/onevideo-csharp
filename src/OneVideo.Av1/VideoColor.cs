namespace RecursiveAI.OneVideo;

/// <summary>Colour primaries, numbered as in ITU-T H.273.</summary>
public enum ColorPrimaries
{
    Bt709 = 1,
    Unspecified = 2,
    Bt470M = 4,
    Bt470Bg = 5,
    Smpte170M = 6,
    Smpte240M = 7,
    Film = 8,
    Bt2020 = 9,
    Xyz = 10,
    Smpte431 = 11,
    Smpte432 = 12,
    Ebu3213 = 22,
}

/// <summary>Transfer characteristics, numbered as in ITU-T H.273.</summary>
public enum TransferCharacteristics
{
    Bt709 = 1,
    Unspecified = 2,
    Bt470M = 4,
    Bt470Bg = 5,
    Smpte170M = 6,
    Smpte240M = 7,
    Linear = 8,
    Log100 = 9,
    Log316 = 10,
    Iec61966 = 11,
    Bt1361 = 12,
    Srgb = 13,
    Bt2020TenBit = 14,
    Bt2020TwelveBit = 15,
    Pq = 16,
    Smpte428 = 17,
    Hlg = 18,
}

/// <summary>Matrix coefficients, numbered as in ITU-T H.273.</summary>
public enum MatrixCoefficients
{
    Identity = 0,
    Bt709 = 1,
    Unspecified = 2,
    Fcc = 4,
    Bt470Bg = 5,
    Smpte170M = 6,
    Smpte240M = 7,
    YCgCo = 8,
    Bt2020NonConstant = 9,
    Bt2020Constant = 10,
}

/// <summary>Where chroma samples sit relative to luma in subsampled pictures.</summary>
public enum ChromaLocation
{
    Unspecified = 0,
    Left = 1,
    Center = 2,
    TopLeft = 3,
}

/// <summary>
/// The signalled colour of a picture. Start from <see cref="Unspecified"/>: the <c>default</c> value of this struct is not it.
/// </summary>
public readonly record struct VideoColorDescription(
    ColorPrimaries Primaries,
    TransferCharacteristics Transfer,
    MatrixCoefficients Matrix,
    bool FullRange,
    ChromaLocation ChromaLocation = ChromaLocation.Unspecified)
{
    public static VideoColorDescription Unspecified => new(ColorPrimaries.Unspecified, TransferCharacteristics.Unspecified, MatrixCoefficients.Unspecified, false);
}

/// <summary>Width of a sample relative to its height.</summary>
public readonly record struct PixelAspectRatio(int Numerator, int Denominator)
{
    public static PixelAspectRatio Square => new(1, 1);
}
