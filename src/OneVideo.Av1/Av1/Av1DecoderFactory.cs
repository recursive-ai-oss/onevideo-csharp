namespace RecursiveAI.OneVideo.Av1;

/// <summary>Creates AV1 decoders: Main and High profiles, 8 and 10 bits, 4:2:0, 4:4:4 and monochrome.</summary>
/// <remarks>
/// Packets are temporal units of OBUs, as MP4 and WebM store them; the configuration data is the <c>av1C</c> record or empty.
/// </remarks>
public sealed class Av1DecoderFactory : IVideoDecoderFactory
{
    public string Name => "OneVideo AV1";

    public bool Supports(in VideoFormatQuery query) => query.Codec == VideoCodec.Av1
        && query.Profile is null or 0 or 1
        && query.BitDepth is null or 8 or 10
        && query.Subsampling is null or ChromaSubsampling.Yuv420 or ChromaSubsampling.Yuv444 or ChromaSubsampling.Monochrome
        // Main profile has no 4:4:4, and a High profile stream is nothing else.
        && (query.Profile is null || query.Subsampling is null || (query.Profile == 1) == (query.Subsampling == ChromaSubsampling.Yuv444));

    public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);
        return new Av1FrameDecoder(configuration, options);
    }
}
