namespace RecursiveAI.OneVideo;

/// <summary>Base class of the errors decoders report.</summary>
public class VideoException : Exception
{
    public VideoException(string message)
        : base(message)
    {
    }

    public VideoException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The stream is corrupt, truncated or otherwise not decodable.</summary>
public sealed class VideoDataException : VideoException
{
    public VideoDataException(string message)
        : base(message)
    {
    }
}

/// <summary>The stream is, as far as can be told, valid but uses something no registered decoder implements.</summary>
public sealed class UnsupportedVideoException : VideoException
{
    /// <param name="feature">The missing feature, for example "H.264 4:4:4 chroma".</param>
    public UnsupportedVideoException(string feature)
        : base($"Unsupported video feature: {feature}.")
    {
        Feature = feature;
    }

    public string Feature { get; }
}

/// <summary>The stream asks for larger pictures or more memory than <see cref="VideoDecoderOptions"/> allow.</summary>
public sealed class VideoLimitExceededException : VideoException
{
    public VideoLimitExceededException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// A decoder that could decode the stream cannot be had now: the system or the graphics card has no more of them, or no more
/// memory for one. It is not about the format. Freeing a decoder (a paused player's, say) and trying again can succeed.
/// </summary>
public sealed class VideoDecoderBusyException : VideoException
{
    public VideoDecoderBusyException(string message)
        : base(message)
    {
    }
}
