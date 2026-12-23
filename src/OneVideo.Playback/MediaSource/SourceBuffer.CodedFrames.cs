using System.Buffers;
using RecursiveAI.OneMedia;

namespace RecursiveAI.OneVideo.Playback;

public sealed partial class SourceBuffer
{
    private const long DefaultDuration = TimeSpan.TicksPerSecond / 30;
    private const long LongestGuess = TimeSpan.TicksPerMillisecond * 100;
    private const long KeptBehind = TimeSpan.TicksPerSecond;
    private const long Sliver = TimeSpan.TicksPerMillisecond;
    private const long Fade = 1024 * TimeSpan.TicksPerSecond / 48_000;

    // Where generated timestamps count from, so that rounding to ticks does not add up.
    private long _generatedBase;
    private long _generatedSamples;
    private long _generatedNext = -1;
    private int _generatedRate;

    // Frames whose duration the container does not give (WebM video), waiting for the next one to say where they end.
    private readonly Dictionary<TrackBuffer, CodedFrame> _held = [];
    private readonly Dictionary<TrackBuffer, long> _guess = [];

    /// <summary>Processes the frames held back for their duration, estimating it.</summary>
    internal void FlushHeld()
    {
        if (_held.Count == 0)
        {
            return;
        }

        lock (_source.Gate)
        {
            foreach ((TrackBuffer track, CodedFrame frame) in _held)
            {
                frame.End = frame.Pts + Guess(track);
                Process(track, frame);
            }

            _held.Clear();
        }

        _source.Changed();
    }

    private void DropHeld()
    {
        foreach (CodedFrame frame in _held.Values)
        {
            frame.Release();
        }

        _held.Clear();
    }

    private long Guess(TrackBuffer track) => _guess.TryGetValue(track, out long guess) ? guess : DefaultDuration;

    // Seconds in a MediaTime as ticks, rounded down, so that frames that abut in the container's units abut here.
    private static long Floor(Int128 numerator, Int128 denominator)
    {
        const long Limit = long.MaxValue / 4;
        Int128 value = numerator * TimeSpan.TicksPerSecond;
        Int128 quotient = value / denominator;
        if (value < 0 && quotient * denominator != value)
        {
            quotient--;
        }

        return quotient > Limit || quotient < -Limit ? throw new InvalidDataException("A timestamp is out of range.") : (long)quotient;
    }

    private void ReceivePacket(PacketView packet)
    {
        PacketInfo info = packet.Info;
        TrackBuffer? track = null;
        foreach (TrackBuffer candidate in Tracks)
        {
            if (candidate.TrackIndex == info.TrackIndex)
            {
                track = candidate;
            }
        }

        if (track is null)
        {
            return; // a track that is neither audio nor video
        }

        MediaTime pts = info.Pts.IsKnown ? info.Pts : info.Dts;
        if (!pts.IsKnown)
        {
            throw new InvalidDataException("A frame has no timestamp.");
        }

        MediaTrack media = track.Config.Track;
        MediaTime presented = media.PresentationTime(pts);
        MediaTime decoded = info.Dts.IsKnown ? media.PresentationTime(info.Dts) : presented;
        var frame = new CodedFrame
        {
            Pts = Floor(presented.Ticks, presented.Timescale),
            Dts = Floor(decoded.Ticks, decoded.Timescale),
            IsKey = info.IsKeyframe,
            IsDisposable = (info.Flags & PacketAttributes.Disposable) != 0,
            IsHidden = (info.Flags & PacketAttributes.Discard) != 0,
            Data = ArrayPool<byte>.Shared.Rent(packet.Data.Length),
            Length = packet.Data.Length,
            DiscardPadding = info.DiscardPadding,
            Config = track.Config,
        };
        packet.Data.CopyTo(frame.Data);
        ReadOnlySpan<byte> alpha = media.Kind == RecursiveAI.OneMedia.TrackKind.Video ? _parser.Alpha : default;
        if (!alpha.IsEmpty)
        {
            frame.Alpha = ArrayPool<byte>.Shared.Rent(alpha.Length);
            frame.AlphaLength = alpha.Length;
            alpha.CopyTo(frame.Alpha);

            // The two streams have keyframes of their own, and decoding can only start where both do.
            frame.IsKey = frame.IsKey && FileVideoFeed.IsAlphaKeyframe(media.Codec, alpha);
        }

        if (GeneratesTimestamps && info.Duration.IsKnown)
        {
            frame.Samples = (int)info.Duration.Ticks;
            frame.Rate = (int)info.Duration.Timescale;
        }
        if (info.Duration.IsKnown)
        {
            MediaTime duration = info.Duration;
            frame.End = Floor(
                ((Int128)presented.Ticks * duration.Timescale) + ((Int128)duration.Ticks * presented.Timescale),
                (Int128)presented.Timescale * duration.Timescale);
            if (frame.End < frame.Pts)
            {
                throw new InvalidDataException("A frame has a negative duration.");
            }
        }

        lock (_source.Gate)
        {
            if (_held.Remove(track, out CodedFrame? held))
            {
                long step = frame.Dts - held.Dts;
                if (step > 0 && step <= Math.Max(LongestGuess, 2 * Guess(track)))
                {
                    _guess[track] = step;
                }

                held.End = held.Pts + (step > 0 && step == Guess(track) ? step : Guess(track));
                Process(track, held);
            }

            if (info.Duration.IsKnown)
            {
                Process(track, frame);
            }
            else
            {
                _held[track] = frame;
            }
        }
    }

