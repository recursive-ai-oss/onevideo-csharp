using System.Runtime.InteropServices;
using RecursiveAI.OneVideo.Android;

namespace RecursiveAI.OneVideo.Tests.Android;

public sealed class OutputCopyTests
{
    [Theory]
    [InlineData(OutputCopy.SemiPlanar, 8)]
    [InlineData(OutputCopy.Planar, 8)]
    [InlineData(OutputCopy.P010, 10)]
    public void CopiesEveryLayoutAtOddAndEdgeSizes(int format, int depth)
    {
        using VideoFramePool pool = new();
        Random random = new(7);
        foreach ((int width, int height) in ((int, int)[])[(1, 1), (2, 2), (15, 3), (16, 16), (33, 17), (318, 180)])
        {
            using VideoFrame source = pool.Rent(new VideoFrameFormat(width, height, BitDepth: depth));
            for (VideoPlane plane = VideoPlane.Y; plane <= VideoPlane.V; plane++)
            {
                if (depth == 8)
                {
                    random.NextBytes(source.GetPlane(plane));
                }
                else
                {
                    foreach (ref ushort sample in source.GetPlane16(plane))
                    {
                        sample = (ushort)random.Next(1024);
                    }
                }
            }

            (byte[] data, OutputLayout layout) = FakeCodec.Lay(source, depth, format, padX: 6, padY: 5);
            Assert.True(OutputCopy.TryPlan(layout, depth, data.Length, out CopyPlan plan));
            using VideoFrame copy = pool.Rent(new VideoFrameFormat(width, height, BitDepth: depth));
            OutputCopy.Copy(data, plan, copy);
            for (VideoPlane plane = VideoPlane.Y; plane <= VideoPlane.V; plane++)
            {
                for (int row = 0; row < copy.GetVisible(plane).Height; row++)
                {
                    Assert.Equal(source.GetVisibleRow(plane, row).ToArray(), copy.GetVisibleRow(plane, row).ToArray());
                }
            }
        }
    }

    [Fact]
    public void RefusesWhatTheBufferDoesNotHold()
    {
        OutputLayout good = new(OutputCopy.SemiPlanar, 64, 48, 64, 48, 0, 0, 63, 47);
        Assert.True(OutputCopy.TryPlan(good, 8, 64 * 72, out _));
        Assert.False(OutputCopy.TryPlan(good, 8, (64 * 72) - 1, out _));
        Assert.False(OutputCopy.TryPlan(good, 10, 1 << 20, out _));
        Assert.False(OutputCopy.TryPlan(good with { ColorFormat = 0x7F420888 }, 8, 1 << 20, out _));
        Assert.False(OutputCopy.TryPlan(good with { Stride = 32 }, 8, 1 << 20, out _));
        Assert.False(OutputCopy.TryPlan(good with { CropRight = int.MaxValue }, 8, 1 << 20, out _));
        Assert.False(OutputCopy.TryPlan(good with { CropLeft = -1 }, 8, 1 << 20, out _));
        Assert.False(OutputCopy.TryPlan(good with { SliceHeight = 1 << 16, Stride = 1 << 18 }, 8, int.MaxValue, out _));
    }
}
