namespace RecursiveAI.OneVideo.Playback;

/// <summary>Sound cut into stretches by an edit list: the stretches of the media's sound, where they are presented.</summary>
/// <param name="media">The sound on the media's own timeline.</param>
/// <param name="map">What is presented of it.</param>
internal sealed class EditedAudioFeed(IAudioFeed media, EditMap map) : IAudioFeed
{
    private long _position; // the next frame to deliver
    private int _span;
    private bool _placed; // the media feed stands at what is due

    public int SampleRate => media.SampleRate;

    public int Channels => media.Channels;

    public FeedStatus Read(Span<float> destination, out int frames)
    {
        frames = 0;
        while (_span < map.Spans.Count && _position >= End(map.Spans[_span]))
        {
            _span++;
            _placed = false;
        }

        if (_span == map.Spans.Count)
        {
            return FeedStatus.Ended;
        }

        EditMap.Span span = map.Spans[_span];
        long start = Frames(span.Movie);
        int room = destination.Length / Channels;
        if (_position < start)
        {
            frames = (int)Math.Min(room, start - _position);
            destination[..(frames * Channels)].Clear();
            _position += frames;
            return FeedStatus.Data;
        }

        if (!_placed)
        {
            _placed = true;
            media.Seek(span.Media + Time(_position - start));
        }

        room = (int)Math.Min(room, End(span) - _position);
        FeedStatus status = media.Read(destination[..(room * Channels)], out frames);
        _position += frames;
        return status;
    }

    public void Seek(TimeSpan time)
    {
        _position = Frames(time);
        _span = 0;
        _placed = false;
    }

    public void Dispose() => media.Dispose();

    private long End(EditMap.Span span) => span.Length.TotalSeconds > 1e9 ? long.MaxValue : Frames(span.Movie + span.Length);

    private long Frames(TimeSpan time) => (long)Math.Round(time.TotalSeconds * SampleRate);

    private TimeSpan Time(long frames) => new((long)Math.Round((double)frames * TimeSpan.TicksPerSecond / SampleRate));
}
