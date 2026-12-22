namespace RecursiveAI.OneVideo.Vp8;

/// <summary>The inverse transforms of RFC 6386 sections 14.3 to 14.5.</summary>
internal static class Transforms
{
    /// <summary>Inverts the Walsh-Hadamard transform into the first coefficient of each of 16 blocks.</summary>
    public static void InverseWalshHadamard(ReadOnlySpan<short> input, Span<short> blocks)
    {
        Span<short> temp = stackalloc short[16];
        for (int i = 0; i < 4; i++)
        {
            int a = input[i] + input[12 + i];
            int b = input[4 + i] + input[8 + i];
            int c = input[4 + i] - input[8 + i];
            int d = input[i] - input[12 + i];
            temp[i] = (short)(a + b);
            temp[4 + i] = (short)(c + d);
            temp[8 + i] = (short)(a - b);
            temp[12 + i] = (short)(d - c);
        }

        for (int i = 0; i < 16; i += 4)
        {
            int a = temp[i] + temp[i + 3];
            int b = temp[i + 1] + temp[i + 2];
            int c = temp[i + 1] - temp[i + 2];
            int d = temp[i] - temp[i + 3];
            blocks[i * 16] = (short)((a + b + 3) >> 3);
            blocks[(i + 1) * 16] = (short)((c + d + 3) >> 3);
            blocks[(i + 2) * 16] = (short)((a - b + 3) >> 3);
            blocks[(i + 3) * 16] = (short)((d - c + 3) >> 3);
        }
    }

    /// <summary>Inverts the DCT of one block and adds it to the prediction at <paramref name="at"/>.</summary>
    public static void AddInverseDct(ReadOnlySpan<short> input, Span<byte> plane, int at, int stride)
    {
        Span<short> temp = stackalloc short[16];
        for (int i = 0; i < 4; i++)
        {
            int a = input[i] + input[8 + i];
            int b = input[i] - input[8 + i];
            int c = Sine(input[4 + i]) - Cosine(input[12 + i]);
            int d = Cosine(input[4 + i]) + Sine(input[12 + i]);
            temp[i] = (short)(a + d);
            temp[12 + i] = (short)(a - d);
            temp[4 + i] = (short)(b + c);
            temp[8 + i] = (short)(b - c);
        }

        for (int y = 0; y < 4; y++, at += stride)
        {
            int i = y * 4;
            int a = temp[i] + temp[i + 2];
            int b = temp[i] - temp[i + 2];
            int c = Sine(temp[i + 1]) - Cosine(temp[i + 3]);
            int d = Cosine(temp[i + 1]) + Sine(temp[i + 3]);
            Span<byte> row = plane.Slice(at, 4);
            row[3] = Clamp(row[3] + (short)((a - d + 4) >> 3));
            row[0] = Clamp(row[0] + (short)((a + d + 4) >> 3));
            row[1] = Clamp(row[1] + (short)((b + c + 4) >> 3));
            row[2] = Clamp(row[2] + (short)((b - c + 4) >> 3));
        }
    }

    /// <summary><see cref="AddInverseDct"/> for a block whose only coefficient is the first.</summary>
    public static void AddDc(short dc, Span<byte> plane, int at, int stride)
    {
        int value = (dc + 4) >> 3;
        for (int y = 0; y < 4; y++, at += stride)
        {
            Span<byte> row = plane.Slice(at, 4);
            row[3] = Clamp(row[3] + value);
            row[0] = Clamp(row[0] + value);
            row[1] = Clamp(row[1] + value);
            row[2] = Clamp(row[2] + value);
        }
    }

    public static byte Clamp(int value) => (byte)Math.Clamp(value, 0, 255);

    // sqrt(2) * sin(pi/8) and sqrt(2) * cos(pi/8) in 16-bit fixed point.
    private static int Sine(int value) => (value * 35468) >> 16;

    private static int Cosine(int value) => value + ((value * 20091) >> 16);
}
