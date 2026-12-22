using System.Runtime.CompilerServices;

namespace RecursiveAI.OneVideo;

/// <summary>The reference conversion, one pixel at a time. It also finishes the rows of the vector kernels.</summary>
internal static unsafe class ScalarConversion
{
    public static void Row<T>(ColorPlan plan, in FramePlanes planes, int row, uint* pixels, int first)
        where T : unmanaged
    {
        VideoRect visible = planes.Visible;
        int y = visible.Y + row;
        T* luma = planes.Y.Row<T>(y);
        for (int i = first; i < visible.Width; i++)
        {
            int x = visible.X + i;
            int l = Sample(luma, x, plan) - plan.LumaOffset;
            int u = Chroma<T>(plan, planes, planes.U, x, y) - plan.ChromaOffset;
            int v = Chroma<T>(plan, planes, planes.V, x, y) - plan.ChromaOffset;
            int r = Matrix(plan, 0, l, u, v);
            int g = Matrix(plan, 3, l, u, v);
            int b = Matrix(plan, 6, l, u, v);
            if (plan.Mapped)
            {
                Map(plan, ref r, ref g, ref b);
            }

            pixels[i] = Pack(plan.Bgra, r, g, b, 255);
        }
    }

    /// <summary>Puts the alpha plane into a converted row.</summary>
    public static void ApplyAlpha<T>(ColorPlan plan, in FramePlanes planes, int row, uint* pixels, bool premultiply)
        where T : unmanaged
    {
        VideoRect visible = planes.Visible;
        T* alpha = planes.Alpha.Row<T>(visible.Y + row) + visible.X;
        int max = plan.SampleMask;
        for (int i = 0; i < visible.Width; i++)
        {
            uint a = (uint)((Sample(alpha, i, plan) * 255) + (max / 2)) / (uint)max;
            uint pixel = pixels[i];
            uint c0 = pixel & 255;
            uint c1 = (pixel >> 8) & 255;
            uint c2 = (pixel >> 16) & 255;
            if (premultiply)
            {
                c0 = Scale(c0, a);
                c1 = Scale(c1, a);
                c2 = Scale(c2, a);
            }

            pixels[i] = c0 | (c1 << 8) | (c2 << 16) | (a << 24);
        }
    }

    /// <summary>A sample of a plane, limited to the bit depth.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Sample<T>(T* row, int index, ColorPlan plan)
        where T : unmanaged
        => (typeof(T) == typeof(byte) ? ((byte*)row)[index] : ((ushort*)row)[index]) & plan.SampleMask;

    // round(c * a / 255), exact for c and a up to 255.
    private static uint Scale(uint c, uint a)
    {
        uint t = (c * a) + 128;
        return (t + (t >> 8)) >> 8;
    }

    /// <summary>
    /// The chroma value at luma position (x, y), times 16: bilinear between the four nearest chroma samples of the visible area,
    /// with the siting of H.273 Table 8.
    /// </summary>
    private static int Chroma<T>(ColorPlan plan, in FramePlanes planes, PlanePointer plane, int x, int y)
        where T : unmanaged
    {
        if (plan.Key.Monochrome)
        {
            return plan.ChromaOffset;
        }

        VideoRect visible = planes.Visible;
        bool coSitedX = plan.Key.ChromaLocation is ChromaLocation.Left or ChromaLocation.TopLeft;
        bool coSitedY = plan.Key.ChromaLocation == ChromaLocation.TopLeft;
        (int x0, int x1, int wx) = Taps(x, planes.ShiftX, coSitedX, visible.X, visible.Width);
        (int y0, int y1, int wy) = Taps(y, planes.ShiftY, coSitedY, visible.Y, visible.Height);
        T* near = plane.Row<T>(y0);
        T* far = plane.Row<T>(y1);
        return (wy * ((wx * Sample(near, x0, plan)) + ((4 - wx) * Sample(near, x1, plan))))
            + ((4 - wy) * ((wx * Sample(far, x0, plan)) + ((4 - wx) * Sample(far, x1, plan))));
    }

    /// <summary>The two chroma samples around a luma position along one axis, and the first one's weight in quarters.</summary>
    private static (int Near, int Far, int NearWeight) Taps(int position, int shift, bool coSited, int visibleStart, int visibleLength)
    {
        if (shift == 0)
        {
            return (position, position, 4);
        }

        int near = position >> 1;
        bool odd = (position & 1) != 0;
        (int far, int weight) = coSited
            ? (odd ? (near + 1, 2) : (near, 4))
            : (odd ? (near + 1, 3) : (near - 1, 3));
        int first = visibleStart >> 1;
        int last = (visibleStart + visibleLength - 1) >> 1;
        return (near, Math.Clamp(far, first, last), weight);
    }

    private static int Matrix(ColorPlan plan, int row, int y, int u, int v)
    {
        int[] m = plan.Matrix;
        int value = (m[row] * y) + (m[row + 1] * u) + (m[row + 2] * v) + (1 << (plan.Shift - 1));
        return Math.Clamp(value >> plan.Shift, 0, plan.OutputMax);
    }

    // Non-linear R'G'B' codes to display codes, through linear light. The vector kernel performs the same operations in the
    // same order, so that the results are identical.
    private static void Map(ColorPlan plan, ref int r, ref int g, ref int b)
    {
        float lr = Float(plan.Decode[r]);
        float lg = Float(plan.Decode[g]);
        float lb = Float(plan.Decode[b]);

        if (plan.Hlg)
        {
            float scene = (0.2627f * lr) + (0.6780f * lg) + (0.0593f * lb);
            float ootf = Float(Lookup(plan.Ootf, scene, ColorPlan.OotfBase, ColorPlan.OotfShift));
            lr *= ootf;
            lg *= ootf;
            lb *= ootf;
        }

        float[] m = plan.Gamut;
        float x = (m[0] * lr) + (m[1] * lg) + (m[2] * lb);
        float y = (m[3] * lr) + (m[4] * lg) + (m[5] * lb);
        float z = (m[6] * lr) + (m[7] * lg) + (m[8] * lb);

        // Out of gamut: move towards the grey of the same luminance until no channel is negative.
        float luminance = MathF.Max((0.2126f * x) + (0.7152f * y) + (0.0722f * z), 0f);
        float lowest = MathF.Min(MathF.Min(x, y), z);
        float keep = lowest < 0f ? luminance / (luminance - lowest) : 1f;
        x = luminance + ((x - luminance) * keep);
        y = luminance + ((y - luminance) * keep);
        z = luminance + ((z - luminance) * keep);

        float highest = MathF.Max(MathF.Max(x, y), z);
        float gain = Float(Lookup(plan.Tone, highest, ColorPlan.ToneBase, ColorPlan.ToneShift));
        r = Encode(plan, x * gain);
        g = Encode(plan, y * gain);
        b = Encode(plan, z * gain);
    }

    private static int Encode(ColorPlan plan, float value)
        => Lookup(plan.Encode, value, ColorPlan.EncodeBase, ColorPlan.EncodeShift);

    // Values below the table's range, negative ones included, take the first entry.
    private static int Lookup(int[] table, float value, int baseBits, int shift)
    {
        int index = (Math.Max(BitConverter.SingleToInt32Bits(value), baseBits) - baseBits) >> shift;
        return table[Math.Min(index, table.Length - 1)];
    }

    private static float Float(int bits) => BitConverter.Int32BitsToSingle(bits);

    private static uint Pack(bool bgra, int r, int g, int b, int a)
        => (uint)((bgra ? b : r) | (g << 8) | ((bgra ? r : b) << 16) | (a << 24));
}
