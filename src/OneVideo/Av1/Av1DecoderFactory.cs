namespace RecursiveAI.OneVideo.Av1;

/// <summary>Creates AV1 decoders: Main profile, 8 and 10 bits, 4:2:0 and monochrome.</summary>
/// <remarks>
/// Packets are temporal units of OBUs, as MP4 and WebM store them; the configuration data is the <c>av1C</c> record or empty.
/// CDEF, super-resolution, loop restoration and film grain are not implemented yet: a stream that uses them ends in
/// <see cref="UnsupportedVideoException"/>.
/// </remarks>
public sealed class Av1DecoderFactory : IVideoDecoderFactory
{
    public string Name => "OneVideo AV1";

    public bool Supports(in VideoFormatQuery query) => query.Codec == VideoCodec.Av1
        && query.Profile is null or 0
        && query.BitDepth is null or 8 or 10
        && query.Subsampling is null or ChromaSubsampling.Yuv420 or ChromaSubsampling.Monochrome;

    public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);
        return new Av1FrameDecoder(configuration, options);
    }
}
