using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>
/// PQ said by the container alone (a WebM Colour element, an MP4 colr box) reaches the frames, from a file and through a source
/// buffer; what a bitstream says for itself stands.
/// </summary>
public class ContainerColorTests
{
    [Theory]
    [InlineData("pq.webm", "video/webm; codecs=\"vp9\"", TransferCharacteristics.Pq, ColorPrimaries.Bt2020)]
    [InlineData("pq.mp4", "video/mp4; codecs=\"avc1.64000a\"", TransferCharacteristics.Pq, ColorPrimaries.Bt2020)]
    [InlineData("sdr-tagged-pq.mp4", "video/mp4; codecs=\"avc1.64000a\"", TransferCharacteristics.Bt709, ColorPrimaries.Bt709)]
    public void TheContainersColourFillsWhatTheBitstreamLeavesOut(string name, string type, TransferCharacteristics transfer, ColorPrimaries primaries)
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Playback", "Data", name));
        using (var rig = new Rig(audio: false, realCodecs: true))
        {
            rig.Player.Open(new MemoryStream(file));
            rig.Player.Update();
            Check(rig);
        }

        using var appended = new Rig(audio: false, realCodecs: true);
        var decoders = new VideoDecoderRegistry();
        decoders.Register(new RecursiveAI.OneVideo.Vp9.Vp9DecoderFactory());
        decoders.Register(new RecursiveAI.OneVideo.H264.H264DecoderFactory());
        using var source = new MediaSource(new MediaSourceOptions { Types = new MediaTypeSupport(decoders) });
        appended.Player.Open(source);
        appended.Player.Update();
        SourceBuffer buffer = source.AddSourceBuffer(type);
        buffer.AppendBuffer(file);
        for (int i = 0; buffer.Updating && i < 100; i++)
        {
            appended.Player.Update();
        }

        source.EndOfStream();
        appended.Player.Update();
        appended.Seek(0.1);
        Check(appended);

        void Check(Rig rig)
        {
            Assert.Null(rig.Player.Error);
            Assert.True(rig.Player.TryGetFrame(out VideoFrame? frame));
            using (frame)
            {
                Assert.Equal(transfer, frame.Color.Transfer);
                Assert.Equal(primaries, frame.Color.Primaries);
            }
        }
    }
}
