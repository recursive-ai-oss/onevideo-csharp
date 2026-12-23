namespace RecursiveAI.OneVideo;

/// <summary>A compression format. The set is open so a host can register a decoder for a codec this library does not name.</summary>
/// <param name="Name">A short lower-case identifier.</param>
public readonly record struct VideoCodec(string Name)
{
    public static VideoCodec H264 => new("h264");

    public static VideoCodec Hevc => new("hevc");

    public static VideoCodec Vp8 => new("vp8");

    public static VideoCodec Vp9 => new("vp9");

    public static VideoCodec Av1 => new("av1");

    /// <summary>Generated frames; see <see cref="TestPatternDecoderFactory"/>.</summary>
    public static VideoCodec TestPattern => new("testpattern");

    public override string ToString() => Name ?? "unknown";
}
