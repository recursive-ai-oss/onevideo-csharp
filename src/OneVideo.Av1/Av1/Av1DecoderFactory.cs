namespace RecursiveAI.OneVideo.Av1;

/// <summary>Creates AV1 decoders: all three profiles at 8 and 10 bits, 4:2:0, 4:2:2, 4:4:4 and monochrome.</summary>
/// <remarks>
/// Packets are temporal units of OBUs, as MP4 and WebM store them; the configuration data is the <c>av1C</c> record or empty.
/// </remarks>
public sealed class Av1DecoderFactory : IVideoDecoderFactory
{
    public string Name => "OneVideo AV1";

    public bool Supports(in VideoFormatQuery query) => query.Codec == VideoCodec.Av1
        && query.Profile is null or 0 or 1 or 2
        && query.BitDepth is null or 8 or 10
        && query.Subsampling is null or ChromaSubsampling.Yuv420 or ChromaSubsampling.Yuv422 or ChromaSubsampling.Yuv444
            or ChromaSubsampling.Monochrome
        // What each profile can carry; at 8 and 10 bits the Professional one has nothing but 4:2:2 and monochrome.
        && (query.Profile, query.Subsampling) is (null, _) or (_, null)
            or (0, ChromaSubsampling.Yuv420 or ChromaSubsampling.Monochrome)
            or (1, ChromaSubsampling.Yuv444)
            or (2, ChromaSubsampling.Yuv422 or ChromaSubsampling.Monochrome);

    public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);
        return new Av1FrameDecoder(configuration, options);
    }
}
