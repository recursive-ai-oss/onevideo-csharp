using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using RecursiveAI.OneVideo.Av1.PostFilter;
using static RecursiveAI.OneVideo.Av1.Av1Constants;

namespace RecursiveAI.OneVideo.Av1;

internal enum Av1Stage
{
    /// <summary>The CDFs, segment map and motion field a frame takes from its references.</summary>
    Begin,

    /// <summary>One superblock row of one tile.</summary>
    Parse,

    /// <summary>What later frames' parsing takes from this one.</summary>
    End,

    /// <summary>One superblock row of one tile.</summary>
    Reconstruct,

    /// <summary>The loop filter over one row of 64x64 blocks.</summary>
    Deblock,

    /// <summary>CDEF and super-resolution over one row of 64x64 blocks.</summary>
    Enhance,

    /// <summary>Loop restoration of one stripe.</summary>
    Restore,

    /// <summary>The grain and scaling tables of one shown frame.</summary>
    PrepareGrain,

    /// <summary>Film grain over some stripes of one shown frame.</summary>
    AddGrain,
}

// The grain stages have a grain job and no frame job.
internal readonly record struct Av1Unit(Av1Stage Stage, Av1FrameJob Job, int Row, int Tile, Av1GrainJob? Grain = null);

// A frame's way from its tile groups to its picture. Parsing a frame waits until its references have been parsed, so frames
// that do not depend on each other parse side by side, as do tiles. Each tile's rows are reconstructed in order, once the
// reference rows they read are final. The loop filter runs down the frame a band behind reconstruction, and CDEF and loop
// restoration follow it row by row. Film grain follows a shown frame down, into a frame of its own.
internal sealed partial class Av1FrameDecoder
{
    // The samples of a picture in halves of its luma samples, with a margin for 4:2:0: how much memory it takes.
    private static int SizeInHalves(SequenceHeader s) => s.SubsamplingX == 0 ? 4 : s.SubsamplingY == 0 ? 3 : 2;

    private RefPicture? _primary;

    // Takes a job for the frame whose header was just read and settles everything that depends on the reference slots.
    private void StartFrame(TimeSpan timestamp, TimeSpan duration)
    {
        FrameHeader h = Header;
        SequenceHeader s = Sequence;
        AbandonJob();
        VideoFrameFormat format = Format(h, s);

        if (_threads.Count > 1)
        {
            // Frames in flight hold up to four buffers each, so large pictures get fewer of them.
            long bytes = (long)format.Width * format.Height * (s.BitDepth > 8 ? 3 : 2) * SizeInHalves(s) / 2;
            _depth = (int)Math.Clamp(_options.MaxFrameMemory / ((s.FilmGrainParamsPresent ? 11 : 10) * bytes), 1, Math.Min(MaxDepth, 2 + (_threads.Count / 2)));

            // Frames that show nothing leave jobs behind without filling the output.
            _threads.WaitUntil(this, static decoder => decoder._jobs.Count < 2 * decoder._depth);
        }

        Av1FrameJob job;
        lock (_threads.Sync)
        {
            job = _freeJobs.Count > 0 ? _freeJobs.Pop() : new Av1FrameJob();
        }

        _job = job;
        _nextTile = 0;
        job.Header.CopyFrom(h);
        job.Sequence = s;
        job.Prepare();
        if (_primary is null)
        {
            FrameCdfs.CopyTo(job.FrameCdfs, 0);
        }

        lock (_threads.Sync)
        {
            RefPicture picture = _freePictures.Count > 0 ? _freePictures.Pop() : new RefPicture();
            picture.Holders = 1;
            picture.Job = job;
            picture.Parsed = picture.Checked = false;
            picture.FinalRows = 0;
            picture.Error = null;
            job.Picture = picture;

            job.Primary = Hold(_primary);
            job.PreviousSegments = job.Primary is { } primary && h.SegmentationEnabled && primary.MiCols == h.MiCols && primary.MiRows == h.MiRows
                ? primary
                : null;
            for (int i = 0; i < RefsPerFrame; i++)
            {
                job.References[i] = h.FrameIsIntra ? null : Hold(Slots[h.RefFrameIdx[i]]);
            }
        }

        // The motion vectors kept for later frames are those to references before this one (section 7.19).
        job.KeptReferences = 0;
        if (!h.FrameIsIntra)
        {
            for (int r = LastFrame; r < 8; r++)
            {
                if (RelativeDistance(RefOrderHint[h.RefFrameIdx[r - LastFrame]], h.OrderHint) < 0)
                {
                    job.KeptReferences |= 1 << r;
                }
            }
        }

        DescribePicture(job);
        job.FindMotionSources();

        // A frame that is over by the time to skip to may never be needed.
        _deferFrame = _operatingPointIdc == 0 && !OutputAllLayers && IsOver(timestamp, duration);
        if (!_deferFrame)
        {
            AttachFrames(job);
        }
    }

