namespace RecursiveAI.OneVideo.H264;

/// <summary>One slice of a picture, kept until its macroblocks are decoded.</summary>
internal sealed class SliceRecord
{
    public SliceHeader Header = new();
    public byte[] Data = [];
    public int Length;
    public int BitPosition;
    public readonly RefEntry[] List0 = new RefEntry[32];
    public readonly RefEntry[] List1 = new RefEntry[32];

    /// <summary>-1 for a slice of a frame, 0 or 1 for one of the top or bottom field.</summary>
    public int Parity;

    public Sps Sps = null!;
    public Pps Pps = null!;
    public ScalingMatrices Scaling = null!;
    public int ChromaQpOffsetCr;

    // The order counts of the current frame or field, which marking may change while the slice waits to be decoded.
    public int Poc;
    public int TopPoc;
    public int BottomPoc;
}

/// <summary>
/// The decoding of one picture, from its slices to published rows. The calling thread fills it; then <see cref="Advance"/>
/// is called, by one thread at a time, until it is finished. A call never waits: where the picture needs rows of an earlier
/// one that are not there yet, it says so in <see cref="WaitOn"/> and returns.
/// </summary>
internal sealed unsafe class PictureJob
{
    private enum Stage
    {
        Slices,
        Complete,
        Resolve,
    }

    private readonly List<SliceRecord> _records = new(4);
    private readonly HashSet<DecodedPicture> _used = new(32);
    private Stage _stage;
    private int _slice;
    private bool _sliceBegun;
    private bool _secondField;
    private int _count;

    public readonly PictureState State = new();
    public readonly SliceDecoder Slices = new();

    /// <summary>The pictures this job holds a reference to, its own not among them.</summary>
    public readonly HashSet<DecodedPicture> Retained = new(32);

    public DecodedPicture Picture = null!;

    /// <summary>What macroblocks no slice delivered are copied from; null for black.</summary>
    public DecodedPicture? ConcealSource;

    /// <summary>Whether later pictures may predict from this one, which then publishes its rows.</summary>
    public bool IsReference;

    /// <summary>Claimed by a thread.</summary>
    public bool Taken;

    /// <summary>Nothing is left to do. Set by the thread that did the last of it.</summary>
    public bool Finished;

    /// <summary><see cref="Finished"/> as seen under the threads' lock.</summary>
    public bool Done;

    /// <summary>The first error met while decoding, for the caller.</summary>
    public Exception? Error;

    public DecodedPicture? WaitOn;
    public int WaitFor;

    public bool CanRun => !Taken && !Done && (WaitOn is null || WaitOn.Progress >= WaitFor);

    public void Start(DecodedPicture picture)
    {
        // A flush may have dropped the last picture between a macroblock's two halves.
        if (!Finished)
        {
            Slices.ClearResidual();
        }

        Picture = picture;
        ConcealSource = null;
        Error = null;
        WaitOn = null;
        Taken = Finished = Done = _sliceBegun = _secondField = IsReference = false;
        _stage = Stage.Slices;
        _slice = 0;
        _count = 0;
        _used.Clear();
    }

    /// <summary>The record for the next slice.</summary>
    public SliceRecord AddSlice()
    {
        if (_count == _records.Count)
        {
            _records.Add(new SliceRecord());
        }

        return _records[_count++];
    }

    /// <summary>Decodes until a macroblock row or a slice ends, a reference is not ready, or the picture is done.</summary>
    public void Advance()
    {
        WaitOn = null;
        if (_stage == Stage.Slices && _slice < _count)
        {
            SliceRecord record = _records[_slice];
            if (!_sliceBegun)
            {
                if (record.Parity != State.Parity && !StartField(record))
                {
                    return;
                }

                // Field and MBAFF pictures, and those of the same sequence, wait for whole references.
                if (Picture.Interlaced && !(Complete(record.List0, record.Header.NumRefIdxL0) && Complete(record.List1, record.Header.NumRefIdxL1)))
                {
                    return;
                }
            }

            DecodeSlice(record);
            if (!Picture.Interlaced)
            {
                Publish();
            }

            return;
        }

        if (_stage == Stage.Slices)
        {
            _stage = Stage.Complete;
        }

        if (_stage == Stage.Complete)
        {
            if (!EndField())
            {
                return;
            }

            if (State.Parity >= 0 && !_secondField)
            {
                RepeatField(State.Parity);
            }

            if (IsReference)
            {
                Picture.PadRows(Picture.Height);
            }

            _stage = Stage.Resolve;
        }

        // Damage travels with prediction, so it is known only once every picture predicted from is complete.
        foreach (DecodedPicture reference in _used)
        {
            if (reference == Picture)
            {
                continue;
            }

            if (reference.Progress != int.MaxValue)
            {
                Wait(reference, int.MaxValue);
                return;
            }

            Picture.Corrupt |= reference.Corrupt;
        }

        Finish();
    }

