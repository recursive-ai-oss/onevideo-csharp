namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// The decoded picture buffer: picture order count (clause 8.2.1), reference lists (8.2.4), reference marking (8.2.5) and
/// output in presentation order (annex C.4). Everything here depends on headers only, never on decoded samples.
/// </summary>
internal sealed class DecodedPictureBuffer
{
    private readonly List<DecodedPicture> _pictures = new(32);
    private readonly Stack<DecodedPicture> _free = new(32);
    private readonly Queue<(VideoFrame Frame, DecodedPicture Picture)> _output;
    private readonly DecodedPicture[] _ordered = new DecodedPicture[64];

    private int _maxLongTermFrameIndex = -1;
    private int _previousPocMsb;
    private int _previousPocLsb;
    private int _previousFrameNumOffset;
    private int _previousFrameNum;
    private int _previousReferenceFrameNum;
    private bool _started;

    // Of the picture being decoded.
    private int _pocMsb;
    private int _frameNumOffset;
    private int _topPoc;
    private int _bottomPoc;

    public DecodedPictureBuffer(Queue<(VideoFrame Frame, DecodedPicture Picture)> output) => _output = output;

    /// <summary>Frames the buffer holds, max_dec_frame_buffering.</summary>
    public int Capacity { get; private set; } = 16;

    /// <summary>Frames that may wait for output, max_num_reorder_frames.</summary>
    public int Reorder { get; private set; } = 16;

    public void Configure(Sps sps)
    {
        int frames = sps.MaxDecFrameBuffering ?? sps.MaxDpbFrames();
        Capacity = Math.Clamp(Math.Max(frames, sps.MaxNumRefFrames), 1, 16);

        // Without bitstream_restriction(), annex E infers the whole buffer, except for the intra profiles. Output order equals
        // decoding order with pic_order_cnt_type 2, so nothing need wait then.
        bool intraOnly = (sps.Constraints & 0x10) != 0 && sps.ProfileIdc is 44 or 86 or 100 or 110 or 122 or 244;
        int reorder = sps.MaxNumReorderFrames ?? (intraOnly ? 0 : Capacity);
        Reorder = sps.PocType == 2 ? 0 : Math.Min(reorder, Capacity);
    }

    public DecodedPicture Take()
    {
        DecodedPicture picture = _free.Count > 0 ? _free.Pop() : new DecodedPicture();
        picture.Holders = 1;
        return picture;
    }

    /// <summary>Lets go of one hold on a picture; the last one recycles it.</summary>
    public void Recycle(DecodedPicture picture)
    {
        if (--picture.Holders == 0)
        {
            picture.Release();
            _free.Push(picture);
        }
    }

    /// <summary>A reference picture to conceal from, or null.</summary>
    public DecodedPicture? LatestReference(int width, int height)
    {
        DecodedPicture? best = null;
        foreach (DecodedPicture picture in _pictures)
        {
            if (picture.IsReference && picture.Frame is not null && picture.Width == width && picture.Height == height
                && (best is null || picture.Id > best.Id))
            {
                best = picture;
            }
        }

        return best;
    }

    /// <summary>Discards everything, for a seek. Frames already queued for output are the caller's to discard.</summary>
    public void Clear()
    {
        foreach (DecodedPicture picture in _pictures)
        {
            Recycle(picture);
        }

        _pictures.Clear();
        _maxLongTermFrameIndex = -1;
        _previousPocMsb = _previousPocLsb = 0;
        _previousFrameNumOffset = _previousFrameNum = _previousReferenceFrameNum = 0;
        _started = false;
    }

    /// <summary>Outputs every waiting picture, at the end of a stream or sequence.</summary>
    public void OutputAll()
    {
        while (Bump())
        {
        }
    }

