namespace RecursiveAI.OneVideo.Playback;

/// <summary>
/// What each frame handed to the device was, as runs: media playing at a rate, silence held by the player, or silence because
/// the ring ran dry. The device thread writes and the player's thread reads, without locks.
/// </summary>
internal sealed class AudioTimeline
{
    private enum Kind
    {
        Play,
        Hold,
        Starved,
    }

    private readonly record struct Run(Kind Kind, long Start, double Media, double TicksPerFrame, int Epoch);

    private readonly Run[] _runs = new Run[256];
    private long _head;
    private long _tail;

    // Writer's memory of the last run.
    private Run _last;
    private bool _any;
    private double _nextMedia;
    private int _playedEpoch = -1;

    public void Play(long frame, double media, double ticksPerFrame, int frames, int epoch)
    {
        bool continues = _any && _last.Kind == Kind.Play && _last.Epoch == epoch && _last.TicksPerFrame == ticksPerFrame
            && Math.Abs(_nextMedia - media) < 100;
        if (!continues)
        {
            Add(new Run(Kind.Play, frame, media, ticksPerFrame, epoch));
        }

        _nextMedia = media + (frames * ticksPerFrame);
        _playedEpoch = epoch;
    }

    public void Hold(long frame, int epoch)
    {
        if (!_any || _last.Kind != Kind.Hold || _last.Epoch != epoch)
        {
            Add(new Run(Kind.Hold, frame, 0, 0, epoch));
        }
    }

    public void Starve(long frame, int epoch)
    {
        if (_playedEpoch != epoch)
        {
            Hold(frame, epoch);
        }
        else if (!_any || _last.Kind != Kind.Starved || _last.Epoch != epoch)
        {
            Add(new Run(Kind.Starved, frame, _nextMedia, 0, epoch));
        }
    }

    /// <summary>The media time reached once <paramref name="heard"/> frames have left the speaker, if it moved in this epoch.</summary>
    public TimeSpan? MediaAt(long heard, int epoch)
    {
        long tail = Volatile.Read(ref _tail);
        long head = _head;
        while (head + 1 < tail && _runs[(head + 1) % _runs.Length].Start <= heard)
        {
            head++;
        }

        Volatile.Write(ref _head, head);
        if (head == tail)
        {
            return null;
        }

        Run run = _runs[head % _runs.Length];
        if (run.Start > heard || run.Epoch != epoch || run.Kind == Kind.Hold)
        {
            return null;
        }

        return new TimeSpan((long)Math.Round(run.Media + ((heard - run.Start) * run.TicksPerFrame)));
    }

    private void Add(in Run run)
    {
        if (_tail - Volatile.Read(ref _head) >= _runs.Length)
        {
            return; // the reader is far behind; try again at the next block
        }

        _runs[_tail % _runs.Length] = run;
        Volatile.Write(ref _tail, _tail + 1);
        _last = run;
        _any = true;
    }
}
