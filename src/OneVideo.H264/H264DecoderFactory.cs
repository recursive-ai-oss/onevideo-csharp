namespace RecursiveAI.OneVideo.H264;

/// <summary>Creates H.264 (ITU-T H.264) decoders. Decoding is not implemented yet, so it reports no support.</summary>
public sealed class H264DecoderFactory : IVideoDecoderFactory
{
    public string Name => "OneVideo H.264";

    public bool Supports(in VideoFormatQuery query) => false;

    public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options) =>
        throw new UnsupportedVideoException("H.264 decoding");
}
