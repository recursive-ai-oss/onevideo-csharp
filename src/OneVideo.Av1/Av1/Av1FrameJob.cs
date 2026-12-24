using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RecursiveAI.OneVideo.Av1.PostFilter;

namespace RecursiveAI.OneVideo.Av1;

/// <summary>Fixed blocks of storage for what parsing hands to reconstruction, shared by the frames in flight. Thread-safe.</summary>
internal sealed class Av1ChunkPool
{
    public const int ChunkLength = 16384;

    /// <summary>The most one reservation may use: a transform block's header and coefficients, or a block's colour map.</summary>
    public const int Reserve = 1040;

    private readonly Lock _lock = new();
    private readonly Stack<int[]> _chunks = new(256);

    public int[] Take()
    {
        lock (_lock)
        {
            if (_chunks.TryPop(out int[]? chunk))
            {
                return chunk;
            }
        }

        return new int[ChunkLength];
    }

    public void Return(int[] chunk)
    {
        lock (_lock)
        {
            _chunks.Push(chunk);
        }
    }
}

/// <summary>What reconstruction needs of a block beyond its <see cref="BlockInfo"/>.</summary>
internal struct Av1BlockRecord
{
    public ushort MiRow;
    public ushort MiCol;
    public byte MiSize;
    public byte SegmentId;
    public byte TxSize;
    public bool Lossless;
    public byte MotionMode;
    public byte CompoundType;
    public byte MaskType;
    public bool InterIntra;
    public byte InterIntraMode;
    public bool WedgeInterIntra;
    public byte WedgeIndex;
    public byte WedgeSign;
    public sbyte AngleDeltaY;
    public sbyte AngleDeltaUv;
    public bool UseFilterIntra;
    public byte FilterIntraMode;
    public bool LocalValid;
    public short CflAlphaU;
    public short CflAlphaV;
    public Av1WarpParameters Warp;
}

[InlineArray(6)]
internal struct Av1WarpParameters
{
    private int _element;
}

/// <summary>
/// One superblock row of one tile as parsing leaves it, a stream in a chain of chunks: for each block in decoding order its
/// <see cref="Av1BlockRecord"/>, its colour maps and the dequantized coefficients of its transform blocks. Writer and reader go
/// to the next chunk before a reservation when fewer than <see cref="Av1ChunkPool.Reserve"/> places are left.
/// </summary>
internal sealed class Av1Segment
{
    public static readonly int RecordLength = (Unsafe.SizeOf<Av1BlockRecord>() + 3) / 4;

    public int BlockCount;
    public int[][] Chunks = new int[4][];
    public int ChunkCount;

    /// <summary>The places used in the last chunk.</summary>
    public int Used;

    public void Add(in Av1BlockRecord record, Av1ChunkPool pool)
    {
        int[] chunk = ReserveSpace(pool);
        Unsafe.WriteUnaligned(ref MemoryMarshal.AsBytes(chunk.AsSpan(Used, RecordLength))[0], record);
        Used += RecordLength;
        BlockCount++;
    }

    /// <summary>The chunk to write into, from <see cref="Used"/>.</summary>
    public int[] ReserveSpace(Av1ChunkPool pool)
    {
        if (ChunkCount == 0 || Av1ChunkPool.ChunkLength - Used < Av1ChunkPool.Reserve)
        {
            if (ChunkCount == Chunks.Length)
            {
                Array.Resize(ref Chunks, Chunks.Length * 2);
            }

            Chunks[ChunkCount++] = pool.Take();
            Used = 0;
        }

        return Chunks[ChunkCount - 1];
    }

    public void Clear(Av1ChunkPool pool)
    {
        for (int i = 0; i < ChunkCount; i++)
        {
            pool.Return(Chunks[i]);
            Chunks[i] = null!;
        }

        ChunkCount = 0;
        BlockCount = 0;
        Used = 0;
    }
}

/// <summary>Reads a segment's chunks in the order they were written.</summary>
internal struct Av1SegmentReader
{
    private Av1Segment _segment;
    private int _chunk;

    public int Position;

    public Av1SegmentReader(Av1Segment segment)
    {
        _segment = segment;
        _chunk = -1;
        Position = 0;
    }

