namespace RecursiveAI.OneVideo.Playback;

/// <summary>
/// Decodes an audio feed into a ring of short stereo blocks at the output rate, each stamped with its media time. One decoding
/// thread produces (<see cref="Step"/>); the device callback consumes (<see cref="Render"/>).
/// </summary>
internal sealed class AudioPipeline : IDisposable
{
    public const int OutputRate = 48_000;
    private const int BlockFrames = 480;
    private const int Blocks = 16;
    private const int PrimedBlocks = 4;
    private const int InputFrames = 4096;

    private readonly record struct Block(long Media, double Rate, int Epoch, int Frames);

    private readonly IAudioFeed _feed;
    private readonly IRateProcessor _resampling = new ResamplingRateProcessor();
    private IRateProcessor? _stretching; // made when first wanted
    private IRateProcessor _processor;
    private bool _holding; // the stretcher has input it has not given out
    private bool _draining;
    private bool _preservePitch = true;
    private readonly float[] _ring = new float[Blocks * BlockFrames * 2];
    private readonly Block[] _blocks = new Block[Blocks];
    private readonly float[] _input = new float[InputFrames * 2];
    private float[] _raw = [];

    // The producer clears the ring under the gate; the consumer only tries to enter it, so the device thread never waits.
    private readonly Lock _gate = new();
    private long _head;
    private long _tail;
    private int _offset;

    private readonly Lock _request = new();
    private int _epoch;
    private TimeSpan _target;
    private double _requestedRate = 1;
    private long _padUntil = -1;

    private int _workingEpoch = -1;
    private double _rate = 1;
    private double _cursor; // media seconds of the next output frame
    private int _inputStart;
    private int _inputEnd;
    private bool _sourceEnded;
    private bool _flushed;
    private bool _waiting;
    private int _finishedEpoch = -1;
    private long _dataEnd;
    private Exception? _failure;

    public AudioPipeline(IAudioFeed feed)
    {
        _feed = feed;
        _processor = _resampling;
    }

    /// <summary>Whether a rate other than 1 keeps the pitch; takes effect with the next <see cref="Seek"/>.</summary>
    public bool PreservesPitch
    {
        set
        {
            lock (_request)
            {
                _preservePitch = value;
            }
        }
    }

    public int Epoch => Volatile.Read(ref _epoch);

    /// <summary>All of the track has been decoded into the ring.</summary>
    public bool Finished => Volatile.Read(ref _finishedEpoch) == Epoch;

    /// <summary>Where the track's sound ends; meaningful once <see cref="Finished"/>.</summary>
    public TimeSpan End => new(Interlocked.Read(ref _dataEnd));

    public bool Waiting => Volatile.Read(ref _waiting);

    public Exception? Failure => Volatile.Read(ref _failure);

    private long Buffered => Volatile.Read(ref _tail) - Volatile.Read(ref _head);

    // A source that has no more to give for now will not fill the ring further: what is there can be played.
    public bool Primed => Volatile.Read(ref _workingEpoch) == Epoch && (Buffered >= PrimedBlocks || Finished || (Waiting && Buffered > 0));

    public bool Stalled => Waiting && Buffered == 0 && !Volatile.Read(ref _holding);

    /// <summary>Nothing is left to play, and the track has more.</summary>
    public bool Empty => !Finished && Buffered == 0 && !Volatile.Read(ref _holding);

    /// <summary>After the track ends, silence is produced up to this time so the audio clock keeps running; negative for no limit.</summary>
    public TimeSpan PadUntil
    {
        set => Interlocked.Exchange(ref _padUntil, value.Ticks);
    }

    public void Seek(TimeSpan target, double rate)
    {
        lock (_request)
        {
            _target = target;
            _requestedRate = rate > 0 ? rate : 1;
            _waiting = false;
            Volatile.Write(ref _epoch, _epoch + 1);
        }
    }

    public bool Step()
    {
        try
        {
            return Decode();
        }
        catch (Exception e)
        {
            Volatile.Write(ref _failure, e);
            return false;
        }
    }