    private static VideoFrameFormat Format(FrameHeader h, SequenceHeader s) => new(
        (h.FrameWidth + 127) & ~127,
        (h.FrameHeight + 127) & ~127,
        s.MonoChrome ? ChromaSubsampling.Monochrome
            : s.SubsamplingX == 0 ? ChromaSubsampling.Yuv444
            : s.SubsamplingY == 0 ? ChromaSubsampling.Yuv422
            : ChromaSubsampling.Yuv420,
        s.BitDepth);

    private static RefPicture? Hold(RefPicture? picture)
    {
        if (picture is not null)
        {
            picture.Holders++;
        }

        return picture;
    }

    // Under the lock.
    private void Unhold(RefPicture? picture)
    {
        if (picture is null)
        {
            return;
        }

        if (--picture.Holders == 0)
        {
            picture.Frame?.Dispose();
            picture.Frame = null;
            _freePictures.Push(picture);
        }
        else
        {
            DropIfUnused(picture);
        }
    }

    // A frame put off whose picture only its own job still holds: nothing can come to need it. Under the lock.
    private void DropIfUnused(RefPicture picture)
    {
        if (picture.Holders == 1 && picture.Deferred is { } job)
        {
            picture.Deferred = null;
            picture.Job = null;
            _deferred.Remove(picture);
            Release(job);
        }
    }

    // Puts the decoding of a picture that was put off under way, after that of the pictures it is decoded from.
    private void Activate(RefPicture? picture)
    {
        if (picture?.Deferred is not { } job)
        {
            return;
        }

        // The frames put off are few, which bounds the depth of this.
        foreach (RefPicture? reference in job.References)
        {
            Activate(reference);
        }

        Activate(job.Primary);
        if (_threads.Count > 1)
        {
            _threads.WaitUntil(this, static decoder => decoder._jobs.Count < 2 * decoder._depth);
        }

        AttachFrames(job);
        picture.Deferred = null;
        _deferred.Remove(picture);

        // Its error comes from TryReceive, in the order the frames are put under way.
        Av1Output report = NewOutput(picture);
        _outputs.Enqueue(report);
        lock (_threads.Sync)
        {
            _jobs.Add(job);
        }

        DecodedFrames++;
        _threads.Run();
    }

    // The buffers a job decodes into, and the picture that others see.
    private void AttachFrames(Av1FrameJob job)
    {
        FrameHeader h = job.Header;
        SequenceHeader s = job.Sequence;
        RentFrames(job, Format(h, s));
        VideoFrame frame = job.Restored ?? job.UpscaledCdef!;
        frame.SetVisible(new VideoRect(0, 0, h.UpscaledWidth, h.FrameHeight));
        frame.Color = s.ColorDescription.Matrix == MatrixCoefficients.Unspecified && s.ColorDescription.Primaries == ColorPrimaries.Unspecified
            && _configuration.Color != VideoColorDescription.Unspecified
            ? _configuration.Color
            : s.ColorDescription;
        frame.PixelAspectRatio = _configuration.PixelAspectRatio;
        job.Picture.Frame = frame.AddRef();
    }

    // Rented here so that running out of frame memory is the calling thread's error.
    private void RentFrames(Av1FrameJob job, in VideoFrameFormat format)
    {
        FrameHeader h = job.Header;
        job.Current = _pool.Rent(format, clear: false);
        job.Cdef = job.UseCdef ? _pool.Rent(format, clear: false) : job.Current.AddRef();
        if (h.UseSuperres)
        {
            VideoFrameFormat upscaled = format with { Width = (h.UpscaledWidth + 127) & ~127 };
            job.UpscaledCdef = _pool.Rent(upscaled, clear: false);
            if (h.UsesLr)
            {
                job.UpscaledCurrent = _pool.Rent(upscaled, clear: false);
            }
        }
        else
        {
            job.UpscaledCdef = job.Cdef.AddRef();
            job.UpscaledCurrent = job.Current.AddRef();
        }

        if (h.UsesLr)
        {
            job.Restored = _pool.Rent(job.UpscaledCdef.Format, clear: false);
        }
    }

