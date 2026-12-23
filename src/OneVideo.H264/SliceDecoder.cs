namespace RecursiveAI.OneVideo.H264;

/// <summary>Why <see cref="SliceDecoder.Continue"/> returned.</summary>
internal enum SliceStatus
{
    Finished,
    RowDone,

    /// <summary>A reference has not published <see cref="SliceDecoder.WaitFor"/> lines yet.</summary>
    Blocked,
}

/// <summary>
/// Decodes slice_data() (clause 7.3.4) into a picture: one macroblock at a time, parsed and then reconstructed. An instance
/// holds all the scratch a picture needs and serves one picture at a time. Between the two halves of a macroblock it can return
/// to wait for a reference, and carry on later.
/// </summary>
internal sealed unsafe partial class SliceDecoder
{
    private const int LumaCoefficients = 256;

    private readonly CabacDecoder _cabac = new();
    private RbspReader _bits;
    private PictureState _state = null!;
    private DecodedPicture _picture = null!;
    private SliceHeader _header = null!;
    private Sps _sps = null!;
    private Pps _pps = null!;
    private bool _isCabac;

    // 4:0:0: there are no chroma planes and no chroma syntax.
    private bool _monochrome;

    // Samples of more than 8 bits take 16: offsets along a line are shifted by _wide. _qpOffset is QpBdOffset, the same for
    // luma and chroma; _qp and the macroblocks' quantisers are QP'Y, which includes it.
    private int _bitDepth = 8;
    private int _wide;
    private int _max = 255;
    private int _qpOffset;
    private int _sliceIndex;
    private int _qp;
    private int _lastQpDelta;

    // The current macroblock and its neighbours A (left), B (above), C (above right) and D (above left), -1 when unavailable.
    private int _address;
    private int _mbX;
    private int _mbY;
    private int _mbA;
    private int _mbB;
    private int _mbC;
    private int _mbD;

    // Levels of the current macroblock: 16 luma blocks of 16 (or 4 of 64), then 4 Cb and 4 Cr blocks of 16.
    private readonly int[] _coefficients = new int[384];
    private readonly int[] _lumaDc = new int[16];
    private readonly int[] _chromaDc = new int[8];

    private ScalingMatrices? _scaling;
    private readonly int[] _levelScale4x4 = new int[6 * 6 * 16];
    private readonly int[] _levelScale8x8 = new int[2 * 6 * 64];
    private int _chromaQpOffsetCb;
    private int _chromaQpOffsetCr;

    /// <summary>Prepares for a picture.</summary>
    public void StartPicture(PictureState state, DecodedPicture picture, Sps sps, Pps pps, ScalingMatrices scaling, int chromaQpOffsetCr)
    {
        _state = state;
        _picture = picture;
        _sps = sps;
        _pps = pps;
        _isCabac = pps.Cabac;
        _monochrome = sps.ChromaFormatIdc == 0;
        _bitDepth = picture.BitDepth;
        _wide = picture.Shift;
        _max = (1 << _bitDepth) - 1;
        _qpOffset = 6 * (_bitDepth - 8);
        _fieldPicture = state.Parity >= 0;
        _mbaff = state.Mbaff;
        _chromaQpOffsetCr = chromaQpOffsetCr;
        _chromaQpOffsetCb = pps.ChromaQpOffsetCb;
        SetScaling(scaling);
    }

    public int ChromaQpOffsetCb => _chromaQpOffsetCb;

    public int ChromaQpOffsetCr => _chromaQpOffsetCr;

    private void SetScaling(ScalingMatrices scaling)
    {
        if (ReferenceEquals(scaling, _scaling))
        {
            return;
        }

        _scaling = scaling;

        // LevelScale4x4 and LevelScale8x8 (clause 8.5.9).
        ReadOnlySpan<byte> adjust4 = [10, 16, 13, 11, 18, 14, 13, 20, 16, 14, 23, 18, 16, 25, 20, 18, 29, 23];
        ReadOnlySpan<byte> adjust8 =
        [
            20, 18, 32, 19, 25, 24, 22, 19, 35, 21, 28, 26, 26, 23, 42, 24, 33, 31,
            28, 25, 45, 26, 35, 33, 32, 28, 51, 30, 40, 38, 36, 32, 58, 34, 46, 43,
        ];

        for (int list = 0; list < 6; list++)
        {
            for (int m = 0; m < 6; m++)
            {
                for (int i = 0; i < 16; i++)
                {
                    int x = i & 3;
                    int y = i >> 2;
                    int kind = ((x | y) & 1) == 0 ? 0 : (x & y & 1) != 0 ? 1 : 2;
                    _levelScale4x4[(((list * 6) + m) * 16) + i] = scaling.M4x4[(list * 16) + i] * adjust4[(m * 3) + kind];
                }
            }
        }

        for (int list = 0; list < 2; list++)
        {
            for (int m = 0; m < 6; m++)
            {
                for (int i = 0; i < 64; i++)
                {
                    int x = (i & 7) % 4;
                    int y = (i >> 3) % 4;
                    int kind = x == 0 && y == 0 ? 0
                        : (x & 1) != 0 && (y & 1) != 0 ? 1
                        : x == 2 && y == 2 ? 2
                        : (x == 0 && (y & 1) != 0) || (y == 0 && (x & 1) != 0) ? 3
                        : (x == 0 && y == 2) || (x == 2 && y == 0) ? 4
                        : 5;
                    _levelScale8x8[(((list * 6) + m) * 64) + i] = scaling.M8x8[(list * 64) + i] * adjust8[(m * 6) + kind];
                }
            }
        }
    }