    // §5.5.8 coded frame processing, for one frame. The lock is held.
    private void Process(TrackBuffer track, CodedFrame frame)
    {
        long duration = frame.End - frame.Pts;
        long rawPts = frame.Pts;
        long rawDts = frame.Dts;
        long pts;
        long dts;
        while (true)
        {
            if (_mode == AppendMode.Sequence && _groupStart is { } start)
            {
                SetOffset(start - rawPts);
                _groupEnd = start;
                foreach (TrackBuffer t in Tracks)
                {
                    t.NeedRandomAccessPoint = true;
                }

                _groupStart = null;
            }

            pts = rawPts + _offset;
            dts = rawDts + _offset;
            if (track.LastDts is { } last && (dts < last || dts - last > 2 * track.LastDuration!.Value))
            {
                // A discontinuity: a new coded frame group.
                if (_mode == AppendMode.Segments)
                {
                    _groupEnd = pts;
                }
                else
                {
                    _groupStart = _groupEnd;
                }

                foreach (TrackBuffer t in Tracks)
                {
                    t.ResetGroup();
                }

                continue;
            }

            break;
        }

        long end = pts + duration;
        if (GeneratesTimestamps)
        {
            // "Generate timestamps": each frame starts where the last one ended, which is where the offset now points.
            end = GeneratedEnd(frame);
            duration = end - pts;
            SetOffset(end);
            _generatedNext = _offset;
        }

        long windowStart = Ticks(_appendWindowStart);
        bool past = !double.IsPositiveInfinity(_appendWindowEnd) && end > Ticks(_appendWindowEnd);
        if (pts < windowStart || past)
        {
            // Sound that starts before the window is cut at its start; what lies wholly before it still primes the decoder.
            if (track.Kind != TrackKind.Audio || past)
            {
                track.NeedRandomAccessPoint = true;
                frame.Release();
                return;
            }

            if (end <= windowStart + TimeSpan.TicksPerMicrosecond)
            {
                (frame.Pts, frame.Dts, frame.End, frame.Full) = (pts, dts, end, duration);
                KeepBeforeWindow(track, frame);
                return;
            }

            frame.Trim = windowStart - pts;
            pts = dts = windowStart;
            duration = end - pts;
        }

        if (track.NeedRandomAccessPoint)
        {
            if (!frame.IsKey)
            {
                frame.Release();
                return;
            }

            track.NeedRandomAccessPoint = false;
        }

        // Frames already buffered that this one overlaps. The first of a group may start inside one.
        if (track.LastDts is null)
        {
            if (track.Kind == TrackKind.Audio)
            {
                Splice(track, frame, pts, end);
            }

            int at = track.Find(pts, 0);
            if (at >= 0)
            {
                CodedFrame overlapped = track[at];

                // A video frame goes when the new one starts where it does, within a microsecond. A sound frame that starts
                // about where the new one does goes; one that only reaches into it by rounding stays.
                if (track.Kind == TrackKind.Audio ? overlapped.Pts >= pts - Sliver : pts < overlapped.Pts + TimeSpan.TicksPerMicrosecond)
                {
                    track.Remove(overlapped.Pts, overlapped.Pts + 1);
                }
            }

            AttachBeforeWindow(track, frame, pts);
        }
        else
        {
            track.DropBeforeWindow();
        }

        if (track.Kind == TrackKind.Audio)
        {
            KeepRemainder(track, track.HighestEnd ?? pts, end);
        }

        if (track.HighestEnd is not { } highest)
        {
            track.Remove(pts, end);
        }
        else if (highest <= pts)
        {
            track.Remove(highest, end);
        }

        if (frame.Full == 0)
        {
            frame.Full = end - pts + frame.Trim;
        }

        frame.Pts = pts;
        frame.Dts = dts;
        frame.End = end;
        track.Add(frame);
        track.LastDts = dts;
        track.LastDuration = duration;
        if (track.HighestEnd is not { } before || end > before)
        {
            track.HighestEnd = end;
        }

        _groupEnd = Math.Max(_groupEnd, end);
        double current = _source.Duration;
        var groupEnd = new TimeSpan(_groupEnd);
        if (groupEnd > MediaSource.ToTime(current))
        {
            _source.ChangeDuration(groupEnd.TotalSeconds);
        }
    }

