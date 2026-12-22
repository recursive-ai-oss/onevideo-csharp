namespace RecursiveAI.OneVideo.H264;

/// <summary>The co-located macroblock of direct prediction (clause 8.4.1.2.1).</summary>
internal sealed unsafe partial class SliceDecoder
{
    private enum VerticalScale
    {
        OneToOne,
        FrameToField,
        FieldToFrame,
    }

    // Found once for each macroblock that predicts directly: the picture, where in it, and how its lines map to ours.
    private DecodedPicture _colPicture = null!;
    private int _colAddress;
    private int _colOffset;
    private VerticalScale _colScale;

    /// <summary>Tables 8-6 and 8-8.</summary>
    private void FindColocated()
    {
        DecodedPicture picture = Reference(1, 0).Picture;
        _colPicture = picture;
        _colScale = VerticalScale.OneToOne;
        _colAddress = _address;
        _colOffset = 0;
        if (!picture.Interlaced)
        {
            return;
        }

        int width = _state.WidthInMbs;
        int gridY = _address / width;
        int pairTop = ((gridY & ~1) * width) + _mbX;
        if (_fieldPicture)
        {
            int field = _record.List1[0].Field == 2 ? 1 : 0;
            if (picture.CodedFields)
            {
                _colAddress = pairTop + (field * width);
            }
            else if (!picture.FieldMb[pairTop])
            {
                // A frame's two macroblock rows stand behind one of the field's: the block row picks between them.
                _colScale = VerticalScale.FrameToField;
                _colAddress = pairTop;
            }
        }
        else if (!_field)
        {
            if (picture.CodedFields || picture.FieldMb[pairTop])
            {
                // Of the two fields, the one nearer in output order.
                RefEntry first = _record.List1[0];
                int parity = Math.Abs((long)first.TopPoc - _currentPoc) < Math.Abs((long)first.BottomPoc - _currentPoc) ? 0 : 1;
                _colScale = VerticalScale.FieldToFrame;
                _colAddress = pairTop + (parity * width);
                _colOffset = 8 * (gridY & 1);
            }
        }
        else if (!picture.CodedFields && !picture.FieldMb[pairTop])
        {
            _colScale = VerticalScale.FrameToField;
            _colAddress = pairTop;
        }
    }

    /// <summary>The motion of the block of the co-located picture that direct prediction takes its cue from.</summary>
    /// <param name="block">A 4x4 block of the current macroblock, in raster order.</param>
    private void Colocated(int block, out Mv mv, out int reference, out int referenceId)
    {
        DecodedPicture picture = _colPicture;
        mv = default;
        reference = -1;
        referenceId = -1;
        int address = _colAddress;
        int x = block & 3;
        int y = block >> 2;
        if (_colScale == VerticalScale.FrameToField)
        {
            address += (y >> 1) * _state.WidthInMbs;
            y = (2 * y * 4 % 16) >> 2;
        }
        else if (_colScale == VerticalScale.FieldToFrame)
        {
            y = (_colOffset + (4 * (y >> 1))) >> 2;
        }

        if (picture.Intra[address])
        {
            return;
        }

        int quadrant = (address * 4) + ((y >> 1) * 2) + (x >> 1);
        for (int list = 0; list < 2; list++)
        {
            int index = picture.RefIndex[list][quadrant];
            if (index >= 0)
            {
                reference = index;
                referenceId = picture.RefId[list][quadrant];
                mv = picture.Motion[list][(address * 16) + (y * 4) + x];
                return;
            }
        }
    }

    /// <summary>MapColToList0 (clause 8.4.1.2.3): the lowest index of list 0 that names what the co-located block did.</summary>
    private int MapColocated(int referenceId)
    {
        RefPlanes[] list = _lists[0];
        bool frames = !_field;
        if (!frames && (referenceId & 3) == 0)
        {
            // A frame's motion seen from a field: the field of the same parity of the frame it named.
            referenceId += 1 + _parity;
        }

        for (int i = 0; i < _listCount[0]; i++)
        {
            if (frames ? list[i].Id >> 2 == referenceId >> 2 : list[i].Id == referenceId)
            {
                return i;
            }
        }

        _picture.Corrupt = true;
        return 0;
    }
}
