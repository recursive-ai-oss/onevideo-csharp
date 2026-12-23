using RecursiveAI.OneMedia;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>What <see cref="ISegmentStream.Read"/> found.</summary>
internal enum SegmentStreamEvent
{
    NeedData,
    InitializationSegment,
    MediaSegmentStart,
    Packet,
    MediaSegmentEnd,
}

/// <summary>
/// A push parser for one segmented byte stream. Invalid input throws <see cref="MediaException"/>, and goes on doing so until
/// <see cref="Reset"/>.
/// </summary>
internal interface ISegmentStream : IDisposable
{
    /// <summary>The tracks of the last complete initialization segment.</summary>
    IReadOnlyList<MediaTrack> Tracks { get; }

    MediaTime Duration { get; }

    /// <summary>The packet, after <see cref="Read"/> returned one; valid until the next call.</summary>
    PacketView Current { get; }

    /// <summary>The alpha plane that comes with the current packet, or nothing.</summary>
    ReadOnlySpan<byte> Alpha => default;

    /// <summary>Copies bytes to the end of the stream; they may be split anywhere.</summary>
    void Append(ReadOnlySpan<byte> data);

    SegmentStreamEvent Read();

    /// <summary>Drops what has been appended and not read; the last initialization segment stays in force.</summary>
    void Reset();
}