    /// <summary>Device thread: fills <paramref name="output"/> from the ring and records what each frame is.</summary>
    /// <returns>The number of frames of media written, ahead of the silence.</returns>
    public int Render(Span<float> output, long position, bool playing, float fromGain, float toGain, AudioTimeline timeline)
    {
        int frames = output.Length / 2;
        int filled = 0;
        int epoch = Epoch;
        if (!_gate.TryEnter())
        {
            output.Clear();
            timeline.Hold(position, epoch);
            return 0;
        }

        try
        {
            long head = _head;
            long tail = Volatile.Read(ref _tail);
            while (head < tail && _blocks[head % Blocks].Epoch != epoch)
            {
                head++;
                _offset = 0;
            }

            while (playing && filled < frames && head < tail)
            {
                int slot = (int)(head % Blocks);
                Block block = _blocks[slot];
                if (block.Epoch != epoch)
                {
                    break;
                }

                int take = Math.Min(frames - filled, block.Frames - _offset);
                double ticksPerFrame = block.Rate * TimeSpan.TicksPerSecond / OutputRate;
                double media = block.Media + (_offset * ticksPerFrame);
                timeline.Play(position + filled, media, ticksPerFrame, take, epoch);
                ReadOnlySpan<float> source = _ring.AsSpan(((slot * BlockFrames) + _offset) * 2, take * 2);
                for (int i = 0; i < take; i++)
                {
                    float gain = fromGain + ((toGain - fromGain) * (filled + i + 1) / frames);
                    output[(filled + i) * 2] = source[i * 2] * gain;
                    output[((filled + i) * 2) + 1] = source[(i * 2) + 1] * gain;
                }

                filled += take;
                _offset += take;
                if (_offset == block.Frames)
                {
                    head++;
                    _offset = 0;
                }
            }

            Volatile.Write(ref _head, head);
        }
        finally
        {
            _gate.Exit();
        }

        if (filled < frames)
        {
            output[(filled * 2)..].Clear();
            if (playing)
            {
                timeline.Starve(position + filled, epoch);
            }
            else
            {
                timeline.Hold(position + filled, epoch);
            }
        }

        return filled;
    }

    public void Dispose() => _feed.Dispose();

    private bool Decode()
    {
        if (_failure is not null)
        {
            return false;
        }

        if (Epoch != _workingEpoch)
        {
            int epoch;
            TimeSpan target;
            bool preserve;
            lock (_request)
            {
                (epoch, target, _rate, preserve) = (_epoch, _target, _requestedRate, _preservePitch);
            }

            lock (_gate)
            {
                Volatile.Write(ref _head, _tail);
                _offset = 0;
            }

            _feed.Seek(target);
            // At the rate the media was made for there is nothing to keep, and the sound goes through untouched.
            _processor = preserve && _rate != 1 ? _stretching ??= new StretchingRateProcessor() : _resampling;
            _processor.Reset((double)_feed.SampleRate / OutputRate, _rate);
            _draining = false;
            Volatile.Write(ref _holding, false);
            _cursor = target.TotalSeconds;
            _inputStart = _inputEnd = 0;
            _sourceEnded = _flushed = false;
            Volatile.Write(ref _workingEpoch, epoch);
        }

        if (Buffered >= Blocks)
        {
            return false;
        }

        int slot = (int)(_tail % Blocks);
        Span<float> block = _ring.AsSpan(slot * BlockFrames * 2, BlockFrames * 2);
        int produced = 0;
        bool skipped = false;
        while (produced < BlockFrames)
        {
            Span<float> room = block[(produced * 2)..];
            if (_flushed)
            {
                int pad = Padding(produced);
                room[..(pad * 2)].Clear();
                produced += pad;
                break;
            }

            // The source has run out for now and so has what was made of it: give out what the stretcher is holding back
            // for want of what follows, and start it afresh when that comes.
            if (_draining)
            {
                int held = _processor.Flush(room);
                produced += held;
                if (held > 0)
                {
                    continue;
                }

                _processor.Reset((double)_feed.SampleRate / OutputRate, _rate);
                _draining = false;
                Volatile.Write(ref _holding, false);
                break;
            }

            if (_inputStart == _inputEnd && !_sourceEnded)
            {
                FeedStatus status = ReadInput();
                Volatile.Write(ref _waiting, status == FeedStatus.Waiting);
                if (status == FeedStatus.Waiting)
                {
                    if (_holding && Buffered == 0)
                    {
                        _draining = true;
                        continue;
                    }

                    break;
                }

                _sourceEnded = status == FeedStatus.Ended;
                if (status == FeedStatus.Data && _inputEnd == 0)
                {
                    skipped = true; // the feed is working its way to a seek target
                    break;
                }

                continue;
            }

            if (_inputStart < _inputEnd)
            {
                _processor.Process(_input.AsSpan(_inputStart * 2, (_inputEnd - _inputStart) * 2), room, out int used, out int written);
                _inputStart += used;
                if (used > 0 && _processor == _stretching)
                {
                    Volatile.Write(ref _holding, true);
                }

                produced += written;
                continue;
            }

            int rest = _processor.Flush(room);
            produced += rest;
            if (rest == 0)
            {
                _flushed = true;
                Volatile.Write(ref _holding, false);
                Interlocked.Exchange(ref _dataEnd, Ticks(_cursor + (produced * _rate / OutputRate)));
                Volatile.Write(ref _finishedEpoch, _workingEpoch);
            }
        }

        if (produced == 0)
        {
            return skipped;
        }

        _blocks[slot] = new Block(Ticks(_cursor), _rate, _workingEpoch, produced);
        _cursor += produced * _rate / OutputRate;
        Volatile.Write(ref _tail, _tail + 1);
        return true;
    }