    /// <summary>Handles a gap in frame_num (clause 8.2.5.2). Returns false when frames are missing that the stream does not allow for.</summary>
    public bool FillFrameNumGap(SliceHeader header, Sps sps, Func<DecodedPicture> missingFrame)
    {
        if (!_started || header.IsIdr)
        {
            // Joining a stream part way: there is nothing to compare with.
            if (!_started && !header.IsIdr)
            {
                _previousReferenceFrameNum = header.FrameNum;
                _previousFrameNum = header.FrameNum;
            }

            return true;
        }

        int max = 1 << sps.Log2MaxFrameNum;
        if (header.FrameNum == _previousReferenceFrameNum || header.FrameNum == (_previousReferenceFrameNum + 1) % max)
        {
            return true;
        }

        if (!sps.GapsAllowed)
        {
            return false;
        }

        int next = (_previousReferenceFrameNum + 1) % max;
        int missing = (header.FrameNum - next + max) % max;

        // The sliding window keeps at most 16 of them.
        if (missing > 32)
        {
            next = (header.FrameNum - 32 + max) % max;
        }

        for (; next != header.FrameNum; next = (next + 1) % max)
        {
            DecodedPicture picture = missingFrame();
            if (_previousFrameNum > next)
            {
                _previousFrameNumOffset += max;
            }

            _previousFrameNum = next;
            _previousReferenceFrameNum = next;
            picture.FrameNum = next;
            picture.Poc = 0;
            picture.NeededForOutput = false;
            UpdateFrameNumWrap(next, max);
            SlideWindow(sps);
            picture.ShortTerm = true;
            MakeRoom();
            _pictures.Add(picture);
        }

        return true;
    }

    /// <summary>PicOrderCnt of the frame about to be decoded (clause 8.2.1).</summary>
    public int ComputePoc(SliceHeader header, Sps sps)
    {
        if (sps.PocType == 0)
        {
            int max = 1 << sps.Log2MaxPocLsb;
            int previousMsb = header.IsIdr ? 0 : _previousPocMsb;
            int previousLsb = header.IsIdr ? 0 : _previousPocLsb;
            _pocMsb = header.PocLsb < previousLsb && previousLsb - header.PocLsb >= max / 2 ? unchecked(previousMsb + max)
                : header.PocLsb > previousLsb && header.PocLsb - previousLsb > max / 2 ? unchecked(previousMsb - max)
                : previousMsb;
            _topPoc = unchecked(_pocMsb + header.PocLsb);
            _bottomPoc = unchecked(_topPoc + header.DeltaPocBottom);
            return Math.Min(_topPoc, _bottomPoc);
        }

        int maxFrameNum = 1 << sps.Log2MaxFrameNum;
        _frameNumOffset = header.IsIdr ? 0
            : _previousFrameNum > header.FrameNum ? unchecked(_previousFrameNumOffset + maxFrameNum)
            : _previousFrameNumOffset;
        if (sps.PocType == 2)
        {
            int value = header.IsIdr ? 0 : unchecked((2 * (_frameNumOffset + header.FrameNum)) - (header.NalRefIdc == 0 ? 1 : 0));
            _topPoc = _bottomPoc = value;
            return value;
        }

        int[] offsets = sps.OffsetForRefFrame;
        int absolute = offsets.Length != 0 ? unchecked(_frameNumOffset + header.FrameNum) : 0;
        if (header.NalRefIdc == 0 && absolute > 0)
        {
            absolute--;
        }

        long expected = 0;
        if (absolute > 0)
        {
            long perCycle = 0;
            foreach (int offset in offsets)
            {
                perCycle += offset;
            }

            expected = unchecked((absolute - 1) / offsets.Length * perCycle);
            for (int i = 0; i <= (absolute - 1) % offsets.Length; i++)
            {
                expected += offsets[i];
            }
        }

        if (header.NalRefIdc == 0)
        {
            expected += sps.OffsetForNonRefPic;
        }

        _topPoc = unchecked((int)(expected + header.DeltaPoc0));
        _bottomPoc = unchecked((int)(_topPoc + (long)sps.OffsetForTopToBottom + header.DeltaPoc1));
        return Math.Min(_topPoc, _bottomPoc);
    }