    private static void DescribePicture(Av1FrameJob job)
    {
        FrameHeader h = job.Header;
        SequenceHeader s = job.Sequence;
        RefPicture picture = job.Picture;
        picture.Size(h.MiCols, h.MiRows);
        picture.FrameType = h.FrameType;
        picture.ShowableFrame = h.ShowableFrame;
        picture.CurrentFrameId = h.CurrentFrameId;
        picture.UpscaledWidth = h.UpscaledWidth;
        picture.FrameWidth = h.FrameWidth;
        picture.FrameHeight = h.FrameHeight;
        picture.RenderWidth = h.RenderWidth;
        picture.RenderHeight = h.RenderHeight;
        picture.BitDepth = s.BitDepth;
        picture.MonoChrome = s.MonoChrome;
        picture.SubsamplingX = s.SubsamplingX;
        picture.SubsamplingY = s.SubsamplingY;
        picture.OrderHint = h.OrderHint;
        h.OrderHints.CopyTo(picture.SavedOrderHints, 0);
        h.GmParams.CopyTo(picture.GmParams, 0);
        h.LoopFilterRefDeltas.CopyTo(picture.LoopFilterRefDeltas, 0);
        h.LoopFilterModeDeltas.CopyTo(picture.LoopFilterModeDeltas, 0);
        h.FeatureEnabled.CopyTo(picture.FeatureEnabled, 0);
        h.FeatureData.CopyTo(picture.FeatureData, 0);
        picture.FilmGrain = h.FilmGrain;
    }

    // Every tile is there: the reference frame update process (section 7.20), and the frame joins the ones being decoded.
    private void Submit(TimeSpan timestamp, TimeSpan duration)
    {
        Av1FrameJob job = _job!;
        _job = null;
        FrameHeader h = job.Header;
        RefPicture picture = job.Picture;
        bool afresh = h.FrameType == KeyFrame;
        if (afresh)
        {
            _keyPacket = _packet;
        }

        bool defer = _deferFrame;
        if (h.ShowFrame)
        {
            SettleHeld(timestamp, duration);
        }

        if (!defer)
        {
            foreach (RefPicture? reference in job.References)
            {
                Activate(reference);
            }

            Activate(job.Primary);
        }

        lock (_threads.Sync)
        {
            for (int i = 0; i < NumRefFrames; i++)
            {
                if (((h.RefreshFrameFlags >> i) & 1) != 0)
                {
                    SetSlot(i, picture);
                    RefValid[i] = true;
                    RefOrderHint[i] = h.OrderHint;
                }
            }
        }

        if (defer)
        {
            picture.Deferred = job;
            _deferred.Add(picture);
            if (h.ShowFrame)
            {
                Av1Output over = NewShown(picture, timestamp, duration, h.FilmGrain);
                Show(over);
            }

            lock (_threads.Sync)
            {
                DropIfUnused(picture);
            }

            // Where each frame needs the one before, putting them off only delays them and holds their storage.
            long bytes = (long)h.FrameWidth * h.FrameHeight * (job.Sequence.BitDepth > 8 ? 3 : 2) * SizeInHalves(job.Sequence) / 2;
            while (_deferred.Count > Math.Clamp(_options.MaxFrameMemory / (4 * bytes), 0, MaxDeferred))
            {
                Activate(_deferred[0]);
            }

            return;
        }

        if (_threads.Count > 1)
        {
            Av1Output report = NewOutput(picture);
            _outputs.Enqueue(report);
        }

        // Taken before the job can finish and let go of the picture.
        Av1Output? shown = null;
        if (h.ShowFrame)
        {
            shown = NewShown(picture, timestamp, duration, h.FilmGrain);
        }

        lock (_threads.Sync)
        {
            _jobs.Add(job);
        }

        DecodedFrames++;
        _threads.Run();

        // On the calling thread the frame is decoded by now, so its error belongs to this call.
        if (_threads.Count == 1 && picture.Error is { } error)
        {
            if (shown is not null)
            {
                Release(shown);
            }

            ExceptionDispatchInfo.Throw(error);
        }

        if (shown is not null)
        {
            Show(shown);
        }
    }

    private void SetSlot(int index, RefPicture? picture)
    {
        lock (_threads.Sync)
        {
            RefPicture? old = Slots[index];
            if (old != picture)
            {
                Slots[index] = Hold(picture);
                Unhold(old);
            }
        }
    }

    private void ShowExisting(TimeSpan timestamp, TimeSpan duration)
    {
        FrameHeader h = Header;
        RefPicture shown = Slots[h.FrameToShowMapIdx]!;
        SettleHeld(timestamp, duration);
        Av1Output output = NewShown(shown, timestamp, duration, h.FilmGrain);
        if (h.FrameType == KeyFrame)
        {
            // Reference frame loading followed by the update of every slot (sections 7.21 and 7.20).
            for (int i = 0; i < NumRefFrames; i++)
            {
                SetSlot(i, shown);
                RefValid[i] = true;
                RefOrderHint[i] = shown.OrderHint;
            }
        }

        Show(output);
    }

