using RecursiveAI.OneMedia;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>
/// A track's edit list (ISO/IEC 14496-12 section 8.6.6): which stretches of its media are presented, and where. OneMedia places
/// packet times by the first stretch alone; this places them by all of them.
/// </summary>
internal sealed class EditMap
{
    private readonly Span[] _spans;

    private EditMap(Span[] spans) => _spans = spans;

    /// <summary>More than one stretch of media is presented.</summary>
    public bool IsCut => _spans.Length > 1;

    public IReadOnlyList<Span> Spans => _spans;

    /// <summary>Where the last stretch ends, when it says.</summary>
    public TimeSpan? End => _spans[^1].Length.TotalSeconds > 1e9 ? null : _spans[^1].Movie + _spans[^1].Length;

    /// <summary>
    /// The map, or null when the track has no edit list or one that goes back over its media, which packets read once cannot
    /// follow.
    /// </summary>
    public static EditMap? Create(MediaTrack track)
    {
        if (track.Edit.Edits is not { } edits)
        {
            return null;
        }

        var spans = new List<Span>(edits.Count);
        TimeSpan at = default;
        TimeSpan read = TimeSpan.MinValue;
        for (int i = 0; i < edits.Count; i++)
        {
            EditSegment edit = edits[i];
            TimeSpan length = edit.Duration.IsKnown ? edit.Duration.ToTimeSpan() : default;
            if (!edit.IsEmpty)
            {
                TimeSpan media = edit.MediaStart.ToTimeSpan();

                // A length of nothing on the last edit means the rest of the media.
                bool open = length <= TimeSpan.Zero && i == edits.Count - 1;
                if (media < TimeSpan.Zero || media < read || (length <= TimeSpan.Zero && !open))
                {
                    return null;
                }

                spans.Add(new Span(at, media, open ? TimeSpan.MaxValue - media - at : length));
                read = open ? TimeSpan.MaxValue : media + length;
            }

            at += length;
        }

        return spans.Count == 0 ? null : new EditMap([.. spans]);
    }

    /// <summary>Where a packet is presented; one that runs past its stretch ends with it.</summary>
    public (TimeSpan Time, TimeSpan Duration) Present(TimeSpan media, TimeSpan duration)
    {
        Span span = _spans[^1];
        foreach (Span candidate in _spans)
        {
            if (media < candidate.Media + candidate.Length)
            {
                span = candidate;
                break;
            }
        }

        TimeSpan from = media > span.Media ? media : span.Media;
        TimeSpan to = media + duration < span.Media + span.Length ? media + duration : span.Media + span.Length;
        return (span.Movie + (from - span.Media), to > from ? to - from : default);
    }

    /// <summary>The media presented at <paramref name="time"/>, or next after it.</summary>
    public TimeSpan MediaAt(TimeSpan time)
    {
        foreach (Span span in _spans)
        {
            if (time < span.Movie + span.Length)
            {
                return span.Media + (time > span.Movie ? time - span.Movie : default);
            }
        }

        return _spans[^1].Media + _spans[^1].Length;
    }

    /// <summary>One stretch: where it is presented, where it starts in the media, and how long it is.</summary>
    public readonly record struct Span(TimeSpan Movie, TimeSpan Media, TimeSpan Length);
}