    private int _next;

    // The macroblock last begun. Looking ahead in an MBAFF pair moves the current address without beginning one.
    private int _started;
    private bool _pending;
    private int _skips;
    private bool _afterSkips;
    private bool _coded;
    private int _end;

    /// <summary>The picture a blocked slice waits for, and the luma lines it needs of it.</summary>
    public DecodedPicture? WaitOn { get; private set; }

    public int WaitFor { get; private set; }

    /// <summary>Starts a slice. <paramref name="bits"/> is positioned after the slice header.</summary>
    public void BeginSlice(SliceHeader header, RbspReader bits)
    {
        _header = header;
        _bits = bits;
        _qp = header.Qp + _qpOffset;
        _lastQpDelta = 0;
        _sliceIndex = _state.Slices.Count;
        _state.Slices.Add(new SliceParameters(header.DisableDeblocking, header.AlphaOffset, header.BetaOffset));
        PrepareSliceMotion();

        int count = _state.WidthInMbs * _state.Rows;
        _next = header.FirstMb < count ? header.FirstMb * (_mbaff ? 2 : 1) : count;
        _pending = false;
        _skips = -1;
        _afterSkips = false;
        _lookahead = false;
        _topSkipped = false;
        if (_next >= count)
        {
            throw new VideoDataException("first_mb_in_slice is outside the picture.");
        }

        if (_isCabac)
        {
            while (_bits.BitPosition % 8 != 0)
            {
                _bits.Skip(1); // cabac_alignment_one_bit
            }

            _cabac.InitContexts(header.Type, header.CabacInitIdc, header.Qp);
            _cabac.Start(_bits.Data, _bits.Length, _bits.BitPosition / 8);
        }
        else
        {
            _end = _bits.StopBitPosition();
        }
    }

    /// <summary>Decodes macroblocks until a row or the slice ends, or a reference is not ready.</summary>
    public SliceStatus Continue() => _isCabac ? ContinueCabac() : ContinueCavlc();

    // The grid address of the macroblock with address CurrMbAddr in the slice's frame or field.
    private int Grid(int next)
    {
        int width = _state.WidthInMbs;
        if (_mbaff)
        {
            int pair = next >> 1;
            return ((((pair / width) * 2) + (next & 1)) * width) + (pair % width);
        }

        return _fieldPicture ? ((((next / width) * 2) + _state.Parity) * width) + (next % width) : next;
    }

    // In MBAFF frames: what the bottom macroblock's skip flag said, when it was read ahead of the top one's decoding.
    private bool _lookahead;
    private bool _lookaheadSkip;
    private bool _topSkipped;

    private SliceStatus ContinueCabac()
    {
        int width = _state.WidthInMbs;
        int count = width * _state.Rows;
        while (true)
        {
            if (!_pending)
            {
                if (!ColocatedReady(_next / width))
                {
                    return SliceStatus.Blocked;
                }

                if (_mbaff)
                {
                    DecodeCabacPairMember();
                }
                else
                {
                    StartMacroblock(Grid(_next), _fieldPicture);
                    if (_header.Type != SliceType.I && ReadSkipFlag())
                    {
                        DecodeSkip();
                    }
                    else
                    {
                        DecodeMacroblock();
                    }
                }

                _pending = true;
            }

            if (!CompleteMacroblock())
            {
                return SliceStatus.Blocked;
            }

            // The top macroblock of an MBAFF pair is never the last of a slice.
            if ((!_mbaff || (_next & 1) != 0) && _cabac.Terminate() != 0)
            {
                return SliceStatus.Finished;
            }

            if (++_next >= count)
            {
                throw new VideoDataException("The slice runs past the picture.");
            }

            if (_next % (_mbaff ? 2 * width : width) == 0)
            {
                return SliceStatus.RowDone;
            }
        }
    }

