namespace RecursiveAI.OneVideo.Vp8;

internal sealed partial class FrameDecoder
{
    // Blocks of one macroblock's residue: 16 luma, 4 U, 4 V, then the second-order block.
    private const int Y2 = 24;

    // One entry per macroblock, with a row above and a column to the left that stay intra with zero vectors.
    private MacroblockInfo[] _info = [];
    private MotionVector[] _vectors = []; // 16 per macroblock
    private byte[] _aboveModes = []; // the bottom subblock modes of the row above, 4 per column
    private byte[] _aboveContext = []; // whether blocks above have coefficients: 4 Y, 2 U, 2 V, 1 Y2 per column

    private readonly byte[] _leftModes = new byte[4];
    private readonly byte[] _leftContext = new byte[9];
    private readonly short[] _coefficients = new short[25 * 16];
    private readonly byte[] _ends = new byte[25]; // per block, the position after its last decoded coefficient

    private void AllocateMacroblocks(int columns, int rows)
    {
        int count = (columns + 1) * (rows + 1);
        _info = new MacroblockInfo[count];
        _vectors = new MotionVector[count * 16];
        _aboveModes = new byte[columns * 4];
        _aboveContext = new byte[columns * 9];
    }

    private void DecodeMacroblocks(VideoFrame frame)
    {
        Picture picture = new(frame);
        SetTopEdge(picture.Y, picture.LumaLayout, (_columns * 16) + 4);
        SetTopEdge(picture.U, picture.ChromaLayout, _columns * 8);
        SetTopEdge(picture.V, picture.ChromaLayout, _columns * 8);
        Array.Clear(_aboveModes);
        Array.Clear(_aboveContext);

        for (int row = 0; row < _rows; row++)
        {
            Array.Clear(_leftModes);
            Array.Clear(_leftContext);
            SetLeftEdge(picture.Y, picture.LumaLayout, row, 16);
            SetLeftEdge(picture.U, picture.ChromaLayout, row, 8);
            SetLeftEdge(picture.V, picture.ChromaLayout, row, 8);

            // Section 12.3: right of the last macroblock, the row above continues with its last sample.
            if (row > 0)
            {
                VideoPlaneLayout luma = picture.LumaLayout;
                int end = luma.Origin + (((row * 16) - 1) * luma.Stride) + (_columns * 16);
                picture.Y.Slice(end, 4).Fill(picture.Y[end - 1]);
            }

            ref BoolDecoder tokens = ref _partitions[row & (_partitionCount - 1)];
            int index = ((row + 1) * (_columns + 1)) + 1;
            for (int column = 0; column < _columns; column++, index++)
            {
                ref MacroblockInfo info = ref _info[index];
                bool skip = ReadModes(ref info, index, column, row);
                bool hasSecondOrder = info.Mode is not (MacroblockMode.Subblocks or MacroblockMode.Split);
                bool coded = !skip && ReadResidue(ref tokens, column, info.Segment, hasSecondOrder);
                if (skip)
                {
                    ClearContexts(column, hasSecondOrder);
                }

                info.FilterLevel = (byte)FilterLevelOf(info);
                info.FilterInside = coded || !hasSecondOrder;
                Reconstruct(picture, info, index, column, row, coded);
            }
        }
    }

    private static void SetTopEdge(Span<byte> plane, in VideoPlaneLayout layout, int width) =>
        plane.Slice(layout.Origin - layout.Stride - 1, width + 1).Fill(127);

    private static void SetLeftEdge(Span<byte> plane, in VideoPlaneLayout layout, int row, int size)
    {
        int at = layout.Origin + (row * size * layout.Stride) - 1;
        for (int y = 0; y < size; y++, at += layout.Stride)
        {
            plane[at] = 129;
        }
    }

