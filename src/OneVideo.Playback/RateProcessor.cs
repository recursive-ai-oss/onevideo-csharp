using OneAudio;
using OneAudio.Resampling;
using OneAudio.TimeStretching;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>
/// Turns source frames into output frames for a playback rate, by resampling, which moves the pitch with the speed, or by time
/// stretching, which keeps it. Either way an output frame stands for <c>rate</c> frames' worth of media time.
/// </summary>
internal interface IRateProcessor
{
    /// <summary>Interleaved stereo in and out; counts are frames.</summary>
    void Process(ReadOnlySpan<float> input, Span<float> output, out int used, out int written);

    /// <summary>Writes what is still held at the end of the input; 0 when nothing is left.</summary>
    int Flush(Span<float> output);

    /// <summary>Starts again for input of <paramref name="inputPerOutput"/> frames to an output frame's time, played at <paramref name="rate"/>.</summary>
    void Reset(double inputPerOutput, double rate);
}

internal sealed class ResamplingRateProcessor : IRateProcessor
{
    private IResampler? _resampler;
    private bool _bypass = true;

    public void Reset(double inputPerOutput, double rate)
    {
        double inputFramesPerOutputFrame = inputPerOutput * rate;
        _bypass = Math.Abs(inputFramesPerOutputFrame - 1) < 1e-9;
        if (_bypass)
        {
            return;
        }

        double ratio = Math.Clamp(1 / inputFramesPerOutputFrame, 1.0 / 64, 64);
        if (_resampler is null)
        {
            _resampler = AudioResampler.Create(2, ResamplerQuality.Polyphase, ratio, new ResamplerOptions { MinRatio = 1.0 / 64, MaxRatio = 64 });
        }
        else
        {
            _resampler.Reset();
            _resampler.SetRatio(ratio);
        }
    }

    public void Process(ReadOnlySpan<float> input, Span<float> output, out int used, out int written)
    {
        if (_bypass)
        {
            used = written = Math.Min(input.Length, output.Length) / 2;
            input[..(used * 2)].CopyTo(output);
            return;
        }

        _resampler!.Process(input, output, out used, out written);
    }

    public int Flush(Span<float> output) => _bypass ? 0 : _resampler!.Flush(output);
}

/// <summary>Brings the input to the output's rate, then changes its speed with OneAudio's time stretcher.</summary>
internal sealed class StretchingRateProcessor : IRateProcessor
{
    private const int HeldFrames = 2048;

    private readonly ResamplingRateProcessor _convert = new();
    private readonly TimeStretcher _stretcher = new(AudioPipeline.OutputRate, 2);
    private readonly float[] _held = new float[HeldFrames * 2];
    private int _start;
    private int _end;

    public void Reset(double inputPerOutput, double rate)
    {
        _convert.Reset(inputPerOutput, 1);
        _stretcher.Reset();
        _stretcher.Rate = rate;
        _start = _end = 0;
    }

    public void Process(ReadOnlySpan<float> input, Span<float> output, out int used, out int written)
    {
        used = written = 0;
        if (_start == _end)
        {
            _convert.Process(input, _held, out used, out int converted);
            (_start, _end) = (0, converted);
        }

        if (_start < _end)
        {
            Stretch(output, out written);
        }
    }

    public int Flush(Span<float> output)
    {
        while (true)
        {
            while (_start < _end)
            {
                int before = _start;
                Stretch(output, out int written);
                if (written > 0 || _start == before)
                {
                    return written;
                }
            }

            int rest = _convert.Flush(_held);
            if (rest == 0)
            {
                return _stretcher.Flush(output);
            }

            (_start, _end) = (0, rest);
        }
    }

    private void Stretch(Span<float> output, out int written)
    {
        _stretcher.Process(_held.AsSpan(_start * 2, (_end - _start) * 2), output, out int used, out written);
        _start += used;
    }
}
