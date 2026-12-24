namespace RecursiveAI.OneVideo.Android;

/// <summary>A codec call failed, or did not return in time.</summary>
internal sealed class CodecException(string message, bool hung = false) : Exception(message)
{
    public bool Hung { get; } = hung;
}

/// <summary>How a codec is configured. <see cref="ColorFormat"/> is a <c>MediaCodecInfo.CodecCapabilities</c> color format.</summary>
internal sealed record CodecSettings(string Mime, int Width, int Height, int ColorFormat, int MaxInputSize, byte[] Csd);

internal readonly record struct CodecOutput(int Index, long PresentationTimeUs, bool EndOfStream, bool HasData);

/// <summary>The layout of an output buffer, as its buffer format states it. Zero stands for a value not stated.</summary>
internal readonly record struct OutputLayout(
    int ColorFormat, int Width, int Height, int Stride, int SliceHeight, int CropLeft, int CropTop, int CropRight, int CropBottom);

/// <summary>
/// One decoder in buffer mode: the NDK's <c>AMediaCodec</c>, or a stand-in in tests. Failures are <see cref="CodecException"/>.
/// A buffer's memory is valid from the call that returns it until it is queued or released.
/// </summary>
internal interface ICodec : IDisposable
{
    string Name { get; }

    void Start(CodecSettings settings);

    /// <returns>An input buffer's index, or -1 when none came free in time.</returns>
    int DequeueInput(long timeoutUs);

    nint GetInput(int index, out int capacity);

    void QueueInput(int index, int size, long presentationTimeUs, bool endOfStream);

    bool DequeueOutput(long timeoutUs, out CodecOutput output);

    /// <returns>The first byte of the picture, with <paramref name="length"/> bytes readable.</returns>
    nint GetOutput(int index, out int length, out OutputLayout layout);

    void ReleaseOutput(int index);

    void Flush();
}