    private Av1Output NewOutput(RefPicture picture)
    {
        Av1Output output = _freeOutputs.Count > 0 ? _freeOutputs.Pop() : new Av1Output();
        output.Packet = _packet;
        output.Serial = ++_serial;
        output.KeyPacket = _keyPacket;
        lock (_threads.Sync)
        {
            output.Picture = Hold(picture)!;
        }

        return output;
    }

    private Av1Output NewShown(RefPicture picture, TimeSpan timestamp, TimeSpan duration, in FilmGrainParams grain)
    {
        Av1Output output = NewOutput(picture);
        // A frame put off has no picture yet; it gets one if it is wanted after all.
        output.Frame = picture.Frame?.ShareBuffer();
        output.Timestamp = timestamp;
        output.Duration = duration;
        output.Grain = grain;
        output.Matrix = Sequence.MatrixCoefficients;
        return output;
    }

    // With scalable streams only the last shown frame of the temporal unit is output.
    private void Show(Av1Output output)
    {
        if (_operatingPointIdc != 0 && !OutputAllLayers)
        {
            if (_pending is not null)
            {
                Release(_pending);
            }

            _pending = output;
        }
        else
        {
            Enqueue(output);
        }
    }

    private void Enqueue(Av1Output output)
    {
        if (IsOver(output.Timestamp, output.Duration))
        {
            Hold(output);
        }
        else
        {
            // A frame held back that this one covers is not wanted.
            if (_held is { } held)
            {
                _held = null;
                Supersede(held);
            }

            Queue(output);
        }
    }

    private void Queue(Av1Output output)
    {
        if (output.Frame is null)
        {
            Activate(output.Picture);
            output.Frame = output.Picture.Frame!.ShareBuffer();
        }

        if (output.Grain.ApplyGrain)
        {
            try
            {
                StartGrain(output);
                GrainedFrames++;
            }
            catch
            {
                Release(output);
                throw;
            }
        }

        _queued++;
        _outputs.Enqueue(output);

        if (output.GrainJob is not null)
        {
            _threads.Run();
        }
    }

    private bool IsOver(TimeSpan timestamp, TimeSpan duration) =>
        _skipTo is { } time && timestamp <= time && (duration <= TimeSpan.Zero || timestamp + duration <= time);

    // Keeps the latest frame that is over by the time to skip to, and lets go of the other.
    private void Hold(Av1Output output)
    {
        if (_held is { } held)
        {
            if (output.Timestamp < held.Timestamp)
            {
                Release(output);
                return;
            }

            Supersede(held);
        }

        _held = output;
    }

    // A frame held back that a later one replaces. The later one, or a frame before it, may still turn out to be damaged, and
    // then this one is wanted after all: it waits behind their entries, and is let go when it is reached.
    private void Supersede(Av1Output held)
    {
        while (_outputs.TryPeek(out Av1Output? head) && head.Superseded)
        {
            Release(_outputs.Dequeue());
        }

        if (_outputs.Count == 0)
        {
            Release(held);
            return;
        }

        held.Superseded = true;
        _outputs.Enqueue(held);
    }

    // Before a shown frame: the one held back is wanted if this one is past the time. One that this frame covers stays until
    // this one is queued, so that damage to this one leaves it.
    private void SettleHeld(TimeSpan timestamp, TimeSpan duration)
    {
        if (_held is not { } held || IsOver(timestamp, duration))
        {
            return;
        }

        if (timestamp > _skipTo || timestamp < held.Timestamp)
        {
            GiveOutHeld();
        }
    }

    // Decodes the held frame if that was put off, and queues it. Its error comes from TryReceive.
    private void GiveOutHeld()
    {
        if (_held is not { } held)
        {
            return;
        }

        _held = null;
        Queue(held);
    }

    private void Release(Av1Output output)
    {
        ReleaseGrain(output);
        output.Frame?.Dispose();
        output.Frame = null;
        lock (_threads.Sync)
        {
            Unhold(output.Picture);
        }

        output.Picture = null!;
        output.Superseded = false;
        _freeOutputs.Push(output);
    }

