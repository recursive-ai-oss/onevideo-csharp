using System.Diagnostics;

namespace RecursiveAI.OneVideo.Linux;

/// <summary>
/// Creates H.264 decoders that run on the decoder of the machine's NVIDIA graphics card (NVDEC), through the libraries the
/// installed driver brings. Nothing is decoded in managed code and nothing is shipped to decode with.
/// <code>
/// var nvdec = new LinuxVideoDecoderFactory { H264 = true };
/// registry.Register(nvdec);
/// nvdec.Prepare();
/// </code>
/// </summary>
/// <remarks>
/// H.264 is off unless the host turns <see cref="H264"/> on; no library is loaded before that. Where it is off, or there is
/// no such card or driver, H.264 is not supported. Thread-safe.
/// </remarks>
public sealed class LinuxVideoDecoderFactory : IVideoDecoderFactory
{
    private readonly Lock _lock = new();
    private Task<(NvCaps? Caps, string? Reason)>? _probe;
    private int _stuck;

    public LinuxVideoDecoderFactory()
        : this(NvApi.Instance)
    {
    }

    internal LinuxVideoDecoderFactory(INvApi api) => Api = api;

    public string Name => "Linux NVDEC";

    /// <summary>Whether to decode H.264 with the system's decoder. Off by default: turn it on only where you may.</summary>
    public bool H264 { get; init; }

    /// <summary>Told which decoder is in use and why not, for a host's log. Called on decoding threads.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>Longest a call into the driver may take.</summary>
    public TimeSpan CodecTimeout { get; init; } = TimeSpan.FromSeconds(3);

    // Longest a question waits for the driver to be looked at.
    internal TimeSpan ProbeWait { get; init; } = TimeSpan.FromMilliseconds(40);

    // Longest one call spends on packets being decoded again before it returns.
    internal TimeSpan CatchUpSlice { get; init; } = TimeSpan.FromMilliseconds(20);

    // Most compressed data each decoder keeps to replay: 50 s of video at 5 Mbit/s.
    internal int MaxKeptBytes { get; init; } = 32 << 20;

    internal INvApi Api { get; }

    internal bool IsStuck => Volatile.Read(ref _stuck) > 0;

    /// <summary>
    /// Starts finding out, in the background, what the machine decodes; call it early. Until that is done,
    /// <see cref="Supports"/> waits only briefly and then says no. The answer is found once and kept. With
    /// <see cref="H264"/> off there is nothing to find out.
    /// </summary>
    /// <returns>A task that ends when the answer is known. It does not fail.</returns>
    public Task Prepare() => H264 ? Probe() : Task.CompletedTask;

    public bool Supports(in VideoFormatQuery query)
    {
        if (!H264 || query.Codec != VideoCodec.H264 || IsStuck
            || query.Profile is not (null or 66 or 77 or 100)
            || query.Level is not (null or (>= 9 and <= 52))
            || query.BitDepth is not (null or 8)
            || query.Subsampling is not (null or ChromaSubsampling.Yuv420)
            || query.Width < 0 || query.Height < 0 || (long)query.Width * query.Height > VideoDecoderOptions.Default.MaxPixels)
        {
            return false;
        }

        Task<(NvCaps? Caps, string? Reason)> probe = Probe();
        if (!probe.Wait(ProbeWait) || probe.Result.Caps is not { } caps)
        {
            return false;
        }

        // The query gives the picture's size; what is coded is whole macroblocks.
        return query.Width == 0 || query.Height == 0
            || (query.Width <= caps.MaxWidth && query.Height <= caps.MaxHeight && caps.Takes((query.Width + 15) & ~15, (query.Height + 15) & ~15));
    }

    public bool IsPowerEfficient(in VideoFormatQuery query) => Supports(query);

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

        return new LinuxVideoDecoder(this, configuration, options);
    }

    /// <summary>What the card takes, waiting for the answer as long as one call may take.</summary>
    internal NvCaps Caps()
    {
        Task<(NvCaps? Caps, string? Reason)> probe = Probe();
        long start = Stopwatch.GetTimestamp();
        if (!probe.Wait(CodecTimeout))
        {
            throw new NvException($"the driver did not answer in {Stopwatch.GetElapsedTime(start).TotalSeconds:0.0} s", hung: true);
        }

        return probe.Result.Caps ?? throw new UnsupportedVideoException($"H.264 on this machine ({probe.Result.Reason})");
    }

    internal NvCaps? KnownCaps => _probe is { IsCompletedSuccessfully: true } probe ? probe.Result.Caps : null;

    internal void ReportStuck(bool stuck) => Interlocked.Add(ref _stuck, stuck ? 1 : -1);

    private Task<(NvCaps? Caps, string? Reason)> Probe()
    {
        lock (_lock)
        {
            return _probe ??= Task.Factory.StartNew(Ask, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        (NvCaps?, string?) Ask()
        {
            try
            {
                NvCaps caps = Api.Probe();
                Log?.Invoke($"H.264: NVDEC takes {caps.MinWidth}x{caps.MinHeight} to {caps.MaxWidth}x{caps.MaxHeight}, "
                    + $"{caps.MaxMacroblocks} macroblocks");
                return (caps, null);
            }
            catch (NvException e)
            {
                Log?.Invoke($"H.264: not supported: {e.Message}");
                return (null, e.Message);
            }
        }
    }
}
