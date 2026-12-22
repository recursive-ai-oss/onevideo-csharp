namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// Creates H.264 (ITU-T H.264) decoders for the Constrained Baseline, Main, High and High 10 profiles: 4:2:0 and monochrome
/// pictures of 8 to 10 bits, progressive and interlaced. A configuration with an <c>avcC</c> record takes length-prefixed packets; an empty one takes Annex B.
/// </summary>
/// <remarks>
/// More than 10 bits, 4:2:2, 4:4:4, flexible macroblock ordering, arbitrary slice order, data partitioning and
/// SP/SI slices end in <see cref="UnsupportedVideoException"/>. Baseline streams that use those Baseline-only tools are refused
/// when they are met, since a profile number does not say whether a stream uses them.
/// </remarks>
public sealed class H264DecoderFactory : IVideoDecoderFactory
{
    public string Name => "OneVideo H.264";

    public bool Supports(in VideoFormatQuery query) =>
        query.Codec == VideoCodec.H264
        && query.Profile is null or 66 or 77 or 100 or 110
        && query.Level is null or (>= 9 and <= 62)
        && query.BitDepth is null or (>= 8 and <= 10)
        && query.Subsampling is null or ChromaSubsampling.Yuv420 or ChromaSubsampling.Monochrome
        && query.Width >= 0 && query.Height >= 0 && (long)query.Width * query.Height <= VideoDecoderOptions.Default.MaxPixels;

    public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);
        if (configuration.Codec != VideoCodec.H264)
        {
            throw new UnsupportedVideoException($"video codec {configuration.Codec} in an H.264 decoder");
        }

        return new H264Decoder(configuration, options);
    }
}
