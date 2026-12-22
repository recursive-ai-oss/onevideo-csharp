namespace RecursiveAI.OneVideo;

/// <summary>The colour formulas of the standards, in double precision. Only table and coefficient building uses them.</summary>
internal static class ColorMath
{
    /// <summary>HDR reference white, shown as SDR white's neighbourhood (ITU-R BT.2408).</summary>
    public const double SdrWhiteNits = 203;

    /// <summary>The SDR reference display's exponent (ITU-R BT.1886 with zero black).</summary>
    public const double DisplayGamma = 2.4;

    // SMPTE ST 2084 / ITU-R BT.2100 Table 4.
    private const double M1 = 2610.0 / 16384;
    private const double M2 = 2523.0 / 4096 * 128;
    private const double C1 = 3424.0 / 4096;
    private const double C2 = 2413.0 / 4096 * 32;
    private const double C3 = 2392.0 / 4096 * 32;

    public static double PqToNits(double signal)
    {
        double p = Math.Pow(signal, 1 / M2);
        return 10000 * Math.Pow(Math.Max(p - C1, 0) / (C2 - (C3 * p)), 1 / M1);
    }

    public static double NitsToPq(double nits)
    {
        double y = Math.Pow(Math.Max(nits, 0) / 10000, M1);
        return Math.Pow((C1 + (C2 * y)) / (1 + (C3 * y)), M2);
    }

    /// <summary>The inverse HLG OETF (BT.2100 Table 5): signal to scene light, both from 0 to 1.</summary>
    public static double HlgToScene(double signal)
    {
        const double A = 0.17883277;
        const double B = 1 - (4 * A);
        double c = 0.5 - (A * Math.Log(4 * A));
        return signal <= 0.5 ? signal * signal / 3 : (Math.Exp((signal - c) / A) + B) / 12;
    }

    /// <summary>IEC 61966-2-1, as in H.273 transfer characteristics 13.</summary>
    public static double SrgbFromLinear(double linear)
        => linear <= 0.0031308 ? 12.92 * linear : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;

    /// <summary>
    /// Maps luminance up to <paramref name="peak"/> into 0 to 1, both in units of SDR white: the EETF of BT.2408 Annex 5 with
    /// black at zero. A 1:1 region in PQ is followed by a Hermite roll-off from the knee to the peak.
    /// </summary>
    public static double ToneMap(double value, double peak)
    {
        if (peak <= 1)
        {
            return Math.Min(value, 1);
        }

        double sourceWhite = NitsToPq(peak * SdrWhiteNits);
        double e = Math.Min(NitsToPq(value * SdrWhiteNits) / sourceWhite, 1);
        double maxLum = NitsToPq(SdrWhiteNits) / sourceWhite;
        double knee = (1.5 * maxLum) - 0.5;
        if (e < knee)
        {
            return Math.Min(value, 1);
        }

        double t = (e - knee) / (1 - knee);
        double t2 = t * t;
        double t3 = t2 * t;
        double mapped = (((2 * t3) - (3 * t2) + 1) * knee) + ((t3 - (2 * t2) + t) * (1 - knee)) + (((-2 * t3) + (3 * t2)) * maxLum);
        return Math.Min(PqToNits(mapped * sourceWhite) / SdrWhiteNits, 1);
    }

    /// <summary>The matrix from (Y, Cb, Cr), chroma centred on zero, to (R, G, B): H.273 8.3.</summary>
    public static double[,] YuvToRgb(MatrixCoefficients matrix)
    {
        double kr, kb;
        switch (matrix)
        {
            case MatrixCoefficients.Identity:
                // Y carries G, Cb carries B and Cr carries R.
                return new double[,] { { 0, 0, 1 }, { 1, 0, 0 }, { 0, 1, 0 } };
            case MatrixCoefficients.YCgCo:
                return new double[,] { { 1, -1, 1 }, { 1, 1, 0 }, { 1, -1, -1 } };
            case MatrixCoefficients.Bt709:
                (kr, kb) = (0.2126, 0.0722);
                break;
            case MatrixCoefficients.Fcc:
                (kr, kb) = (0.30, 0.11);
                break;
            case MatrixCoefficients.Bt470Bg:
            case MatrixCoefficients.Smpte170M:
                (kr, kb) = (0.299, 0.114);
                break;
            case MatrixCoefficients.Smpte240M:
                (kr, kb) = (0.212, 0.087);
                break;
            case MatrixCoefficients.Bt2020NonConstant:
                (kr, kb) = (0.2627, 0.0593);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(matrix));
        }

        double kg = 1 - kr - kb;
        return new double[,]
        {
            { 1, 0, 2 * (1 - kr) },
            { 1, -2 * kb * (1 - kb) / kg, -2 * kr * (1 - kr) / kg },
            { 1, 2 * (1 - kb), 0 },
        };
    }

    /// <summary>The linear-light matrix from the given primaries to BT.709's; all have a D65 white.</summary>
    public static double[,] ToBt709(ColorPrimaries primaries)
    {
        if (primaries == ColorPrimaries.Bt709)
        {
            return new double[,] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
        }

        // Chromaticities of H.273 Table 2: red, green, blue.
        double[,] source = primaries == ColorPrimaries.Bt2020
            ? RgbToXyz(0.708, 0.292, 0.170, 0.797, 0.131, 0.046)
            : RgbToXyz(0.680, 0.320, 0.265, 0.690, 0.150, 0.060);
        double[,] target = Invert(RgbToXyz(0.640, 0.330, 0.300, 0.600, 0.150, 0.060));
        return Multiply(target, source);
    }

    private static double[,] RgbToXyz(double xr, double yr, double xg, double yg, double xb, double yb)
    {
        const double Xw = 0.3127;
        const double Yw = 0.3290;
        double[,] m =
        {
            { xr / yr, xg / yg, xb / yb },
            { 1, 1, 1 },
            { (1 - xr - yr) / yr, (1 - xg - yg) / yg, (1 - xb - yb) / yb },
        };

        // Scale each primary so that R = G = B = 1 is the white point.
        double[,] inverse = Invert(m);
        for (int column = 0; column < 3; column++)
        {
            double s = (inverse[column, 0] * Xw / Yw) + inverse[column, 1] + (inverse[column, 2] * (1 - Xw - Yw) / Yw);
            for (int row = 0; row < 3; row++)
            {
                m[row, column] *= s;
            }
        }

        return m;
    }

    private static double[,] Invert(double[,] m)
    {
        double[,] result = new double[3, 3];
        for (int r = 0; r < 3; r++)
        {
            for (int c = 0; c < 3; c++)
            {
                result[c, r] = (m[(r + 1) % 3, (c + 1) % 3] * m[(r + 2) % 3, (c + 2) % 3])
                    - (m[(r + 1) % 3, (c + 2) % 3] * m[(r + 2) % 3, (c + 1) % 3]);
            }
        }

        double determinant = (m[0, 0] * result[0, 0]) + (m[0, 1] * result[1, 0]) + (m[0, 2] * result[2, 0]);
        for (int r = 0; r < 3; r++)
        {
            for (int c = 0; c < 3; c++)
            {
                result[r, c] /= determinant;
            }
        }

        return result;
    }

    private static double[,] Multiply(double[,] a, double[,] b)
    {
        double[,] result = new double[3, 3];
        for (int r = 0; r < 3; r++)
        {
            for (int c = 0; c < 3; c++)
            {
                result[r, c] = (a[r, 0] * b[0, c]) + (a[r, 1] * b[1, c]) + (a[r, 2] * b[2, c]);
            }
        }

        return result;
    }
}
