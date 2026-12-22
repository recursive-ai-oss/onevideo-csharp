using RecursiveAI.OneVideo.Vp8;

namespace RecursiveAI.OneVideo;

/// <summary>
/// Creates VP8 decoders (RFC 6386), all four bitstream versions, including the second stream that carries alpha in WebM.
/// Register it with a <see cref="VideoDecoderRegistry"/>.
/// </summary>
public sealed class Vp8DecoderFactory : IVideoDecoderFactory
{
    public string Name => "VP8";

    public bool Supports(in VideoFormatQuery query) => query.Codec == VideoCodec.Vp8
        && query.Profile is null or (>= 0 and <= 3)
        && query.BitDepth is null or 8
        && query.Subsampling is null or ChromaSubsampling.Yuv420;

    public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);
        return new Vp8Decoder(configuration, options);
    }
}
