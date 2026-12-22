using OneAudio;
using RecursiveAI.OneMedia;

namespace RecursiveAI.OneVideo.Playback;

/// <summary><c>MediaSource.readyState</c>.</summary>
public enum MediaSourceReadyState
{
    /// <summary>Not attached to a player.</summary>
    Closed,

    /// <summary>Attached and ready for data.</summary>
    Open,

    /// <summary>Attached, after <see cref="MediaSource.EndOfStream"/>.</summary>
    Ended,
}

/// <summary>The argument of <c>endOfStream()</c>.</summary>
public enum EndOfStreamError
{
    /// <summary><c>"network"</c>.</summary>
    Network,

    /// <summary><c>"decode"</c>.</summary>
    Decode,
}

/// <summary><c>SourceBuffer.mode</c>.</summary>
public enum AppendMode
{
    /// <summary>The timestamps in the segments place them.</summary>
    Segments,

    /// <summary>Segments follow one another in the order appended.</summary>
    Sequence,
}

/// <summary>Events fired at a <see cref="MediaSource"/>; the names are the DOM event names.</summary>
public enum MediaSourceEvent
{
    /// <summary><c>sourceopen</c>.</summary>
    SourceOpen,

    /// <summary><c>sourceended</c>.</summary>
    SourceEnded,

    /// <summary><c>sourceclose</c>.</summary>
    SourceClose,
}

/// <summary>Events fired at a <see cref="SourceBuffer"/>.</summary>
public enum SourceBufferEvent
{
    /// <summary><c>updatestart</c>.</summary>
    UpdateStart,

    /// <summary><c>update</c>.</summary>
    Update,

    /// <summary><c>updateend</c>.</summary>
    UpdateEnd,

    /// <summary><c>error</c>.</summary>
    Error,

    /// <summary><c>abort</c>.</summary>
    Abort,
}

/// <summary>Events fired at a <see cref="SourceBufferList"/>.</summary>
public enum SourceBufferListEvent
{
    /// <summary><c>addsourcebuffer</c>.</summary>
    AddSourceBuffer,

    /// <summary><c>removesourcebuffer</c>.</summary>
    RemoveSourceBuffer,
}

/// <summary>An exception the JavaScript API throws.</summary>
public sealed class MediaSourceException : Exception
{
    internal MediaSourceException(string name, string message)
        : base(message) => Name = name;

    /// <summary>
    /// The JavaScript error name: <c>TypeError</c>, <c>InvalidStateError</c>, <c>NotSupportedError</c>, <c>NotFoundError</c>
    /// or <c>QuotaExceededError</c>.
    /// </summary>
    public string Name { get; }

    internal static MediaSourceException Type(string message) => new("TypeError", message);

    internal static MediaSourceException InvalidState(string message) => new("InvalidStateError", message);

    internal static MediaSourceException NotSupported(string message) => new("NotSupportedError", message);

    internal static MediaSourceException NotFound(string message) => new("NotFoundError", message);

    internal static MediaSourceException QuotaExceeded(string message) => new("QuotaExceededError", message);
}

/// <summary>An <c>AudioTrack</c> or <c>VideoTrack</c> of a <see cref="SourceBuffer"/>.</summary>
/// <param name="Id">Unique within the media source.</param>
/// <param name="Language">BCP 47 or ISO 639 code, or empty.</param>
/// <param name="Label">The track's name, or empty.</param>
/// <param name="Selected">The video track shown, or an enabled audio track.</param>
public sealed record SourceTrack(string Id, string Language, string Label, bool Selected);

/// <summary>How a <see cref="MediaSource"/> is put together.</summary>
public sealed record MediaSourceOptions
{
    /// <summary>What can be decoded.</summary>
    public required MediaTypeSupport Types { get; init; }

    /// <summary>Most bytes of coded frames a source buffer with video holds.</summary>
    public long VideoQuota { get; init; } = 150 * 1024 * 1024;

    /// <summary>Most bytes of coded frames an audio-only source buffer holds.</summary>
    public long AudioQuota { get; init; } = 12 * 1024 * 1024;

    /// <summary>Limits on what appended bytes may make the parser allocate.</summary>
    public MediaLimits Limits { get; init; } = MediaLimits.Default;

    internal Func<bool, MediaLimits, ISegmentStream>? Parser { get; init; }

    internal Func<IDemuxer, MediaTrack, IAudioDecoder>? AudioDecoder { get; init; }
}
