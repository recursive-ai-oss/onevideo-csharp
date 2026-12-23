using System.Buffers;
using RecursiveAI.OneMedia;
using RecursiveAI.OneMedia.Codecs.Aac;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>The setup of the frames that follow one initialization segment; frames that share it need no new decoder.</summary>
internal sealed class TrackConfig
{
    public TrackConfig(MediaTrack track, MediaFormatId container)
    {
        Container = container;
        Track = track;
        Video = track.Kind == TrackKind.Video ? MediaTracks.VideoConfiguration(track) : null;
    }

    public MediaTrack Track { get; }

    /// <summary>The byte stream it came from, which says how the setup bytes are written.</summary>
    public MediaFormatId Container { get; }

    public VideoCodecConfiguration? Video { get; }

    public bool Matches(MediaTrack other) =>
        other.Codec == Track.Codec
        && DecoderSetup(other).Span.SequenceEqual(DecoderSetup(Track).Span)
        && Nullable.Equals(other.Video, Track.Video)
        && Nullable.Equals(other.Audio, Track.Audio);

    // An MP4 AAC track's configuration (esds) also carries bit rates, which differ between qualities that decode as one stream.
    private static ReadOnlyMemory<byte> DecoderSetup(MediaTrack track) =>
        track.Codec == CodecId.Aac && EsDescriptor.TryParse(track.Configuration.Data, out EsDescriptor? es) && es is { DecoderSpecificInfo.IsEmpty: false }
            ? es.DecoderSpecificInfo
            : track.Configuration.Data;
}

/// <summary>A coded frame. Times are in ticks of <see cref="TimeSpan"/> on the presentation timeline.</summary>
internal sealed class CodedFrame
{
    private const int Overhead = 128;

    public long Pts;
    public long Dts;
    public long End;
    public bool IsKey;
    public bool IsDisposable;
    public bool IsHidden;
    public byte[] Data = [];
    public int Length;
    public byte[] Alpha = []; // video only
    public int AlphaLength;
    public MediaTime DiscardPadding;
    public TrackConfig Config = null!;
    public bool Removed;

    /// <summary>The samples and their rate, in byte streams that carry no timestamps.</summary>
    public int Samples;

    public int Rate;

    /// <summary>How long the packet's sound is, however little of it is played.</summary>
    public long Full;

    // Sound only, around splices and the append window.

    /// <summary>How much of the packet's sound lies before <see cref="Pts"/> and is not played.</summary>
    public long Trim;

    /// <summary>Cut short at <see cref="End"/> by sound that was appended over it.</summary>
    public bool Cut;

    /// <summary>Packets a decoder that starts at this frame takes first, and whose sound is not played.</summary>
    public CodedFrame[] Lead = [];

    /// <summary>The packets that followed a cut frame, for fading out over what replaced them.</summary>
    public CodedFrame[] Tail = [];

    public long Cost
    {
        get
        {
            long cost = Data.Length + Alpha.Length + Overhead;
            foreach (CodedFrame frame in Lead)
            {
                cost += frame.Cost;
            }

            foreach (CodedFrame frame in Tail)
            {
                cost += frame.Cost;
            }

            return cost;
        }
    }

    /// <summary>The packet and its times, without what is around it.</summary>
    public CodedFrame Copy()
    {
        var copy = new CodedFrame
        {
            Pts = Pts,
            Dts = Dts,
            End = End,
            IsKey = IsKey,
            Data = ArrayPool<byte>.Shared.Rent(Length),
            Length = Length,
            DiscardPadding = DiscardPadding,
            Config = Config,
            Full = Full,
        };
        Data.AsSpan(0, Length).CopyTo(copy.Data);
        return copy;
    }

    public void Release()
    {
        Removed = true;
        foreach (CodedFrame frame in Lead)
        {
            frame.Release();
        }

        foreach (CodedFrame frame in Tail)
        {
            frame.Release();
        }

        Lead = Tail = [];
        if (Data.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(Data);
            Data = [];
            Length = 0;
        }

        if (Alpha.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(Alpha);
            Alpha = [];
            AlphaLength = 0;
        }
    }
}

/// <summary>
/// One track's coded frames. They are kept in decode order, random access points placed by presentation time, so presentation
/// times are out of order only by as much as the codec reorders them. The media source's lock guards it.
/// </summary>
internal sealed class TrackBuffer
{
    private const long MinimumGap = 10 * TimeSpan.TicksPerMillisecond;
    private const long MaximumGap = 250 * TimeSpan.TicksPerMillisecond;