    public bool TryReceive([NotNullWhen(true)] out VideoFrame? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = null;
        while (_outputs.TryPeek(out Av1Output? head))
        {
            if (head.Superseded)
            {
                // Everything it waited behind was sound.
                Release(_outputs.Dequeue());
                continue;
            }

            bool ready;
            lock (_threads.Sync)
            {
                ready = IsReady(head);
            }

            if (!ready)
            {
                if (!_draining && _queued < _depth)
                {
                    return false;
                }

                _threads.WaitUntil(head, static output => IsReady(output));
            }

            _outputs.Dequeue();
            Exception? error = head.Picture.Error;
            long packet = head.Packet;
            long serial = head.Serial;
            if (head.Frame is null)
            {
                Release(head);
                if (error is not null && error != RefPicture.ReferenceFailed)
                {
                    SkipDamaged(packet, serial);
                    ExceptionDispatchInfo.Throw(error);
                }

                continue;
            }

            _queued--;
            if (error is not null)
            {
                Release(head);
                continue;
            }

            try
            {
                frame = Present(head);
            }
            finally
            {
                Release(head);
            }

            return true;
        }

        return false;
    }

    // What one thread does on an error, when later frames are already on their way: the frame held back from before the damage
    // is given out, the rest of the damaged packet is dropped as though never read, nothing more is shown until a key frame,
    // and without one among them the decoder waits for the next.
    private void SkipDamaged(long damagedPacket, long damaged)
    {
        Av1Output? wanted = null; // the latest frame from before the damage that was replaced or is still held back
        bool queuedBefore = false;
        int kept = 0;
        for (int left = _outputs.Count; left > 0; left--)
        {
            Av1Output next = _outputs.Dequeue();
            if (next.Serial < damaged)
            {
                if (next.Superseded)
                {
                    wanted = Later(wanted, next);
                    continue;
                }

                queuedBefore = true;
            }
            else if (next.KeyPacket <= damagedPacket)
            {
                Drop(next);
                continue;
            }

            _outputs.Enqueue(next);
            kept++;
        }

        if (_held is { } held && (held.Serial < damaged || held.KeyPacket <= damagedPacket))
        {
            _held = null;
            if (held.Serial < damaged)
            {
                wanted = Later(wanted, held);
            }
            else
            {
                Release(held);
            }
        }

        // A key frame put off or held back has no entry in the queue, so it is not looked for there.
        if (_keyPacket <= damagedPacket)
        {
            AbandonFrame();
            ResetReferences();
        }

        if (wanted is null)
        {
            return;
        }

        // A later one from before the damage is on its way already, or this one is damaged itself.
        if (queuedBefore || wanted.Picture.Error is not null)
        {
            Release(wanted);
            return;
        }

        wanted.Superseded = false;
        Queue(wanted);

        // It goes before what was kept.
        for (; kept > 0; kept--)
        {
            _outputs.Enqueue(_outputs.Dequeue());
        }
    }

    private Av1Output Later(Av1Output? one, Av1Output other)
    {
        if (one is null)
        {
            return other;
        }

        (Av1Output earlier, Av1Output later) = one.Serial < other.Serial ? (one, other) : (other, one);
        Release(earlier);
        return later;
    }

    // Lets go of an entry taken off the queue before its turn.
    private void Drop(Av1Output output)
    {
        if (!output.Superseded && output.Frame is not null)
        {
            _queued--;
        }

        Release(output);
    }

    // Whether a frame already read from this packet turns out to be damaged, waiting for it to be decoded. Its error still
    // comes from TryReceive, which then drops what followed it.
    private bool FailedInThisPacket()
    {
        foreach (Av1Output output in _outputs)
        {
            if (output.Frame is null && !output.Superseded && output.Packet == _packet)
            {
                _threads.WaitUntil(this, static decoder => decoder._jobs.Count == 0);
                if (output.Picture.Error is { } error && error != RefPicture.ReferenceFailed)
                {
                    return true;
                }
            }
        }

        return false;
    }

    // With threads, the frames before may still be on their way when a key frame comes that is not shown. It does not replace
    // every reference, so whether they were sound has to be known first: one thread would have dropped all the references.
    private void ResetIfDamaged()
    {
        _threads.WaitUntil(this, static decoder => decoder._jobs.Count == 0);
        bool failed = false;
        long damagedPacket = 0;
        foreach (Av1Output output in _outputs)
        {
            if (output.Frame is null && !output.Superseded && output.Picture.Error is { } error && error != RefPicture.ReferenceFailed)
            {
                failed = true;
                damagedPacket = output.Packet;
            }
        }

        if (!failed || _keyPacket > damagedPacket)
        {
            return;
        }

        if (_pending is not null)
        {
            Release(_pending);
            _pending = null;
        }

        ResetReferences();
    }

    // A frame whose tile groups never all came.
    private void AbandonJob()
    {
        if (_job is not { } job)
        {
            return;
        }

        _job = null;
        lock (_threads.Sync)
        {
            if (job.Picture is { } picture)
            {
                picture.Job = null;
            }

            Release(job);
        }
    }