    // Sections 10, 11 and 16. Returns whether the macroblock has no coefficients.
    private bool ReadModes(ref MacroblockInfo info, int index, int column, int row)
    {
        ref BoolDecoder header = ref _header;
        if (_updateSegmentMap)
        {
            info.Segment = (byte)(header.ReadBool(_segmentProbabilities[0]) == 0
                ? header.ReadBool(_segmentProbabilities[1])
                : 2 + header.ReadBool(_segmentProbabilities[2]));
        }

        bool skip = _skipEnabled && header.ReadBool(_skipProbability) != 0;
        if (!_keyFrame && header.ReadBool(_intraProbability) != 0)
        {
            ReadInterModes(ref info, index, column, row);
            return skip;
        }

        info.Reference = Intra;
        Span<MotionVector> vectors = _vectors.AsSpan(index * 16, 16);
        vectors.Clear();
        Span<byte> above = _aboveModes.AsSpan(column * 4, 4);
        Span<byte> left = _leftModes;
        info.Mode = _keyFrame ? ReadKeyFrameLumaMode() : ReadInterFrameLumaMode();
        if (info.Mode == MacroblockMode.Subblocks)
        {
            ulong low = 0;
            ulong high = 0;
            for (int i = 0; i < 16; i++)
            {
                SubblockMode mode = ReadSubblockMode(above[i & 3], left[i >> 2]);
                above[i & 3] = left[i >> 2] = (byte)mode;
                if (i < 8)
                {
                    low |= (ulong)mode << (i * 8);
                }
                else
                {
                    high |= (ulong)mode << ((i - 8) * 8);
                }
            }

            info.SubblockModes = low;
            info.MoreSubblockModes = high;
        }
        else
        {
            // Section 11.3: the subblock mode a whole-block mode stands for, as context for its neighbours.
            SubblockMode implied = info.Mode switch
            {
                MacroblockMode.Vertical => SubblockMode.Vertical,
                MacroblockMode.Horizontal => SubblockMode.Horizontal,
                MacroblockMode.TrueMotion => SubblockMode.TrueMotion,
                _ => SubblockMode.Dc,
            };
            above.Fill((byte)implied);
            left.Fill((byte)implied);
        }

        ReadOnlySpan<byte> uv = _keyFrame ? Tables.KeyFrameUvModeProbabilities : _probabilities.UvModes;
        info.ChromaMode = header.ReadBool(uv[0]) == 0 ? MacroblockMode.Dc
            : header.ReadBool(uv[1]) == 0 ? MacroblockMode.Vertical
            : header.ReadBool(uv[2]) == 0 ? MacroblockMode.Horizontal
            : MacroblockMode.TrueMotion;
        return skip;
    }

    private MacroblockMode ReadKeyFrameLumaMode()
    {
        ref BoolDecoder header = ref _header;
        if (header.ReadBool(145) == 0)
        {
            return MacroblockMode.Subblocks;
        }

        return header.ReadBool(156) == 0
            ? (header.ReadBool(163) == 0 ? MacroblockMode.Dc : MacroblockMode.Vertical)
            : (header.ReadBool(128) == 0 ? MacroblockMode.Horizontal : MacroblockMode.TrueMotion);
    }

    private MacroblockMode ReadInterFrameLumaMode()
    {
        ref BoolDecoder header = ref _header;
        byte[] p = _probabilities.YModes;
        if (header.ReadBool(p[0]) == 0)
        {
            return MacroblockMode.Dc;
        }

        if (header.ReadBool(p[1]) == 0)
        {
            return header.ReadBool(p[2]) == 0 ? MacroblockMode.Vertical : MacroblockMode.Horizontal;
        }

        return header.ReadBool(p[3]) == 0 ? MacroblockMode.TrueMotion : MacroblockMode.Subblocks;
    }