    /// <summary>How much sound a decoder is given before what is wanted from it.</summary>
    public const long Preroll = 200 * TimeSpan.TicksPerMillisecond;

    /// <summary>Sound frames this close follow on from one another.</summary>
    public const long Seam = 5 * TimeSpan.TicksPerMillisecond;

    // More packets than any codec needs for a preroll: a bound on what frames of no length can make a splice copy.
    private const int MostCopied = 128;

    private readonly List<CodedFrame> _frames = [];
    private readonly List<MediaTimeRange> _ranges = [];
    private bool _rangesStale;
    private long _reorder = TimeSpan.TicksPerSecond;
    private long _maxDuration;

    public required TrackKind Kind { get; init; }

    public int TrackIndex { get; set; }

    public long TrackId { get; set; }

    public required TrackConfig Config { get; set; }

    // The coded frame processing state of the current coded frame group.
    public long? LastDts;
    public long? LastDuration;
    public long? HighestEnd;
    public bool NeedRandomAccessPoint = true;
    public CodedFrame? LastAppended;

    /// <summary>Sound from before the append window, waiting for the first frame inside it.</summary>
    public List<CodedFrame> BeforeWindow { get; } = [];

    /// <summary>The sound being appended over, as far back as a decoder needs to take it up again.</summary>
    public List<CodedFrame> Replaced { get; } = [];

    public long Bytes { get; private set; }

    public int Count => _frames.Count;

    public CodedFrame this[int index] => _frames[index];

    /// <summary>Gaps up to this long are played through and not reported as unbuffered.</summary>
    public long GapTolerance => Math.Clamp(2 * _maxDuration, MinimumGap, MaximumGap);

    public void ResetGroup()
    {
        LastDts = LastDuration = HighestEnd = null;
        NeedRandomAccessPoint = true;
        LastAppended = null;
        DropBeforeWindow();
        DropReplaced();
    }

    public void DropReplaced()
    {
        foreach (CodedFrame frame in Replaced)
        {
            frame.Release();
        }

        Replaced.Clear();
    }

    public void KeepReplaced(CodedFrame copy)
    {
        Replaced.Add(copy);
        long length = 0;
        for (int i = Replaced.Count - 1; i >= 0; i--)
        {
            if (length >= Preroll || Replaced.Count - i > MostCopied)
            {
                Replaced[i].Release();
                Replaced.RemoveAt(i);
            }
            else
            {
                length += Replaced[i].Full;
            }
        }
    }

    public void DropBeforeWindow()
    {
        foreach (CodedFrame frame in BeforeWindow)
        {
            frame.Release();
        }

        BeforeWindow.Clear();
    }

