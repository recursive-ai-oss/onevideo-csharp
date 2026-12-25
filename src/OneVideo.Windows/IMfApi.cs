namespace RecursiveAI.OneVideo.Windows;

/// <summary>A call into the system's decoder failed. <c>OutOfMemory</c> covers a graphics card with nothing left to give.</summary>
internal sealed class MfException(string message, bool outOfMemory = false, bool hung = false) : Exception(message)
{
    public bool OutOfMemory { get; } = outOfMemory;

    /// <summary>The call never returned.</summary>
    public bool Hung { get; } = hung;
}

/// <summary>
/// The largest picture the system's H.264 decoder takes, and the largest its graphics hardware decodes (zero where there is
/// none).
/// </summary>
internal readonly record struct MfCaps(int MaxWidth, int MaxHeight, int HardwareMaxWidth, int HardwareMaxHeight)
{
    // The documented smallest picture.
    public const int MinSize = 48;

    public bool Takes(int width, int height) => width <= MaxWidth && height <= MaxHeight;

    public bool HardwareTakes(int width, int height) =>
        HardwareMaxWidth > 0 && width <= HardwareMaxWidth && height <= HardwareMaxHeight;
}

/// <summary>A decoded picture as the decoder describes it: the buffer's picture size, the part of it to show, and its time.</summary>
internal readonly record struct MfPicture(
    int FrameWidth, int FrameHeight, int Left, int Top, int Width, int Height, long Time, bool Interlaced, bool BottomFieldFirst);

internal interface IMfApi
{
    /// <summary>What the system decodes.</summary>
    /// <exception cref="MfException">It has no H.264 decoder.</exception>
    MfCaps Probe();

    /// <summary>
    /// A decoder for a stream of this coded size, on the graphics hardware where asked and possible. It and what it returns
    /// are used on the calling thread only.
    /// </summary>
    IMfDevice Open(int width, int height, bool hardware);
}

internal interface IMfDevice : IDisposable
{
    bool IsHardware { get; }

    /// <summary>One access unit in Annex B. False when pictures have to be taken first.</summary>
    bool TryInput(ReadOnlySpan<byte> data, long time);

    /// <summary>The next picture, which is held until the next call. False when more input is needed.</summary>
    bool TryOutput(out MfPicture picture);

    /// <summary>Copies the visible part of the held picture, as NV12.</summary>
    void Copy(Span<byte> luma, int lumaStride, Span<byte> chroma, int chromaStride);

    /// <summary>No more is coming before the pictures still held are out.</summary>
    void Drain();

    /// <summary>Forgets the input and pictures held.</summary>
    void Flush();
}