    // The tree of section 11.2. Key frames pick the probabilities by the neighbouring modes; inter frames do not.
    private SubblockMode ReadSubblockMode(int above, int left)
    {
        ReadOnlySpan<byte> p = _keyFrame
            ? Tables.KeyFrameBModeProbabilities.Slice(((above * 10) + left) * 9, 9)
            : Tables.InterBModeProbabilities;
        ref BoolDecoder header = ref _header;
        if (header.ReadBool(p[0]) == 0)
        {
            return SubblockMode.Dc;
        }

        if (header.ReadBool(p[1]) == 0)
        {
            return SubblockMode.TrueMotion;
        }

        if (header.ReadBool(p[2]) == 0)
        {
            return SubblockMode.Vertical;
        }

        if (header.ReadBool(p[3]) == 0)
        {
            if (header.ReadBool(p[4]) == 0)
            {
                return SubblockMode.Horizontal;
            }

            return header.ReadBool(p[5]) == 0 ? SubblockMode.RightDown : SubblockMode.VerticalRight;
        }

        if (header.ReadBool(p[6]) == 0)
        {
            return SubblockMode.LeftDown;
        }

        if (header.ReadBool(p[7]) == 0)
        {
            return SubblockMode.VerticalLeft;
        }

        return header.ReadBool(p[8]) == 0 ? SubblockMode.HorizontalDown : SubblockMode.HorizontalUp;
    }

    // Sections 16.2 to 16.4.
    private void ReadInterModes(ref MacroblockInfo info, int index, int column, int row)
    {
        ref BoolDecoder header = ref _header;
        int reference = header.ReadBool(_lastProbability) == 0 ? Last
            : header.ReadBool(_goldenProbability) == 0 ? Golden
            : AltRef;
        info.Reference = (byte)reference;

        int above = index - (_columns + 1);
        int left = index - 1;
        Span<int> counts = stackalloc int[4];
        Span<MotionVector> near = stackalloc MotionVector[4];
        counts.Clear();
        near.Clear();
        FindNearVectors(reference, above, left, above - 1, near, counts);

        // The bounds of section 16.3: a macroblock and a margin of 16 samples, in eighths of a sample.
        int minX = -((column + 1) * 128);
        int maxX = (_columns - column) * 128;
        int minY = -((row + 1) * 128);
        int maxY = (_rows - row) * 128;
        MotionVector best = near[0].Clamp(minX, maxX, minY, maxY);

        Span<MotionVector> vectors = _vectors.AsSpan(index * 16, 16);
        ReadOnlySpan<byte> contexts = Tables.ModeContexts;
        if (header.ReadBool(contexts[counts[0] * 4]) == 0)
        {
            info.Mode = MacroblockMode.Zero;
            vectors.Clear();
        }
        else if (header.ReadBool(contexts[(counts[1] * 4) + 1]) == 0)
        {
            info.Mode = MacroblockMode.Nearest;
            vectors.Fill(near[1].Clamp(minX, maxX, minY, maxY));
        }
        else if (header.ReadBool(contexts[(counts[2] * 4) + 2]) == 0)
        {
            info.Mode = MacroblockMode.Near;
            vectors.Fill(near[2].Clamp(minX, maxX, minY, maxY));
        }
        else if (header.ReadBool(contexts[(counts[3] * 4) + 3]) == 0)
        {
            info.Mode = MacroblockMode.New;
            vectors.Fill(ReadVector(best));
        }
        else
        {
            info.Mode = MacroblockMode.Split;
            ReadSplitVectors(best, above, left, vectors);
        }
    }

    private void FindNearVectors(int reference, int above, int left, int aboveLeft, Span<MotionVector> near, Span<int> counts)
    {
        int found = 0;
        for (int n = 0; n < 3; n++)
        {
            int neighbour = n == 0 ? above : n == 1 ? left : aboveLeft;
            int other = _info[neighbour].Reference;
            if (other == Intra)
            {
                continue;
            }

            int weight = n == 2 ? 1 : 2;
            MotionVector vector = _vectors[(neighbour * 16) + 15];
            if (vector == default)
            {
                counts[0] += weight;
                continue;
            }

            if (SignBias(other) != SignBias(reference))
            {
                vector = new MotionVector((short)-vector.X, (short)-vector.Y);
            }

            // The first neighbour with a vector always starts the list; later ones merge with the newest entry.
            if (n == 0 || vector != near[found])
            {
                near[++found] = vector;
                counts[found] += weight;
            }
            else
            {
                counts[found] += weight;
            }
        }

        if (counts[3] > 0 && near[found] == near[1])
        {
            counts[1]++;
        }

        counts[3] = (((_info[above].IsSplit ? 1 : 0) + (_info[left].IsSplit ? 1 : 0)) * 2) + (_info[aboveLeft].IsSplit ? 1 : 0);
        if (counts[2] > counts[1])
        {
            (counts[1], counts[2]) = (counts[2], counts[1]);
            (near[1], near[2]) = (near[2], near[1]);
        }

        if (counts[1] >= counts[0])
        {
            near[0] = near[1];
        }
    }

