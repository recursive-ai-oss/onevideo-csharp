namespace RecursiveAI.OneVideo.Playback;

internal enum FeedStatus
{
    /// <summary>Data was delivered.</summary>
    Data,

    /// <summary>Nothing yet; ask again later.</summary>
    Waiting,

    /// <summary>The stream is over until the next seek.</summary>
    Ended,

    /// <summary>
    /// Video only: what follows does not continue what came before, or needs another configuration. Finish what the decoder
    /// holds, take <see cref="IVideoFeed.Configuration"/> again, and ask for the next packet.
    /// </summary>
    Restart,
}

/// <summary>One video track's packets in decode order. Used by one thread at a time.</summary>
internal interface IVideoFeed : IDisposable
{
    VideoCodecConfiguration Configuration { get; }

    /// <summary>Moves to the next packet, which <see cref="Current"/> then returns.</summary>
    FeedStatus Next();

    /// <summary>The packet found by the last <see cref="Next"/> that returned data; valid until the next call.</summary>
    VideoPacket Current { get; }

    /// <summary>True when no other packet depends on the current one.</summary>
    bool IsDisposable { get; }

    /// <summary>True when the current packet's frame is to be decoded, for those that follow, and never shown.</summary>
    bool IsHidden { get; }

    /// <summary>Continues from a keyframe at or before <paramref name="time"/>.</summary>
    void Seek(TimeSpan time);
}

/// <summary>One audio track as interleaved float PCM on the presentation timeline. Used by one thread at a time.</summary>
internal interface IAudioFeed : IDisposable
{
    int SampleRate { get; }

    int Channels { get; }

    /// <summary>Reads whole frames that follow on from the previous ones; gaps in the track come as silence.</summary>
    FeedStatus Read(Span<float> destination, out int frames);

    /// <summary>The next frame read is the one at <paramref name="time"/>.</summary>
    void Seek(TimeSpan time);
}