    private bool Complete(RefEntry[] list, int count)
    {
        for (int i = 0; i < count; i++)
        {
            DecodedPicture picture = list[i].Picture!;
            if (picture != Picture && picture.Progress != int.MaxValue)
            {
                Wait(picture, int.MaxValue);
                return false;
            }
        }

        return true;
    }

    /// <summary>Conceals what no slice delivered and deblocks what is left of the frame or field.</summary>
    private bool EndField()
    {
        if (ConcealSource is { } source && source.Progress != int.MaxValue && HasMissingMacroblocks())
        {
            Wait(source, int.MaxValue);
            return false;
        }

        Conceal();
        Deblocker.FilterRows(State, Picture, State.Rows, Slices.ChromaQpOffsetCb, Slices.ChromaQpOffsetCr);
        return true;
    }

    // The first field is finished and becomes something the second may predict from.
    private bool StartField(SliceRecord record)
    {
        if (!EndField())
        {
            return false;
        }

        _secondField = true;
        Picture.PadFieldSides(State.Parity);
        State.Reset(State.WidthInMbs, State.HeightInMbs, record.Parity, mbaff: false);
        Slices.StartPicture(State, Picture, record.Sps, record.Pps, record.Scaling, record.ChromaQpOffsetCr);
        return true;
    }

    // A field without its other one is shown with each line twice.
    private void RepeatField(int parity)
    {
        Picture.Corrupt = true;
        for (int plane = 0; plane < (Picture.U == null ? 1 : 3); plane++)
        {
            int width = (plane == 0 ? Picture.Width : Picture.Width / 2) << Picture.Shift;
            int height = plane == 0 ? Picture.Height : Picture.Height / 2;
            int stride = plane == 0 ? Picture.StrideY : Picture.StrideC;
            byte* samples = plane == 0 ? Picture.Y : plane == 1 ? Picture.U : Picture.V;
            for (int y = 0; y < height; y += 2)
            {
                new ReadOnlySpan<byte>(samples + ((y + parity) * stride), width).CopyTo(new Span<byte>(samples + ((y + 1 - parity) * stride), width));
            }
        }

        int across = State.WidthInMbs;
        for (int y = 0; y < State.HeightInMbs; y += 2)
        {
            for (int x = 0; x < across; x++)
            {
                Picture.ClearMotion(((y + 1 - parity) * across) + x);
            }
        }
    }

    /// <summary>Ends a job that failed in a way no stream should cause.</summary>
    public void Fail(Exception error)
    {
        Error = error;
        Picture.Corrupt = true;
        WaitOn = null;
        Slices.ClearResidual();
        Finish();
    }

    private void Finish()
    {
        Finished = true;
        Picture.Progress = int.MaxValue;
    }

    private void Wait(DecodedPicture picture, int lines)
    {
        WaitOn = picture;
        WaitFor = lines;
    }