    private static long Ticks(double seconds) => (long)Math.Round(seconds * TimeSpan.TicksPerSecond);

    private int Padding(int produced)
    {
        long until = Interlocked.Read(ref _padUntil);
        int room = BlockFrames - produced;
        if (until < 0)
        {
            return room;
        }

        double left = ((double)until / TimeSpan.TicksPerSecond) - _cursor - (produced * _rate / OutputRate);
        return left <= 1e-6 ? 0 : (int)Math.Min(room, Math.Ceiling(left * OutputRate / _rate));
    }

    // Reads from the feed and folds the channels down (or up) to stereo.
    private FeedStatus ReadInput()
    {
        int channels = _feed.Channels;
        if (channels == 2)
        {
            FeedStatus direct = _feed.Read(_input, out int count);
            (_inputStart, _inputEnd) = (0, direct == FeedStatus.Data ? count : 0);
            return direct;
        }

        if (_raw.Length < InputFrames * channels)
        {
            _raw = new float[InputFrames * channels];
        }

        FeedStatus status = _feed.Read(_raw.AsSpan(0, InputFrames * channels), out int frames);
        (_inputStart, _inputEnd) = (0, status == FeedStatus.Data ? frames : 0);
        for (int i = 0; i < _inputEnd; i++)
        {
            ReadOnlySpan<float> f = _raw.AsSpan(i * channels, channels);
            (float left, float right) = Downmix(f);
            _input[i * 2] = left;
            _input[(i * 2) + 1] = right;
        }

        return status;
    }

    // WAVE channel order: front left and right, centre, low frequency, then surrounds (ITU-R BS.775 weights; LFE is left out).
    internal static (float Left, float Right) Downmix(ReadOnlySpan<float> f)
    {
        const float Half = 0.70710678f;
        switch (f.Length)
        {
            case 1:
                return (f[0], f[0]);
            case 2:
                return (f[0], f[1]);
            case 3:
                return (f[0] + (Half * f[2]), f[1] + (Half * f[2]));
            case 4:
                return (f[0] + (Half * f[2]), f[1] + (Half * f[3]));
            case 5:
                return (f[0] + (Half * (f[2] + f[3])), f[1] + (Half * (f[2] + f[4])));
            default:
                float left = f[0] + (Half * f[2]);
                float right = f[1] + (Half * f[2]);
                for (int c = 4; c + 1 < f.Length; c += 2)
                {
                    left += Half * f[c];
                    right += Half * f[c + 1];
                }

                return (left, right);
        }
    }
}
