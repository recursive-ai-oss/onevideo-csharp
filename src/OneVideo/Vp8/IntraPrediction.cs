namespace RecursiveAI.OneVideo.Vp8;

/// <summary>Macroblock modes; the first five are also the intra modes (RFC 6386 sections 11 and 16).</summary>
internal enum MacroblockMode : byte
{
    Dc,
    Vertical,
    Horizontal,
    TrueMotion,
    Subblocks,
    Nearest,
    Near,
    Zero,
    New,
    Split,
}

internal enum SubblockMode : byte
{
    Dc,
    TrueMotion,
    Vertical,
    Horizontal,
    LeftDown,
    RightDown,
    VerticalRight,
    VerticalLeft,
    HorizontalDown,
    HorizontalUp,
}

/// <summary>
/// Intra prediction (RFC 6386 section 12). The row above and the column left of a block are read from the plane itself; at
/// picture edges the caller has put the specified substitute values in the frame's border.
/// </summary>
internal static class IntraPrediction
{
    /// <param name="plane">The whole plane.</param>
    /// <param name="at">Index of the block's first sample.</param>
    /// <param name="stride">Distance between rows.</param>
    /// <param name="size">16 for luma, 8 for chroma.</param>
    /// <param name="mode">One of the four whole-block modes.</param>
    /// <param name="hasAbove">Whether the block is below the picture's top edge.</param>
    /// <param name="hasLeft">Whether the block is right of the picture's left edge.</param>
    public static void PredictBlock(Span<byte> plane, int at, int stride, int size, MacroblockMode mode, bool hasAbove, bool hasLeft)
    {
        int above = at - stride;
        switch (mode)
        {
            case MacroblockMode.Dc:
                {
                    int value = 128;
                    if (hasAbove || hasLeft)
                    {
                        int sum = 0;
                        int shift = (size == 16 ? 3 : 2) + (hasAbove ? 1 : 0) + (hasLeft ? 1 : 0);
                        for (int i = 0; i < size; i++)
                        {
                            sum += (hasAbove ? plane[above + i] : 0) + (hasLeft ? plane[at + (i * stride) - 1] : 0);
                        }

                        value = (sum + (1 << (shift - 1))) >> shift;
                    }

                    for (int y = 0; y < size; y++)
                    {
                        plane.Slice(at + (y * stride), size).Fill((byte)value);
                    }

                    break;
                }

            case MacroblockMode.Vertical:
                for (int y = 0; y < size; y++)
                {
                    plane.Slice(above, size).CopyTo(plane.Slice(at + (y * stride), size));
                }

                break;

            case MacroblockMode.Horizontal:
                for (int y = 0; y < size; y++)
                {
                    int row = at + (y * stride);
                    plane.Slice(row, size).Fill(plane[row - 1]);
                }

                break;

            default:
                {
                    int corner = plane[above - 1];
                    for (int y = 0; y < size; y++)
                    {
                        int row = at + (y * stride);
                        int difference = plane[row - 1] - corner;
                        for (int x = 0; x < size; x++)
                        {
                            plane[row + x] = Transforms.Clamp(plane[above + x] + difference);
                        }
                    }

                    break;
                }
        }
    }

