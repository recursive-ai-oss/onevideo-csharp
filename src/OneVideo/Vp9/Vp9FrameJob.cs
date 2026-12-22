namespace RecursiveAI.OneVideo.Vp9;

/// <summary>Fixed blocks of coefficient storage, shared by the segments of the frames in flight. Thread-safe.</summary>
internal sealed class Vp9TokenPool
{
    public const int ChunkLength = 8192;

    /// <summary>The room a transform block may need: its count and up to 1024 coefficients.</summary>
    public const int Reserve = 1025;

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

/// <summary>
/// What parsing hands to reconstruction for one superblock row of one tile column: the blocks in decoding order, each
/// <c>miRow | miColumn &lt;&lt; 14 | <see cref="Coded"/></c>, and for every transform block of the coded ones a count followed
/// by that many coefficients, each <c>position | value &lt;&lt; 10</c>, not yet dequantized. The counts and coefficients fill a
/// chain of chunks: whoever writes or reads them goes to the next chunk before a transform block when fewer than
/// <see cref="Vp9TokenPool.Reserve"/> places are left.
/// </summary>
internal sealed class Vp9Segment
{
    public const int Coded = 1 << 28;

    public int[] Blocks = [];
    public int BlockCount;
    public int[][] Chunks = new int[4][];
    public int ChunkCount;

    /// <summary>The places used in the last chunk.</summary>
    public int TokenCount;

    public void Clear(Vp9TokenPool pool)
    {
        for (int i = 0; i < ChunkCount; i++)
        {
            pool.Return(Chunks[i]);
            Chunks[i] = null!;
        }

        ChunkCount = 0;
        BlockCount = 0;
        TokenCount = 0;
    }

    /// <summary>Makes room for the most blocks a superblock row can have, 64 to each superblock of its width.</summary>
    public void Reserve(int superblocks)
    {
        if (Blocks.Length < 64 * superblocks)
        {
            Blocks = new int[64 * superblocks];
        }
    }

    public void AddBlock(int block) => Blocks[BlockCount++] = block;

    /// <summary>The chunk to write one transform block into, from <see cref="TokenCount"/>.</summary>
    public int[] ReserveTokens(Vp9TokenPool pool)
    {
        if (ChunkCount == 0 || Vp9TokenPool.ChunkLength - TokenCount < Vp9TokenPool.Reserve)
        {
            if (ChunkCount == Chunks.Length)
            {
                Array.Resize(ref Chunks, Chunks.Length * 2);
            }

            Chunks[ChunkCount++] = pool.Take();
            TokenCount = 0;
        }

        return Chunks[ChunkCount - 1];
    }
}

/// <summary>
/// One frame on its way through parsing, reconstruction and the loop filter. Jobs are reused: <see cref="Generation"/> tells a
/// later frame whether the job that was producing one of its references is still doing so.
/// </summary>
internal sealed class Vp9FrameJob
{
    public readonly Vp9FrameHeader Header = new();
    public readonly Vp9Plane[] Planes = new Vp9Plane[3];
    public readonly Vp9Reference[] References = [new(), new(), new()];
    public readonly VideoFrame?[] ReferenceFrames = new VideoFrame?[3];
    public readonly Vp9FrameJob?[] ReferenceJobs = new Vp9FrameJob?[3];
    public readonly int[] ReferenceGenerations = new int[3];
    public VideoFrame? Target;
    public Vp9OutputEntry? Entry;
    public int Generation;

    public byte[] Data = [];
    public int CompressedStart;
    public int[] TileStarts = [];
    public int[] TileSizes = [];

    public int MiColumns;
    public int MiRows;
    public int SuperblockRows;
    public int SuperblockColumns;
    public int TileColumns;
    public int FilterChunks;
    public bool UsePreviousMvs;
    public bool ClearSegments;
    public Vp9ModeInfo[] Info = [];
    public readonly byte[] FilterLevels = new byte[Vp9LoopFilter.LevelsLength];

    public Vp9Segment[] Segments = [];

    /// <summary>For each superblock row, tile column and reference: the superblock rows of the reference that must be final.</summary>
    public int[] ReferenceRows = [];