    public int[] ReserveSpace()
    {
        if (_chunk < 0 || Av1ChunkPool.ChunkLength - Position < Av1ChunkPool.Reserve)
        {
            _chunk++;
            Position = 0;
        }

        return _segment.Chunks[_chunk];
    }

    public Av1BlockRecord ReadRecord()
    {
        int[] chunk = ReserveSpace();
        Av1BlockRecord record = Unsafe.ReadUnaligned<Av1BlockRecord>(
            ref MemoryMarshal.AsBytes(chunk.AsSpan(Position, Av1Segment.RecordLength))[0]);
        Position += Av1Segment.RecordLength;
        return record;
    }
}

/// <summary>One picture on its way out: a frame to show, or a decoded frame whose error must be reported.</summary>
internal sealed class Av1Output
{
    public RefPicture Picture = null!;

    /// <summary>Null for the entry that reports a decoded frame's error.</summary>
    public VideoFrame? Frame;

    /// <summary>A key frame: after an error, decoding can go on from here.</summary>
    public bool StartsAfresh;

    /// <summary>Which packet it came in.</summary>
    public long Packet;

    /// <summary>The order the entries were made in: less than a frame's error entry means made before that frame.</summary>
    public long Serial;

    /// <summary>
    /// A frame held back that a later one replaced while frames were still unchecked: given out only if one of them turns out
    /// to be damaged.
    /// </summary>
    public bool Superseded;

    public TimeSpan Timestamp;
    public TimeSpan Duration;
    public FilmGrainParams Grain;
    public int Matrix;

    /// <summary>The film grain being added to <see cref="Frame"/>, or null.</summary>
    public Av1GrainJob? GrainJob;
}

/// <summary>
/// One frame on its way through parsing, reconstruction and the filters. The calling thread fills it from the frame header and
/// the tile groups; from then on the progress fields are guarded by the decoder's lock. Jobs are reused.
/// </summary>
internal sealed partial class Av1FrameJob
{
    public readonly FrameHeader Header = new();
    public readonly FrameBlocks Blocks = new();
    public readonly ushort[] FrameCdfs = new ushort[Av1Cdf.Length];
    public readonly ushort[] SavedCdfs = new ushort[Av1Cdf.Length];
    public SequenceHeader Sequence = null!;

    // The references of an inter frame by ref_frame - 1, the one the frame takes its state from, and the frame's own.
    public readonly RefPicture?[] References = new RefPicture?[7];
    public RefPicture? Primary;
    public RefPicture? PreviousSegments;
    public RefPicture Picture = null!;

    /// <summary>The references whose motion vectors the frame keeps, one bit each.</summary>
    public int KeptReferences;

    /// <summary>The references whose motion vectors the frame projects, one bit each by ref_frame - 1.</summary>
    public int MotionSources;

    // The decoded frame and what each filter writes; a stage that does not run shares the frame before it.
    public VideoFrame? Current;
    public VideoFrame? Cdef;
    public VideoFrame? UpscaledCurrent;
    public VideoFrame? UpscaledCdef;
    public VideoFrame? Restored;

    public byte[] Data = [];
    public int DataLength;
    public int[] TileOffsets = [];
    public int[] TileSizes = [];

    public int Tiles;
    public int SuperblockRows;
    public int Bands;
    public int Stripes;
    public bool UseDeblock;
    public bool UseCdef;
    public bool UseEnhance;

    public Av1Segment[] Segments = [];

    /// <summary>For each superblock row, tile column and reference: the luma rows of the reference that must be final.</summary>
    public int[] ReferenceRows = [];

    public bool[] Skips = [];

    // Per tile.
    public TileDecoder?[] Parsers = [];
    public int[] ParsedRows = [];
    public int[] ReconstructedRows = [];
    public bool[] ParseBusy = [];
    public bool[] ReconstructBusy = [];

    public bool BeginTaken;
    public bool Begun;
    public bool EndTaken;

    // Bands are rows of 64 luma samples. The counts are of leading ones that are done.
    public int[] ReconstructedTiles = [];
    public int ReconstructedBands;
    public int DeblockedBands;
    public bool DeblockBusy;
    public int EnhanceNext;
    public int EnhancedBands;
    public bool[] Enhanced = [];
    public int RestoreNext;
    public int RestoredStripes;
    public bool[] RestoredStripe = [];

    public int Running;

