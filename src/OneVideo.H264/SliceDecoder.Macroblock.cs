namespace RecursiveAI.OneVideo.H264;

/// <summary>macroblock_layer() (clause 7.3.5) down to the residual.</summary>
internal sealed unsafe partial class SliceDecoder
{
    private enum Partitioning
    {
        P16x16,
        P16x8,
        P8x16,
        P8x8,
    }

    private const int DirectPrediction = 0;
    private const int L0 = 1;
    private const int L1 = 2;

    // Inter prediction of the current macroblock: how it is split, and per partition the lists used (0 for direct), the
    // shape of the sub-partitions, the reference indices and the motion vector differences.
    private Partitioning _partitioning;
    private readonly int[] _direction = new int[4];
    private readonly int[] _subShape = new int[4];
    private readonly sbyte[] _references = new sbyte[2 * 4];
    private readonly Mv[] _differences = new Mv[2 * 16];

    private int _intra16Mode;

    private int PartitionCount => _partitioning switch { Partitioning.P16x16 => 1, Partitioning.P8x8 => 4, _ => 2 };

    private void DecodeMacroblock()
    {
        ref MacroblockInfo info = ref _state.Info[_address];
        int type = ReadMacroblockType();
        int intraType = _header.Type switch
        {
            SliceType.I => type,
            SliceType.P => type - 5,
            _ => type - 23,
        };

        int cbp = 0;
        bool smallPartitions = false;
        if (intraType == 25)
        {
            DecodePcm();
            return;
        }

        if (intraType == 0)
        {
            bool is8x8 = _pps.Transform8x8Mode && ReadTransformSizeFlag();
            info.Flags |= is8x8 ? MbFlags.Intra8x8 | MbFlags.Transform8x8 : MbFlags.Intra4x4;
            ReadIntraModes(is8x8);
            info.ChromaMode = (byte)ReadChromaPredMode();
        }
        else if (intraType > 0)
        {
            info.Flags |= MbFlags.Intra16x16;
            _intra16Mode = (intraType - 1) % 4;
            cbp = ((((intraType - 1) / 4) % 3) << 4) | (intraType >= 13 ? 15 : 0);
            _state.IntraModes.AsSpan(_address * 16, 16).Fill(2);
            info.ChromaMode = (byte)ReadChromaPredMode();
        }
        else
        {
            info.Flags |= MbFlags.Inter;
            _state.IntraModes.AsSpan(_address * 16, 16).Fill(2);
            smallPartitions = ReadInterPrediction(type, ref info);
        }

        if ((info.Flags & MbFlags.Intra16x16) == 0)
        {
            cbp = ReadCodedBlockPattern((info.Flags & MbFlags.IntraNxN) != 0);
            if ((cbp & 15) != 0 && _pps.Transform8x8Mode && (info.Flags & MbFlags.IntraNxN) == 0 && !smallPartitions
                && ((info.Flags & MbFlags.Direct) == 0 || _sps.Direct8x8Inference)
                && ReadTransformSizeFlag())
            {
                info.Flags |= MbFlags.Transform8x8;
            }
        }

        info.Cbp = (byte)cbp;
        if (cbp != 0 || (info.Flags & MbFlags.Intra16x16) != 0)
        {
            int delta = ReadQpDelta();
            _lastQpDelta = delta;
            _qp = (_qp + delta + 52 + _qpOffset) % (52 + _qpOffset);
        }
        else
        {
            _lastQpDelta = 0;
        }

        info.Qp = (byte)_qp;
        if ((info.Flags & MbFlags.Inter) != 0)
        {
            DeriveMotion();
        }
        else
        {
            StoreIntraMotion();
        }

        ParseResidual(ref info);
    }

    private void DecodeSkip()
    {
        ref MacroblockInfo info = ref _state.Info[_address];
        _lastQpDelta = 0;
        info.Qp = (byte)_qp;
        _state.IntraModes.AsSpan(_address * 16, 16).Fill(2);
        if (_isCabac)
        {
            _state.Mvd[0].AsSpan(_address * 32, 32).Clear();
            _state.Mvd[1].AsSpan(_address * 32, 32).Clear();
        }

        _partitioning = Partitioning.P8x8;
        if (_header.Type == SliceType.B)
        {
            info.Flags |= MbFlags.Inter | MbFlags.Skip | MbFlags.Direct;
            info.Direct8x8 = 15;
            _direction.AsSpan().Clear();
            DeriveMotion();
        }
        else
        {
            info.Flags |= MbFlags.Inter | MbFlags.Skip;
            DerivePSkipMotion();
        }
    }

