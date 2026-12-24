using OneAudio.Devices;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>The audio device playing one <see cref="AudioPipeline"/>, and the clock read from it.</summary>
internal sealed class AudioOutput : IDisposable
{
    private readonly AudioPipeline _pipeline;
    private readonly AudioTimeline _timeline = new();
    private readonly TimeProvider _clock;
    private long _rendered;
    private long _soundEnd; // where the last media given to the device ends, in rendered frames
    private float _gain = -1; // device thread
    private volatile float _targetGain = 1;
    private volatile bool _playing;
    private long _lastPlayed = -1;
    private long _lastStamp;
    private long _abandoned; // device frames that went down with a lost stream
    private long _inFlight; // as last seen on a working device
    private long _losses;
    private bool _unusable; // the device cannot be started at all
    private bool _suspended;

    public AudioOutput(AudioPipeline pipeline, IAudioDeviceBackend? backend, TimeProvider clock)
    {
        _pipeline = pipeline;
        _clock = clock;
        Device = AudioOutputDevice.Open(Render, new DeviceStreamOptions { SampleRate = AudioPipeline.OutputRate, Channels = 2 }, backend);
    }

    public AudioOutputDevice Device { get; }

    public bool Started { get; private set; }

    public bool Playing
    {
        set => _playing = value;
    }

    /// <summary>
    /// Stops the device's stream while the player is paused, so that it costs no power and the system sees no sound being
    /// played. What it has queued stays, and is heard when it goes on.
    /// </summary>
    public bool Suspended
    {
        set
        {
            if (!Started || _unusable || value == _suspended)
            {
                return;
            }

            _suspended = value;
            if (value)
            {
                Device.Suspend();
            }
            else
            {
                Device.Resume();
                _lastPlayed = -1; // the time spent stopped is not time that sound has moved on
            }
        }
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
            try
            {
                Device.Start();
            }
            catch (PlatformNotSupportedException)
            {
                // A browser cannot start the system backend's thread: playback runs silently on the clock.
                _unusable = true;
            }
        }
    }

    /// <summary>
    /// Throws away what the device has queued, if it can, after a seek has made it old. Where it cannot,
    /// <see cref="SoundQueued"/> stays true until that has played out.
    /// </summary>
    public void Discard()
    {
        if (Started && !_unusable)
        {
            Device.Discard();
        }
    }

    /// <summary>
    /// Looks at the device, and returns true when there was one to play on and it is gone, or there never was one. To be
    /// called all the while, lost or not, so that nothing which happens to the device goes unseen.
    /// </summary>
    public bool CheckLost()
    {
        DeviceCounters counters = Device.Counters;

        // What was written to a stream that was then lost is never played, yet stays counted as written. Left in, it
        // would pass for sound still queued, and the clock would fall that much further behind with every loss.
        long unplayed = counters.FramesWritten - counters.FramesPlayed;
        if (counters.BufferFrames == 0)
        {
            _abandoned = unplayed; // no stream is open: none of it ever will be
            _inFlight = 0;
        }
        else if (counters.DeviceLosses != _losses)
        {
            // Lost and reopened between two looks: about as much went as was in flight before.
            _abandoned += _inFlight;
            _inFlight = 0;
        }
        else
        {
            _inFlight = Math.Max(0, unplayed - _abandoned);
        }

        _losses = counters.DeviceLosses;
        return Started && (_unusable || Device.State == DeviceState.NoDevice);
    }

    /// <summary>The media time now being heard, or null while it is not moving.</summary>
    public TimeSpan? Position()
    {
        long heard = Heard();
        return heard <= 0 ? null : _timeline.MediaAt(heard, _pipeline.Epoch);
    }

    /// <summary>
    /// Whether media already given to the device has still to be heard. While the player holds the sound, as it does for a
    /// seek, that is the sound from before.
    /// </summary>
    public bool SoundQueued => Heard() < Volatile.Read(ref _soundEnd);

    // The number of rendered frames that have left the speaker.
    private long Heard()
    {
        DeviceCounters counters = Device.Counters;
        long rendered = Volatile.Read(ref _rendered);
        int deviceRate = Device.DeviceFormat.SampleRate;
        long queued = Math.Max(0, counters.FramesWritten - counters.FramesPlayed - _abandoned) * AudioPipeline.OutputRate / deviceRate;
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

        return heard;
    }

    public void Dispose() => Device.Dispose();

    private void Render(Span<float> output, in RenderContext context)
    {
        float target = _targetGain;
        float from = _gain < 0 ? target : _gain;
        _gain = target;
        int media = _pipeline.Render(output, _rendered, _playing, from, target, _timeline);
        if (media > 0)
        {
            Volatile.Write(ref _soundEnd, _rendered + media);
        }

        Volatile.Write(ref _rendered, _rendered + (output.Length / 2));
    }
}