    /// <summary>Why the frame cannot be decoded; the units still to run then do nothing.</summary>
    public Exception? Fault;

    public bool UseRestoration => Header.UsesLr;

    public int SuperblockSize4 => Sequence.Use128x128Superblock ? 32 : 16;

    public int Columns => Header.TileCols;

    // The tile's first superblock row and how many it has.
    public int FirstRow(int tile) => Header.MiRowStarts[tile / Columns] / SuperblockSize4;

    public int RowCount(int tile) =>
        (Header.MiRowStarts[(tile / Columns) + 1] - Header.MiRowStarts[tile / Columns] + SuperblockSize4 - 1) / SuperblockSize4;

    public Av1Segment Segment(int row, int column) => Segments[(row * Columns) + column];

    public RefPicture Reference(int refFrame) => References[refFrame - Av1Constants.LastFrame]!;

    public int RelativeDistance(int a, int b)
    {
        if (!Sequence.EnableOrderHint)
        {
            return 0;
        }

        int diff = a - b;
        int m = 1 << (Sequence.OrderHintBits - 1);
        return (diff & (m - 1)) - (diff & m);
    }

    public int RelativeDistanceTo(int refFrame) => RelativeDistance(Header.OrderHints[refFrame], Header.OrderHint);

    /// <summary>Sizes the arrays for the header's picture and clears the progress.</summary>
    public void Prepare()
    {
        FrameHeader h = Header;
        Tiles = h.TileCols * h.TileRows;
        SuperblockRows = (h.MiRows + SuperblockSize4 - 1) / SuperblockSize4;
        Bands = (h.MiRows + 15) >> 4;
        Stripes = LoopRestoration.StripeCount(h.FrameHeight);
        UseDeblock = h.LoopFilterLevel[0] != 0 || h.LoopFilterLevel[1] != 0;
        UseCdef = h.CdefBits != 0 || h.CdefYPriStrength[0] != 0 || h.CdefYSecStrength[0] != 0 || h.CdefUvPriStrength[0] != 0
            || h.CdefUvSecStrength[0] != 0;
        UseEnhance = UseCdef || h.UseSuperres;

        if (ParsedRows.Length < Tiles)
        {
            TileOffsets = new int[Tiles];
            TileSizes = new int[Tiles];
            Parsers = new TileDecoder?[Tiles];
            ParsedRows = new int[Tiles];
            ReconstructedRows = new int[Tiles];
            ParseBusy = new bool[Tiles];
            ReconstructBusy = new bool[Tiles];
        }

        int segments = SuperblockRows * Columns;
        if (Segments.Length < segments)
        {
            int before = Segments.Length;
            Array.Resize(ref Segments, segments);
            for (int i = before; i < segments; i++)
            {
                Segments[i] = new Av1Segment();
            }

            ReferenceRows = new int[segments * 7];
        }

        if (ReconstructedTiles.Length < Math.Max(Bands, Stripes))
        {
            ReconstructedTiles = new int[Math.Max(Bands, Stripes)];
            Enhanced = new bool[Math.Max(Bands, Stripes)];
            RestoredStripe = new bool[Math.Max(Bands, Stripes)];
        }

        if (UseCdef && Skips.Length < h.MiCols * h.MiRows)
        {
            Skips = new bool[h.MiCols * h.MiRows];
        }

        Array.Clear(ReferenceRows);
        Array.Clear(ParsedRows);
        Array.Clear(ReconstructedRows);
        Array.Clear(ParseBusy);
        Array.Clear(ReconstructBusy);
        Array.Clear(ReconstructedTiles);
        Array.Clear(Enhanced);
        Array.Clear(RestoredStripe);
        BeginTaken = Begun = EndTaken = DeblockBusy = false;
        ReconstructedBands = DeblockedBands = EnhanceNext = EnhancedBands = RestoreNext = RestoredStripes = 0;
        Running = 0;
        DataLength = 0;
        Fault = null;
    }