    /// <summary>Predicts one 4x4 luma subblock (section 12.3).</summary>
    /// <param name="plane">The luma plane.</param>
    /// <param name="at">Index of the subblock's first sample.</param>
    /// <param name="stride">Distance between rows.</param>
    /// <param name="aboveRight">Index of the four samples that continue the row above.</param>
    /// <param name="mode">The subblock's mode.</param>
    public static void PredictSubblock(Span<byte> plane, int at, int stride, int aboveRight, SubblockMode mode)
    {
        // The edge, from the bottom of the left column up to the corner and then rightwards along the row above.
        Span<byte> e = stackalloc byte[13];
        e[0] = plane[at + (3 * stride) - 1];
        e[1] = plane[at + (2 * stride) - 1];
        e[2] = plane[at + stride - 1];
        e[3] = plane[at - 1];
        e[4] = plane[at - stride - 1];
        plane.Slice(at - stride, 4).CopyTo(e[5..]);
        plane.Slice(aboveRight, 4).CopyTo(e[9..]);

        Span<byte> b = stackalloc byte[16];
        switch (mode)
        {
            case SubblockMode.Dc:
                b.Fill((byte)((e[0] + e[1] + e[2] + e[3] + e[5] + e[6] + e[7] + e[8] + 4) >> 3));
                break;

            case SubblockMode.TrueMotion:
                for (int y = 0; y < 4; y++)
                {
                    for (int x = 0; x < 4; x++)
                    {
                        b[(y * 4) + x] = Transforms.Clamp(e[3 - y] + e[5 + x] - e[4]);
                    }
                }

                break;

            case SubblockMode.Vertical:
                for (int x = 0; x < 4; x++)
                {
                    b[x] = b[4 + x] = b[8 + x] = b[12 + x] = Average3(e, 5 + x);
                }

                break;

            case SubblockMode.Horizontal:
                b[..4].Fill(Average3(e, 3));
                b.Slice(4, 4).Fill(Average3(e, 2));
                b.Slice(8, 4).Fill(Average3(e, 1));
                b.Slice(12, 4).Fill((byte)((e[1] + (3 * e[0]) + 2) >> 2));
                break;

            case SubblockMode.LeftDown:
                for (int y = 0; y < 4; y++)
                {
                    for (int x = 0; x < 4; x++)
                    {
                        int i = x + y;
                        b[(y * 4) + x] = i < 6 ? Average3(e, 6 + i) : (byte)((e[11] + (3 * e[12]) + 2) >> 2);
                    }
                }

                break;

            case SubblockMode.RightDown:
                for (int y = 0; y < 4; y++)
                {
                    for (int x = 0; x < 4; x++)
                    {
                        b[(y * 4) + x] = Average3(e, 4 + x - y);
                    }
                }

                break;

            case SubblockMode.VerticalRight:
                b[12] = Average3(e, 2);
                b[8] = Average3(e, 3);
                b[13] = b[4] = Average3(e, 4);
                b[9] = b[0] = Average2(e, 4);
                b[14] = b[5] = Average3(e, 5);
                b[10] = b[1] = Average2(e, 5);
                b[15] = b[6] = Average3(e, 6);
                b[11] = b[2] = Average2(e, 6);
                b[7] = Average3(e, 7);
                b[3] = Average2(e, 7);
                break;

            case SubblockMode.VerticalLeft:
                b[0] = Average2(e, 5);
                b[4] = Average3(e, 6);
                b[8] = b[1] = Average2(e, 6);
                b[5] = b[12] = Average3(e, 7);
                b[9] = b[2] = Average2(e, 7);
                b[13] = b[6] = Average3(e, 8);
                b[10] = b[3] = Average2(e, 8);
                b[14] = b[7] = Average3(e, 9);
                b[11] = Average3(e, 10);
                b[15] = Average3(e, 11);
                break;

            case SubblockMode.HorizontalDown:
                b[12] = Average2(e, 0);
                b[13] = Average3(e, 1);
                b[8] = b[14] = Average2(e, 1);
                b[9] = b[15] = Average3(e, 2);
                b[10] = b[4] = Average2(e, 2);
                b[11] = b[5] = Average3(e, 3);
                b[6] = b[0] = Average2(e, 3);
                b[7] = b[1] = Average3(e, 4);
                b[2] = Average3(e, 5);
                b[3] = Average3(e, 6);
                break;

            default:
                {
                    // Left column only, top to bottom: l0 = e[3] down to l3 = e[0].
                    b[0] = (byte)((e[3] + e[2] + 1) >> 1);
                    b[1] = Average3(e, 2);
                    b[2] = b[4] = (byte)((e[2] + e[1] + 1) >> 1);
                    b[3] = b[5] = Average3(e, 1);
                    b[6] = b[8] = (byte)((e[1] + e[0] + 1) >> 1);
                    b[7] = b[9] = (byte)((e[1] + (3 * e[0]) + 2) >> 2);
                    b[10] = b[11] = b[12] = b[13] = b[14] = b[15] = e[0];
                    break;
                }
        }

        for (int y = 0; y < 4; y++)
        {
            b.Slice(y * 4, 4).CopyTo(plane.Slice(at + (y * stride), 4));
        }
    }

    private static byte Average2(ReadOnlySpan<byte> e, int i) => (byte)((e[i] + e[i + 1] + 1) >> 1);

    private static byte Average3(ReadOnlySpan<byte> e, int i) => (byte)((e[i - 1] + (2 * e[i]) + e[i + 1] + 2) >> 2);
}
