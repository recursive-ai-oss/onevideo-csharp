namespace RecursiveAI.OneVideo.MacOS;

/// <summary>A call into the system failed.</summary>
internal sealed class VtException(string message, VtFailure failure = VtFailure.Decoder, bool hung = false) : Exception(message)
{
    public VtFailure Failure { get; } = hung ? VtFailure.Hung : failure;

    public bool Hung => Failure == VtFailure.Hung;
}

internal enum VtFailure
{
    /// <summary>The decoder failed or was lost (the system's video service restarted); another may do.</summary>
    Decoder,

    /// <summary>The picture's data was refused; the decoder is good for the next.</summary>
    Data,

    /// <summary>The system has no decoder or memory to give now.</summary>
    Busy,

    /// <summary>The system does not decode such a stream.</summary>
    Unsupported,

    /// <summary>A call never returned.</summary>
    Hung,
}

/// <summary>Whether the machine decodes H.264 in hardware.</summary>
internal readonly record struct VtCaps(bool Hardware);

/// <summary>The size of a decoded picture's buffer.</summary>
internal readonly record struct VtPicture(int Width, int Height);

internal interface IVtApi
{
    /// <summary>What the system decodes.</summary>
    /// <exception cref="VtException">It has no H.264 decoder.</exception>
    VtCaps Probe();

    /// <summary>A decoder; it is used on the calling thread only.</summary>
    IVtDevice Open(bool hardware);

    /// <summary>Lets go of a picture, which may outlive its decoder.</summary>
    void Release(nint picture);
}

internal interface IVtDevice : IDisposable
{
    /// <summary>Whether the system reports that it decodes on the hardware.</summary>
    bool IsHardware { get; }

    /// <summary>
    /// Takes the parameter sets of the pictures to come. Unless a fresh one is asked for, the decoder, with its reference
    /// pictures, is kept where the system lets it be.
    /// </summary>
    /// <param name="sets">The sequence parameter set, then the picture parameter sets, as NAL units.</param>
    /// <param name="fullRange">Whether the samples use the full range, so that they are not converted.</param>
    /// <param name="fresh">No reference picture is needed any more, as at an IDR picture.</param>
    void Configure(IReadOnlyList<byte[]> sets, bool fullRange, bool fresh);

    /// <summary>
    /// Decodes one picture, its NAL units behind four-byte lengths, and returns it for <see cref="IVtApi.Release"/>; zero when
    /// the system leaves it out.
    /// </summary>
    nint Decode(ReadOnlySpan<byte> sample);

    VtPicture Describe(nint picture);

    /// <summary>Copies a region of a picture as NV12. The left and top edges are even.</summary>
    void Copy(nint picture, int left, int top, int width, int height, Span<byte> luma, int lumaStride, Span<byte> chroma, int chromaStride);
}