    // Gives up the job's frames, pictures and storage and keeps it for another. Under the lock.
    private void Release(Av1FrameJob job)
    {
        job.Current?.Dispose();
        job.Cdef?.Dispose();
        job.UpscaledCurrent?.Dispose();
        job.UpscaledCdef?.Dispose();
        job.Restored?.Dispose();
        job.Current = job.Cdef = job.UpscaledCurrent = job.UpscaledCdef = job.Restored = null;
        for (int i = 0; i < job.References.Length; i++)
        {
            Unhold(job.References[i]);
            job.References[i] = null;
        }

        Unhold(job.Primary);
        Unhold(job.Picture);
        job.Primary = job.PreviousSegments = null;
        job.Picture = null!;
        foreach (Av1Segment segment in job.Segments)
        {
            segment.Clear(_chunks);
        }

        for (int i = 0; i < job.Parsers.Length; i++)
        {
            if (job.Parsers[i] is { } parser)
            {
                _freeParsers.Push(parser);
                job.Parsers[i] = null;
            }
        }

        _freeJobs.Push(job);
    }

    bool IDecodeWork<Av1Unit>.TryTake(out Av1Unit unit)
    {
        // Parsing is what the other stages wait for, so threads see to it first. A single thread instead takes each row as far
        // as it can, while it is in the cache.
        bool single = _threads.Count == 1;
        if (!single)
        {
            foreach (Av1FrameJob job in _jobs)
            {
                if (TryTakeParse(job, out unit))
                {
                    return true;
                }
            }
        }

        // Grain next: it is the last stage of the frames that have been waiting longest.
        if (TryTakeGrain(out unit))
        {
            return true;
        }

        foreach (Av1FrameJob job in _jobs)
        {
            if (job.Begun && (TryTakeFilter(job, out unit) || TryTakeReconstruct(job, out unit)))
            {
                return true;
            }

            if (single && TryTakeParse(job, out unit))
            {
                return true;
            }
        }

        unit = default;
        return false;
    }

    private static bool Take(Av1FrameJob job, Av1Stage stage, int row, int tile, out Av1Unit unit)
    {
        job.Running++;
        unit = new Av1Unit(stage, job, row, tile);
        return true;
    }

    private bool TryTakeParse(Av1FrameJob job, out Av1Unit unit)
    {
        unit = default;
        if (job.Picture.Parsed)
        {
            return false;
        }

        if (!job.Begun)
        {
            if (job.BeginTaken || (job.Primary is { Parsed: false }))
            {
                return false;
            }

            // Of the other references, parsing reads only what their frame headers gave.
            for (int sources = job.MotionSources, i = 0; sources != 0; sources >>= 1, i++)
            {
                if ((sources & 1) != 0 && !job.References[i]!.Parsed)
                {
                    return false;
                }
            }

            job.BeginTaken = true;
            return Take(job, Av1Stage.Begin, 0, 0, out unit);
        }

        // The tile furthest up, so that rows complete across the picture.
        int tile = -1;
        int first = 0;
        bool finished = true;
        for (int i = 0; i < job.Tiles; i++)
        {
            int parsed = job.ParsedRows[i];
            if (parsed == job.RowCount(i))
            {
                continue;
            }

            finished = false;
            int row = job.FirstRow(i) + parsed;
            if (!job.ParseBusy[i] && (tile < 0 || row < first))
            {
                tile = i;
                first = row;
            }
        }

        if (tile >= 0)
        {
            job.ParseBusy[tile] = true;
            job.Parsers[tile] ??= _freeParsers.Count > 0 ? _freeParsers.Pop() : new TileDecoder();
            return Take(job, Av1Stage.Parse, job.ParsedRows[tile], tile, out unit);
        }

        if (finished && !job.EndTaken)
        {
            job.EndTaken = true;
            return Take(job, Av1Stage.End, 0, 0, out unit);
        }

        return false;
    }

    private static bool TryTakeReconstruct(Av1FrameJob job, out Av1Unit unit)
    {
        int tile = -1;
        int first = 0;
        for (int i = 0; i < job.Tiles; i++)
        {
            int done = job.ReconstructedRows[i];
            if (job.ReconstructBusy[i] || done >= job.ParsedRows[i])
            {
                continue;
            }

            int row = job.FirstRow(i) + done;
            if ((tile < 0 || row < first) && ReferencesReady(job, row, i % job.Columns))
            {
                tile = i;
                first = row;
            }
        }

        if (tile < 0)
        {
            unit = default;
            return false;
        }

        job.ReconstructBusy[tile] = true;
        return Take(job, Av1Stage.Reconstruct, first, tile, out unit);
    }

