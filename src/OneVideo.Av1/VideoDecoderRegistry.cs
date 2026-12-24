namespace RecursiveAI.OneVideo;

/// <summary>
/// A question about what can be decoded. Null and zero mean "any". Profile and level use the codec's own numbers:
/// H.264 <c>profile_idc</c> and <c>level_idc</c>, HEVC <c>general_profile_idc</c> and <c>general_level_idc</c>, VP9 profile and
/// ten times the level, AV1 <c>seq_profile</c> and <c>seq_level_idx</c>.
/// </summary>
public readonly record struct VideoFormatQuery(VideoCodec Codec)
{
    public int? Profile { get; init; }

    public int? Level { get; init; }

    public int? BitDepth { get; init; }

    public ChromaSubsampling? Subsampling { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }
}

/// <summary>Creates decoders. Ours, and a host's operating system or hardware decoders, all plug in through this.</summary>
public interface IVideoDecoderFactory
{
    /// <summary>For diagnostics.</summary>
    string Name { get; }

    bool Supports(in VideoFormatQuery query);

    /// <summary>Whether decoding what <see cref="Supports"/> accepts spares the battery, as dedicated hardware does.</summary>
    bool IsPowerEfficient(in VideoFormatQuery query) => false;

    /// <exception cref="UnsupportedVideoException">The configuration needs something the decoder lacks.</exception>
    IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options);
}

/// <summary>The decoders a host has made available. Later registrations are preferred. Thread-safe.</summary>
public sealed class VideoDecoderRegistry
{
    private readonly Lock _lock = new();
    private IVideoDecoderFactory[] _factories = [];

    public void Register(IVideoDecoderFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        lock (_lock)
        {
            _factories = [factory, .. _factories];
        }
    }

    public bool IsSupported(in VideoFormatQuery query) => Find(query) is not null;

    /// <summary>The preferred factory for the query, or null.</summary>
    public IVideoDecoderFactory? Find(in VideoFormatQuery query)
    {
        foreach (IVideoDecoderFactory factory in Volatile.Read(ref _factories))
        {
            if (factory.Supports(query))
            {
                return factory;
            }
        }

        return null;
    }

    /// <summary>A decoder from the preferred factory that accepts the configuration.</summary>
    /// <exception cref="UnsupportedVideoException">No registered decoder accepts it.</exception>
    public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        options ??= VideoDecoderOptions.Default;
        VideoFormatQuery query = new(configuration.Codec) { Width = configuration.Width, Height = configuration.Height };
        UnsupportedVideoException? refusal = null;
        foreach (IVideoDecoderFactory factory in Volatile.Read(ref _factories))
        {
            if (!factory.Supports(query))
            {
                continue;
            }

            try
            {
                return factory.Create(configuration, options);
            }
            catch (UnsupportedVideoException exception)
            {
                refusal ??= exception;
            }
        }

        throw refusal ?? new UnsupportedVideoException($"video codec {configuration.Codec}");
    }
}