    private void DecodeCabacPairMember()
    {
        int address = Grid(_next);
        bool top = (_next & 1) == 0;
        if (top)
        {
            _pairField = InferField(address);
            _lookahead = false;
        }

        StartMacroblock(address, _pairField);
        bool skip = _header.Type != SliceType.I && (_lookahead ? _lookaheadSkip : ReadSkipFlag());
        if (skip && top)
        {
            // A skipped top macroblock takes its field flag from the bottom one, so that has to be looked at first.
            int below = address + _state.WidthInMbs;
            _state.Info[address].Flags |= MbFlags.Skip;
            SetupNeighbors(below, _pairField);
            _lookaheadSkip = ReadSkipFlag();
            _lookahead = true;
            if (!_lookaheadSkip)
            {
                _pairField = ReadFieldFlag(address);
            }

            _state.Info[address].Slice = -1;
            StartMacroblock(address, _pairField);
        }
        else if (!skip && top)
        {
            _pairField = ReadFieldFlag(address);
            _state.Info[address].Slice = -1;
            StartMacroblock(address, _pairField);
        }

        if (skip)
        {
            DecodeSkip();
        }
        else
        {
            DecodeMacroblock();
        }
    }

    private SliceStatus ContinueCavlc()
    {
        int width = _state.WidthInMbs;
        int count = width * _state.Rows;
        while (true)
        {
            if (!_pending)
            {
                if (_header.Type != SliceType.I && _skips < 0)
                {
                    _skips = _bits.Ue(count - _next, "mb_skip_run");
                    _afterSkips = _skips > 0;
                }

                if (_skips <= 0)
                {
                    if (_afterSkips)
                    {
                        _afterSkips = false;
                        if (_bits.BitPosition >= _end)
                        {
                            return SliceStatus.Finished;
                        }
                    }

                    if (_next >= count)
                    {
                        throw new VideoDataException("The slice runs past the picture.");
                    }
                }

                if (!ColocatedReady(_next / width))
                {
                    return SliceStatus.Blocked;
                }

                _coded = _skips <= 0;
                int address = Grid(_next);
                if (_mbaff)
                {
                    bool top = (_next & 1) == 0;
                    if (top)
                    {
                        _pairField = InferField(address);
                        _topSkipped = !_coded;
                    }

                    if (_coded && (top || _topSkipped))
                    {
                        _pairField = _bits.Bit();
                    }
                    else if (!_coded && top && _skips == 1 && _bits.BitPosition < _end)
                    {
                        // The run ends here and the bottom macroblock is coded: its flag is the next bit.
                        RbspReader ahead = _bits;
                        _pairField = ahead.Bit();
                    }
                }

                StartMacroblock(address, _mbaff ? _pairField : _fieldPicture);
                if (_coded)
                {
                    DecodeMacroblock();
                }
                else
                {
                    DecodeSkip();
                    _skips--;
                }

                _pending = true;
            }

            if (!CompleteMacroblock())
            {
                return SliceStatus.Blocked;
            }

            _next++;
            if (_coded)
            {
                _skips = -1;
                if (_bits.BitPosition >= _end)
                {
                    return SliceStatus.Finished;
                }
            }

            if (_next % (_mbaff ? 2 * width : width) == 0)
            {
                return SliceStatus.RowDone;
            }
        }
    }

    /// <summary>The second half of a macroblock: its prediction from other pictures, its samples and what follows.</summary>
    private bool CompleteMacroblock()
    {
        ref MacroblockInfo info = ref _state.Info[_address];
        if ((info.Flags & MbFlags.Pcm) == 0)
        {
            if ((info.Flags & MbFlags.Inter) != 0 && !_referencesComplete && !MotionReady())
            {
                return false;
            }

            if ((info.Flags & MbFlags.Skip) != 0)
            {
                CompensateMotion();
            }
            else
            {
                Reconstruct(ref info);
            }
        }

        _pending = false;
        FinishMacroblock();
        return true;
    }

    /// <summary>
    /// Deblocks a row as soon as the row below it is complete, while its samples are still in the cache. Rows behind a gap,
    /// and interlaced pictures, wait for the end of the picture.
    /// </summary>
    private void FinishMacroblock()
    {
        if (_picture.Interlaced || _address != _state.Decoded)
        {
            return;
        }

        _state.Decoded++;
        if (_mbX == _state.WidthInMbs - 1)
        {
            Deblocker.FilterRows(_state, _picture, _mbY, _chromaQpOffsetCb, _chromaQpOffsetCr);
        }
    }

    private void StartMacroblock(int address, bool field)
    {
        ref MacroblockInfo info = ref _state.Info[address];
        if (info.Slice >= 0)
        {
            throw new VideoDataException("A macroblock is coded twice.");
        }

        _started = address;
        info = default;
        info.Slice = _sliceIndex;
        info.Flags = field ? MbFlags.Field : MbFlags.None;
        SetupNeighbors(address, field);
        if (_mbaff)
        {
            SelectReferences();
        }

        _picture.FieldMb[address] = field && _mbaff;
        _state.NonZero.AsSpan(address * PictureState.BlocksPerMb, PictureState.BlocksPerMb).Clear();
    }

    private int Available(int address) => _state.Info[address].Slice == _sliceIndex ? address : -1;
}
