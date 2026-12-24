namespace RecursiveAI.OneVideo.Android;

/// <summary>
/// Creates VP9 and AV1 decoders that run on the device's hardware decoders, and go on with a managed decoder where those
/// cannot. Register it after the managed decoders, so that it is preferred, and give it the same ones to fall back on:
/// <code>registry.Register(new AndroidVideoDecoderFactory(new Vp9DecoderFactory(), new Av1DecoderFactory()));</code>
/// </summary>
/// <remarks>
/// It supports a codec only where the system's preferred decoder for it is not one of Android's software decoders, so
/// elsewhere, on other systems too, the registry goes straight to the decoders registered before it. Thread-safe.
/// </remarks>
public sealed class AndroidVideoDecoderFactory : IVideoDecoderFactory
{
    private readonly Lock _lock = new();
    private readonly IVideoDecoderFactory[] _fallbacks;
    private readonly Func<string, ICodec> _create;
    private readonly Dictionary<string, string?> _names = [];
    private int _hung;

    /// <param name="fallbacks">Software decoders, in order of preference. Without one, what the device cannot decode ends in an error.</param>
    public AndroidVideoDecoderFactory(params IVideoDecoderFactory[] fallbacks)
        : this(NdkCodec.Create, fallbacks)
    {
    }

    internal AndroidVideoDecoderFactory(Func<string, ICodec> create, params IVideoDecoderFactory[] fallbacks)
    {
        ArgumentNullException.ThrowIfNull(fallbacks);
        _create = create;
        _fallbacks = [.. fallbacks];
    }

    public string Name => "Android MediaCodec";

    /// <summary>
    /// Whether to use Android's software decoders where there is no hardware one. They give no advantage over the managed
    /// decoders; this is for testing on emulators.
    /// </summary>
    public bool UseSoftwareCodecs { get; init; }

    /// <summary>Longest a call into a codec may take, and a wait for its first frame.</summary>
    public TimeSpan CodecTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Longest a codec that has given frames may then make no progress when one is needed. Shorter than
    /// <see cref="CodecTimeout"/>: giving up on a codec that was only slow loses no frame.
    /// </summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(1.5);

    /// <summary>Told which decoder is in use and why, for a host's log. Called on decoding threads.</summary>
    public Action<string>? Log { get; init; }

    // Most compressed data each decoder keeps to replay: 50 s of video at 5 Mbit/s.
    internal int MaxKeptBytes { get; init; } = 32 << 20;

    public bool Supports(in VideoFormatQuery query) =>
        Mime(query.Codec) is { } mime
        && query.Profile is null or 0 or 2
        && (query.Codec == VideoCodec.Vp9 || query.Profile is null or 0)
        && query.BitDepth is null or 8 or 10
        && query.Subsampling is null or ChromaSubsampling.Yuv420
        && query.Width >= 0 && query.Height >= 0 && (long)query.Width * query.Height <= VideoDecoderOptions.Default.MaxPixels
        && DecoderName(mime) is not null;

    public bool IsPowerEfficient(in VideoFormatQuery query) => Supports(query)
        && !IsSoftwareCodec(DecoderName(Mime(query.Codec)!)!);

    public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);
        if (Mime(configuration.Codec) is not { } mime)
        {
            throw new UnsupportedVideoException($"video codec {configuration.Codec} in an Android codec");
        }

        return new AndroidVideoDecoder(this, mime, configuration, options);
    }

    // H.264 would be "video/avc" here, with its parameter sets as configuration data and its own probe of the stream.
    private static string? Mime(VideoCodec codec) =>
        codec == VideoCodec.Vp9 ? "video/x-vnd.on2.vp9" : codec == VideoCodec.Av1 ? "video/av01" : null;

    internal static bool IsSoftwareCodec(string name) =>
        name.StartsWith("c2.android.", StringComparison.OrdinalIgnoreCase) || name.StartsWith("OMX.google.", StringComparison.OrdinalIgnoreCase);

    /// <summary>A codec that answers within the time limit and is one to be used.</summary>
    /// <exception cref="CodecException">There is none.</exception>
    internal ICodec OpenCodec(string mime)
    {
        // A call that never returned keeps its thread; a device that does that is left alone from then on.
        if (Volatile.Read(ref _hung) != 0)
        {
            throw new CodecException("A codec of this device has stopped answering before.");
        }

        TimedCodec codec = new(() => _create(mime), CodecTimeout);
        if (!UseSoftwareCodecs && IsSoftwareCodec(codec.Name))
        {
            codec.Dispose();
            throw new CodecException($"The device has no hardware decoder ({codec.Name}).");
        }

        return codec;
    }

    internal void ReportHung() => Volatile.Write(ref _hung, 1);

    internal IVideoDecoder? CreateFallback(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        VideoFormatQuery query = new(configuration.Codec) { Width = configuration.Width, Height = configuration.Height };
        foreach (IVideoDecoderFactory factory in _fallbacks)
        {
            if (factory.Supports(query))
            {
                return factory.Create(configuration, options);
            }
        }

        return null;
    }

    // Asked once per type: which codecs a device has does not change.
    private string? DecoderName(string mime)
    {
        lock (_lock)
        {
            if (!_names.TryGetValue(mime, out string? name))
            {
                try
                {
                    using ICodec codec = OpenCodec(mime);
                    name = codec.Name;
                }
                catch (CodecException e)
                {
                    Log?.Invoke($"{mime}: managed decoder: {e.Message}");
                }

                _names[mime] = name;
            }

            return name;
        }
    }
}