    // Progress, all guarded by the decoder's lock.
    public bool BeginTaken;
    public bool Begun;
    public bool EndTaken;
    public bool Parsed;
    public int[] ParsedRows = [];
    public int[] ReconstructedRows = [];
    public bool[] ParseBusy = [];
    public bool[] ReconstructBusy = [];
    public int[] FilteredChunks = [];
    public bool[] FilterBusy = [];

    /// <summary>Superblock rows from the top whose samples will not change again.</summary>
    public int FinalRows;

    public int Running;

    // Written by the parsing of one tile column each, read once parsing has ended.
    public Exception?[] Errors = [];
    public Exception? Error;

    /// <summary>A fault of the decoder itself in one of the job's units.</summary>
    public Exception? Fault;

    public ref int ReferenceRow(int row, int column, int reference) => ref ReferenceRows[(((row * TileColumns) + column) * 3) + reference];

    public Vp9Segment Segment(int row, int column) => Segments[(row * TileColumns) + column];

    /// <summary>Sizes the arrays for the header's picture and clears the progress.</summary>
    public void Prepare()
    {
        MiColumns = Header.MiColumns;
        MiRows = Header.MiRows;
        SuperblockRows = (MiRows + 7) >> 3;
        SuperblockColumns = (MiColumns + 7) >> 3;
        TileColumns = 1 << Header.TileColumnsLog2;
        FilterChunks = (SuperblockColumns + Vp9LoopFilter.ChunkSuperblocks - 1) / Vp9LoopFilter.ChunkSuperblocks;

        if (Info.Length < MiColumns * MiRows)
        {
            Info = new Vp9ModeInfo[MiColumns * MiRows];
        }

        int segments = SuperblockRows * TileColumns;
        if (Segments.Length < segments)
        {
            int before = Segments.Length;
            Array.Resize(ref Segments, segments);
            for (int i = before; i < segments; i++)
            {
                Segments[i] = new Vp9Segment();
            }

            ReferenceRows = new int[segments * 3];
        }

        // A tile column is at most one superblock wider than an even share.
        int widest = Math.Min(SuperblockColumns, (SuperblockColumns >> Header.TileColumnsLog2) + 1);
        for (int i = 0; i < segments; i++)
        {
            Segments[i].Reserve(widest);
        }

        if (ParsedRows.Length < TileColumns)
        {
            ParsedRows = new int[TileColumns];
            ReconstructedRows = new int[TileColumns];
            ParseBusy = new bool[TileColumns];
            ReconstructBusy = new bool[TileColumns];
            Errors = new Exception?[TileColumns];
        }

        if (FilteredChunks.Length < SuperblockRows)
        {
            FilteredChunks = new int[SuperblockRows];
            FilterBusy = new bool[SuperblockRows];
        }

        Array.Clear(ReferenceRows);
        Array.Clear(ParsedRows);
        Array.Clear(ReconstructedRows);
        Array.Clear(ParseBusy);
        Array.Clear(ReconstructBusy);
        Array.Clear(FilteredChunks);
        Array.Clear(FilterBusy);
        Array.Clear(Errors);
        Error = null;
        Fault = null;
        BeginTaken = Begun = EndTaken = Parsed = false;
        FinalRows = 0;
        Running = 0;
    }
}

/// <summary>What one packet will give: its picture, once every frame in the packet is decoded.</summary>
internal sealed class Vp9OutputEntry
{
    public VideoFrame? Frame;
    public bool Discard;

    public TimeSpan Timestamp;

    /// <summary>The packet belongs to a stream with alpha, whose last key frame up to it is <see cref="AlphaKey"/>.</summary>
    public bool HasAlpha;
    public long AlphaKey;

    /// <summary>The picture is one shown again from a reference slot.</summary>
    public bool Repeat;

    /// <summary>The packet's number, and that of the last packet up to it with a key frame.</summary>
    public long Packet;
    public long KeyPacket;

    /// <summary>Frames of this packet still being decoded.</summary>
    public int Pending;

    public Exception? Error;

    // A shown picture that an earlier packet's frame is still decoding.
    public Vp9FrameJob? Waits;
    public int WaitsGeneration;

    public bool Ready => Pending == 0 && (Waits is null || Waits.Generation != WaitsGeneration);
}
