using OneAudio.Devices;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>How much of the media is ready, with the values of <c>HTMLMediaElement.readyState</c>.</summary>
public enum MediaReadyState
{
    /// <summary>Nothing is known yet.</summary>
    HaveNothing = 0,

    /// <summary>Duration and size are known; there is no picture or sound for the current position.</summary>
    HaveMetadata = 1,

    /// <summary>The current position can be shown, but playback cannot advance.</summary>
    HaveCurrentData = 2,

    /// <summary>Playback can advance.</summary>
    HaveFutureData = 3,

    /// <summary>Playback can advance and the source is not running short of data.</summary>
    HaveEnoughData = 4,
}

/// <summary>The values of <c>HTMLMediaElement.networkState</c>.</summary>
public enum MediaNetworkState
{
    /// <summary>Nothing is open.</summary>
    Empty = 0,

    /// <summary>A source is open and no data is being fetched: a file once loaded, or after a failure that came after loading.</summary>
    Idle = 1,

    /// <summary>A source is loading, or a media source is attached.</summary>
    Loading = 2,

    /// <summary>The source cannot be played.</summary>
    NoSource = 3,
}

/// <summary>The media element events a player raises; the names are the HTML event names.</summary>
public enum MediaPlayerEvent
{
    /// <summary><c>loadstart</c>.</summary>
    LoadStart,

    /// <summary><c>progress</c>.</summary>
    Progress,

    /// <summary><c>suspend</c>.</summary>
    Suspend,

    /// <summary><c>abort</c>: a new load or a close replaced a source that had not failed to load.</summary>
    Abort,

    /// <summary><c>emptied</c>.</summary>
    Emptied,

    /// <summary><c>stalled</c>: no data has arrived for three seconds.</summary>
    Stalled,

    /// <summary><c>durationchange</c>.</summary>
    DurationChange,

    /// <summary><c>resize</c>.</summary>
    Resize,

    /// <summary><c>loadedmetadata</c>.</summary>
    LoadedMetadata,

    /// <summary><c>loadeddata</c>.</summary>
    LoadedData,

    /// <summary><c>canplay</c>.</summary>
    CanPlay,

    /// <summary><c>canplaythrough</c>.</summary>
    CanPlayThrough,

    /// <summary><c>play</c>.</summary>
    Play,

    /// <summary><c>playing</c>.</summary>
    Playing,

    /// <summary><c>pause</c>.</summary>
    Pause,

    /// <summary><c>waiting</c>.</summary>
    Waiting,

    /// <summary><c>seeking</c>.</summary>
    Seeking,

    /// <summary><c>seeked</c>.</summary>
    Seeked,

    /// <summary><c>timeupdate</c>.</summary>
    TimeUpdate,

    /// <summary><c>ended</c>.</summary>
    Ended,

    /// <summary><c>ratechange</c>.</summary>
    RateChange,

    /// <summary><c>volumechange</c>.</summary>
    VolumeChange,

    /// <summary><c>error</c>; see <see cref="MediaPlayer.Error"/>.</summary>
    Error,
}

/// <summary>Why playback failed, with the values of <c>MediaError.code</c>.</summary>
public enum MediaErrorCode
{
    /// <summary>The load was aborted.</summary>
    Aborted = 1,

    /// <summary>The source could not be read.</summary>
    Network = 2,

    /// <summary>The media is damaged beyond recovery or uses something the decoder lacks.</summary>
    Decode = 3,

    /// <summary>The container or a codec is not supported.</summary>
    SourceNotSupported = 4,
}

/// <summary>A fatal playback error.</summary>
/// <param name="Code">The category.</param>
/// <param name="Message">What went wrong.</param>
/// <param name="Exception">The cause, when there is one.</param>
public sealed record MediaError(MediaErrorCode Code, string Message, Exception? Exception = null);

/// <summary>How a seek picks its position.</summary>
public enum SeekPrecision
{
    /// <summary>The requested time: the frame covering it is decoded from the keyframe before it.</summary>
    Exact,

    /// <summary>The keyframe at or before the requested time, which is faster (<c>fastSeek</c>).</summary>
    Keyframe,
}

/// <summary>A stretch of media time.</summary>
/// <param name="Start">First instant.</param>
/// <param name="End">Instant after the last.</param>
public readonly record struct MediaTimeRange(TimeSpan Start, TimeSpan End);

/// <summary>Frame counts since the source was opened.</summary>
/// <param name="Decoded">Frames the decoder output.</param>
/// <param name="Dropped">Frames that became late before the host took them.</param>
/// <param name="Corrupt">Data errors and frames marked corrupt.</param>
public readonly record struct VideoPlaybackQuality(long Decoded, long Dropped, long Corrupt);

/// <summary>How a <see cref="MediaPlayer"/> is put together.</summary>
public sealed record MediaPlayerOptions
{
    /// <summary>The video decoders the player may use.</summary>
    public required VideoDecoderRegistry Decoders { get; init; }

    /// <summary>Limits and threading for video decoders.</summary>
    public VideoDecoderOptions DecoderOptions { get; init; } = VideoDecoderOptions.Default;

    /// <summary>False to play without sound: audio tracks are ignored and no device is opened.</summary>
    public bool Audio { get; init; } = true;

    /// <summary>The audio backend; null uses the system's.</summary>
    public IAudioDeviceBackend? AudioBackend { get; init; }

    /// <summary>The clock used where audio is not the master, and between audio position updates. Use <see cref="ManualClock"/> for repeatable time.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// True to decode on the thread that calls <see cref="MediaPlayer.Update"/> instead of on worker threads. Each update then finishes all
    /// decoding the current position needs, so the frame at a time is available at once. For headless use, tests and single-threaded hosts. Always true
    /// in a browser, which cannot start threads.
    /// </summary>
    public bool DecodeOnCallerThread
    {
        get => field || OperatingSystem.IsBrowser();
        init;
    }

    /// <summary>Decoded frames kept ahead of the current position, at least 2.</summary>
    public int VideoQueueLength { get; init; } = 4;
}

/// <summary>A clock that moves only when told to.</summary>
public sealed class ManualClock : TimeProvider
{
    private long _ticks;

    /// <inheritdoc />
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <inheritdoc />
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    /// <summary>Moves the clock forward.</summary>
    /// <param name="by">How far; not negative.</param>
    public void Advance(TimeSpan by)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        Interlocked.Add(ref _ticks, by.Ticks);
    }
}
