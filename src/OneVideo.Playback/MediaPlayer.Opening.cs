using RecursiveAI.OneMedia;

namespace RecursiveAI.OneVideo.Playback;

// Opening a file. A stream is opened on a thread of its own, since its reads can take any time at all.
public sealed partial class MediaPlayer
{
    // How long Open(Stream) waits for a stream that is answering, so one that has its data is open when Open returns.
    private static readonly TimeSpan OpenWait = TimeSpan.FromMilliseconds(200);

    private StreamSource? _stream;
    private Opening? _opening;

    private static Loaded OpenFile(IMediaSource source, bool withAudio)
    {
        FileVideoFeed? video = null;
        MediaFile? file = null;
        try
        {
            var options = new MediaOpenOptions { LeaveOpen = true };
            file = MediaFile.Open(source, options: options);
            MediaTrack? videoTrack = file.Video;
            MediaTrack? audioTrack = withAudio ? file.Audio : null;
            TimeSpan? duration = PresentedDuration(file);
            if (videoTrack is not null)
            {
                video = new FileVideoFeed(file, videoTrack);
                file = null;
            }

            // Audio reads through its own demuxer.
            IAudioFeed? audio = null;
            if (audioTrack is not null)
            {
                EditMap? edits = EditMap.Create(audioTrack) is { IsCut: true } cut ? cut : null;
                audio = new FileAudioFeed(() => MediaFile.Open(source, options: options), audioTrack.Index, source, media: edits is not null);
                audio = edits is null ? audio : new EditedAudioFeed(audio, edits);
            }

            return new Loaded(video, audio, duration);
        }
        catch
        {
            video?.Dispose();
            throw;
        }
        finally
        {
            file?.Dispose();
        }
    }

    // An iTunes gapless tag says how much of the sound is heard, and leaves the movie header stating all of it: without an
    // edit list to say otherwise, such a file is as long as its longest track.
    private static TimeSpan? PresentedDuration(MediaFile file)
    {
        if (file.Audio is { Edit: { Edits: null or { Count: 0 } } edit, Duration.IsKnown: true } audio && file.Format == MediaFormatId.IsoBmff
            && (edit.Priming is { IsKnown: true, Ticks: > 0 } || edit.EndPadding is { IsKnown: true, Ticks: > 0 }))
        {
            TimeSpan sound = audio.Duration.ToTimeSpan();
            TimeSpan picture = file.Video is { Duration.IsKnown: true } video ? video.Duration.ToTimeSpan() : default;
            TimeSpan longest = picture > sound ? picture : sound;
            if (longest > TimeSpan.Zero)
            {
                return longest;
            }
        }

        return file.Duration;
    }

    private void Load(Func<IMediaSource> open)
    {
        Close();
        StartLoad();
        try
        {
            _source = open();
            _stream = _source as StreamSource;
            if (_stream is null || _options.DecodeOnCallerThread)
            {
                Loaded loaded = OpenFile(_source, _options.Audio);
                Attach(loaded);
                return;
            }
        }
        catch (Exception e)
        {
            Fail(e, loading: true);
            return;
        }

        _opening = new Opening(_stream, _options.Audio);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (!_opening.Wait(5))
        {
            if (_stream.Blocked || System.Diagnostics.Stopwatch.GetElapsedTime(started) >= OpenWait)
            {
                return;
            }
        }

        FinishOpening();
    }

    private void Attach(Loaded loaded)
    {
        RotationDegrees = loaded.Video?.RotationDegrees ?? 0;
        Attach(loaded.Video, loaded.Audio, loaded.Duration);
    }

    // Takes what the opening thread made, once it has.
    private void FinishOpening()
    {
        if (_opening is not { IsDone: true } opening)
        {
            WatchOpening();
            return;
        }

        _opening = null;
        _waitingSince = -1;
        _stalledRaised = false;
        if (opening.Failure is { } failure)
        {
            _startAt = null;
            Fail(failure, loading: true);
            return;
        }

        try
        {
            Attach(opening.Result!);
        }
        catch (Exception e)
        {
            Fail(e, loading: true);
            return;
        }

        if (_startAt is { } start)
        {
            _startAt = null;
            Seek(start);
        }
    }

    // HTML: stalled, when no data has come for about three seconds while loading.
    private void WatchOpening()
    {
        if (_opening is null || _stream is not { Blocked: true })
        {
            _waitingSince = -1;
            return;
        }

        long now = _options.Clock.GetTimestamp();
        if (_waitingSince < 0)
        {
            _waitingSince = now;
        }
        else if (!_stalledRaised && _options.Clock.GetElapsedTime(_waitingSince, now) >= StalledAfter)
        {
            _stalledRaised = true;
            Raise(MediaPlayerEvent.Stalled);
        }
    }

    private sealed record Loaded(FileVideoFeed? Video, IAudioFeed? Audio, TimeSpan? Duration)
    {
        public void Dispose()
        {
            Video?.Dispose();
            Audio?.Dispose();
        }
    }

    // One source being opened. Whoever is last, the thread or an abandoning player, disposes what was made.
    private sealed class Opening
    {
        private readonly StreamSource _source;
        private readonly Lock _lock = new();
        private readonly Thread _thread;
        private bool _done;
        private bool _abandoned;

        public Opening(StreamSource source, bool withAudio)
        {
            _source = source;
            _thread = new Thread(() => Run(withAudio)) { IsBackground = true, Name = "OneVideo open" };
            _thread.Start();
        }

        public bool IsDone => Volatile.Read(ref _done);

        public Loaded? Result { get; private set; }

        public Exception? Failure { get; private set; }

        public bool Wait(int milliseconds) => _thread.Join(milliseconds);

        public void Abandon()
        {
            lock (_lock)
            {
                _abandoned = true;
                if (_done)
                {
                    Result?.Dispose();
                }

                // Disposing also ends the reads a thread still opening would make.
                _source.Dispose();
            }
        }

        private void Run(bool withAudio)
        {
            Loaded? result = null;
            Exception? failure = null;
            try
            {
                result = OpenFile(_source, withAudio);
            }
            catch (Exception e)
            {
                failure = e;
            }

            lock (_lock)
            {
                if (_abandoned)
                {
                    result?.Dispose();
                    return;
                }

                (Result, Failure) = (result, failure);
                Volatile.Write(ref _done, true);
            }
        }
    }
}