    /// <summary>Builds RefPicList0 and, for B slices, RefPicList1 (clause 8.2.4). Entries without a picture are null.</summary>
    public void BuildReferenceLists(SliceHeader header, Sps sps, int currentPoc, DecodedPicture?[] list0, DecodedPicture?[] list1)
    {
        int maxFrameNum = 1 << sps.Log2MaxFrameNum;
        UpdateFrameNumWrap(header.FrameNum, maxFrameNum);
        Array.Clear(list0);
        Array.Clear(list1);
        if (header.Type == SliceType.I)
        {
            return;
        }

        int count = 0;
        if (header.Type == SliceType.P)
        {
            // Short-term frames by falling PicNum, then long-term by rising LongTermPicNum.
            count = Collect(count, static (p, _) => p.ShortTerm, static (a, b) => b.FrameNumWrap - a.FrameNumWrap, 0);
            count = Collect(count, static (p, _) => p.LongTerm, static (a, b) => a.LongTermFrameIdx - b.LongTermFrameIdx, 0);
            Array.Copy(_ordered, list0, Math.Min(count, header.NumRefIdxL0));
            Modify(header, sps, 0, list0, header.NumRefIdxL0);
            return;
        }

        int length = 0;
        for (int list = 0; list < 2; list++)
        {
            count = 0;
            for (int half = 0; half < 2; half++)
            {
                // List 0 takes the frames before this one, nearest first, then those after; list 1 the reverse.
                bool before = (list == 0) == (half == 0);
                count = before
                    ? Collect(count, static (p, poc) => p.ShortTerm && p.Poc <= poc, static (a, b) => b.Poc.CompareTo(a.Poc), currentPoc)
                    : Collect(count, static (p, poc) => p.ShortTerm && p.Poc > poc, static (a, b) => a.Poc.CompareTo(b.Poc), currentPoc);
            }

            count = Collect(count, static (p, _) => p.LongTerm, static (a, b) => a.LongTermFrameIdx - b.LongTermFrameIdx, 0);
            DecodedPicture?[] target = list == 0 ? list0 : list1;
            Array.Copy(_ordered, target, Math.Min(count, target.Length));
            length = count;
        }

        // Two identical lists: exchange the first two entries of list 1.
        if (length > 1 && list0.AsSpan(0, length).SequenceEqual(list1.AsSpan(0, length)))
        {
            (list1[0], list1[1]) = (list1[1], list1[0]);
        }

        Array.Clear(list0, header.NumRefIdxL0, list0.Length - header.NumRefIdxL0);
        Array.Clear(list1, header.NumRefIdxL1, list1.Length - header.NumRefIdxL1);
        Modify(header, sps, 0, list0, header.NumRefIdxL0);
        Modify(header, sps, 1, list1, header.NumRefIdxL1);
    }

    private int Collect(int count, Func<DecodedPicture, int, bool> include, Comparison<DecodedPicture> order, int poc)
    {
        int start = count;
        foreach (DecodedPicture picture in _pictures)
        {
            if (include(picture, poc) && count < _ordered.Length)
            {
                // Insertion keeps the sort stable and allocation free.
                int at = count++;
                while (at > start && order(picture, _ordered[at - 1]) < 0)
                {
                    _ordered[at] = _ordered[at - 1];
                    at--;
                }

                _ordered[at] = picture;
            }
        }

        return count;
    }

    /// <summary>ref_pic_list_modification() applied (clause 8.2.4.3).</summary>
    private void Modify(SliceHeader header, Sps sps, int list, DecodedPicture?[] entries, int active)
    {
        int max = 1 << sps.Log2MaxFrameNum;
        int predicted = header.FrameNum;
        for (int index = 0; index < header.ModificationCount[list]; index++)
        {
            RefModification modification = header.Modifications[list][index];
            DecodedPicture? picture;
            if (modification.Idc == 2)
            {
                picture = FindLongTerm((int)Math.Min(modification.Value, int.MaxValue));
            }
            else
            {
                if (modification.Value >= (uint)max)
                {
                    throw new VideoDataException("abs_diff_pic_num_minus1 is out of range.");
                }

                int difference = (int)modification.Value + 1;
                int noWrap = predicted + (modification.Idc == 0 ? -difference : difference);
                noWrap += noWrap < 0 ? max : noWrap >= max ? -max : 0;
                predicted = noWrap;
                picture = FindShortTerm(noWrap > header.FrameNum ? noWrap - max : noWrap);
            }

            // Insert at index, shifting the rest up and dropping the later copy. A picture that is not held, as after joining
            // a stream part way or losing frames, leaves an entry without one, which conceals what is predicted from it.
            for (int i = active; i > index; i--)
            {
                entries[i] = entries[i - 1];
            }

            entries[index] = picture;
            int to = index + 1;
            for (int from = index + 1; from <= active; from++)
            {
                if (picture is null || entries[from] != picture)
                {
                    entries[to++] = entries[from];
                }
            }

            entries[active] = null;
        }
    }

