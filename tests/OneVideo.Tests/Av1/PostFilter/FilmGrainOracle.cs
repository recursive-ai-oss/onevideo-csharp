using System.Text.Json;
using RecursiveAI.OneVideo.Av1.PostFilter;

namespace RecursiveAI.OneVideo.Tests.Av1.PostFilter;

/// <summary>
/// Applies grain to frames decoded without it, with the film_grain_params a header trace reports. The JSON holds width,
/// height, depth, mono, matrix and one object of syntax elements per frame; pictures are raw planar 4:2:0 or grey.
/// </summary>
internal static class FilmGrainOracle
{
    public static byte[] Apply(string json, byte[] pictures)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        int width = root.GetProperty("width").GetInt32();
        int height = root.GetProperty("height").GetInt32();
        int depth = root.GetProperty("depth").GetInt32();
        bool mono = root.GetProperty("mono").GetBoolean();
        int matrix = root.GetProperty("matrix").GetInt32();

        using TestFrames frames = new();
        VideoFrame input = frames.Rent(width, height, depth, mono);
        VideoFrame output = frames.Rent(width, height, depth, mono);
        FilmGrain grain = new();
        using MemoryStream result = new();
        int offset = 0;
        foreach (JsonElement frame in root.GetProperty("frames").EnumerateArray())
        {
            for (int plane = 0; plane < TestFrames.Planes(input); plane++)
            {
                for (int y = 0; y < input.GetVisible((VideoPlane)plane).Height; y++)
                {
                    for (int x = 0; x < input.GetVisible((VideoPlane)plane).Width; x++)
                    {
                        int sample = pictures[offset++];
                        if (depth > 8)
                        {
                            sample |= pictures[offset++] << 8;
                        }

                        TestFrames.Set(input, plane, x, y, sample);
                    }
                }
            }

            if (frame.GetProperty("apply_grain").GetInt32() == 0)
            {
                throw new NotSupportedException("A frame without grain.");
            }

            grain.Apply(Parameters(frame, width, height, matrix), input, output);
            for (int plane = 0; plane < TestFrames.Planes(output); plane++)
            {
                for (int y = 0; y < output.GetVisible((VideoPlane)plane).Height; y++)
                {
                    result.Write(output.GetVisibleRow((VideoPlane)plane, y));
                }
            }
        }

        return result.ToArray();
    }

    private static FilmGrainParams Parameters(JsonElement frame, int width, int height, int matrix)
    {
        int Value(string name) => frame.TryGetProperty(name, out JsonElement element) ? element.GetInt32() : 0;
        byte[] Values(string name) => frame.TryGetProperty(name, out JsonElement element)
            ? [.. element.EnumerateArray().Select(e => (byte)e.GetInt32())]
            : [];
        return new FilmGrainParams
        {
            Width = width,
            Height = height,
            GrainSeed = (ushort)Value("grain_seed"),
            NumYPoints = Value("num_y_points"),
            PointYValue = Values("point_y_value"),
            PointYScaling = Values("point_y_scaling"),
            ChromaScalingFromLuma = Value("chroma_scaling_from_luma") != 0,
            NumCbPoints = Value("num_cb_points"),
            PointCbValue = Values("point_cb_value"),
            PointCbScaling = Values("point_cb_scaling"),
            NumCrPoints = Value("num_cr_points"),
            PointCrValue = Values("point_cr_value"),
            PointCrScaling = Values("point_cr_scaling"),
            GrainScalingMinus8 = Value("grain_scaling_minus_8"),
            ArCoeffLag = Value("ar_coeff_lag"),
            ArCoeffsYPlus128 = Values("ar_coeffs_y_plus_128"),
            ArCoeffsCbPlus128 = Values("ar_coeffs_cb_plus_128"),
            ArCoeffsCrPlus128 = Values("ar_coeffs_cr_plus_128"),
            ArCoeffShiftMinus6 = Value("ar_coeff_shift_minus_6"),
            GrainScaleShift = Value("grain_scale_shift"),
            CbMult = Value("cb_mult"),
            CbLumaMult = Value("cb_luma_mult"),
            CbOffset = Value("cb_offset"),
            CrMult = Value("cr_mult"),
            CrLumaMult = Value("cr_luma_mult"),
            CrOffset = Value("cr_offset"),
            OverlapFlag = Value("overlap_flag") != 0,
            ClipToRestrictedRange = Value("clip_to_restricted_range") != 0,
            MatrixCoefficients = matrix,
        };
    }
}
