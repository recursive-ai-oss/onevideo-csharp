using OneAudio;
using OneAudio.Resampling;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>
/// A decoder's output as 48 kHz stereo, whatever its own rate and channels are, so that a change of quality can change either
/// without the sound path noticing.
/// </summary>
internal sealed class StereoDecoder : IDisposable
{
    private const int Rate = 48_000;
    private const int BlockFrames = 2048;

    private readonly IAudioDecoder _decoder;
    private readonly IResampler? _resampler;
    private readonly int _channels;
    private float[]? _raw;
    private float[]? _stereo;
    private int _start;
    private int _end;

    private readonly Func<bool>? _mayResume;
    private bool _ended;

    /// <param name="decoder">The decoder.</param>
    /// <param name="mayResume">Whether a decoder that has just given nothing may give more once there is more to read.</param>
    public StereoDecoder(IAudioDecoder decoder, Func<bool>? mayResume = null)
    {
        _mayResume = mayResume;
        _decoder = decoder;
        _channels = decoder.Format.Channels;
        if (decoder.Format.SampleRate != Rate)
        {
            double ratio = (double)Rate / decoder.Format.SampleRate;
            _resampler = AudioResampler.Create(2, ResamplerQuality.Polyphase, ratio, new ResamplerOptions { MinRatio = 1.0 / 64, MaxRatio = 64 });
        }
    }

    public IAudioDecoder Inner => _decoder;

    /// <summary>Reads stereo frames; 0 when the decoder has no more.</summary>
    public int Read(Span<float> destination)
    {
        if (_resampler is null && _channels == 2)
        {
            return _decoder.Read(destination);
        }

        while (true)
        {
            if (_start == _end && !_ended)
            {
                Fill();
            }

            if (_resampler is null)
            {
                int count = Math.Min(destination.Length / 2, _end - _start);
                _stereo.AsSpan(_start * 2, count * 2).CopyTo(destination);
                _start += count;
                return count;
            }

            if (_start == _end)
            {
                // The resampler keeps its tail for as long as more may follow it.
                return _ended ? _resampler.Flush(destination) : 0;
            }

            _resampler.Process(_stereo.AsSpan(_start * 2, (_end - _start) * 2), destination, out int used, out int written);
            _start += used;
            if (written > 0)
            {
                return written;
            }
        }
    }

    public void Dispose() => _decoder.Dispose();

    private void Fill()
    {
        _raw ??= new float[BlockFrames * _channels];
        _stereo ??= new float[BlockFrames * 2];
        int frames = _decoder.Read(_raw);
        for (int i = 0; i < frames; i++)
        {
            (_stereo[i * 2], _stereo[(i * 2) + 1]) = AudioPipeline.Downmix(_raw.AsSpan(i * _channels, _channels));
        }

        (_start, _end, _ended) = (0, frames, frames == 0 && _mayResume?.Invoke() != true);
    }
}