    private DecodedPicture? FindShortTerm(int picNum)
    {
        foreach (DecodedPicture picture in _pictures)
        {
            if (picture.ShortTerm && picture.FrameNumWrap == picNum)
            {
                return picture;
            }
        }

        return null;
    }

    private DecodedPicture? FindLongTerm(int picNum)
    {
        foreach (DecodedPicture picture in _pictures)
        {
            if (picture.LongTerm && picture.LongTermFrameIdx == picNum)
            {
                return picture;
            }
        }

        return null;
    }

    private void UpdateFrameNumWrap(int current, int max)
    {
        foreach (DecodedPicture picture in _pictures)
        {
            picture.FrameNumWrap = picture.FrameNum > current ? picture.FrameNum - max : picture.FrameNum;
        }
    }

    private void SlideWindow(Sps sps)
    {
        while (true)
        {
            int count = 0;
            DecodedPicture? oldest = null;
            foreach (DecodedPicture picture in _pictures)
            {
                if (picture.IsReference)
                {
                    count++;
                    if (picture.ShortTerm && (oldest is null || picture.FrameNumWrap < oldest.FrameNumWrap))
                    {
                        oldest = picture;
                    }
                }
            }

            if (count < Math.Max(sps.MaxNumRefFrames, 1))
            {
                return;
            }

            // With no short-term frame to drop, the stream overfills the buffer with long-term ones.
            oldest ??= _pictures.Find(static p => p.IsReference)!;
            oldest.ShortTerm = oldest.LongTerm = false;
        }
    }

    private void UnmarkLongTerm(int frameIndex, DecodedPicture? except)
    {
        foreach (DecodedPicture picture in _pictures)
        {
            if (picture.LongTerm && picture.LongTermFrameIdx == frameIndex && picture != except)
            {
                picture.LongTerm = false;
            }
        }
    }

    public void UnmarkAll()
    {
        foreach (DecodedPicture picture in _pictures)
        {
            picture.ShortTerm = picture.LongTerm = false;
        }
    }

    /// <summary>memory_management_control_operation 1 to 6 (clause 8.2.5.4).</summary>
    private void ApplyOperations(SliceHeader header, DecodedPicture current)
    {
        for (int i = 0; i < header.MarkingCount; i++)
        {
            MarkingOperation operation = header.Markings[i];
            int picNum = header.FrameNum - (operation.DifferenceOfPicNumsMinus1 + 1);
            switch (operation.Op)
            {
                case 1:
                    if (FindShortTerm(picNum) is { } unused)
                    {
                        unused.ShortTerm = false;
                    }

                    break;
                case 2:
                    if (FindLongTerm(operation.LongTermPicNum) is { } longTerm)
                    {
                        longTerm.LongTerm = false;
                    }

                    break;
                case 3:
                    if (FindShortTerm(picNum) is { } promoted && operation.LongTermFrameIdx <= _maxLongTermFrameIndex)
                    {
                        UnmarkLongTerm(operation.LongTermFrameIdx, promoted);
                        promoted.ShortTerm = false;
                        promoted.LongTerm = true;
                        promoted.LongTermFrameIdx = operation.LongTermFrameIdx;
                    }

                    break;
                case 4:
                    _maxLongTermFrameIndex = operation.MaxLongTermFrameIdxPlus1 - 1;
                    foreach (DecodedPicture picture in _pictures)
                    {
                        if (picture.LongTermFrameIdx > _maxLongTermFrameIndex)
                        {
                            picture.LongTerm = false;
                        }
                    }

                    break;
                case 5:
                    UnmarkAll();
                    _maxLongTermFrameIndex = -1;
                    break;
                default:
                    UnmarkLongTerm(operation.LongTermFrameIdx, current);
                    current.LongTerm = true;
                    current.LongTermFrameIdx = operation.LongTermFrameIdx;
                    break;
            }
        }
    }

