using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// Scaling and inverse transforms (clause 8.5). Coefficient blocks are in raster order. The functions that add a residual to
/// the picture also zero the coefficients they consumed, leaving the buffer ready for the next macroblock.
/// </summary>
internal static unsafe class Transforms
{
    /// <summary>Scaling (clause 8.5.12.1) and the 4x4 transform (8.5.12.2), added to the prediction.</summary>
    /// <param name="d">The block's top-left sample.</param>
    /// <param name="stride">Picture stride in bytes.</param>
    /// <param name="c">16 levels.</param>
    /// <param name="scale">LevelScale4x4 for qP % 6, 16 entries.</param>
    /// <param name="qp">qP.</param>
    /// <param name="hasDc">True when c[0] is an already scaled DC value from a DC transform.</param>
    /// <param name="max">The largest sample value; above 255 the samples are 16 bits wide.</param>
    public static void Add4x4(byte* d, int stride, Span<int> c, ReadOnlySpan<int> scale, int qp, bool hasDc, int max = 255)
    {
        if (Vector128.IsHardwareAccelerated)
        {
            TransformKernels.Add4x4(d, stride, c, scale, qp, hasDc, max);
        }
        else
        {
            Add4x4Scalar(d, stride, c, scale, qp, hasDc, max);
        }
    }

    public static void Add4x4Scalar(byte* d, int stride, Span<int> c, ReadOnlySpan<int> scale, int qp, bool hasDc, int max = 255)
    {
        Span<int> t = stackalloc int[16];
        int shift = qp / 6;
        for (int i = 0; i < 16; i++)
        {
            t[i] = shift >= 4 ? (c[i] * scale[i]) << (shift - 4) : ((c[i] * scale[i]) + (1 << (3 - shift))) >> (4 - shift);
        }

        if (hasDc)
        {
            t[0] = c[0];
        }

        c[..16].Clear();
        for (int i = 0; i < 16; i += 4)
        {
            int e0 = t[i] + t[i + 2];
            int e1 = t[i] - t[i + 2];
            int e2 = (t[i + 1] >> 1) - t[i + 3];
            int e3 = t[i + 1] + (t[i + 3] >> 1);
            t[i] = e0 + e3;
            t[i + 1] = e1 + e2;
            t[i + 2] = e1 - e2;
            t[i + 3] = e0 - e3;
        }

        for (int x = 0; x < 4; x++)
        {
            int e0 = t[x] + t[x + 8];
            int e1 = t[x] - t[x + 8];
            int e2 = (t[x + 4] >> 1) - t[x + 12];
            int e3 = t[x + 4] + (t[x + 12] >> 1);
            Add(d, x, e0 + e3, max);
            Add(d + stride, x, e1 + e2, max);
            Add(d + (2 * stride), x, e1 - e2, max);
            Add(d + (3 * stride), x, e0 - e3, max);
        }
    }

    private static void Add(byte* row, int x, int residual, int max)
    {
        if (max == 255)
        {
            row[x] = (byte)Math.Clamp(row[x] + ((residual + 32) >> 6), 0, 255);
        }
        else
        {
            ushort* samples = (ushort*)row;
            samples[x] = (ushort)Math.Clamp(samples[x] + ((residual + 32) >> 6), 0, max);
        }
    }

    /// <summary>Scaling (clause 8.5.13.1) and the 8x8 transform (8.5.13.2), added to the prediction.</summary>
    public static void Add8x8(byte* d, int stride, Span<int> c, ReadOnlySpan<int> scale, int qp, int max = 255)
    {
        if (Vector128.IsHardwareAccelerated)
        {
            TransformKernels.Add8x8(d, stride, c, scale, qp, max);
        }
        else
        {
            Add8x8Scalar(d, stride, c, scale, qp, max);
        }
    }

