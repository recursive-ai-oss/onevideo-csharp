using System.Diagnostics;

namespace RecursiveAI.OneVideo.Windows;

/// <summary>
/// Creates H.264 decoders that run on the Windows system's own decoder (Media Foundation), on the graphics card through
/// Direct3D 11 where it can and otherwise in the system's software. Nothing is decoded in managed code and nothing is shipped
/// to decode with.
/// <code>
/// var system = new WindowsVideoDecoderFactory { H264 = true };
/// registry.Register(system);
/// system.Prepare();
/// </code>
/// </summary>
/// <remarks>
/// H.264 is off unless the host turns <see cref="H264"/> on; nothing of the system is loaded before that. Where it is off, or
/// the system has no decoder (some Windows editions come without the media features), H.264 is not supported. Thread-safe.
/// </remarks>
public sealed class WindowsVideoDecoderFactory : IVideoDecoderFactory
{
    private const int MaxLevel = 51; // the decoder's documented limit

    private readonly Lock _lock = new();
    private Task<(MfCaps? Caps, string? Reason)>? _probe;
    private int _stuck;

    public WindowsVideoDecoderFactory()
        : this(MfApi.Instance)
    {
    }

    internal WindowsVideoDecoderFactory(IMfApi api) => Api = api;

    public string Name => "Windows Media Foundation";

    /// <summary>Whether to decode H.264 with the system's decoder. Off by default: turn it on only where you may.</summary>
    public bool H264 { get; init; }

    /// <summary>Told which decoder is in use and why not, for a host's log. Called on decoding threads.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>Longest a call into the system's decoder may take.</summary>
    public TimeSpan CodecTimeout { get; init; } = TimeSpan.FromSeconds(3);

    // Longest a question waits for the system to be looked at.
    internal TimeSpan ProbeWait { get; init; } = TimeSpan.FromMilliseconds(40);

    // Most compressed data each decoder keeps to replay: 50 s of video at 5 Mbit/s.
    internal int MaxKeptBytes { get; init; } = 32 << 20;

    // Leaves the graphics card out, to check the system's software decoder where there is a card.
    internal bool SoftwareOnly { get; init; }

    internal IMfApi Api { get; }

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
            || query.Width < 0 || query.Height < 0 || (long)query.Width * query.Height > VideoDecoderOptions.Default.MaxPixels)
        {
            return false;
        }

        Task<(MfCaps? Caps, string? Reason)> probe = Probe();
        if (!probe.Wait(ProbeWait) || probe.Result.Caps is not { } caps)
        {
            return false;
        }

        return query.Width == 0 || query.Height == 0
            || (query.Width >= MfCaps.MinSize && query.Height >= MfCaps.MinSize && caps.Takes(query.Width, query.Height));
    }

    /// <summary>True where what <see cref="Supports"/> accepts is decoded by the graphics hardware.</summary>
    public bool IsPowerEfficient(in VideoFormatQuery query)
    {
        if (!Supports(query) || KnownCaps is not { } caps)
        {
            return false;
        }

        return query.Width == 0 || query.Height == 0 ? caps.HardwareMaxWidth > 0 : caps.HardwareTakes(query.Width, query.Height);
    }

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

        return new WindowsVideoDecoder(this, configuration, options);
    }

    /// <summary>What the system takes, waiting for the answer as long as one call may take.</summary>
    internal MfCaps Caps()
    {
        Task<(MfCaps? Caps, string? Reason)> probe = Probe();
        long start = Stopwatch.GetTimestamp();
        if (!probe.Wait(CodecTimeout))
        {
            throw new MfException($"the system's decoder did not answer in {Stopwatch.GetElapsedTime(start).TotalSeconds:0.0} s", hung: true);
        }

        return probe.Result.Caps ?? throw new UnsupportedVideoException($"H.264 on this machine ({probe.Result.Reason})");
    }

    internal MfCaps? KnownCaps => _probe is { IsCompletedSuccessfully: true } probe ? probe.Result.Caps : null;

    internal void ReportStuck(bool stuck) => Interlocked.Add(ref _stuck, stuck ? 1 : -1);

    private Task<(MfCaps? Caps, string? Reason)> Probe()
    {
        lock (_lock)
        {
            return _probe ??= Task.Factory.StartNew(Ask, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        (MfCaps?, string?) Ask()
        {
            try
            {
                MfCaps caps = Api.Probe();
                Log?.Invoke($"H.264: the system decodes up to {caps.MaxWidth}x{caps.MaxHeight}, "
                    + (caps.HardwareMaxWidth > 0 ? $"on the graphics card up to {caps.HardwareMaxWidth}x{caps.HardwareMaxHeight}" : "in software only"));
                return (caps, null);
            }
            catch (MfException e)
            {
                Log?.Invoke($"H.264: not supported: {e.Message}");
                return (null, e.Message);
            }
        }
    }
}
