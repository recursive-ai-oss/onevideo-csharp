namespace RecursiveAI.OneVideo.Vp8;

internal sealed partial class FrameDecoder
{
    // Section 15: macroblock by macroblock in raster order, after the whole picture is reconstructed.
    private void ApplyLoopFilter(VideoFrame frame)
    {
        if (_filterLevel == 0)
        {
            return;
        }

        Picture picture = new(frame);
        int lumaStride = picture.LumaLayout.Stride;
        int chromaStride = picture.ChromaLayout.Stride;
        for (int row = 0; row < _rows; row++)
        {
            int index = ((row + 1) * (_columns + 1)) + 1;
            for (int column = 0; column < _columns; column++, index++)
            {
                MacroblockInfo info = _info[index];
                int level = info.FilterLevel;
                if (level == 0)
                {
                    continue;
                }

                // Section 15.4.
                int interior = level;
                if (_sharpness > 0)
                {
                    interior >>= _sharpness > 4 ? 2 : 1;
                    interior = Math.Min(interior, 9 - _sharpness);
                }

                interior = Math.Max(interior, 1);
                int macroblockLimit = ((level + 2) * 2) + interior;
                int subblockLimit = (level * 2) + interior;
                int y = picture.LumaLayout.Origin + (row * 16 * lumaStride) + (column * 16);

                if (_simpleFilter)
                {
                    // Luma only.
                    if (column > 0)
                    {
                        LoopFilter.Simple(picture.Y, y, 1, lumaStride, macroblockLimit);
                    }

                    for (int x = 4; info.FilterInside && x < 16; x += 4)
                    {
                        LoopFilter.Simple(picture.Y, y + x, 1, lumaStride, subblockLimit);
                    }

                    if (row > 0)
                    {
                        LoopFilter.Simple(picture.Y, y, lumaStride, 1, macroblockLimit);
                    }

                    for (int line = 4; info.FilterInside && line < 16; line += 4)
                    {
                        LoopFilter.Simple(picture.Y, y + (line * lumaStride), lumaStride, 1, subblockLimit);
                    }

                    continue;
                }

                int threshold = _keyFrame
                    ? (level >= 40 ? 2 : level >= 15 ? 1 : 0)
                    : (level >= 40 ? 3 : level >= 20 ? 2 : level >= 15 ? 1 : 0);
                int c = picture.ChromaLayout.Origin + (row * 8 * chromaStride) + (column * 8);

                if (column > 0)
                {
                    LoopFilter.Macroblock(picture.Y, y, 1, lumaStride, 16, macroblockLimit, interior, threshold);
                    LoopFilter.Macroblock(picture.U, c, 1, chromaStride, 8, macroblockLimit, interior, threshold);
                    LoopFilter.Macroblock(picture.V, c, 1, chromaStride, 8, macroblockLimit, interior, threshold);
                }

                if (info.FilterInside)
                {
                    for (int x = 4; x < 16; x += 4)
                    {
                        LoopFilter.Subblock(picture.Y, y + x, 1, lumaStride, 16, subblockLimit, interior, threshold);
                    }

                    LoopFilter.Subblock(picture.U, c + 4, 1, chromaStride, 8, subblockLimit, interior, threshold);
                    LoopFilter.Subblock(picture.V, c + 4, 1, chromaStride, 8, subblockLimit, interior, threshold);
                }

                if (row > 0)
                {
                    LoopFilter.Macroblock(picture.Y, y, lumaStride, 1, 16, macroblockLimit, interior, threshold);
                    LoopFilter.Macroblock(picture.U, c, chromaStride, 1, 8, macroblockLimit, interior, threshold);
                    LoopFilter.Macroblock(picture.V, c, chromaStride, 1, 8, macroblockLimit, interior, threshold);
                }

                if (info.FilterInside)
                {
                    for (int line = 4; line < 16; line += 4)
                    {
                        LoopFilter.Subblock(picture.Y, y + (line * lumaStride), lumaStride, 1, 16, subblockLimit, interior, threshold);
                    }

                    LoopFilter.Subblock(picture.U, c + (4 * chromaStride), chromaStride, 1, 8, subblockLimit, interior, threshold);
                    LoopFilter.Subblock(picture.V, c + (4 * chromaStride), chromaStride, 1, 8, subblockLimit, interior, threshold);
                }
            }
        }
    }

    // Section 5: the reference's edge samples repeat around it.
    private static void ExtendBorders(VideoFrame frame)
    {
        for (VideoPlane plane = VideoPlane.Y; plane <= VideoPlane.V; plane++)
        {
            VideoPlaneLayout layout = frame.GetLayout(plane);
            Span<byte> samples = frame.GetPlane(plane);
            int border = layout.BorderX;

            // The whole row: at least the requested border follows the last column, up to the stride.
            int width = layout.Stride;
            int end = border + layout.Width;
            for (int y = 0; y < layout.Height; y++)
            {
                Span<byte> line = samples.Slice((layout.Origin + (y * layout.Stride)) - border, width);
                line[..border].Fill(line[border]);
                line[end..].Fill(line[end - 1]);
            }

            int top = layout.Origin - border;
            int bottom = top + ((layout.Height - 1) * layout.Stride);
            for (int y = 1; y <= layout.BorderY; y++)
            {
                samples.Slice(top, width).CopyTo(samples.Slice(top - (y * layout.Stride), width));
                samples.Slice(bottom, width).CopyTo(samples.Slice(bottom + (y * layout.Stride), width));
            }
        }
    }
}