    public static void Add8x8Scalar(byte* d, int stride, Span<int> c, ReadOnlySpan<int> scale, int qp, int max = 255)
    {
        Span<int> t = stackalloc int[64];
        int shift = qp / 6;
        for (int i = 0; i < 64; i++)
        {
            t[i] = shift >= 6 ? (c[i] * scale[i]) << (shift - 6) : ((c[i] * scale[i]) + (1 << (5 - shift))) >> (6 - shift);
        }

        c[..64].Clear();
        for (int i = 0; i < 64; i += 8)
        {
            Transform8(t[i..], 1);
        }

        for (int x = 0; x < 8; x++)
        {
            Transform8(t[x..], 8);
            for (int y = 0; y < 8; y++)
            {
                Add(d + (y * stride), x, t[x + (8 * y)], max);
            }
        }
    }

    private static void Transform8(Span<int> v, int step)
    {
        int d0 = v[0], d1 = v[step], d2 = v[2 * step], d3 = v[3 * step];
        int d4 = v[4 * step], d5 = v[5 * step], d6 = v[6 * step], d7 = v[7 * step];
        int e0 = d0 + d4;
        int e1 = -d3 + d5 - d7 - (d7 >> 1);
        int e2 = d0 - d4;
        int e3 = d1 + d7 - d3 - (d3 >> 1);
        int e4 = (d2 >> 1) - d6;
        int e5 = -d1 + d7 + d5 + (d5 >> 1);
        int e6 = d2 + (d6 >> 1);
        int e7 = d3 + d5 + d1 + (d1 >> 1);
        int f0 = e0 + e6;
        int f1 = e1 + (e7 >> 2);
        int f2 = e2 + e4;
        int f3 = e3 + (e5 >> 2);
        int f4 = e2 - e4;
        int f5 = (e3 >> 2) - e5;
        int f6 = e0 - e6;
        int f7 = e7 - (e1 >> 2);
        v[0] = f0 + f7;
        v[step] = f2 + f5;
        v[2 * step] = f4 + f3;
        v[3 * step] = f6 + f1;
        v[4 * step] = f6 - f1;
        v[5 * step] = f4 - f3;
        v[6 * step] = f2 - f5;
        v[7 * step] = f0 - f7;
    }

    /// <summary>The Intra_16x16 luma DC transform and its scaling (clause 8.5.10), in place.</summary>
    public static void LumaDc(Span<int> c, int levelScale, int qp)
    {
        Span<int> t = stackalloc int[16];
        for (int i = 0; i < 4; i++)
        {
            int a = c[i * 4], b = c[(i * 4) + 1], e = c[(i * 4) + 2], f = c[(i * 4) + 3];
            t[i * 4] = a + b + e + f;
            t[(i * 4) + 1] = a + b - e - f;
            t[(i * 4) + 2] = a - b - e + f;
            t[(i * 4) + 3] = a - b + e - f;
        }

        int shift = qp / 6;
        for (int x = 0; x < 4; x++)
        {
            int a = t[x], b = t[x + 4], e = t[x + 8], f = t[x + 12];
            c[x] = a + b + e + f;
            c[x + 4] = a + b - e - f;
            c[x + 8] = a - b - e + f;
            c[x + 12] = a - b + e - f;
        }

        for (int i = 0; i < 16; i++)
        {
            c[i] = shift >= 6 ? (c[i] * levelScale) << (shift - 6) : ((c[i] * levelScale) + (1 << (5 - shift))) >> (6 - shift);
        }
    }

    /// <summary>The 4:2:0 chroma DC transform and its scaling (clause 8.5.11), in place.</summary>
    public static void ChromaDc(Span<int> c, int levelScale, int qp)
    {
        int a = c[0], b = c[1], e = c[2], f = c[3];
        c[0] = a + b + e + f;
        c[1] = a - b + e - f;
        c[2] = a + b - e - f;
        c[3] = a - b - e + f;
        for (int i = 0; i < 4; i++)
        {
            c[i] = ((c[i] * levelScale) << (qp / 6)) >> 5;
        }
    }
}
