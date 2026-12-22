namespace RecursiveAI.OneVideo.Tests;

public class VideoFrameTests
{
    private static readonly VideoFrameFormat Format = new(66, 34, Border: 16);

    [Fact]
    public void ReturnsToThePoolOnlyWhenTheLastReferenceGoes()
    {
        using VideoFramePool pool = new();
        VideoFrame frame = pool.Rent(Format);
        frame.AddRef();
        frame.GetPlane(VideoPlane.Y)[0] = 7;
        frame.Dispose();

        VideoFrame other = pool.Rent(Format);
        Assert.NotSame(frame, other);
        Assert.Equal(7, frame.GetPlane(VideoPlane.Y)[0]);

        frame.Dispose();
        Assert.Throws<ObjectDisposedException>(() => frame.Dispose());
        Assert.Throws<ObjectDisposedException>(() => frame.AddRef());
        Assert.Throws<ObjectDisposedException>(() => frame.GetPlane(VideoPlane.Y).Length);
        Assert.Same(frame, pool.Rent(Format));
    }

    [Fact]
    public void RecycledBufferShowsNothingOfTheLastPicture()
    {
        using VideoFramePool pool = new();
        VideoFrame frame = pool.Rent(Format with { HasAlpha = true });
        for (VideoPlane plane = VideoPlane.Y; plane <= VideoPlane.Alpha; plane++)
        {
            frame.GetPlane(plane).Fill(99);
        }

        frame.Timestamp = TimeSpan.FromSeconds(1);
        frame.Dispose();
        long allocated = pool.AllocatedBytes;

        frame = pool.Rent(Format with { HasAlpha = true });
        Assert.Equal(allocated, pool.AllocatedBytes);
        Assert.Equal(TimeSpan.Zero, frame.Timestamp);
        Assert.Equal(-1, frame.GetPlane(VideoPlane.Y).IndexOfAnyExcept((byte)0));
        Assert.Equal(-1, frame.GetPlane(VideoPlane.U).IndexOfAnyExcept((byte)128));
        Assert.Equal(-1, frame.GetPlane(VideoPlane.V).IndexOfAnyExcept((byte)128));
        Assert.Equal(-1, frame.GetPlane(VideoPlane.Alpha).IndexOfAnyExcept((byte)255));
    }

    [Theory]
    [InlineData(1, 1, 0, 8)]
    [InlineData(66, 34, 16, 8)]
    [InlineData(1921, 1081, 80, 10)]
    public unsafe void PlanesAreAlignedAndBordered(int width, int height, int border, int depth)
    {
        using VideoFramePool pool = new();
        using VideoFrame frame = pool.Rent(new VideoFrameFormat(width, height, BitDepth: depth, Border: border));
        for (VideoPlane plane = VideoPlane.Y; plane <= VideoPlane.V; plane++)
        {
            VideoPlaneLayout layout = frame.GetLayout(plane);
            int chroma = plane == VideoPlane.Y ? 0 : 1;
            Assert.Equal((width + chroma) >> chroma, layout.Width);
            Assert.True(layout.BorderX >= (border + chroma) >> chroma);
            Assert.True(layout.Stride - layout.BorderX - layout.Width >= (border + chroma) >> chroma);
            int length = depth > 8 ? frame.GetPlane16(plane).Length : frame.GetPlane(plane).Length;
            Assert.Equal(layout.Stride * (layout.Height + (2 * layout.BorderY)), length);
            fixed (byte* origin = frame.GetVisibleRow(plane, 0))
            {
                Assert.Equal(0, (nint)origin % 64);
            }
        }
    }

    [Fact]
    public void SharedBufferHasItsOwnPropertiesAndOutlivesTheOriginal()
    {
        using VideoFramePool pool = new();
        VideoFrame first = pool.Rent(Format);
        first.Timestamp = TimeSpan.FromSeconds(1);
        first.GetPlane(VideoPlane.Y)[0] = 7;

        VideoFrame second = first.ShareBuffer();
        second.Timestamp = TimeSpan.FromSeconds(2);
        Assert.Equal(TimeSpan.FromSeconds(1), first.Timestamp);
        first.Dispose();

        using VideoFrame other = pool.Rent(Format);
        other.GetPlane(VideoPlane.Y)[0] = 1;
        Assert.Equal(7, second.GetPlane(VideoPlane.Y)[0]);
        second.Dispose();
    }

    [Fact]
    public void MemoryLimitHoldsAndASizeChangeFreesIdleBuffers()
    {
        using VideoFramePool pool = new(maxBytes: 20_000);
        VideoFrame small = pool.Rent(new VideoFrameFormat(64, 64));
        Assert.Throws<VideoLimitExceededException>(() => pool.Rent(new VideoFrameFormat(128, 128)));
        small.Dispose();
        using VideoFrame large = pool.Rent(new VideoFrameFormat(128, 90));
        Assert.Equal(128 * 90 * 3 / 2, pool.AllocatedBytes);
    }

    [Fact]
    public void CanBeReleasedFromOtherThreads()
    {
        using VideoFramePool pool = new();
        Parallel.For(0, 2000, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ =>
        {
            VideoFrame frame = pool.Rent(Format, clear: false);
            VideoFrame view = frame.ShareBuffer();
            frame.AddRef();
            Task.Run(frame.Dispose).Wait();
            view.Dispose();
            frame.Dispose();
        });

        using VideoFrame last = pool.Rent(Format);
        Assert.InRange(pool.AllocatedBytes, 1, 64 * 8192);
    }

    [Fact]
    public void WarmPoolRentsWithoutAllocating()
    {
        using VideoFramePool pool = new();
        pool.Rent(Format).Dispose();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            VideoFrame frame = pool.Rent(Format);
            frame.ShareBuffer().Dispose();
            frame.Dispose();
        }

        // The first ShareBuffer creates the second frame object.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1000);
    }

    [Fact]
    public void ChromaRectangleCoversEveryVisibleLumaSample()
    {
        using VideoFramePool pool = new();
        using VideoFrame frame = pool.Rent(new VideoFrameFormat(8, 8));
        frame.SetVisible(new VideoRect(1, 1, 2, 3));
        Assert.Equal(new VideoRect(0, 0, 2, 2), frame.GetVisible(VideoPlane.U));
        frame.SetVisible(new VideoRect(2, 2, 3, 3));
        Assert.Equal(new VideoRect(1, 1, 2, 2), frame.GetVisible(VideoPlane.V));
    }

    [Theory]
    [InlineData(64, 8, 8)]
    [InlineData(127, 80, 8)]
    [InlineData(1920, 16, 10)]
    public void RightBorderIsAtLeastAsWideAsTheLeft(int width, int border, int bitDepth)
    {
        using VideoFramePool pool = new();
        using VideoFrame frame = pool.Rent(new VideoFrameFormat(width, 16, BitDepth: bitDepth, Border: border));
        foreach (VideoPlane plane in new[] { VideoPlane.Y, VideoPlane.U, VideoPlane.V })
        {
            VideoPlaneLayout layout = frame.GetLayout(plane);
            Assert.True(layout.Stride - layout.BorderX - layout.Width >= layout.BorderX);
        }
    }
}
