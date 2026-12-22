namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// The managed VP9 decoder: profile 0 (8-bit 4:2:0). The alpha stream that WebM can carry beside the colour one is not decoded.
/// </summary>
public sealed class Vp9DecoderFactory : IVideoDecoderFactory
{
    public string Name => "OneVideo VP9";

    public bool Supports(in VideoFormatQuery query) => query.Codec == VideoCodec.Vp9
        && query.Profile is null or 0
        && query.BitDepth is null or 8
        && query.Subsampling is null or ChromaSubsampling.Yuv420;

    /// <remarks>The stream describes itself, so <see cref="VideoCodecConfiguration.Data"/> is not read.</remarks>
    public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);
        if (configuration.Codec != VideoCodec.Vp9)
        {
            throw new UnsupportedVideoException($"video codec {configuration.Codec} in the VP9 decoder");
        }

        return new Vp9Decoder(configuration, options);
    }
}
