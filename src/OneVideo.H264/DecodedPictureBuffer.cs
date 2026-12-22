namespace RecursiveAI.OneVideo.H264;

/// <summary>An entry of a reference picture list: a frame or one of its fields, with what marking may change later.</summary>
internal struct RefEntry
{
    public DecodedPicture? Picture;

    /// <summary>0 for the frame, 1 for the top field, 2 for the bottom field.</summary>
    public int Field;

    public bool LongTerm;
    public int Poc;
    public int TopPoc;
    public int BottomPoc;

    /// <summary>Names the reference picture itself, however it is listed.</summary>
    public readonly int Id => (Picture!.Id * 4) + Field;

    public readonly bool Same(in RefEntry other) => Picture == other.Picture && Field == other.Field;
}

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
    private readonly RefEntry[] _fields0 = new RefEntry[66];
    private readonly RefEntry[] _fields1 = new RefEntry[66];

    // A first field that waits for the second: it stays in the buffer whatever its marking, and is not output yet.
    private DecodedPicture? _first;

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
            if (picture != _first && picture.IsReference && picture.Frame is not null && picture.Width == width && picture.Height == height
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
        _first = null;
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
            picture.Poc = picture.TopPoc = picture.BottomPoc = 0;
            picture.NeededForOutput = false;
            UpdateFrameNumWrap(next, max);
            SlideWindow(sps, picture);
            picture.ShortFields = picture.Fields = 3;
            MakeRoom();
            _pictures.Add(picture);
        }

        return true;
    }

    /// <summary>
    /// PicOrderCnt of the frame or field about to be decoded (clause 8.2.1); the picture takes the order counts of its fields.
    /// </summary>
    public int ComputePoc(SliceHeader header, Sps sps, DecodedPicture picture)
    {
        int poc = Compute(header, sps);
        if (!header.FieldPic || !header.BottomField)
        {
            picture.TopPoc = _topPoc;
        }

        if (!header.FieldPic || header.BottomField)
        {
            picture.BottomPoc = _bottomPoc;
        }

        return poc;
    }

    private int Compute(SliceHeader header, Sps sps)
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
            return header.FieldPic ? _topPoc : Math.Min(_topPoc, _bottomPoc);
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
        if (!header.FieldPic)
        {
            return Math.Min(_topPoc, _bottomPoc);
        }

        if (header.BottomField)
        {
            _bottomPoc = unchecked((int)(expected + sps.OffsetForTopToBottom + header.DeltaPoc0));
            return _bottomPoc;
        }

        return _topPoc;
    }

    /// <summary>
    /// Builds RefPicList0 and, for B slices, RefPicList1 (clause 8.2.4), of 32 entries each. Entries without a picture have
    /// none.
    /// </summary>
    public void BuildReferenceLists(SliceHeader header, Sps sps, DecodedPicture current, int currentPoc, RefEntry[] list0, RefEntry[] list1)
    {
        UpdateFrameNumWrap(header.FrameNum, 1 << sps.Log2MaxFrameNum);
        Array.Clear(list0);
        Array.Clear(list1);
        if (header.Type == SliceType.I)
        {
            return;
        }

        bool field = header.FieldPic;
        int parity = header.BottomField ? 1 : 0;
        int lists = header.Type == SliceType.P ? 1 : 2;
        int length = 0;
        for (int list = 0; list < lists; list++)
        {
            int count;
            if (header.Type == SliceType.P)
            {
                // Short-term frames by falling FrameNumWrap.
                count = field
                    ? Collect(0, static (p, _) => p.ShortFields != 0, static (a, b) => b.FrameNumWrap - a.FrameNumWrap, 0)
                    : Collect(0, static (p, _) => p.ShortTerm, static (a, b) => b.FrameNumWrap - a.FrameNumWrap, 0);
            }
            else
            {
                count = 0;
                for (int half = 0; half < 2; half++)
                {
                    // List 0 takes the frames before this one, nearest first, then those after; list 1 the reverse.
                    bool before = (list == 0) == (half == 0);
                    count = (field, before) switch
                    {
                        (false, true) => Collect(count, static (p, poc) => p.ShortTerm && p.Poc <= poc, static (a, b) => b.Poc.CompareTo(a.Poc), currentPoc),
                        (false, false) => Collect(count, static (p, poc) => p.ShortTerm && p.Poc > poc, static (a, b) => a.Poc.CompareTo(b.Poc), currentPoc),
                        (true, true) => Collect(count, static (p, poc) => p.ShortFields != 0 && p.FieldsPoc(p.ShortFields) <= poc, static (a, b) => b.FieldsPoc(b.ShortFields).CompareTo(a.FieldsPoc(a.ShortFields)), currentPoc),
                        _ => Collect(count, static (p, poc) => p.ShortFields != 0 && p.FieldsPoc(p.ShortFields) > poc, static (a, b) => a.FieldsPoc(a.ShortFields).CompareTo(b.FieldsPoc(b.ShortFields)), currentPoc),
                    };
                }
            }

            int shorts = count;
            count = field
                ? Collect(count, static (p, _) => p.LongFields != 0, static (a, b) => a.LongTermFrameIdx - b.LongTermFrameIdx, 0)
                : Collect(count, static (p, _) => p.LongTerm, static (a, b) => a.LongTermFrameIdx - b.LongTermFrameIdx, 0);

            RefEntry[] ordered = list == 0 ? _fields0 : _fields1;
            int entries = 0;
            if (field)
            {
                entries = Alternate(ordered, entries, 0, shorts, parity, longTerm: false);
                entries = Alternate(ordered, entries, shorts, count, parity, longTerm: true);
            }
            else
            {
                for (; entries < count; entries++)
                {
                    ordered[entries] = Entry(_ordered[entries], 0);
                }
            }

            RefEntry[] target = list == 0 ? list0 : list1;
            ordered.AsSpan(0, Math.Min(entries, target.Length)).CopyTo(target);
            if (list == 0)
            {
                length = entries;
            }
            else if (entries > 1 && entries == length)
            {
                // Two identical lists: exchange the first two entries of list 1.
                bool same = true;
                for (int i = 0; i < entries && same; i++)
                {
                    same = _fields0[i].Same(_fields1[i]);
                }

                if (same)
                {
                    (list1[0], list1[1]) = (list1[1], list1[0]);
                }
            }
        }

        Array.Clear(list0, header.NumRefIdxL0, list0.Length - header.NumRefIdxL0);
        Array.Clear(list1, header.NumRefIdxL1, list1.Length - header.NumRefIdxL1);
        Modify(header, sps, 0, list0, header.NumRefIdxL0);
        if (lists == 2)
        {
            Modify(header, sps, 1, list1, header.NumRefIdxL1);
        }
    }

    private static RefEntry Entry(DecodedPicture picture, int field) => new()
    {
        Picture = picture,
        Field = field,
        LongTerm = field == 0 ? picture.LongTerm : (picture.LongFields & field) != 0,
        Poc = field == 0 ? picture.Poc : picture.FieldsPoc(field),
        TopPoc = picture.TopPoc,
        BottomPoc = picture.BottomPoc,
    };

    /// <summary>The fields of an ordered run of frames, the parities taking turns from that of the current field (clause 8.2.4.2.5).</summary>
    private int Alternate(RefEntry[] to, int count, int start, int end, int parity, bool longTerm)
    {
        Span<int> next = [start, start];
        int turn = parity;
        while (true)
        {
            for (int side = 0; side < 2; side++)
            {
                while (next[side] < end && ((longTerm ? _ordered[next[side]].LongFields : _ordered[next[side]].ShortFields) & (1 << side)) == 0)
                {
                    next[side]++;
                }
            }

            if (next[turn] >= end)
            {
                turn ^= 1;
                if (next[turn] >= end)
                {
                    return count;
                }
            }

            if (count >= to.Length)
            {
                return count;
            }

            to[count++] = Entry(_ordered[next[turn]++], 1 << turn);
            turn ^= 1;
        }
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
    private void Modify(SliceHeader header, Sps sps, int list, RefEntry[] entries, int active)
    {
        int max = (1 << sps.Log2MaxFrameNum) * (header.FieldPic ? 2 : 1);
        int current = header.FieldPic ? (2 * header.FrameNum) + 1 : header.FrameNum;
        int predicted = current;
        Span<RefEntry> moved = entries;
        for (int index = 0; index < header.ModificationCount[list]; index++)
        {
            RefModification modification = header.Modifications[list][index];
            RefEntry entry;
            if (modification.Idc == 2)
            {
                entry = FindLongTerm(header, (int)Math.Min(modification.Value, int.MaxValue));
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
                entry = FindShortTerm(header, noWrap > current ? noWrap - max : noWrap);
            }

            // Insert at index, shifting the rest up and dropping the later copy. A picture that is not held, as after joining
            // a stream part way or losing frames, leaves an entry without one, which conceals what is predicted from it.
            // A list of 32 can push its last entry off the end here, which the truncation would have done.
            RefEntry after = default;
            for (int i = active; i > index; i--)
            {
                if (i < moved.Length)
                {
                    moved[i] = moved[i - 1];
                }
                else
                {
                    after = moved[i - 1];
                }
            }

            moved[index] = entry;
            int to = index + 1;
            for (int from = index + 1; from <= active; from++)
            {
                RefEntry candidate = from < moved.Length ? moved[from] : after;
                if ((entry.Picture is null || !candidate.Same(entry)) && to < moved.Length)
                {
                    moved[to++] = candidate;
                }
            }

            if (active < moved.Length)
            {
                moved[active] = default;
            }
        }
    }

    // PicNum of a frame is FrameNumWrap; of a field twice that, plus one for the current parity (clause 8.2.4.1).
    private RefEntry FindShortTerm(SliceHeader header, int picNum)
    {
        foreach (DecodedPicture picture in _pictures)
        {
            if (!header.FieldPic)
            {
                if (picture.ShortTerm && picture.FrameNumWrap == picNum)
                {
                    return Entry(picture, 0);
                }

                continue;
            }

            int field = ((picNum & 1) != 0) == header.BottomField ? 2 : 1;
            if ((picture.ShortFields & field) != 0 && picture.FrameNumWrap == picNum >> 1)
            {
                return Entry(picture, field);
            }
        }

        return default;
    }

    private RefEntry FindLongTerm(SliceHeader header, int picNum)
    {
        foreach (DecodedPicture picture in _pictures)
        {
            if (!header.FieldPic)
            {
                if (picture.LongTerm && picture.LongTermFrameIdx == picNum)
                {
                    return Entry(picture, 0);
                }

                continue;
            }

            int field = ((picNum & 1) != 0) == header.BottomField ? 2 : 1;
            if ((picture.LongFields & field) != 0 && picture.LongTermFrameIdx == picNum >> 1)
            {
                return Entry(picture, field);
            }
        }

        return default;
    }

    private void UpdateFrameNumWrap(int current, int max)
    {
        foreach (DecodedPicture picture in _pictures)
        {
            picture.FrameNumWrap = picture.FrameNum > current ? picture.FrameNum - max : picture.FrameNum;
        }
    }

    private void SlideWindow(Sps sps, DecodedPicture current)
    {
        while (true)
        {
            int count = 0;
            DecodedPicture? oldest = null;
            DecodedPicture? any = null;
            foreach (DecodedPicture picture in _pictures)
            {
                if (picture.IsReference && picture != current)
                {
                    count++;
                    any ??= picture;
                    if (picture.ShortFields != 0 && (oldest is null || picture.FrameNumWrap < oldest.FrameNumWrap))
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
            oldest ??= any!;
            oldest.ShortFields = oldest.LongFields = 0;
        }
    }

    private void UnmarkLongTerm(int frameIndex, DecodedPicture? except)
    {
        foreach (DecodedPicture picture in _pictures)
        {
            if (picture.LongFields != 0 && picture.LongTermFrameIdx == frameIndex && picture != except)
            {
                picture.LongFields = 0;
            }
        }
    }

    public void UnmarkAll()
    {
        foreach (DecodedPicture picture in _pictures)
        {
            picture.ShortFields = picture.LongFields = 0;
        }
    }

    /// <summary>memory_management_control_operation 1 to 6 (clause 8.2.5.4).</summary>
    private void ApplyOperations(SliceHeader header, DecodedPicture current, int fields)
    {
        int currentNumber = header.FieldPic ? (2 * header.FrameNum) + 1 : header.FrameNum;
        for (int i = 0; i < header.MarkingCount; i++)
        {
            MarkingOperation operation = header.Markings[i];
            int picNum = currentNumber - (operation.DifferenceOfPicNumsMinus1 + 1);
            switch (operation.Op)
            {
                case 1:
                    if (FindShortTerm(header, picNum) is { Picture: { } unused } first)
                    {
                        unused.ShortFields &= header.FieldPic ? ~first.Field : 0;
                    }

                    break;
                case 2:
                    if (FindLongTerm(header, operation.LongTermPicNum) is { Picture: { } longTerm } second)
                    {
                        longTerm.LongFields &= header.FieldPic ? ~second.Field : 0;
                    }

                    break;
                case 3:
                    if (FindShortTerm(header, picNum) is { Picture: { } promoted } third && operation.LongTermFrameIdx <= _maxLongTermFrameIndex)
                    {
                        UnmarkLongTerm(operation.LongTermFrameIdx, promoted);
                        int moved = header.FieldPic ? third.Field : 3;
                        if (promoted.LongTermFrameIdx != operation.LongTermFrameIdx)
                        {
                            promoted.LongFields &= moved;
                        }

                        promoted.ShortFields &= ~moved;
                        promoted.LongFields |= moved;
                        promoted.LongTermFrameIdx = operation.LongTermFrameIdx;
                    }

                    break;
                case 4:
                    _maxLongTermFrameIndex = operation.MaxLongTermFrameIdxPlus1 - 1;
                    foreach (DecodedPicture picture in _pictures)
                    {
                        if (picture.LongTermFrameIdx > _maxLongTermFrameIndex)
                        {
                            picture.LongFields = 0;
                        }
                    }

                    break;
                case 5:
                    UnmarkAll();
                    _maxLongTermFrameIndex = -1;
                    break;
                default:
                    UnmarkLongTerm(operation.LongTermFrameIdx, current);
                    current.LongFields |= fields;
                    current.LongTermFrameIdx = operation.LongTermFrameIdx;
                    break;
            }
        }
    }

    /// <summary>
    /// Marks the decoded frame or field, stores it and queues whatever is now due for output (clauses 8.2.5 and C.4). A first
    /// field is held until <see cref="Store"/> is told of the second, or <see cref="Complete"/> that there is none.
    /// </summary>
    public void Store(DecodedPicture current, SliceHeader header, Sps sps)
    {
        bool reset = header.HasMmco5;
        bool reference = header.NalRefIdc != 0;
        bool second = header.FieldPic && current == _first;
        int fields = !header.FieldPic ? 3 : header.BottomField ? 2 : 1;
        UpdateFrameNumWrap(header.FrameNum, 1 << sps.Log2MaxFrameNum);
        if (header.IsIdr)
        {
            UnmarkAll();
            current.ShortFields = header.LongTermReference ? 0 : fields;
            current.LongFields = header.LongTermReference ? fields : 0;
            current.LongTermFrameIdx = 0;
            _maxLongTermFrameIndex = header.LongTermReference ? 0 : -1;
        }
        else if (reference)
        {
            if (header.AdaptiveMarking)
            {
                ApplyOperations(header, current, fields);
            }

            // The sliding window; after adaptive marking it only guards against a buffer the stream overfills. A second field
            // joins the first, which has its place already.
            bool isLong = (current.LongFields & fields) != 0;
            if ((!header.AdaptiveMarking || !isLong) && !(second && current.IsReference))
            {
                SlideWindow(sps, current);
            }

            if (!isLong)
            {
                current.ShortFields |= fields;
            }
        }

        if (reset)
        {
            // The picture now counts as frame_num 0 with its order counts rebased.
            if (header.FieldPic)
            {
                if (header.BottomField)
                {
                    current.BottomPoc = _bottomPoc = 0;
                }
                else
                {
                    current.TopPoc = _topPoc = 0;
                }
            }
            else
            {
                int low = Math.Min(_topPoc, _bottomPoc);
                _topPoc -= low;
                _bottomPoc -= low;
                current.TopPoc = _topPoc;
                current.BottomPoc = _bottomPoc;
            }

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
            _previousPocLsb = !reset ? header.PocLsb : header.FieldPic && header.BottomField ? 0 : _topPoc;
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

        if (header.FieldPic && !second)
        {
            _first = current;
            RemoveUnused();
            // A field that goes straight out once its frame is whole must not push out what is due after it.
            if (current.IsReference || AnyWaitingBefore(current.Poc))
            {
                MakeRoom();
            }

            _pictures.Add(current);
            return;
        }

        if (second)
        {
            current.Poc = current.FieldsPoc(3);
            Complete(current);
            return;
        }

        Add(current);
    }

    /// <summary>A first field's frame is as whole as it will be: it is now due for output like any other.</summary>
    public void Complete(DecodedPicture current)
    {
        _first = null;
        _pictures.Remove(current);
        Add(current);
    }

    private void Add(DecodedPicture current)
    {
        current.Frame!.FieldOrder = !current.Interlaced ? VideoFieldOrder.Progressive
            : current.TopPoc <= current.BottomPoc ? VideoFieldOrder.TopFieldFirst : VideoFieldOrder.BottomFieldFirst;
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
        int at = _pictures[0] == _first && _pictures.Count > 1 ? 1 : 0;
        DecodedPicture oldest = _pictures[at];
        _pictures.RemoveAt(at);
        Recycle(oldest);
    }

    private void RemoveUnused()
    {
        for (int i = _pictures.Count - 1; i >= 0; i--)
        {
            DecodedPicture picture = _pictures[i];
            if (!picture.IsReference && !picture.NeededForOutput && picture != _first)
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
