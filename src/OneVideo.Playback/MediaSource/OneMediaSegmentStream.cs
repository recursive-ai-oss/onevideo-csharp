using RecursiveAI.OneMedia;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>Fragmented MP4 and WebM, parsed by OneMedia's <see cref="SegmentParser"/>.</summary>
internal sealed class OneMediaSegmentStream(bool webm, MediaLimits limits) : ISegmentStream
{
    private readonly SegmentParser _parser = new(webm ? MediaFormatId.Matroska : MediaFormatId.IsoBmff, limits);

    public IReadOnlyList<MediaTrack> Tracks => _parser.Tracks;

    public MediaTime Duration => _parser.Duration;

    public PacketView Current => _parser.Current;

    public ReadOnlySpan<byte> Alpha => _parser.LastBlockAdditional;

    public void Append(ReadOnlySpan<byte> data) => _parser.Append(data);

    public SegmentStreamEvent Read() => _parser.Read() switch
    {
        SegmentEvent.InitializationSegment => SegmentStreamEvent.InitializationSegment,
        SegmentEvent.MediaSegmentStart => SegmentStreamEvent.MediaSegmentStart,
        SegmentEvent.Packet => SegmentStreamEvent.Packet,
        SegmentEvent.MediaSegmentEnd => SegmentStreamEvent.MediaSegmentEnd,
        _ => SegmentStreamEvent.NeedData,
    };

    public void Reset() => _parser.Reset();

    public void Dispose() => _parser.Dispose();
}