    // A square block of I_PCM samples of 9 or 10 bits, packed from sample number first on.
    private void WidePcm(ReadOnlySpan<byte> packed, int first, byte* to, int stride, int size)
    {
        int bit = first * _bitDepth;
        for (int y = 0; y < size; y++, to += stride)
        {
            for (int x = 0; x < size; x++, bit += _bitDepth)
            {
                // A sample of at most 10 bits lies within two bytes.
                int two = (packed[bit >> 3] << 8) | packed[(bit >> 3) + 1];
                ((ushort*)to)[x] = (ushort)((two >> (16 - (bit & 7) - _bitDepth)) & _max);
            }
        }
    }

    private void DecodePcm()
    {
        ref MacroblockInfo info = ref _state.Info[_address];
        info.Flags |= MbFlags.Pcm;
        info.Cbp = 0x2f;
        info.Qp = (byte)_qp;
        info.DcCoded = 7;
        _lastQpDelta = 0;
        _state.NonZero.AsSpan(_address * PictureState.BlocksPerMb, PictureState.BlocksPerMb).Fill(16);
        _state.IntraModes.AsSpan(_address * 16, 16).Fill(2);
        StoreIntraMotion();

        byte[] data = _bits.Data;
        int at;
        if (_isCabac)
        {
            at = _cabac.BytePosition;
        }
        else
        {
            _bits.ByteAlign();
            at = _bits.BitPosition / 8;
        }

        int count = _monochrome ? 256 : 384;
        int size = count * _bitDepth / 8;
        if (at + size > _bits.Length)
        {
            throw new VideoDataException("An I_PCM macroblock is truncated.");
        }

        ReadOnlySpan<byte> samples = data.AsSpan(at, size);
        if (_wide != 0)
        {
            WidePcm(samples, 0, _dstY, _strideY, 16);
            if (!_monochrome)
            {
                WidePcm(samples, 256, _dstU, _strideC, 8);
                WidePcm(samples, 320, _dstV, _strideC, 8);
            }
        }
        else
        {
            for (int y = 0; y < 16; y++)
            {
                samples.Slice(y * 16, 16).CopyTo(new Span<byte>(_dstY + (y * _strideY), 16));
            }

            for (int y = 0; y < (_monochrome ? 0 : 8); y++)
            {
                samples.Slice(256 + (y * 8), 8).CopyTo(new Span<byte>(_dstU + (y * _strideC), 8));
                samples.Slice(320 + (y * 8), 8).CopyTo(new Span<byte>(_dstV + (y * _strideC), 8));
            }
        }

        if (_isCabac)
        {
            _cabac.Start(data, _bits.Length, at + size);
            _state.Mvd[0].AsSpan(_address * 32, 32).Clear();
            _state.Mvd[1].AsSpan(_address * 32, 32).Clear();
        }
        else
        {
            _bits.Skip(size * 8);
        }
    }

    /// <summary>Whether a neighbouring macroblock's samples and modes may be used for intra prediction.</summary>
    private bool UsableForIntra(int address) =>
        address >= 0 && (!_pps.ConstrainedIntraPred || (_state.Info[address].Flags & MbFlags.Intra) != 0);

    private void ReadIntraModes(bool is8x8)
    {
        Span<sbyte> modes = _state.IntraModes.AsSpan(_address * 16, 16);
        int blocks = is8x8 ? 4 : 16;
        for (int block = 0; block < blocks; block++)
        {
            int raster = is8x8 ? ((block >> 1) * 8) + ((block & 1) * 2) : Tables.BlockRaster[block];
            int x = raster & 3;
            int y = raster >> 2;

            // predIntra4x4PredMode (clause 8.3.1.1).
            int left = x > 0 ? modes[raster - 1] : -1;
            if (x == 0 && UsableForIntra(_leftMb[y]))
            {
                // An 8x8 block takes the mode at one corner of the 8x8 block to its left (clause 8.3.2.1).
                int row = _leftRow[y];
                if (is8x8)
                {
                    row = (row & 2) + (y == 2 && !_field && _mixedLeft ? 1 : 0);
                }

                left = _state.IntraModes[(_leftMb[y] * 16) + (row * 4) + 3];
            }

            int above = y > 0 ? modes[raster - 4] : UsableForIntra(_mbB) ? _state.IntraModes[(_mbB * 16) + 12 + x] : -1;
            int predicted = left < 0 || above < 0 ? 2 : Math.Min(left, above);
            int remaining = ReadIntraModeSyntax();
            sbyte mode = (sbyte)(remaining < 0 ? predicted : remaining < predicted ? remaining : remaining + 1);
            if (is8x8)
            {
                modes[raster] = modes[raster + 1] = modes[raster + 4] = modes[raster + 5] = mode;
            }
            else
            {
                modes[raster] = mode;
            }
        }
    }

