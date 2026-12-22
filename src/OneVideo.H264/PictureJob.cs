namespace RecursiveAI.OneVideo.H264;

/// <summary>One slice of a picture, kept until its macroblocks are decoded.</summary>
internal sealed class SliceRecord
{
    public SliceHeader Header = new();
    public byte[] Data = [];
    public int Length;
    public int BitPosition;
    public readonly DecodedPicture[] List0 = new DecodedPicture[32];
    public readonly DecodedPicture[] List1 = new DecodedPicture[32];

    // What the decoded picture buffer may change while the slice waits to be decoded.
    public readonly int[] Poc0 = new int[32];
    public readonly int[] Poc1 = new int[32];
    public readonly bool[] LongTerm0 = new bool[32];
    public readonly bool[] LongTerm1 = new bool[32];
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
    private int _count;

    public readonly PictureState State = new();
    public readonly SliceDecoder Slices = new();

    /// <summary>The pictures this job holds a reference to, its own not among them.</summary>
    public readonly HashSet<DecodedPicture> Retained = new(32);

    public DecodedPicture Picture = null!;

    /// <summary>PicOrderCnt of the picture as it is decoded; marking may change <see cref="DecodedPicture.Poc"/>.</summary>
    public int Poc;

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
        Taken = Finished = Done = _sliceBegun = false;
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
            DecodeSlice(_records[_slice]);
            Publish();
            return;
        }

        if (_stage == Stage.Slices)
        {
            _stage = Stage.Complete;
        }

        if (_stage == Stage.Complete)
        {
            if (ConcealSource is { } source && source.Progress != int.MaxValue && HasMissingMacroblocks())
            {
                Wait(source, int.MaxValue);
                return;
            }

            Conceal();
            Deblocker.FilterRows(State, Picture, State.HeightInMbs, Slices.ChromaQpOffsetCb, Slices.ChromaQpOffsetCr);
            if (IsReference)
            {
                Picture.PadRows(Picture.Height);
            }

            _stage = Stage.Resolve;
        }

        // Damage travels with prediction, so it is known only once every picture predicted from is complete.
        foreach (DecodedPicture reference in _used)
        {
            if (reference.Progress != int.MaxValue)
            {
                Wait(reference, int.MaxValue);
                return;
            }

            Picture.Corrupt |= reference.Corrupt;
        }

        Finish();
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
                Slices.SetReferences(record, Poc);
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
            if (State.Info[address].Slice < 0)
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
            if (State.Info[address].Slice >= 0)
            {
                continue;
            }

            if (slice < 0)
            {
                slice = State.Slices.Count;
                State.Slices.Add(new SliceParameters(1, 0, 0));
                current.Corrupt = true;
            }

            State.Info[address] = new MacroblockInfo { Slice = slice, Flags = MbFlags.Intra16x16 };
            State.NonZero.AsSpan(address * PictureState.BlocksPerMb, PictureState.BlocksPerMb).Clear();
            for (int list = 0; list < 2; list++)
            {
                current.Motion[list].AsSpan(address * 16, 16).Clear();
                current.RefIndex[list].AsSpan(address * 4, 4).Fill(-1);
                current.RefId[list].AsSpan(address * 4, 4).Fill(-1);
            }

            current.Intra[address] = true;

            int x = address % State.WidthInMbs;
            int y = address / State.WidthInMbs;
            for (int plane = 0; plane < 3; plane++)
            {
                int size = plane == 0 ? 16 : 8;
                int stride = plane == 0 ? current.StrideY : current.StrideC;
                byte* to = (plane == 0 ? current.Y : plane == 1 ? current.U : current.V) + (y * size * stride) + (x * size);
                byte* from = source is null ? null : (plane == 0 ? source.Y : plane == 1 ? source.U : source.V) + (y * size * stride) + (x * size);
                for (int row = 0; row < size; row++, to += stride)
                {
                    Span<byte> line = new(to, size);
                    if (from is null)
                    {
                        line.Fill(plane == 0 ? (byte)0 : (byte)128);
                    }
                    else
                    {
                        new ReadOnlySpan<byte>(from + (row * stride), size).CopyTo(line);
                    }
                }
            }
        }
    }
}