    // What parsing needs before its tiles, from frames that have been parsed.
    public void Begin()
    {
        FrameHeader h = Header;
        // Only the frames that parsing waited for, so that what happens here does not depend on the number of threads. A frame
        // that predicts from another damaged one is decoded, and dropped on its way out: that one's error comes before it.
        for (int sources = MotionSources, i = 0; sources != 0; sources >>= 1, i++)
        {
            if ((sources & 1) != 0 && References[i]!.Error is not null)
            {
                Fault = RefPicture.ReferenceFailed;
                return;
            }
        }

        if (Primary is { } primary)
        {
            if (primary.Error is not null)
            {
                Fault = RefPicture.ReferenceFailed;
                return;
            }

            // load_cdfs( ) with the counters cleared.
            primary.Cdfs.CopyTo(FrameCdfs, 0);
            foreach (ushort position in Av1Cdf.CounterPositions)
            {
                FrameCdfs[position] = 0;
            }
        }

        Blocks.Prepare(h.MiCols, h.MiRows);
        for (int plane = 0; plane < Sequence.NumPlanes; plane++)
        {
            if (h.FrameRestorationType[plane] != Av1Constants.RestoreNone)
            {
                int subX = plane == 0 ? 0 : Sequence.SubsamplingX;
                int subY = plane == 0 ? 0 : Sequence.SubsamplingY;
                int unit = h.LoopRestorationSize[plane];
                int rows = Math.Max((((h.FrameHeight + subY) >> subY) + (unit >> 1)) / unit, 1);
                int cols = Math.Max((((h.UpscaledWidth + subX) >> subX) + (unit >> 1)) / unit, 1);
                Blocks.LrUnitRows[plane] = rows;
                Blocks.LrUnitCols[plane] = cols;
                if (Blocks.LrUnits[plane].Length < rows * cols)
                {
                    Blocks.LrUnits[plane] = new LoopRestorationUnit[rows * cols];
                }
            }
        }

        int count = h.MiCols * h.MiRows;
        if (PreviousSegments is { } previous)
        {
            Array.Copy(previous.SegmentIds, Blocks.PrevSegmentIds, count);
        }
        else
        {
            Array.Clear(Blocks.PrevSegmentIds, 0, count);
        }

        if (h.UseRefFrameMvs)
        {
            PrepareMotionField();
        }
    }

    // Before a superblock row of a tile is parsed: what nothing but the row itself reads, done with it so that the threads
    // share it and the next frame does not wait for one of them to do it all.
    public void BeginRow(int tile, int row)
    {
        RowArea(tile, row, out int top, out int bottom, out int left, out int right);
        FrameHeader h = Header;
        bool lastRow = bottom >= h.MiRows;
        bool lastColumn = right >= h.MiCols;
        Blocks.Clear(top, (lastRow ? Blocks.Rows : bottom) - top, left, (lastColumn ? Blocks.Stride : right) - left);
        if (h.UseRefFrameMvs)
        {
            EstimateMotionField(top >> 1, Math.Min(bottom, h.MiRows) >> 1, left >> 1, Math.Min(right, h.MiCols) >> 1);
        }
    }

    // What later frames take from the row's blocks (section 7.20).
    public void EndRow(int tile, int row)
    {
        RowArea(tile, row, out int top, out int bottom, out int left, out int right);
        FrameHeader h = Header;
        bottom = Math.Min(bottom, h.MiRows);
        right = Math.Min(right, h.MiCols);
        StoreMotionField(Picture, top, bottom, left, right);
        byte[] segments = h.SegmentationEnabled && !h.SegmentationUpdateMap ? Blocks.PrevSegmentIds : Blocks.SegmentIds;
        int stride = segments == Blocks.SegmentIds ? Blocks.Stride : h.MiCols;
        for (int y = top; y < bottom; y++)
        {
            segments.AsSpan((y * stride) + left, right - left).CopyTo(Picture.SegmentIds.AsSpan((y * h.MiCols) + left));
        }
    }

    // In 4x4 blocks; the bottom and right may lie past the frame.
    private void RowArea(int tile, int row, out int top, out int bottom, out int left, out int right)
    {
        FrameHeader h = Header;
        top = h.MiRowStarts[tile / Columns] + (row * SuperblockSize4);
        bottom = top + SuperblockSize4;
        left = h.MiColStarts[tile % Columns];
        right = h.MiColStarts[(tile % Columns) + 1];
    }

    // The CDFs later frames start from, once every tile is parsed.
    public void End() => (Header.DisableFrameEndUpdateCdf ? FrameCdfs : SavedCdfs).CopyTo(Picture.Cdfs, 0);
}
