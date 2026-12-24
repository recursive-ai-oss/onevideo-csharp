using System.Diagnostics.CodeAnalysis;

namespace RecursiveAI.OneVideo;

/// <summary>What is needed to open a decoder for one video track.</summary>
public sealed record VideoCodecConfiguration(VideoCodec Codec)
{
    /// <summary>
    /// The codec's configuration record as the container stores it (<c>avcC</c>, <c>hvcC</c>, <c>vpcC</c>, <c>av1C</c>), or empty.
    /// For H.264, an <c>avcC</c> means packets hold length-prefixed NAL units; empty means Annex B start codes.
    /// </summary>
    public ReadOnlyMemory<byte> Data { get; init; }

    /// <summary>The container's picture size; zero when unknown. The stream's own size wins.</summary>
    public int Width { get; init; }

    public int Height { get; init; }

    /// <summary>The container's colour description. What the stream specifies wins.</summary>
    public VideoColorDescription Color { get; init; } = VideoColorDescription.Unspecified;

    public PixelAspectRatio PixelAspectRatio { get; init; } = PixelAspectRatio.Square;

    /// <summary>Whether packets carry alpha data (VP8 and VP9 in WebM).</summary>
    public bool HasAlpha { get; init; }
}

/// <summary>
/// One access unit (H.264), frame or superframe (VP8, VP9) or temporal unit (AV1). The bytes are only borrowed for the call:
/// a decoder copies what it keeps.
/// </summary>
public readonly ref struct VideoPacket
{
    public VideoPacket(ReadOnlySpan<byte> data, TimeSpan timestamp, TimeSpan duration = default, bool isKeyframe = false, ReadOnlySpan<byte> alphaData = default)
    {
        Data = data;
        Timestamp = timestamp;
        Duration = duration;
        IsKeyframe = isKeyframe;
        AlphaData = alphaData;
    }

    public ReadOnlySpan<byte> Data { get; }

    /// <summary>Presentation time, carried to the frame the packet produces.</summary>
    public TimeSpan Timestamp { get; }

    /// <summary>Zero when unknown.</summary>
    public TimeSpan Duration { get; }

    /// <summary>The container's keyframe flag: a hint, which the stream itself overrides.</summary>
    public bool IsKeyframe { get; }

    public ReadOnlySpan<byte> AlphaData { get; }
}

/// <summary>
/// Turns packets into frames in presentation order. Call it from one thread at a time.
/// </summary>
/// <remarks>
/// <para>
/// The loop is: <see cref="TrySend"/> a packet, then <see cref="TryReceive"/> until it returns false. When
/// <see cref="TrySend"/> returns false the packet was not taken: receive at least one frame and send it again. At the end of
/// the stream call <see cref="Drain"/> and receive the rest.
/// </para>
/// <para>
/// The picture size, bit depth and layout may change from any frame to the next.
/// </para>
/// <para>
/// <see cref="TrySend"/> and <see cref="TryReceive"/> throw <see cref="VideoDataException"/> for damaged data,
/// <see cref="UnsupportedVideoException"/> and <see cref="VideoLimitExceededException"/>. A packet that caused an error counts as
/// consumed. After a data error the decoder stays usable; it may drop or mark frames until the next keyframe.
/// </para>
/// </remarks>
public interface IVideoDecoder : IDisposable
{
    /// <returns>False when the decoder cannot take more until a frame is received; <see cref="TryReceive"/> then returns one.</returns>
    bool TrySend(in VideoPacket packet);

    /// <summary>
    /// The next frame in presentation order, which the caller must dispose. It waits for decoding in progress when the decoder
    /// is full or draining; otherwise it may return false while frames are still being decoded.
    /// </summary>
    bool TryReceive([NotNullWhen(true)] out VideoFrame? frame);

    /// <summary>
    /// For an exact seek: of the frames that are over by <paramref name="time"/>, only the latest is wanted, and not even that one
    /// when a later frame is showing at the time. A decoder may leave out the others, and the work on them that nothing else needs, and may hold the latest until it sees the next; a frame is
    /// over when its timestamp and duration, if it has one, do not reach past the time. Call it after <see cref="Flush"/>, which
    /// cancels it, and before the first packet. The default does nothing, and every frame is then given out.
    /// </summary>
    void SkipTo(TimeSpan time)
    {
    }

    /// <summary>
    /// True when <see cref="TryReceive"/> returned false only so as not to take long over work that is not done: call it again,
    /// also when full or draining. The default is false.
    /// </summary>
    bool IsCatchingUp => false;

    /// <summary>Marks the end of the stream. <see cref="Flush"/> before sending again.</summary>
    void Drain();

    /// <summary>Discards everything buffered, for a seek. The next packet must be a random access point.</summary>
    void Flush();
}
