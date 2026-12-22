namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// Decodes slice_data() (clause 7.3.4) into a picture: one macroblock at a time, parsed and then reconstructed. An instance
/// holds all the scratch a picture needs and serves one picture at a time.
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
    public void StartPicture(PictureState state, DecodedPicture picture, Sps sps, Pps pps)
    {
        _state = state;
        _picture = picture;
        _sps = sps;
        _pps = pps;
        _isCabac = pps.Cabac;
        ScalingMatrices scaling = pps.ResolveScaling(sps, out _chromaQpOffsetCr);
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

    /// <summary>Decodes one slice. <paramref name="bits"/> is positioned after the slice header.</summary>
    public void Decode(SliceHeader header, RbspReader bits)
    {
        _header = header;
        _bits = bits;
        _qp = header.Qp;
        _lastQpDelta = 0;
        _sliceIndex = _state.Slices.Count;
        _state.Slices.Add(new SliceParameters(header.DisableDeblocking, header.AlphaOffset, header.BetaOffset));
        PrepareSliceMotion();

        int count = _state.WidthInMbs * _state.HeightInMbs;
        int address = header.FirstMb;
        if (address >= count)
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
            while (true)
            {
                StartMacroblock(address);
                if (header.Type != SliceType.I && ReadSkipFlag())
                {
                    DecodeSkip();
                }
                else
                {
                    DecodeMacroblock();
                }

                FinishMacroblock();
                if (_cabac.Terminate() != 0)
                {
                    break;
                }

                if (++address >= count)
                {
                    throw new VideoDataException("The slice runs past the picture.");
                }
            }

            return;
        }

        int end = _bits.StopBitPosition();
        while (true)
        {
            if (header.Type != SliceType.I)
            {
                int run = _bits.Ue(count - address, "mb_skip_run");
                for (int i = 0; i < run; i++)
                {
                    StartMacroblock(address++);
                    DecodeSkip();
                    FinishMacroblock();
                }

                if (run > 0 && _bits.BitPosition >= end)
                {
                    break;
                }
            }

            if (address >= count)
            {
                throw new VideoDataException("The slice runs past the picture.");
            }

            StartMacroblock(address++);
            DecodeMacroblock();
            FinishMacroblock();
            if (_bits.BitPosition >= end)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Deblocks a row as soon as the row below it is complete, while its samples are still in the cache. Rows behind a gap
    /// wait for the end of the picture.
    /// </summary>
    private void FinishMacroblock()
    {
        if (_address != _state.Decoded)
        {
            return;
        }

        _state.Decoded++;
        if (_mbX == _state.WidthInMbs - 1)
        {
            Deblocker.FilterRows(_state, _picture, _mbY, _chromaQpOffsetCb, _chromaQpOffsetCr);
        }
    }

    private void StartMacroblock(int address)
    {
        int width = _state.WidthInMbs;
        _address = address;
        _mbX = address % width;
        _mbY = address / width;
        if (_state.Info[address].Slice >= 0)
        {
            throw new VideoDataException("A macroblock is coded twice.");
        }

        _mbA = _mbX > 0 ? Available(address - 1) : -1;
        _mbB = _mbY > 0 ? Available(address - width) : -1;
        _mbC = _mbY > 0 && _mbX < width - 1 ? Available(address - width + 1) : -1;
        _mbD = _mbY > 0 && _mbX > 0 ? Available(address - width - 1) : -1;

        ref MacroblockInfo info = ref _state.Info[address];
        info = default;
        info.Slice = _sliceIndex;
        _state.NonZero.AsSpan(address * PictureState.BlocksPerMb, PictureState.BlocksPerMb).Clear();
    }

    private int Available(int address) => _state.Info[address].Slice == _sliceIndex ? address : -1;
}
