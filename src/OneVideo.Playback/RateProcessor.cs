using OneAudio;
using OneAudio.Resampling;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>
/// Turns source frames into output frames for a playback rate. This is where a pitch-preserving time stretcher goes; the one
/// implementation resamples, so a change of speed changes the pitch.
/// </summary>
internal interface IRateProcessor
{
    /// <summary>Interleaved stereo in and out; counts are frames.</summary>
    void Process(ReadOnlySpan<float> input, Span<float> output, out int used, out int written);

    /// <summary>Writes what is still held at the end of the input; 0 when nothing is left.</summary>
    int Flush(Span<float> output);

    /// <summary>Starts again for <paramref name="inputFramesPerOutputFrame"/>.</summary>
    void Reset(double inputFramesPerOutputFrame);
}

internal sealed class ResamplingRateProcessor : IRateProcessor
{
    private IResampler? _resampler;
    private bool _bypass = true;

    public void Reset(double inputFramesPerOutputFrame)
    {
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