    private bool SignBias(int reference) => reference == Golden ? _goldenSignBias : reference == AltRef && _altRefSignBias;

    private void ReadSplitVectors(MotionVector best, int above, int left, Span<MotionVector> vectors)
    {
        ref BoolDecoder header = ref _header;

        // Top and bottom, left and right, quarters, or all sixteen.
        int split = header.ReadBool(110) == 0 ? 3
            : header.ReadBool(111) == 0 ? 2
            : header.ReadBool(150) == 0 ? 0
            : 1;
        ReadOnlySpan<byte> partitions = Tables.SplitPartitions.Slice(split * 16, 16);
        int count = split == 3 ? 16 : split == 2 ? 4 : 2;
        for (int partition = 0; partition < count; partition++)
        {
            int first = partitions.IndexOf((byte)partition);
            MotionVector leftVector = (first & 3) == 0 ? _vectors[(left * 16) + first + 3] : vectors[first - 1];
            MotionVector aboveVector = first < 4 ? _vectors[(above * 16) + first + 12] : vectors[first - 4];
            int context = leftVector == aboveVector ? (leftVector == default ? 4 : 3)
                : aboveVector == default ? 2
                : leftVector == default ? 1
                : 0;
            ReadOnlySpan<byte> p = Tables.SubMotionVectorProbabilities.Slice(context * 3, 3);
            MotionVector vector = header.ReadBool(p[0]) == 0 ? leftVector
                : header.ReadBool(p[1]) == 0 ? aboveVector
                : header.ReadBool(p[2]) == 0 ? default
                : ReadVector(best);
            for (int i = first; i < 16; i++)
            {
                if (partitions[i] == partition)
                {
                    vectors[i] = vector;
                }
            }
        }
    }

    // Section 17. Components are coded in quarter samples and kept in eighths.
    private MotionVector ReadVector(MotionVector baseVector)
    {
        int y = ReadVectorComponent(0);
        int x = ReadVectorComponent(19);
        return new MotionVector((short)(baseVector.X + (x * 2)), (short)(baseVector.Y + (y * 2)));
    }

    private int ReadVectorComponent(int offset)
    {
        const int IsLong = 0;
        const int Sign = 1;
        const int Short = 2;
        const int LongBits = 9;

        ref BoolDecoder header = ref _header;
        ReadOnlySpan<byte> p = _probabilities.MotionVectors.AsSpan(offset, 19);
        int value = 0;
        if (header.ReadBool(p[IsLong]) != 0)
        {
            for (int i = 0; i < 3; i++)
            {
                value |= header.ReadBool(p[LongBits + i]) << i;
            }

            for (int i = 9; i > 3; i--)
            {
                value |= header.ReadBool(p[LongBits + i]) << i;
            }

            // A long value is at least 8, so bit 3 is implied when nothing above it is set.
            if ((value & 0xfff0) == 0 || header.ReadBool(p[LongBits + 3]) != 0)
            {
                value |= 8;
            }
        }
        else if (header.ReadBool(p[Short]) == 0)
        {
            value = header.ReadBool(p[Short + 1]) == 0 ? header.ReadBool(p[Short + 2]) : 2 + header.ReadBool(p[Short + 3]);
        }
        else
        {
            value = header.ReadBool(p[Short + 4]) == 0 ? 4 + header.ReadBool(p[Short + 5]) : 6 + header.ReadBool(p[Short + 6]);
        }

        return value != 0 && header.ReadBool(p[Sign]) != 0 ? -value : value;
    }

    private void ClearContexts(int column, bool hasSecondOrder)
    {
        _aboveContext.AsSpan(column * 9, 8).Clear();
        _leftContext.AsSpan(0, 8).Clear();
        if (hasSecondOrder)
        {
            _aboveContext[(column * 9) + 8] = 0;
            _leftContext[8] = 0;
        }
    }

