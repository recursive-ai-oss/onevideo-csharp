namespace RecursiveAI.OneVideo.MacOS;

/// <summary>
/// Creates H.264 decoders that run on the macOS system's own decoder (VideoToolbox), on the media engine where it can and
/// otherwise in the system's software. Nothing is decoded in managed code and nothing is shipped to decode with.
/// <code>
/// var system = new MacOSVideoDecoderFactory { H264 = true };
/// registry.Register(system);
/// system.Prepare();
/// </code>
/// </summary>
/// <remarks>
/// H.264 is off unless the host turns <see cref="H264"/> on; nothing of the system is loaded before that. Where it is off, or
/// the system is not macOS, H.264 is not supported. Thread-safe.
/// </remarks>
public sealed class MacOSVideoDecoderFactory : IVideoDecoderFactory
{
    private const int MaxLevel = 62;

    // The system names no limits. These are what macOS 27 was seen to decode on an Apple M2: to the first size at all, in
    // software where it must, and from the smallest to the second size on the media engine.
    private const int MaxSide = 8192;
    private const int HardwareMinSide = 64;
    private const int HardwareMaxSide = 4096;

    private readonly Lock _lock = new();
    private Task<(VtCaps? Caps, string? Reason)>? _probe;
    private int _stuck;

    public MacOSVideoDecoderFactory()
        : this(VtApi.Instance)
    {
    }

    internal MacOSVideoDecoderFactory(IVtApi api) => Api = api;

    public string Name => "macOS VideoToolbox";

    /// <summary>Whether to decode H.264 with the system's decoder. Off by default: turn it on only where you may.</summary>
    public bool H264 { get; init; }

    /// <summary>Told which decoder is in use and why not, for a host's log. Called on decoding threads.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>Longest a call into the system's decoder may take.</summary>
    public TimeSpan CodecTimeout { get; init; } = TimeSpan.FromSeconds(3);

    // Longest a question waits for the system to be looked at.
    internal TimeSpan ProbeWait { get; init; } = TimeSpan.FromMilliseconds(40);

    // Longest one call spends on packets being decoded again before it returns.
    internal TimeSpan CatchUpSlice { get; init; } = TimeSpan.FromMilliseconds(20);

    // Most compressed data each decoder keeps to replay: 50 s of video at 5 Mbit/s.
    internal int MaxKeptBytes { get; init; } = 32 << 20;

    // Leaves the media engine out, to check the system's software decoder.
    internal bool SoftwareOnly { get; init; }

    internal IVtApi Api { get; }

    internal bool IsStuck => Volatile.Read(ref _stuck) > 0;

    /// <summary>
    /// Starts finding out, in the background, what the system decodes; call it early. Until that is done,
    /// <see cref="Supports"/> waits only briefly and then says no. The answer is found once and kept. With
    /// <see cref="H264"/> off there is nothing to find out.
    /// </summary>
    /// <returns>A task that ends when the answer is known. It does not fail.</returns>
    public Task Prepare() => H264 ? Probe() : Task.CompletedTask;

    public bool Supports(in VideoFormatQuery query)
    {
        if (!H264 || query.Codec != VideoCodec.H264 || IsStuck
            || query.Profile is not (null or 66 or 77 or 100)
            || query.Level is not (null or (>= 9 and <= MaxLevel))
            || query.BitDepth is not (null or 8)
            || query.Subsampling is not (null or ChromaSubsampling.Yuv420)
            || query.Width < 0 || query.Height < 0 || !Takes(query.Width, query.Height)
            || (long)query.Width * query.Height > VideoDecoderOptions.Default.MaxPixels)
        {
            return false;
        }

        Task<(VtCaps? Caps, string? Reason)> probe = Probe();
        return probe.Wait(ProbeWait) && probe.Result.Caps is not null;
    }

    /// <summary>True where what <see cref="Supports"/> accepts is decoded by the media engine.</summary>
    public bool IsPowerEfficient(in VideoFormatQuery query) =>
        Supports(query) && KnownCaps is { Hardware: true } && !SoftwareOnly
        && (query.Width == 0 || query.Height == 0
            || (query.Width is >= HardwareMinSide and <= HardwareMaxSide && query.Height is >= HardwareMinSide and <= HardwareMaxSide));

    public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);
        if (!H264 || configuration.Codec != VideoCodec.H264)
        {
            throw new UnsupportedVideoException($"video codec {configuration.Codec} in the system's decoder");
        }

        if (IsStuck)
        {
            throw new UnsupportedVideoException("H.264 while the system's decoder does not answer");
        }

        if (_probe is { IsCompletedSuccessfully: true } probe && probe.Result.Reason is { } reason)
        {
            throw new UnsupportedVideoException($"H.264 on this machine ({reason})");
        }

        return new MacOSVideoDecoder(this, configuration, options);
    }

    internal static bool Takes(int width, int height) => width <= MaxSide && height <= MaxSide;

    /// <summary>What the system has, waiting for the answer as long as one call may take.</summary>
    internal VtCaps Caps()
    {
        Task<(VtCaps? Caps, string? Reason)> probe = Probe();
        if (!probe.Wait(CodecTimeout))
        {
            throw new VtException("the system's decoder did not answer", hung: true);
        }

        return probe.Result.Caps ?? throw new UnsupportedVideoException($"H.264 on this machine ({probe.Result.Reason})");
    }

    internal VtCaps? KnownCaps => _probe is { IsCompletedSuccessfully: true } probe ? probe.Result.Caps : null;

    internal void ReportStuck(bool stuck) => Interlocked.Add(ref _stuck, stuck ? 1 : -1);

    private Task<(VtCaps? Caps, string? Reason)> Probe()
    {
        lock (_lock)
        {
            return _probe ??= Task.Factory.StartNew(Ask, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        (VtCaps?, string?) Ask()
        {
            try
            {
                VtCaps caps = Api.Probe();
                Log?.Invoke($"H.264: the system decodes it, {(caps.Hardware ? "on the media engine" : "in software only")}");
                return (caps, null);
            }
            catch (VtException e)
            {
                Log?.Invoke($"H.264: not supported: {e.Message}");
                return (null, e.Message);
            }
        }
    }
}
