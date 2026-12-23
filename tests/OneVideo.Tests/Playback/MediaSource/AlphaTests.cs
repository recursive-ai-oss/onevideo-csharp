using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback.Media;

/// <summary>WebM alpha through a source buffer is what it is from a file.</summary>
public sealed class AlphaTests
{
    [Fact]
    public void TheAlphaPlaneComesThroughASourceBuffer()
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Playback", "Data", "vp8-alpha.webm"));
        using var fromFile = new Rig(audio: false);
        fromFile.Player.Open(new MemoryStream(file));
        fromFile.Player.Update();

        using var appended = new Rig(audio: false);
        var decoders = new VideoDecoderRegistry();
        decoders.Register(new Vp8DecoderFactory());
        using var source = new MediaSource(new MediaSourceOptions { Types = new MediaTypeSupport(decoders) });
        appended.Player.Open(source);
        appended.Player.Update();
        SourceBuffer buffer = source.AddSourceBuffer("video/webm");
        buffer.AppendBuffer(file);
        for (int i = 0; buffer.Updating && i < 100; i++)
        {
            appended.Player.Update();
        }

        source.EndOfStream();
        appended.Player.Update();
        Assert.Null(appended.Player.Error);

        foreach (double time in (double[])[0.01, 0.52, 1.71, 0.99, 1.2])
        {
            fromFile.Seek(time);
            appended.Seek(time);
            Assert.Equal(Alpha(fromFile), Alpha(appended));
        }
    }

    private static byte[] Alpha(Rig rig)
    {
        Assert.True(rig.Player.TryGetFrame(out VideoFrame? frame));
        using (frame)
        {
            Assert.True(frame.Format.HasAlpha);
            var plane = new List<byte>();
            for (int row = 0; row < frame.Visible.Height; row++)
            {
                plane.AddRange(frame.GetVisibleRow(VideoPlane.Alpha, row));
            }

            return [.. plane];
        }
    }
}