    // Section 13. Fills the dequantized coefficients and returns whether any block had a token.
    private bool ReadResidue(ref BoolDecoder tokens, int column, int segment, bool hasSecondOrder)
    {
        Span<byte> above = _aboveContext.AsSpan(column * 9, 9);
        Span<byte> left = _leftContext;
        ReadOnlySpan<short> factors = _dequantize.AsSpan(segment * 6, 6);
        Span<short> coefficients = _coefficients;
        coefficients.Clear();
        bool any = false;

        // Block types: 0 luma after a second-order block, 1 second order, 2 chroma, 3 luma with its own DC.
        int lumaType = 3;
        int first = 0;
        if (hasSecondOrder)
        {
            int end = ReadBlock(ref tokens, 1, above[8] + left[8], 0, factors[2], factors[3], coefficients.Slice(Y2 * 16, 16));
            above[8] = left[8] = (byte)(end > 0 ? 1 : 0);
            _ends[Y2] = (byte)end;
            any = end > 0;
            lumaType = 0;
            first = 1;
        }

        for (int i = 0; i < 16; i++)
        {
            ref byte a = ref above[i & 3];
            ref byte l = ref left[i >> 2];
            int end = ReadBlock(ref tokens, lumaType, a + l, first, factors[0], factors[1], coefficients.Slice(i * 16, 16));
            a = l = (byte)(end > first ? 1 : 0);
            _ends[i] = (byte)end;
            any |= end > first;
        }

        for (int i = 16; i < 24; i++)
        {
            // U blocks use contexts 4 and 5, V blocks 6 and 7.
            int plane = i < 20 ? 4 : 6;
            ref byte a = ref above[plane + (i & 1)];
            ref byte l = ref left[plane + ((i >> 1) & 1)];
            int end = ReadBlock(ref tokens, 2, a + l, 0, factors[4], factors[5], coefficients.Slice(i * 16, 16));
            a = l = (byte)(end > 0 ? 1 : 0);
            _ends[i] = (byte)end;
            any |= end > 0;
        }

        return any;
    }

    // Reads one block's tokens (section 13.2) and returns the position after the last one, or the first position if there are none.
    private int ReadBlock(ref BoolDecoder tokens, int type, int context, int first, int dcFactor, int acFactor, Span<short> block)
    {
        ReadOnlySpan<byte> probabilities = _probabilities.Coefficients.AsSpan(type * 264, 264);
        ReadOnlySpan<byte> bands = Tables.CoefficientBands;
        int i = first;
        ReadOnlySpan<byte> p = probabilities.Slice((bands[i] * 33) + (context * 11), 11);
        if (tokens.ReadBool(p[0]) == 0)
        {
            return i;
        }

        while (true)
        {
            // After a zero there can be no end of block, so the first branch is not coded.
            while (tokens.ReadBool(p[1]) == 0)
            {
                if (++i == 16)
                {
                    return 16;
                }

                p = probabilities.Slice(bands[i] * 33, 11);
            }

            int value;
            int next = 2;
            if (tokens.ReadBool(p[2]) == 0)
            {
                value = 1;
                next = 1;
            }
            else if (tokens.ReadBool(p[3]) == 0)
            {
                value = tokens.ReadBool(p[4]) == 0 ? 2 : 3 + tokens.ReadBool(p[5]);
            }
            else if (tokens.ReadBool(p[6]) == 0)
            {
                if (tokens.ReadBool(p[7]) == 0)
                {
                    value = 5 + tokens.ReadBool(159);
                }
                else
                {
                    value = 7 + (2 * tokens.ReadBool(165));
                    value += tokens.ReadBool(145);
                }
            }
            else
            {
                int high = tokens.ReadBool(p[8]);
                int category = (2 * high) + tokens.ReadBool(p[9 + high]);
                ReadOnlySpan<byte> extra = category switch
                {
                    0 => Tables.Category3,
                    1 => Tables.Category4,
                    2 => Tables.Category5,
                    _ => Tables.Category6,
                };
                value = 0;
                foreach (byte probability in extra)
                {
                    value = (value << 1) | tokens.ReadBool(probability);
                }

                value += 3 + (8 << category);
            }

            if (tokens.ReadFlag())
            {
                value = -value;
            }

            block[Tables.ZigZag[i]] = (short)(value * (i > 0 ? acFactor : dcFactor));
            if (++i == 16)
            {
                return 16;
            }

            p = probabilities.Slice((bands[i] * 33) + (next * 11), 11);
            if (tokens.ReadBool(p[0]) == 0)
            {
                return i;
            }
        }
    }