    private static bool ReferencesReady(Av1FrameJob job, int row, int column)
    {
        int at = ((row * job.Columns) + column) * RefsPerFrame;
        for (int i = 0; i < RefsPerFrame; i++)
        {
            if (job.References[i] is { } reference && reference.FinalRows < job.ReferenceRows[at + i])
            {
                return false;
            }
        }

        return true;
    }

    // Each filter follows the one before it far enough down that nothing it reads changes again: intra prediction of a band
    // reads the unfiltered samples above it, and each horizontal edge of the loop filter changes rows on both sides.
    private static bool TryTakeFilter(Av1FrameJob job, out Av1Unit unit)
    {
        unit = default;
        int bands = job.Bands;
        int filtered = job.UseDeblock ? job.DeblockedBands : job.ReconstructedBands;
        if (job.UseRestoration && job.RestoreNext < job.Stripes)
        {
            int stripe = job.RestoreNext;
            bool ready = job.UseEnhance
                ? job.EnhancedBands >= Math.Min(stripe + 1, bands)
                : filtered >= Math.Min(stripe + 2, bands);
            if (ready)
            {
                job.RestoreNext++;
                return Take(job, Av1Stage.Restore, stripe, 0, out unit);
            }
        }

        if (job.UseEnhance && job.EnhanceNext < bands && filtered >= Math.Min(job.EnhanceNext + 2, bands))
        {
            return Take(job, Av1Stage.Enhance, job.EnhanceNext++, 0, out unit);
        }

        if (job.UseDeblock && !job.DeblockBusy && job.DeblockedBands < bands
            && job.ReconstructedBands >= Math.Min(job.DeblockedBands + 2, bands))
        {
            job.DeblockBusy = true;
            return Take(job, Av1Stage.Deblock, job.DeblockedBands, 0, out unit);
        }

        return false;
    }