    /// <summary>Marks the decoded picture, stores it and queues whatever is now due for output (clauses 8.2.5 and C.4).</summary>
    public void Store(DecodedPicture current, SliceHeader header, Sps sps)
    {
        bool reset = header.HasMmco5;
        bool reference = header.NalRefIdc != 0;
        UpdateFrameNumWrap(header.FrameNum, 1 << sps.Log2MaxFrameNum);
        current.ShortTerm = current.LongTerm = false;
        if (header.IsIdr)
        {
            UnmarkAll();
            current.LongTerm = header.LongTermReference;
            current.ShortTerm = !header.LongTermReference;
            current.LongTermFrameIdx = 0;
            _maxLongTermFrameIndex = header.LongTermReference ? 0 : -1;
        }
        else if (reference)
        {
            if (header.AdaptiveMarking)
            {
                ApplyOperations(header, current);
            }

            // The sliding window; after adaptive marking it only guards against a buffer the stream overfills.
            if (!header.AdaptiveMarking || !current.LongTerm)
            {
                SlideWindow(sps);
            }

            current.ShortTerm = !current.LongTerm;
        }

        if (reset)
        {
            // The picture now counts as frame_num 0 with its order counts rebased.
            int low = Math.Min(_topPoc, _bottomPoc);
            _topPoc -= low;
            _bottomPoc -= low;
            current.Poc = 0;
            current.FrameNum = 0;
        }

        _started = true;
        _previousFrameNum = reset ? 0 : header.FrameNum;
        _previousFrameNumOffset = reset ? 0 : _frameNumOffset;
        if (reference)
        {
            _previousReferenceFrameNum = reset ? 0 : header.FrameNum;
            _previousPocMsb = reset ? 0 : _pocMsb;
            _previousPocLsb = reset ? _topPoc : header.PocLsb;
        }

        if (header.IsIdr || reset)
        {
            if (header.IsIdr && header.NoOutputOfPriorPics)
            {
                foreach (DecodedPicture picture in _pictures)
                {
                    picture.NeededForOutput = false;
                }
            }
            else
            {
                OutputAll();
            }
        }

        RemoveUnused();
        current.NeededForOutput = true;
        while (_pictures.Count >= Capacity)
        {
            // A non-reference picture that is due before everything waiting goes straight out (C.4.5.3).
            if (!current.IsReference && !AnyWaitingBefore(current.Poc))
            {
                Emit(current);
                Recycle(current);
                return;
            }

            if (!Bump())
            {
                Drop();
            }
        }

        _pictures.Add(current);
        int waiting = 0;
        foreach (DecodedPicture picture in _pictures)
        {
            waiting += picture.NeededForOutput ? 1 : 0;
        }

        for (; waiting > Reorder; waiting--)
        {
            Bump();
        }
    }

    private bool AnyWaitingBefore(int poc)
    {
        foreach (DecodedPicture picture in _pictures)
        {
            if (picture.NeededForOutput && picture.Poc < poc)
            {
                return true;
            }
        }

        return false;
    }

    private void MakeRoom()
    {
        RemoveUnused();
        while (_pictures.Count >= Capacity)
        {
            if (!Bump())
            {
                Drop();
            }
        }
    }

    // A buffer full of references nothing is waiting on: the stream holds more than it declared.
    private void Drop()
    {
        DecodedPicture oldest = _pictures[0];
        _pictures.RemoveAt(0);
        Recycle(oldest);
    }

    private void RemoveUnused()
    {
        for (int i = _pictures.Count - 1; i >= 0; i--)
        {
            DecodedPicture picture = _pictures[i];
            if (!picture.IsReference && !picture.NeededForOutput)
            {
                _pictures.RemoveAt(i);
                Recycle(picture);
            }
        }
    }

    /// <summary>Outputs the waiting picture with the smallest order count and frees it if it is no longer a reference.</summary>
    private bool Bump()
    {
        int best = -1;
        for (int i = 0; i < _pictures.Count; i++)
        {
            if (_pictures[i].NeededForOutput && (best < 0 || _pictures[i].Poc < _pictures[best].Poc))
            {
                best = i;
            }
        }

        if (best < 0)
        {
            return false;
        }

        DecodedPicture picture = _pictures[best];
        Emit(picture);
        picture.NeededForOutput = false;
        if (!picture.IsReference)
        {
            _pictures.RemoveAt(best);
            Recycle(picture);
        }

        return true;
    }

    private void Emit(DecodedPicture picture)
    {
        picture.Holders++;
        _output.Enqueue((picture.Frame!.ShareBuffer(), picture));
    }
}