    // Sections 12, 14 and 18.
    private void Reconstruct(in Picture picture, in MacroblockInfo info, int index, int column, int row, bool coded)
    {
        VideoPlaneLayout luma = picture.LumaLayout;
        VideoPlaneLayout chroma = picture.ChromaLayout;
        int y = luma.Origin + (row * 16 * luma.Stride) + (column * 16);
        int c = chroma.Origin + (row * 8 * chroma.Stride) + (column * 8);
        Span<short> coefficients = _coefficients;

        if (coded && info.Mode is not (MacroblockMode.Subblocks or MacroblockMode.Split) && _ends[Y2] > 0)
        {
            Transforms.InverseWalshHadamard(coefficients.Slice(Y2 * 16, 16), coefficients);
        }

        if (info.Reference == Intra)
        {
            bool hasAbove = row > 0;
            bool hasLeft = column > 0;
            if (info.Mode != MacroblockMode.Subblocks)
            {
                IntraPrediction.PredictBlock(picture.Y, y, luma.Stride, 16, info.Mode, hasAbove, hasLeft);
            }
            else
            {
                for (int i = 0; i < 16; i++)
                {
                    int at = y + ((i >> 2) * 4 * luma.Stride) + ((i & 3) * 4);

                    // Right-hand subblocks below the first row take the samples above the macroblock (section 12.3).
                    int aboveRight = (i & 3) == 3 ? y - luma.Stride + 16 : at - luma.Stride + 4;
                    ulong modes = i < 8 ? info.SubblockModes : info.MoreSubblockModes;
                    IntraPrediction.PredictSubblock(picture.Y, at, luma.Stride, aboveRight, (SubblockMode)(byte)(modes >> ((i & 7) * 8)));
                    if (coded)
                    {
                        AddResidue(i, picture.Y, at, luma.Stride);
                    }
                }
            }

            IntraPrediction.PredictBlock(picture.U, c, chroma.Stride, 8, info.ChromaMode, hasAbove, hasLeft);
            IntraPrediction.PredictBlock(picture.V, c, chroma.Stride, 8, info.ChromaMode, hasAbove, hasLeft);
        }
        else
        {
            PredictInter(picture, info, index, column, row);
        }

        if (!coded)
        {
            return;
        }

        if (info.Mode != MacroblockMode.Subblocks)
        {
            for (int i = 0; i < 16; i++)
            {
                AddResidue(i, picture.Y, y + ((i >> 2) * 4 * luma.Stride) + ((i & 3) * 4), luma.Stride);
            }
        }

        for (int i = 0; i < 4; i++)
        {
            int at = c + ((i >> 1) * 4 * chroma.Stride) + ((i & 1) * 4);
            AddResidue(16 + i, picture.U, at, chroma.Stride);
            AddResidue(20 + i, picture.V, at, chroma.Stride);
        }
    }

    private void AddResidue(int block, Span<byte> plane, int at, int stride)
    {
        ReadOnlySpan<short> coefficients = _coefficients.AsSpan(block * 16, 16);
        if (_ends[block] > 1)
        {
            Transforms.AddInverseDct(coefficients, plane, at, stride);
        }
        else if (coefficients[0] != 0)
        {
            Transforms.AddDc(coefficients[0], plane, at, stride);
        }
    }