    private long GeneratedEnd(CodedFrame frame)
    {
        if (_offset != _generatedNext || frame.Rate != _generatedRate)
        {
            (_generatedBase, _generatedSamples, _generatedRate) = (_offset, 0, frame.Rate);
        }

        _generatedSamples += frame.Samples;
        return _generatedBase + (long)((Int128)_generatedSamples * TimeSpan.TicksPerSecond / Math.Max(1, _generatedRate));
    }

    private static void KeepBeforeWindow(TrackBuffer track, CodedFrame frame)
    {
        List<CodedFrame> kept = track.BeforeWindow;
        kept.Add(frame);
        while (kept.Count > 0 && (frame.End - kept[0].Pts > TrackBuffer.Preroll || kept.Count > 64))
        {
            kept[0].Release();
            kept.RemoveAt(0);
        }
    }

    private static void AttachBeforeWindow(TrackBuffer track, CodedFrame frame, long pts)
    {
        List<CodedFrame> kept = track.BeforeWindow;
        if (kept.Count > 0 && frame.Lead.Length == 0 && Math.Abs(kept[^1].End - (pts - frame.Trim)) <= TrackBuffer.Seam)
        {
            frame.Lead = [.. kept];
            kept.Clear();
        }

        track.DropBeforeWindow();
    }

    // §5.5.11 audio splice: sound appended into the middle of what is buffered. The old frame that reaches the new start is cut
    // there, what followed it is kept for a short cross-fade, and the new frames' decoder is primed with what led up to it.
    private static void Splice(TrackBuffer track, CodedFrame frame, long pts, long end)
    {
        int at = track.Find(pts - Sliver, 0);
        if (at < 0 || track[at].Pts >= pts - Sliver)
        {
            return;
        }

        CodedFrame before = track[at];
        bool overlaps = before.End > pts + Sliver || (at + 1 < track.Count && track[at + 1].Pts < end - Sliver);
        if (!overlaps)
        {
            return;
        }

        if (before.Config == frame.Config || frame.Config.Matches(before.Config.Track))
        {
            frame.Lead = track.LeadThrough(at);
        }

        track.DropReplaced();
        foreach (CodedFrame old in track.LeadThrough(at))
        {
            track.KeepReplaced(old);
        }

        track.CutShort(at, pts, track.CopiesAfter(at, pts + Fade));
    }

