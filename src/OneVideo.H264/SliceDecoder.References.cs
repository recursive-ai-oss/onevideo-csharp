namespace RecursiveAI.OneVideo.H264;

/// <summary>A reference list entry as macroblocks predict from it: a frame, or one field of one.</summary>
internal unsafe struct RefPlanes
{
    public DecodedPicture Picture;
    public byte* Y;
    public byte* U;
    public byte* V;
    public int StrideY;
    public int StrideC;
    public int Height;

    /// <summary>The lines of padding above and below, in luma samples. A field has none of its own.</summary>
    public int BorderY;

    /// <summary>0 for a frame, 1 for a top field, 2 for a bottom field.</summary>
    public int Field;

    /// <summary>Names the reference picture itself: the frame's number times four, plus <see cref="Field"/>.</summary>
    public int Id;

    public int Poc;
    public bool LongTerm;

    public static RefPlanes Of(in RefEntry entry, int field)
    {
        DecodedPicture picture = entry.Picture!;
        int second = field == 2 ? 1 : 0;
        int fields = field == 0 ? 1 : 2;
        return new RefPlanes
        {
            Picture = picture,
            Y = picture.Y + (second * picture.StrideY),
            U = picture.U + (second * picture.StrideC),
            V = picture.V + (second * picture.StrideC),
            StrideY = fields * picture.StrideY,
            StrideC = fields * picture.StrideC,
            Height = picture.Height / fields,
            BorderY = field == 0 ? DecodedPicture.Border : 0,
            Field = field,
            Id = (picture.Id * 4) + field,
            Poc = field == 0 ? entry.Poc : field == 1 ? entry.TopPoc : entry.BottomPoc,
            LongTerm = entry.LongTerm,
        };
    }
}

/// <summary>The reference lists of a slice.</summary>
internal sealed unsafe partial class SliceDecoder
{
    // The lists as coded, and for MBAFF frames the lists of fields that field macroblocks of each parity index.
    private readonly RefPlanes[][] _frameLists = [new RefPlanes[32], new RefPlanes[32]];
    private readonly RefPlanes[][][] _fieldLists = [[new RefPlanes[32], new RefPlanes[32]], [new RefPlanes[32], new RefPlanes[32]]];
    private readonly int[] _frameCount = new int[2];

    // Those of the current macroblock.
    private RefPlanes[][] _lists = null!;
    private readonly int[] _listCount = new int[2];
    private int _currentPoc;

    private readonly uint[] _usedEntries = new uint[2];
    private bool _referencesComplete;
    private SliceRecord _record = null!;

    /// <summary>The reference picture lists and order counts of the next slice.</summary>
    public void SetReferences(SliceRecord record)
    {
        _record = record;
        _frameCount[0] = record.Header.NumRefIdxL0;
        _frameCount[1] = record.Header.NumRefIdxL1;
        _usedEntries[0] = _usedEntries[1] = 0;

        // An interlaced picture starts a slice only once its references are whole, the other field of its own among them.
        _referencesComplete = true;
        for (int list = 0; list < 2; list++)
        {
            RefEntry[] entries = list == 0 ? record.List0 : record.List1;
            for (int i = 0; i < _frameCount[list]; i++)
            {
                _frameLists[list][i] = RefPlanes.Of(entries[i], entries[i].Field);
                _referencesComplete &= _picture.Interlaced || entries[i].Picture!.Progress == int.MaxValue;
                if (_mbaff && i < 16)
                {
                    for (int parity = 0; parity < 2; parity++)
                    {
                        _fieldLists[parity][list][2 * i] = RefPlanes.Of(entries[i], 1 + parity);
                        _fieldLists[parity][list][(2 * i) + 1] = RefPlanes.Of(entries[i], 2 - parity);
                    }
                }
            }
        }

        SelectReferences();
    }

    // The lists, their lengths and the current order count of a frame or field macroblock.
    private void SelectReferences()
    {
        bool fields = _mbaff && _field;
        _lists = fields ? _fieldLists[_parity] : _frameLists;
        _listCount[0] = fields ? 2 * _frameCount[0] : _frameCount[0];
        _listCount[1] = fields ? 2 * _frameCount[1] : _frameCount[1];
        _currentPoc = !_mbaff ? _record.Poc
            : !_field ? Math.Min(_record.TopPoc, _record.BottomPoc)
            : _parity == 0 ? _record.TopPoc : _record.BottomPoc;
    }

    /// <summary>Adds the pictures the slice predicted from.</summary>
    public void CollectUsed(HashSet<DecodedPicture> used)
    {
        for (int list = 0; list < 2; list++)
        {
            RefEntry[] entries = list == 0 ? _record.List0 : _record.List1;
            for (uint left = _usedEntries[list]; left != 0; left &= left - 1)
            {
                used.Add(entries[System.Numerics.BitOperations.TrailingZeroCount(left)].Picture!);
            }

            _usedEntries[list] = 0;
        }
    }

    /// <summary>An entry the macroblock predicts from, noted so that damage travels with it.</summary>
    private ref readonly RefPlanes Reference(int list, int index)
    {
        _usedEntries[list] |= 1u << (_mbaff && _field ? index >> 1 : index);
        return ref _lists[list][index];
    }
}
