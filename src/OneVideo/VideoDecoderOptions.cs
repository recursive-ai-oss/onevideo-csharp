namespace RecursiveAI.OneVideo;

/// <summary>Limits and resources of a decoder.</summary>
public sealed record VideoDecoderOptions
{
    public static VideoDecoderOptions Default { get; } = new();

    /// <summary>Threads to decode with; 0 uses one per processor. Output is the same at every count. A browser decodes with one.</summary>
    public int ThreadCount { get; init; }

    public int MaxWidth { get; init; } = 8192;

    public int MaxHeight { get; init; } = 8192;

    /// <summary>Largest coded picture, in luma samples. The default admits 8192x4352.</summary>
    public long MaxPixels { get; init; } = 8192L * 4352;

    /// <summary>Most frame memory one decoder may hold.</summary>
    public long MaxFrameMemory { get; init; } = 1L << 30;

    public int EffectiveThreadCount =>
        // Browser WASM cannot start threads.
        OperatingSystem.IsBrowser() ? 1 : ThreadCount > 0 ? ThreadCount : Environment.ProcessorCount;

    /// <summary>Throws unless a picture of this size is within the limits. Decoders call it before allocating anything for one.</summary>
    public void CheckPictureSize(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new VideoDataException($"Invalid picture size {width}x{height}.");
        }

        if (width > MaxWidth || height > MaxHeight || (long)width * height > MaxPixels)
        {
            throw new VideoLimitExceededException($"A {width}x{height} picture is larger than allowed.");
        }
    }
}