    private void PredictInter(in Picture picture, in MacroblockInfo info, int index, int column, int row)
    {
        VideoFrame reference = info.Reference == Last ? _last! : info.Reference == Golden ? _golden! : _altRef!;
        Picture source = new(reference);
        VideoPlaneLayout luma = picture.LumaLayout;
        VideoPlaneLayout chroma = picture.ChromaLayout;
        ReadOnlySpan<MotionVector> vectors = _vectors.AsSpan(index * 16, 16);
        bool bilinear = _version != 0;

        // Version 3 has no chroma sub-sample positions (section 18.1).
        int mask = _version == 3 ? ~7 : ~0;
        bool split = info.Mode == MacroblockMode.Split;

        if (!split)
        {
            MotionVector v = vectors[0];
            InterPrediction.Predict(source.Y, luma, picture.Y, column * 16, row * 16, 16, 16, v.X, v.Y, bilinear);
        }
        else
        {
            for (int i = 0; i < 16; i++)
            {
                MotionVector v = vectors[i];
                InterPrediction.Predict(source.Y, luma, picture.Y, (column * 16) + ((i & 3) * 4), (row * 16) + ((i >> 2) * 4), 4, 4, v.X, v.Y, bilinear);
            }
        }

        // Each 4x4 chroma block takes the average of the vectors of the four luma blocks over it.
        int size = split ? 4 : 8;
        for (int i = 0; i < 4; i += split ? 1 : 4)
        {
            int first = ((i >> 1) * 8) + ((i & 1) * 2);
            int x = Average(vectors[first].X + vectors[first + 1].X + vectors[first + 4].X + vectors[first + 5].X) & mask;
            int y = Average(vectors[first].Y + vectors[first + 1].Y + vectors[first + 4].Y + vectors[first + 5].Y) & mask;
            int left = (column * 8) + ((i & 1) * 4);
            int top = (row * 8) + ((i >> 1) * 4);
            InterPrediction.Predict(source.U, chroma, picture.U, left, top, size, size, x, y, bilinear);
            InterPrediction.Predict(source.V, chroma, picture.V, left, top, size, size, x, y, bilinear);
        }

        // Rounds halves away from zero.
        static int Average(int sum) => (sum + (sum < 0 ? -4 : 4)) / 8;
    }

    private int FilterLevelOf(in MacroblockInfo info)
    {
        // A frame level of zero switches the filter off, whatever the segments say (section 15).
        if (_filterLevel == 0)
        {
            return 0;
        }

        int level = _filterLevel;
        if (_segmentation)
        {
            level = Math.Clamp(_segmentValuesAbsolute ? _segmentFilterLevel[info.Segment] : level + _segmentFilterLevel[info.Segment], 0, 63);
        }

        if (_filterDeltas)
        {
            level += _referenceDelta[info.Reference];
            if (info.Reference == Intra)
            {
                level += info.Mode == MacroblockMode.Subblocks ? _modeDelta[0] : 0;
            }
            else
            {
                level += _modeDelta[info.Mode == MacroblockMode.Zero ? 1 : info.Mode == MacroblockMode.Split ? 3 : 2];
            }
        }

        return Math.Clamp(level, 0, 63);
    }

    private struct MacroblockInfo
    {
        public ulong SubblockModes;
        public ulong MoreSubblockModes;
        public MacroblockMode Mode;
        public MacroblockMode ChromaMode;
        public byte Reference;
        public byte Segment;
        public byte FilterLevel;
        public bool FilterInside;

        public readonly bool IsSplit => Reference != Intra && Mode == MacroblockMode.Split;
    }

    /// <summary>A displacement in eighths of a luma sample.</summary>
    private readonly record struct MotionVector(short X, short Y)
    {
        public MotionVector Clamp(int minX, int maxX, int minY, int maxY) =>
            new((short)Math.Clamp(X, minX, maxX), (short)Math.Clamp(Y, minY, maxY));
    }

    private readonly ref struct Picture(VideoFrame frame)
    {
        public Span<byte> Y { get; } = frame.GetPlane(VideoPlane.Y);

        public Span<byte> U { get; } = frame.GetPlane(VideoPlane.U);

        public Span<byte> V { get; } = frame.GetPlane(VideoPlane.V);

        public VideoPlaneLayout LumaLayout { get; } = frame.GetLayout(VideoPlane.Y);

        public VideoPlaneLayout ChromaLayout { get; } = frame.GetLayout(VideoPlane.U);
    }
}