    private void DecodeSlice(SliceRecord record)
    {
        SliceStatus status;
        try
        {
            if (!_sliceBegun)
            {
                _sliceBegun = true;
                Slices.SetReferences(record);
                RbspReader bits = new(record.Data, record.Length);
                bits.Skip(record.BitPosition);
                Slices.BeginSlice(record.Header, bits);
            }

            status = Slices.Continue();
        }
        catch (VideoException error)
        {
            // What the macroblock in hand left behind is not to be trusted; concealment covers it.
            Error ??= error;
            Picture.Corrupt = true;
            int address = Slices.CurrentAddress;
            if (address < State.Info.Length && State.Info[address].Slice == State.Slices.Count - 1)
            {
                State.Info[address].Slice = -1;

                // A later slice must not deblock its row as though nothing were missing there.
                State.Decoded = Math.Min(State.Decoded, address);
            }

            Slices.ClearResidual();
            status = SliceStatus.Finished;
        }

        if (status == SliceStatus.Blocked)
        {
            Wait(Slices.WaitOn!, Slices.WaitFor);
        }
        else if (status == SliceStatus.Finished)
        {
            Slices.CollectUsed(_used);
            _sliceBegun = false;
            _slice++;
        }
    }

    // Deblocking a row changes up to three lines above it, so the last four filtered lines wait for the next row.
    private void Publish()
    {
        int lines = (State.DeblockedRows * 16) - 4;
        if (IsReference && lines > Picture.Progress)
        {
            Picture.PadRows(lines);
            Picture.Progress = lines;
        }
    }

    private bool HasMissingMacroblocks()
    {
        // All of them: an error past the last macroblock takes back one that was counted as decoded.
        for (int address = 0; address < State.Info.Length; address++)
        {
            if (State.Holds(address) && State.Info[address].Slice < 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Fills the macroblocks no slice delivered from the latest reference, or with black.</summary>
    private void Conceal()
    {
        DecodedPicture current = Picture;
        DecodedPicture? source = ConcealSource;
        int slice = -1;
        for (int address = 0; address < State.Info.Length; address++)
        {
            if (!State.Holds(address))
            {
                continue;
            }

            if (State.Info[address].Slice >= 0)
            {
                // The two macroblocks of an MBAFF pair share their lines: one concealed takes the other with it.
                int partner = address + (address / State.WidthInMbs % 2 == 0 ? State.WidthInMbs : -State.WidthInMbs);
                if (!State.Mbaff || State.Info[partner].Slice >= 0)
                {
                    continue;
                }
            }

            if (slice < 0)
            {
                slice = State.Slices.Count;
                State.Slices.Add(new SliceParameters(1, 0, 0));
                current.Corrupt = true;
            }

            if (State.Mbaff && address / State.WidthInMbs % 2 == 0)
            {
                int below = address + State.WidthInMbs;
                if ((State.Info[below].Flags & MbFlags.Field) != 0 || State.Info[below].Slice < 0)
                {
                    State.Info[below].Slice = -1;
                }
            }

            State.Info[address] = new MacroblockInfo { Slice = slice, Flags = MbFlags.Intra16x16 };
            State.NonZero.AsSpan(address * PictureState.BlocksPerMb, PictureState.BlocksPerMb).Clear();
            current.ClearMotion(address);

            int x = address % State.WidthInMbs;
            int y = address / State.WidthInMbs;
            for (int plane = 0; plane < (Picture.U == null ? 1 : 3); plane++)
            {
                int size = plane == 0 ? 16 : 8;
                int step = State.Parity < 0 ? 1 : 2;
                int stride = plane == 0 ? current.StrideY : current.StrideC;
                int width = size << current.Shift;
                int offset = (State.Parity < 0 ? y * size * stride : (((y >> 1) * size * 2) + State.Parity) * stride) + (x * width);
                byte* to = (plane == 0 ? current.Y : plane == 1 ? current.U : current.V) + offset;
                byte* from = source is null ? null : (plane == 0 ? source.Y : plane == 1 ? source.U : source.V) + offset;
                stride *= step;
                for (int row = 0; row < size; row++, to += stride)
                {
                    Span<byte> line = new(to, width);
                    if (from is not null)
                    {
                        new ReadOnlySpan<byte>(from + (row * stride), width).CopyTo(line);
                    }
                    else if (plane == 0 || current.Shift == 0)
                    {
                        line.Fill(plane == 0 ? (byte)0 : (byte)128);
                    }
                    else
                    {
                        new Span<ushort>(to, size).Fill((ushort)(1 << (current.BitDepth - 1)));
                    }
                }
            }
        }
    }
}
