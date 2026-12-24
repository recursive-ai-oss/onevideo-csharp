using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback.Media;

public sealed class MediaTypeSupportTests
{
    private sealed class Factory(params VideoCodec[] codecs) : IVideoDecoderFactory
    {
        public string Name => "stub";

        public bool Supports(in VideoFormatQuery query) => codecs.Contains(query.Codec) && query.BitDepth is null or <= 10
            && query.Profile is not 244 && query.Width <= 4096;

        public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options) => throw new NotSupportedException();
    }

    private static MediaTypeSupport Types(params VideoCodec[] codecs)
    {
        var decoders = new VideoDecoderRegistry();
        decoders.Register(new Factory(codecs));
        return new MediaTypeSupport(decoders);
    }

    [Theory]
    [InlineData("video/mp4; codecs=\"avc1.640028\"", true)]
    [InlineData("video/mp4; codecs=\"avc3.4D401E, mp4a.40.2\"", true)]
    [InlineData("VIDEO/MP4;codecs=avc1.42E01E", true)]
    [InlineData("video/mp4; codecs=\"avc1.F4001F\"", false)] // a profile the decoder refuses
    [InlineData("video/mp4; codecs=\"avc1.64\"", false)]
    [InlineData("video/webm; codecs=\"avc1.640028\"", false)]
    [InlineData("video/webm; codecs=\"vp8, vorbis\"", true)]
    [InlineData("video/webm; codecs=\"vp9,opus\"", true)]
    [InlineData("video/webm; codecs=\"vp09.00.10.08\"", true)]
    [InlineData("video/mp4; codecs=\"vp09.02.10.10.01.09.16.09.01\"", true)]
    [InlineData("video/webm; codecs=\"vp09.02.10.12\"", false)]
    [InlineData("video/webm; codecs=\"vp09.00.10\"", false)]
    [InlineData("video/mp4; codecs=\"av01.0.04M.08\"", true)]
    [InlineData("video/mp4; codecs=\"av01.0.04M.10.0.112.09.16.09.0\"", true)]
    [InlineData("video/mp4; codecs=\"av01.0.4M.08\"", false)]
    [InlineData("video/mp4; codecs=\"hev1.1.6.L93.B0\"", false)]
    [InlineData("video/mp4; codecs=\"hvc1\"", false)]
    [InlineData("audio/mp4; codecs=\"mp4a.40.5\"", true)]
    [InlineData("audio/mp4; codecs=\"flac\"", true)]
    [InlineData("audio/mp4; codecs=\"mp4a.40.34\"", false)]
    [InlineData("audio/webm; codecs=\"opus\"", true)]
    [InlineData("audio/webm; codecs=\"vp9\"", false)]
    [InlineData("audio/webm; codecs=\"mp4a.40.2\"", false)]
    [InlineData("video/mp4", true)]
    [InlineData("audio/mpeg", true)]
    [InlineData("audio/mpeg; codecs=\"mp3\"", true)]
    [InlineData("audio/aac", true)]
    [InlineData("audio/aac; codecs=\"mp4a.40.2\"", false)]
    [InlineData("video/mp2t; codecs=\"avc1.640028\"", false)]
    [InlineData("application/octet-stream", false)]
    [InlineData("video/mp4; codecs=\"", false)]
    [InlineData("nonsense", false)]
    public void IsTypeSupportedAndCanPlayType(string type, bool supported)
    {
        MediaTypeSupport types = Types(VideoCodec.H264, VideoCodec.Vp8, VideoCodec.Vp9, VideoCodec.Av1);
        Assert.Equal(supported, types.IsTypeSupported(type));
        string expected = !supported ? "" : type.Contains("codecs", StringComparison.Ordinal) ? "probably" : "maybe";
        Assert.Equal(expected, types.CanPlayType(type));
    }

    [Theory]
    [InlineData("audio/ogg", "maybe")]
    [InlineData("audio/ogg; codecs=\"opus\"", "probably")]
    [InlineData("audio/ogg; codecs=\"theora\"", "")]
    [InlineData("audio/wav", "maybe")]
    public void FileOnlyTypesAreNotMediaSourceTypes(string type, string canPlay)
    {
        MediaTypeSupport types = Types(VideoCodec.Vp9);
        Assert.False(types.IsTypeSupported(type));
        Assert.Equal(canPlay, types.CanPlayType(type));
    }

    [Fact]
    public void WithoutADecoderTheVideoCodecIsUnsupported()
    {
        MediaTypeSupport types = Types(VideoCodec.Vp9);
        Assert.False(types.IsTypeSupported("video/mp4; codecs=\"avc1.640028\""));
        Assert.True(types.IsTypeSupported("audio/mp4; codecs=\"mp4a.40.2\""));
    }

    [Fact]
    public void DecodingInfo()
    {
        MediaTypeSupport types = Types(VideoCodec.Vp9);
        var video = new VideoMediaConfiguration("video/webm; codecs=\"vp09.00.40.08\"", 1920, 1080, 4_000_000, 30);
        var audio = new AudioMediaConfiguration("audio/webm; codecs=\"opus\"", 2);
        Assert.Equal(new MediaDecodingInfo(true, true, false), types.DecodingInfo(video, audio));
        Assert.Equal(new MediaDecodingInfo(true, false, false), types.DecodingInfo(video with { Width = 3840, Height = 2160, Framerate = 60 }));
        Assert.False(types.DecodingInfo(video with { Width = 8192 }).Supported);
        Assert.False(types.DecodingInfo(null, new AudioMediaConfiguration("audio/mp4; codecs=\"mp4a.40.2\"", 6)).Supported);
        Assert.Throws<ArgumentException>(() => types.DecodingInfo(video with { ContentType = "video/webm; codecs=\"vp9,opus\"" }));

        var real = new VideoDecoderRegistry();
        real.Register(new RecursiveAI.OneVideo.Av1.Av1DecoderFactory());
        var av1 = new MediaTypeSupport(real);
        foreach (string refused in (string[])["av01.1.04M.08.0.110.01.01.01.0", "av01.2.04M.08.0.110.01.01.01.0", "av01.2.04M.12", "av01.0.04M.12", "av01.0.04M.08.0.000.01.01.01.0",
            "av01.0.04M.08.0.100.01.01.01.0", "av01.0.24M.08", "av01"])
        {
            Assert.False(av1.IsTypeSupported($"video/mp4; codecs=\"{refused}\""), refused);
        }

        foreach (string taken in (string[])["av01.0.00M.08", "av01.0.13H.10", "av01.0.04M.08.1.110.01.01.01.0", "av01.0.31M.10", "av01.1.04M.08", "av01.1.04M.10.0.000.01.13.00.1",
            "av01.2.04M.08", "av01.2.04M.10.0.100.01.01.01.0", "av01.2.04M.08.1.110.01.01.01.0"])
        {
            Assert.Equal("probably", av1.CanPlayType($"video/webm; codecs=\"{taken}\""));
            Assert.True(av1.IsTypeSupported($"video/mp4; codecs=\"{taken}\""));
        }

        var small = new VideoMediaConfiguration("video/mp4; codecs=\"av01.0.00M.08\"", 256, 144, 100_000, 30);
        Assert.Equal(new MediaDecodingInfo(true, true, false), av1.DecodingInfo(small));
        Assert.True(av1.DecodingInfo(small with { Width = 1920, Height = 1080 }).Smooth);
        Assert.False(av1.DecodingInfo(small with { Width = 3840, Height = 2160, Framerate = 60 }).Smooth);
        Assert.False(new MediaTypeSupport(real) { MeasuredPixelRate = static _ => 1000 }.DecodingInfo(small).Smooth);

        var decoders = new VideoDecoderRegistry();
        decoders.Register(new Factory(VideoCodec.Vp9));
        var measured = new MediaTypeSupport(decoders) { MeasuredPixelRate = static _ => 1280 * 720 * 30 };
        Assert.False(measured.DecodingInfo(video).Smooth);
    }
}
