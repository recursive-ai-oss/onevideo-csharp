using RecursiveAI.OneVideo.Av1.PostFilter;

namespace RecursiveAI.OneVideo.Av1;

// The loop filter and the stages after it (sections 7.14 to 7.18), a row at a time.
internal sealed partial class Av1FrameDecoder
{
    private static void Deblock(Av1FrameJob job, int band)
    {
        FrameHeader h = job.Header;
        int end = Math.Min(h.MiRows, (band + 1) * 16);
        if (job.Sequence.BitDepth > 8)
        {
            LoopFilter.ApplyRows<ushort>(h, job.Sequence, job.Blocks, job.Current!, Kernels.Av1InterKernels.VectorBits, band * 16, end);
        }
        else
        {
            LoopFilter.ApplyRows<byte>(h, job.Sequence, job.Blocks, job.Current!, Kernels.Av1InterKernels.VectorBits, band * 16, end);
        }
    }

    private static void Enhance(Av1FrameJob job, int band)
    {
        FrameHeader h = job.Header;
        if (job.UseCdef)
        {
            for (int row = band * 16; row < Math.Min(h.MiRows, (band + 1) * 16); row++)
            {
                // CDEF reads them only in the 64x64 blocks it has an index for.
                for (int chunk = 0; chunk < h.MiCols; chunk += 16)
                {
                    if (job.Blocks.CdefIdx[((row >> 4) * job.Blocks.CdefStride) + (chunk >> 4)] == -1)
                    {
                        continue;
                    }

                    for (int col = chunk; col < Math.Min(h.MiCols, chunk + 16); col++)
                    {
                        job.Skips[(row * h.MiCols) + col] = job.Blocks.At(row, col).Skip;
                    }
                }
            }

            CdefParams parameters = new()
            {
                FrameWidth = h.FrameWidth,
                FrameHeight = h.FrameHeight,
                CdefDamping = h.CdefDamping,
                CdefYPriStrength = h.CdefYPriStrength,
                CdefYSecStrength = h.CdefYSecStrength,
                CdefUvPriStrength = h.CdefUvPriStrength,
                CdefUvSecStrength = h.CdefUvSecStrength,
                CdefIdx = job.Blocks.CdefIdx,
                CdefIdxStride = job.Blocks.CdefStride,
                Skips = job.Skips,
                SkipsStride = h.MiCols,
            };
            Cdef.ApplyRow(parameters, job.Current!, job.Cdef!, band);
        }

        if (h.UseSuperres)
        {
            Upscale(job, job.Cdef!, job.UpscaledCdef!, band);
            if (h.UsesLr)
            {
                Upscale(job, job.Current!, job.UpscaledCurrent!, band);
            }
        }
    }

    private static void Upscale(Av1FrameJob job, VideoFrame input, VideoFrame output, int band)
    {
        FrameHeader h = job.Header;
        SuperresParams superres = new(h.FrameWidth, h.UpscaledWidth, h.FrameHeight);
        for (int plane = 0; plane < job.Sequence.NumPlanes; plane++)
        {
            int height = SuperresUpscaler.PlaneHeight(superres, input, (VideoPlane)plane);
            int rows = 64 >> (plane == 0 ? 0 : job.Sequence.SubsamplingY);
            int first = Math.Min(height, band * rows);
            SuperresUpscaler.ApplyRows(superres, input, output, (VideoPlane)plane, first, Math.Min(rows, height - first));
        }
    }

    private static void Restore(Av1FrameJob job, int stripe)
    {
        FrameHeader h = job.Header;
        LoopRestorationParams restoration = new()
        {
            UpscaledWidth = h.UpscaledWidth,
            FrameHeight = h.FrameHeight,
            Y = RestorationPlane(job, 0),
            U = job.Sequence.MonoChrome ? default : RestorationPlane(job, 1),
            V = job.Sequence.MonoChrome ? default : RestorationPlane(job, 2),
        };
        LoopRestoration.ApplyStripe(restoration, job.UpscaledCurrent!, job.UpscaledCdef!, job.Restored!, stripe);
    }

    private static LoopRestorationPlane RestorationPlane(Av1FrameJob job, int plane) => new()
    {
        FrameRestorationType = (LoopRestorationType)job.Header.FrameRestorationType[plane],
        LoopRestorationSize = job.Header.LoopRestorationSize[plane],
        Units = job.Blocks.LrUnits[plane],
        UnitStride = job.Blocks.LrUnitCols[plane],
    };
}