    // Sound that replaces only the front of an old frame leaves the rest of it. What is replaced is remembered, to prime the
    // decoder that takes up the old sound again.
    private static void KeepRemainder(TrackBuffer track, long from, long end)
    {
        for (int at = track.LowerBound(from); at < track.Count && track[at].Pts < end; at++)
        {
            CodedFrame old = track[at];
            if (old.Pts < from)
            {
                continue;
            }

            if (old.End - end < Sliver)
            {
                track.KeepReplaced(old.Copy());
                continue;
            }

            CodedFrame rest = old.Copy();
            rest.Trim = old.Trim + (end - old.Pts);
            rest.Pts = rest.Dts = end;
            rest.Cut = old.Cut;
            rest.Tail = [.. old.Tail.Select(static f => f.Copy())];
            rest.Lead = track.Replaced.Count > 0 ? [.. track.Replaced.Select(static f => f.Copy())] : [.. old.Lead.Select(static f => f.Copy())];
            track.Remove(old.Pts, old.Pts + 1);
            track.Insert(rest);
            return;
        }
    }

    private void SetOffset(long offset)
    {
        _offset = offset;
        _timestampOffset = (double)offset / TimeSpan.TicksPerSecond;
    }

    // §5.5.9 coded frame removal. The lock is held.
    private void RemoveCodedFrames(long start, long end)
    {
        long position = _source.Position().Ticks;
        foreach (TrackBuffer track in Tracks)
        {
            long removeEnd = track.RandomAccessPointFrom(end) ?? Ticks(_source.Duration);
            bool current = track.Find(position, 0) is int at and >= 0 && track[at].Pts >= start && track[at].Pts < removeEnd;
            if (track.Remove(start, removeEnd) is { } lastRemoved)
            {
                if (_mode == AppendMode.Segments)
                {
                    _groupEnd = lastRemoved;
                }
                else
                {
                    _groupStart = _groupEnd;
                }

                foreach (TrackBuffer t in Tracks)
                {
                    t.ResetGroup();
                }
            }

            if ((current || (position >= start && position < removeEnd)) && _source.ActiveSourceBuffers.Items.Contains(this))
            {
                _source.Resync = true;
            }
        }

        if (_bufferFull && Bytes < Quota)
        {
            _bufferFull = false;
        }
    }

    // §5.5.10 coded frame eviction: what has been played goes first, then what is furthest ahead.
    private void Evict(int incoming)
    {
        long excess = Bytes + incoming - Quota;
        if (excess <= 0)
        {
            _bufferFull = false;
            return;
        }

        long position = _source.Position().Ticks;
        lock (_source.Gate)
        {
            TrackBuffer? primary = Tracks.Find(static t => t.Kind == TrackKind.Video) ?? Tracks.Find(static t => t.Count > 0);
            if (primary is not null)
            {
                while (Bytes + incoming > Quota && primary.Count > 0)
                {
                    // Cut at a random access point a second or more on, short of what is being played.
                    long first = primary[0].Pts;
                    long? cut = primary.RandomAccessPointFrom(first + TimeSpan.TicksPerSecond);
                    if (cut is null || cut > position - KeptBehind)
                    {
                        cut = primary.RandomAccessPointFrom(first + 1);
                    }

                    if (cut is not { } to || to > position - KeptBehind)
                    {
                        break;
                    }

                    RemoveCodedFrames(0, to);
                }

                while (Bytes + incoming > Quota && primary.Count > 0)
                {
                    long last = primary.Highest.Pts;
                    long from = long.MaxValue;
                    for (int i = primary.Count - 1; i >= 0; i--)
                    {
                        if (primary[i].IsKey)
                        {
                            from = primary[i].Pts;
                            if (from <= last - TimeSpan.TicksPerSecond)
                            {
                                break;
                            }
                        }
                    }

                    if (from <= position + (5 * TimeSpan.TicksPerSecond) || from == long.MaxValue)
                    {
                        break;
                    }

                    RemoveCodedFrames(from, long.MaxValue / 4);
                }
            }
        }

        _bufferFull = Bytes + incoming > Quota;
        _source.Changed();
    }
}