    /// <summary>mb_pred() or sub_mb_pred() of an inter macroblock. Returns whether any sub-partition is smaller than 8x8.</summary>
    private bool ReadInterPrediction(int type, ref MacroblockInfo info)
    {
        bool isB = _header.Type == SliceType.B;
        bool forceZeroReference = false;
        bool small = false;
        _subShape.AsSpan().Clear();
        if (!isB)
        {
            _direction.AsSpan().Fill(L0);
            _partitioning = type switch
            {
                0 => Partitioning.P16x16,
                1 => Partitioning.P16x8,
                2 => Partitioning.P8x16,
                _ => Partitioning.P8x8,
            };
            forceZeroReference = type == 4;
        }
        else if (type == 0)
        {
            _partitioning = Partitioning.P8x8;
            _direction.AsSpan().Clear();
            info.Flags |= MbFlags.Direct;
            info.Direct8x8 = 15;
        }
        else if (type <= 3)
        {
            _partitioning = Partitioning.P16x16;
            _direction[0] = type;
        }
        else if (type < 22)
        {
            _partitioning = (type & 1) == 0 ? Partitioning.P16x8 : Partitioning.P8x16;

            // Table 7-14: the lists of the two partitions of types 4 to 21.
            ReadOnlySpan<byte> pairs = [1, 1, 2, 2, 1, 2, 2, 1, 1, 3, 2, 3, 3, 1, 3, 2, 3, 3];
            int pair = (type - 4) >> 1;
            _direction[0] = pairs[pair * 2];
            _direction[1] = pairs[(pair * 2) + 1];
        }
        else
        {
            _partitioning = Partitioning.P8x8;
        }

        if (_partitioning == Partitioning.P8x8 && (info.Flags & MbFlags.Direct) == 0)
        {
            for (int i = 0; i < 4; i++)
            {
                int sub = ReadSubMacroblockType();
                if (!isB)
                {
                    _subShape[i] = sub;
                    small |= sub != 0;
                }
                else if (sub == 0)
                {
                    _direction[i] = DirectPrediction;
                    info.Direct8x8 |= (byte)(1 << i);
                    small |= !_sps.Direct8x8Inference;
                }
                else
                {
                    // Table 7-18: lists and shape of sub_mb_type 1 to 12.
                    ReadOnlySpan<byte> lists = [1, 2, 3, 1, 1, 2, 2, 3, 3, 1, 2, 3];
                    ReadOnlySpan<byte> shapes = [0, 0, 0, 1, 2, 1, 2, 1, 2, 3, 3, 3];
                    _direction[i] = lists[sub - 1];
                    _subShape[i] = shapes[sub - 1];
                    small |= shapes[sub - 1] != 0;
                }
            }
        }

        LoadSyntaxNeighbors();
        int parts = PartitionCount;
        for (int list = 0; list < 2; list++)
        {
            int count = _listCount[list];
            for (int i = 0; i < parts; i++)
            {
                int reference = -1;
                if ((_direction[i] & (1 << list)) != 0)
                {
                    (int x, int y, int w, int h) = PartitionRectangle(i);
                    reference = count > 1 && !forceZeroReference ? ReadReferenceIndex(list, x, y, count) : 0;
                    SetReferenceContext(list, x, y, w, h, reference);
                }

                _references[(list * 4) + i] = (sbyte)reference;
            }
        }

        for (int list = 0; list < 2; list++)
        {
            for (int i = 0; i < parts; i++)
            {
                if ((_direction[i] & (1 << list)) == 0)
                {
                    continue;
                }

                (int x, int y, int w, int h) = PartitionRectangle(i);
                int subParts = SubPartitionCount(i);
                for (int j = 0; j < subParts; j++)
                {
                    (int sx, int sy, int sw, int sh) = SubRectangle(i, j, x, y, w, h);
                    _differences[(list * 16) + (i * 4) + j] = ReadMotionDifference(list, sx, sy, sw, sh);
                }
            }
        }

        StoreMotionDifferences();
        return small;
    }

    /// <summary>A macroblock partition in 4x4 block units.</summary>
    private (int X, int Y, int Width, int Height) PartitionRectangle(int index) => _partitioning switch
    {
        Partitioning.P16x16 => (0, 0, 4, 4),
        Partitioning.P16x8 => (0, index * 2, 4, 2),
        Partitioning.P8x16 => (index * 2, 0, 2, 4),
        _ => ((index & 1) * 2, (index >> 1) * 2, 2, 2),
    };

    private int SubPartitionCount(int partition) =>
        _partitioning != Partitioning.P8x8 ? 1 : _subShape[partition] switch { 0 => 1, 3 => 4, _ => 2 };

    private (int X, int Y, int Width, int Height) SubRectangle(int partition, int index, int x, int y, int width, int height) =>
        _partitioning != Partitioning.P8x8 ? (x, y, width, height) : _subShape[partition] switch
        {
            0 => (x, y, 2, 2),
            1 => (x, y + index, 2, 1),
            2 => (x + index, y, 1, 2),
            _ => (x + (index & 1), y + (index >> 1), 1, 1),
        };
}