    void IDecodeWork<Av1Unit>.Run(in Av1Unit unit, int worker)
    {
        if (unit.Grain is not null)
        {
            RunGrain(unit, worker);
            return;
        }

        Av1FrameJob job = unit.Job;
        try
        {
            if (unit.Stage == Av1Stage.Begin)
            {
                job.Begin();
            }
            else if (job.Fault is null)
            {
                Decode(job, unit, worker);
            }
        }
#pragma warning disable CA1031 // A worker must not die with its unit unfinished: the error goes to the caller with the picture.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            // Every access is bounds checked; this is how damage not caught by a specific check shows up.
            Exception fault = exception is IndexOutOfRangeException or ArgumentException
                ? new VideoDataException("Invalid AV1 data.")
                : exception;
            Interlocked.CompareExchange(ref job.Fault, fault, null);
        }
    }

    private void Decode(Av1FrameJob job, in Av1Unit unit, int worker)
    {
        switch (unit.Stage)
        {
            case Av1Stage.Parse:
                Parse(job, unit.Row, unit.Tile);
                break;
            case Av1Stage.End:
                job.End();
                break;
            case Av1Stage.Reconstruct:
                (_reconstructors[worker] ??= new TileDecoder()).ReconstructRow(job, unit.Tile, unit.Row);
                break;
            case Av1Stage.Deblock:
                Deblock(job, unit.Row);
                break;
            case Av1Stage.Enhance:
                Enhance(job, unit.Row);
                break;
            default:
                Restore(job, unit.Row);
                break;
        }
    }

    private void Parse(Av1FrameJob job, int row, int tile)
    {
        TileDecoder parser = job.Parsers[tile]!;
        if (row == 0)
        {
            parser.StartTile(job, tile);
        }

        job.BeginRow(tile, row);
        parser.ParseRow(tile, _chunks);
        job.EndRow(tile, row);
        if (row == job.RowCount(tile) - 1 && !job.Header.DisableFrameEndUpdateCdf && tile == job.Header.ContextUpdateTileId)
        {
            parser.Cdfs.CopyTo(job.SavedCdfs, 0);
        }
    }

    void IDecodeWork<Av1Unit>.Complete(in Av1Unit unit)
    {
        if (unit.Grain is not null)
        {
            CompleteGrain(unit);
            return;
        }

        Av1FrameJob job = unit.Job;
        int tile = unit.Tile;
        switch (unit.Stage)
        {
            case Av1Stage.Begin:
                job.Begun = true;
                break;
            case Av1Stage.Parse:
                job.ParseBusy[tile] = false;
                if (++job.ParsedRows[tile] == job.RowCount(tile))
                {
                    _freeParsers.Push(job.Parsers[tile]!);
                    job.Parsers[tile] = null;
                }

                break;
            case Av1Stage.End:
                job.Picture.Error = job.Fault;
                job.Picture.Parsed = true;
                job.Running--;
                CheckReferences();
                return;
            case Av1Stage.Reconstruct:
                job.ReconstructBusy[tile] = false;
                job.ReconstructedRows[tile]++;
                int perRow = job.SuperblockSize4 / 16;
                for (int band = unit.Row * perRow; band < Math.Min((unit.Row + 1) * perRow, job.Bands); band++)
                {
                    job.ReconstructedTiles[band]++;
                }

                while (job.ReconstructedBands < job.Bands && job.ReconstructedTiles[job.ReconstructedBands] == job.Columns)
                {
                    job.ReconstructedBands++;
                }

                break;
            case Av1Stage.Deblock:
                job.DeblockBusy = false;
                job.DeblockedBands++;
                break;
            case Av1Stage.Enhance:
                job.Enhanced[unit.Row] = true;
                while (job.EnhancedBands < job.Bands && job.Enhanced[job.EnhancedBands])
                {
                    job.EnhancedBands++;
                }

                break;
            default:
                job.RestoredStripe[unit.Row] = true;
                while (job.RestoredStripes < job.Stripes && job.RestoredStripe[job.RestoredStripes])
                {
                    job.RestoredStripes++;
                }

                break;
        }

        job.Running--;
        if (!TryFinish(job))
        {
            Publish(job);
        }
    }

    // Parsing does not wait for every reference, so a frame may be parsed before it is known that one of them failed. Each
    // frame's error is settled here, after those of the frames it predicts from, which come before it in the list. Under the lock.
    private void CheckReferences()
    {
        for (int i = 0; i < _jobs.Count; i++)
        {
            Av1FrameJob job = _jobs[i];
            RefPicture picture = job.Picture;
            if (!picture.Parsed || picture.Checked)
            {
                continue;
            }

            bool known = job.Primary?.Checked ?? true;
            bool failed = job.Primary?.Error is not null;
            foreach (RefPicture? reference in job.References)
            {
                known &= reference?.Checked ?? true;
                failed |= reference?.Error is not null;
            }

            if (!known)
            {
                continue;
            }

            if (failed)
            {
                job.Fault = picture.Error = RefPicture.ReferenceFailed;
            }

            picture.Checked = true;
            if (TryFinish(job))
            {
                i--;
            }
        }
    }

    // Lets go of a job whose last stage is done and whose error is settled. Under the lock.
    private bool TryFinish(Av1FrameJob job)
    {
        RefPicture picture = job.Picture;
        if (job.Running == 0 && picture.Checked && job.ReconstructedBands == job.Bands
            && (!job.UseDeblock || job.DeblockedBands == job.Bands)
            && (!job.UseEnhance || job.EnhancedBands == job.Bands)
            && (!job.UseRestoration || job.RestoredStripes == job.Stripes))
        {
            picture.Error = job.Fault;
            picture.FinalRows = int.MaxValue;
            picture.Job = null;
            _jobs.Remove(job);
            Release(job);
            return true;
        }

        return false;
    }

    private static void Publish(Av1FrameJob job)
    {
        RefPicture picture = job.Picture;

        // The luma rows from the top that the last stage has finished with.
        picture.FinalRows = Math.Max(
            picture.FinalRows,
            job.UseRestoration ? (job.RestoredStripes * 64) - 8
            : job.UseEnhance ? job.EnhancedBands * 64
            : job.UseDeblock ? (job.DeblockedBands * 64) - 8
            : job.ReconstructedBands * 64);
    }

    public void Drain()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        GiveOutHeld();
        _draining = true;
    }

    private void AbandonFrame()
    {
        AbandonJob();
        if (_held is not null)
        {
            Release(_held);
            _held = null;
        }

        DropPending();
        _seenFrameHeader = false;
    }

    private void DropPending()
    {
        if (_pending is not null)
        {
            Release(_pending);
            _pending = null;
        }
    }

    private void ResetReferences()
    {
        for (int i = 0; i < NumRefFrames; i++)
        {
            SetSlot(i, null);
        }

        Array.Clear(RefValid);
        Array.Clear(RefOrderHint);
        _needKeyframe = true;
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // No unit is running while the frames are taken apart.
        _threads.Pause();
        AbandonFrame();
        lock (_threads.Sync)
        {
            foreach (Av1FrameJob job in _jobs)
            {
                job.Picture.Job = null;
                Release(job);
            }

            _jobs.Clear();
        }

        while (_outputs.TryDequeue(out Av1Output? output))
        {
            Release(output);
        }

        _queued = 0;
        ResetReferences();
        _draining = false;
        _skipTo = null;
        _threads.Resume();
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            Flush();
            _threads.Dispose();
            _pool.Dispose();
            _disposed = true;
        }
    }
}
