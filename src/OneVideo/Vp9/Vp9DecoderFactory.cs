namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// The managed VP9 decoder: profiles 0 (8-bit) and 2 (10 and 12-bit), both 4:2:0, with the second stream that carries alpha in
/// WebM.
/// </summary>
public sealed class Vp9DecoderFactory : IVideoDecoderFactory
{
    public string Name => "OneVideo VP9";

    public bool Supports(in VideoFormatQuery query) => query.Codec == VideoCodec.Vp9
        && query.Profile switch
        {
            null => query.BitDepth is null or 8 or 10 or 12,
            0 => query.BitDepth is null or 8,
            2 => query.BitDepth is null or 10 or 12,
            _ => false,
        }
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
