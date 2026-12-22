using OneAudio.Devices;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>The audio device playing one <see cref="AudioPipeline"/>, and the clock read from it.</summary>
internal sealed class AudioOutput : IDisposable
{
    private readonly AudioPipeline _pipeline;
    private readonly AudioTimeline _timeline = new();
    private readonly TimeProvider _clock;
    private long _rendered;
    private float _gain = -1; // device thread
    private volatile float _targetGain = 1;
    private volatile bool _playing;
    private long _lastPlayed = -1;
    private long _lastStamp;

    public AudioOutput(AudioPipeline pipeline, IAudioDeviceBackend? backend, TimeProvider clock)
    {
        _pipeline = pipeline;
        _clock = clock;
        Device = AudioOutputDevice.Open(Render, new DeviceStreamOptions { SampleRate = AudioPipeline.OutputRate, Channels = 2 }, backend);
    }

    public AudioOutputDevice Device { get; }

    public bool Started { get; private set; }

    /// <summary>There was a device to play on and it is gone, or there never was one.</summary>
    public bool Lost => Started && Device.State == DeviceState.NoDevice;

    public bool Playing
    {
        set => _playing = value;
    }

    public float Gain
    {
        set => _targetGain = value;
    }

    public void Start()
    {
        if (!Started)
        {
            Started = true;
            Device.Start();
        }
    }

    /// <summary>The media time now being heard, or null while it is not moving.</summary>
    public TimeSpan? Position()
    {
        DeviceCounters counters = Device.Counters;
        long rendered = Volatile.Read(ref _rendered);
        int deviceRate = Device.DeviceFormat.SampleRate;
        long queued = Math.Max(0, counters.FramesWritten - counters.FramesPlayed) * AudioPipeline.OutputRate / deviceRate;
        long heard = rendered - queued;

        // The device reports once a period; move on with the clock in between.
        long now = _clock.GetTimestamp();
        if (counters.FramesPlayed != _lastPlayed)
        {
            (_lastPlayed, _lastStamp) = (counters.FramesPlayed, now);
        }
        else
        {
            long since = (long)(_clock.GetElapsedTime(_lastStamp, now).TotalSeconds * AudioPipeline.OutputRate);
            heard += Math.Min(since, Math.Min(queued, AudioPipeline.OutputRate / 50));
        }

        return heard <= 0 ? null : _timeline.MediaAt(heard, _pipeline.Epoch);
    }

    public void Dispose() => Device.Dispose();

    private void Render(Span<float> output, in RenderContext context)
    {
        float target = _targetGain;
        float from = _gain < 0 ? target : _gain;
        _gain = target;
        _pipeline.Render(output, _rendered, _playing, from, target, _timeline);
        Volatile.Write(ref _rendered, _rendered + (output.Length / 2));
    }
}