    /// <summary>The first index from which every frame at or after <paramref name="pts"/> is found.</summary>
    public int LowerBound(long pts)
    {
        long key = pts <= long.MinValue + _reorder ? long.MinValue : pts - _reorder;
        int low = 0;
        int high = _frames.Count;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (_frames[middle].Pts < key)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private long Past(long pts) => pts >= long.MaxValue - (2 * _reorder) ? long.MaxValue : pts + (2 * _reorder);

    public int IndexOf(CodedFrame frame)
    {
        if (!frame.Removed)
        {
            for (int i = LowerBound(frame.Pts); i < _frames.Count; i++)
            {
                if (_frames[i] == frame)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    public void Add(CodedFrame frame)
    {
        // How far behind what came before this frame is presented bounds the searches.
        if (HighestEnd is { } highest && highest - frame.Pts > _reorder)
        {
            _reorder = highest - frame.Pts;
        }

        _maxDuration = Math.Max(_maxDuration, frame.End - frame.Pts);
        int at;
        if (!frame.IsKey && LastAppended is { Removed: false } previous && IndexOf(previous) is int found and >= 0)
        {
            at = found + 1;
        }
        else
        {
            at = _frames.Count;
            if (at > 0 && _frames[at - 1].Pts > frame.Pts)
            {
                for (at = LowerBound(frame.Pts); at < _frames.Count && !(_frames[at].IsKey && _frames[at].Pts > frame.Pts); at++)
                {
                }
            }
        }

        _frames.Insert(at, frame);
        LastAppended = frame;
        Bytes += frame.Cost;
        _rangesStale = true;
    }

    /// <summary>Adds a frame outside the order of appending: what is left of one that was partly replaced.</summary>
    public void Insert(CodedFrame frame)
    {
        int at = LowerBound(frame.Pts);
        while (at < _frames.Count && _frames[at].Pts < frame.Pts)
        {
            at++;
        }

        _frames.Insert(at, frame);
        Bytes += frame.Cost;
        _rangesStale = true;
    }

    /// <summary>Ends a sound frame early, keeping copies of what followed it.</summary>
    public void CutShort(int index, long end, CodedFrame[] tail)
    {
        CodedFrame frame = _frames[index];
        Bytes -= frame.Cost;
        foreach (CodedFrame old in frame.Tail)
        {
            old.Release();
        }

        frame.End = end;
        frame.Cut = true;
        frame.Tail = tail;
        Bytes += frame.Cost;
        _rangesStale = true;
    }

    /// <summary>
    /// Copies of the packets a decoder takes to reach the end of frame <paramref name="index"/> from a little before it: that
    /// frame and those it follows on from.
    /// </summary>
    public CodedFrame[] LeadThrough(int index)
    {
        int first = index;
        while (first > 0 && index - first < MostCopied && _frames[first].Lead.Length == 0 && _frames[index].End - _frames[first - 1].Pts <= Preroll
            && !_frames[first - 1].Cut && Math.Abs(_frames[first].Pts - _frames[first - 1].End) <= Seam)
        {
            first--;
        }

        var lead = new List<CodedFrame>();
        long length = 0;
        for (int i = first; i <= index; i++)
        {
            length += _frames[i].Full;
        }

        CodedFrame[] before = _frames[first].Lead;
        for (int i = before.Length - 1; i >= 0 && length < Preroll && lead.Count < MostCopied; i--)
        {
            length += before[i].Full;
            lead.Add(before[i].Copy());
        }

        lead.Reverse();
        for (int i = first; i <= index; i++)
        {
            lead.Add(_frames[i].Copy());
        }

        return [.. lead];
    }

    /// <summary>Copies of the frames that follow on from frame <paramref name="index"/> and start before <paramref name="until"/>.</summary>
    public CodedFrame[] CopiesAfter(int index, long until)
    {
        var copies = new List<CodedFrame>();
        for (int i = index + 1; i < _frames.Count && copies.Count < MostCopied && _frames[i].Pts < until && Math.Abs(_frames[i].Pts - _frames[i - 1].End) <= Seam; i++)
        {
            copies.Add(_frames[i].Copy());
        }

        return [.. copies];
    }

    /// <summary>
    /// Removes the frames presented in [<paramref name="from"/>, <paramref name="to"/>) and those that may depend on them: all
    /// that follow in decode order up to the next random access point.
    /// </summary>
    /// <returns>A removed frame whose decode time is <see cref="LastDts"/>, as its presentation time; else null.</returns>
    public long? Remove(long from, long to)
    {
        if (to <= from)
        {
            return null;
        }

        long? last = null;
        int write = LowerBound(from);
        int read = write;
        int stop = LowerBound(Past(to));
        bool removing = false;
        for (; read < _frames.Count; read++)
        {
            CodedFrame frame = _frames[read];
            if (frame.Pts >= from && frame.Pts < to)
            {
                removing = true;
            }
            else if (frame.IsKey)
            {
                removing = false;
            }

            if (removing)
            {
                if (LastDts == frame.Dts)
                {
                    last = frame.Pts;
                }

                Bytes -= frame.Cost;
                frame.Release();
                _rangesStale = true;
            }
            else
            {
                _frames[write++] = frame;
                if (read >= stop)
                {
                    read++;
                    break;
                }
            }
        }

        if (read > write)
        {
            _frames.RemoveRange(write, read - write);
        }

        return last;
    }

    public void Clear()
    {
        foreach (CodedFrame frame in _frames)
        {
            frame.Release();
        }

        _frames.Clear();
        Bytes = 0;
        _rangesStale = true;
        ResetGroup();
    }

    /// <summary>The frame covering <paramref name="time"/>, or else the next one to start within <paramref name="tolerance"/>; -1 if neither.</summary>
    public int Find(long time, long tolerance)
    {
        int next = -1;
        long limit = time >= long.MaxValue - tolerance ? long.MaxValue : time + tolerance;
        int stop = LowerBound(Past(limit));
        for (int i = LowerBound(time - _maxDuration); i < _frames.Count && i <= stop; i++)
        {
            CodedFrame frame = _frames[i];
            if (frame.Pts <= time && frame.End > time)
            {
                return i;
            }

            if (frame.Pts > time && frame.Pts <= limit && (next < 0 || frame.Pts < _frames[next].Pts))
            {
                next = i;
            }
        }

        return next;
    }

    /// <summary>The first random access point presented at or after <paramref name="time"/>, or null.</summary>
    public long? RandomAccessPointFrom(long time)
    {
        for (int i = LowerBound(time); i < _frames.Count; i++)
        {
            if (_frames[i].IsKey && _frames[i].Pts >= time)
            {
                return _frames[i].Pts;
            }
        }

        return null;
    }

    /// <summary>The highest presentation time and end time of any frame; zero when empty.</summary>
    public (long Pts, long End) Highest
    {
        get
        {
            long pts = 0;
            long end = 0;
            if (_frames.Count > 0)
            {
                for (int i = LowerBound(_frames[^1].Pts - _reorder); i < _frames.Count; i++)
                {
                    pts = Math.Max(pts, _frames[i].Pts);
                    end = Math.Max(end, _frames[i].End);
                }
            }

            return (pts, end);
        }
    }

    /// <summary>The stretches of time the frames cover.</summary>
    public IReadOnlyList<MediaTimeRange> Ranges
    {
        get
        {
            if (_rangesStale)
            {
                _rangesStale = false;
                _ranges.Clear();
                long gap = GapTolerance;
                foreach (CodedFrame frame in _frames)
                {
                    TimeRanges.Add(_ranges, frame.Pts, frame.End, gap);
                }
            }

            return _ranges;
        }
    }
}

/// <summary>Operations on sorted lists of ranges that do not overlap.</summary>
internal static class TimeRanges
{
    /// <summary>Adds [start, end), joining ranges closer than <paramref name="gap"/>. Quick when it is near the end of the list.</summary>
    public static void Add(List<MediaTimeRange> ranges, long start, long end, long gap)
    {
        int i = ranges.Count;
        while (i > 0 && ranges[i - 1].Start.Ticks - gap > end)
        {
            i--;
        }

        int first = i;
        while (first > 0 && ranges[first - 1].End.Ticks >= start - gap)
        {
            first--;
            start = Math.Min(start, ranges[first].Start.Ticks);
            end = Math.Max(end, ranges[first].End.Ticks);
        }

        var range = new MediaTimeRange(new TimeSpan(start), new TimeSpan(end));
        if (first == i)
        {
            ranges.Insert(i, range);
        }
        else
        {
            ranges[first] = range;
            ranges.RemoveRange(first + 1, i - first - 1);
        }
    }

    public static List<MediaTimeRange> Intersect(IReadOnlyList<MediaTimeRange> a, IReadOnlyList<MediaTimeRange> b)
    {
        var result = new List<MediaTimeRange>();
        for (int i = 0, j = 0; i < a.Count && j < b.Count;)
        {
            TimeSpan start = a[i].Start > b[j].Start ? a[i].Start : b[j].Start;
            TimeSpan end = a[i].End < b[j].End ? a[i].End : b[j].End;
            if (start < end)
            {
                result.Add(new MediaTimeRange(start, end));
            }

            if (a[i].End < b[j].End)
            {
                i++;
            }
            else
            {
                j++;
            }
        }

        return result;
    }

    /// <summary>The spec's intersection of several sets of ranges; when ended, each last range reaches the highest end.</summary>
    public static MediaTimeRange[] Buffered(IReadOnlyList<IReadOnlyList<MediaTimeRange>> sets, bool ended)
    {
        TimeSpan highest = TimeSpan.Zero;
        foreach (IReadOnlyList<MediaTimeRange> set in sets)
        {
            if (set.Count > 0 && set[^1].End > highest)
            {
                highest = set[^1].End;
            }
        }

        if (highest == TimeSpan.Zero)
        {
            return [];
        }

        List<MediaTimeRange> result = [new(TimeSpan.Zero, highest)];
        foreach (IReadOnlyList<MediaTimeRange> set in sets)
        {
            IReadOnlyList<MediaTimeRange> ranges = set;
            if (ended && set.Count > 0)
            {
                var extended = set.ToList();
                extended[^1] = extended[^1] with { End = highest };
                ranges = extended;
            }

            result = Intersect(result, ranges);
        }

        return [.. result];
    }
}
