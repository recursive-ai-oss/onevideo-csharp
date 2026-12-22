using T = RecursiveAI.OneVideo.Av1.Av1Tables;

namespace RecursiveAI.OneVideo.Av1;

/// <summary>The blending masks of compound prediction (sections 7.11.3.11 to 7.11.3.13). Each is written w wide.</summary>
internal static class Masks
{
    private const int MasterSize = 64;

    // WedgeMasks[bsize][flipSign][wedge], each block width by block height.
    private static readonly byte[]?[] WedgeMasks = CreateWedgeMasks();

    public static void Wedge(int miSize, int sign, int index, int w, int h, byte[] mask) =>
        WedgeMasks[miSize]!.AsSpan((((sign * 16) + index) * w * h), w * h).CopyTo(mask);

    public static void InterIntra(int mode, int w, int h, byte[] mask)
    {
        int scale = 128 / Math.Max(h, w);
        for (int i = 0; i < h; i++)
        {
            for (int j = 0; j < w; j++)
            {
                mask[(i * w) + j] = mode switch
                {
                    1 => T.IiWeights1d[i * scale],
                    2 => T.IiWeights1d[j * scale],
                    3 => T.IiWeights1d[Math.Min(i, j) * scale],
                    _ => 32,
                };
            }
        }
    }

    public static void DifferenceWeighted(int[] pred0, int[] pred1, int w, int h, int maskType, int bitDepth, int interPostRound, byte[] mask)
    {
        int shift = bitDepth - 8 + interPostRound;
        for (int i = 0; i < w * h; i++)
        {
            int diff = Math.Abs(pred0[i] - pred1[i]);
            if (shift > 0)
            {
                diff = (diff + (1 << (shift - 1))) >> shift;
            }

            int m = Math.Clamp(38 + (diff / 16), 0, 64);
            mask[i] = (byte)(maskType != 0 ? 64 - m : m);
        }
    }

    private static byte[]?[] CreateWedgeMasks()
    {
        const int Horizontal = 0;
        const int Vertical = 1;
        const int Oblique27 = 2;
        const int Oblique63 = 3;
        const int Oblique117 = 4;
        const int Oblique153 = 5;
        byte[][] master = new byte[6][];
        for (int i = 0; i < 6; i++)
        {
            master[i] = new byte[MasterSize * MasterSize];
        }

        const int W = MasterSize;
        for (int j = 0; j < W; j++)
        {
            int shift = MasterSize / 4;
            for (int i = 0; i < W; i += 2)
            {
                master[Oblique63][(i * W) + j] = T.WedgeMasterObliqueEven[Math.Clamp(j - shift, 0, W - 1)];
                shift -= 1;
                master[Oblique63][((i + 1) * W) + j] = T.WedgeMasterObliqueOdd[Math.Clamp(j - shift, 0, W - 1)];
                master[Vertical][(i * W) + j] = T.WedgeMasterVertical[j];
                master[Vertical][((i + 1) * W) + j] = T.WedgeMasterVertical[j];
            }
        }

        for (int i = 0; i < W; i++)
        {
            for (int j = 0; j < W; j++)
            {
                byte msk = master[Oblique63][(i * W) + j];
                master[Oblique27][(j * W) + i] = msk;
                master[Oblique117][(i * W) + W - 1 - j] = (byte)(64 - msk);
                master[Oblique153][((W - 1 - j) * W) + i] = (byte)(64 - msk);
                master[Horizontal][(j * W) + i] = master[Vertical][(i * W) + j];
            }
        }

        byte[]?[] result = new byte[22][];
        for (int bsize = 3; bsize < 22; bsize++)
        {
            if (T.WedgeBits[bsize] == 0)
            {
                continue;
            }

            int w4 = T.Num4x4Wide[bsize];
            int h4 = T.Num4x4High[bsize];
            int w = w4 * 4;
            int h = h4 * 4;
            int shape = h4 > w4 ? 0 : h4 < w4 ? 1 : 2;
            byte[] masks = new byte[2 * 16 * w * h];
            for (int wedge = 0; wedge < 16; wedge++)
            {
                int entry = ((shape * 16) + wedge) * 3;
                int dir = T.WedgeCodebook[entry];
                int xoff = (MasterSize / 2) - ((T.WedgeCodebook[entry + 1] * w) >> 3);
                int yoff = (MasterSize / 2) - ((T.WedgeCodebook[entry + 2] * h) >> 3);
                int sum = 0;
                for (int i = 0; i < w; i++)
                {
                    sum += master[dir][(yoff * W) + xoff + i];
                }

                for (int i = 1; i < h; i++)
                {
                    sum += master[dir][((yoff + i) * W) + xoff];
                }

                int average = (sum + ((w + h - 1) / 2)) / (w + h - 1);
                int flipSign = average < 32 ? 1 : 0;
                for (int i = 0; i < h; i++)
                {
                    for (int j = 0; j < w; j++)
                    {
                        byte value = master[dir][((yoff + i) * W) + xoff + j];
                        masks[((((flipSign * 16) + wedge) * w) * h) + (i * w) + j] = value;
                        masks[(((((1 - flipSign) * 16) + wedge) * w) * h) + (i * w) + j] = (byte)(64 - value);
                    }
                }
            }

            result[bsize] = masks;
        }

        return result;
    }
}
