namespace RecursiveAI.OneVideo.Av1.PostFilter;

/// <summary>FrameRestorationType and LrType. The values are those of the specification.</summary>
internal enum LoopRestorationType : byte
{
    None = 0,
    Wiener = 1,
    SelfGuided = 2,

    /// <summary>A FrameRestorationType only: each unit says which filter it uses.</summary>
    Switchable = 3,
}

/// <summary>What the bitstream says about one restoration unit: LrType, LrWiener, LrSgrSet and LrSgrXqd.</summary>
internal readonly record struct LoopRestorationUnit
{
    /// <summary>LrType: None, Wiener or SelfGuided.</summary>
    public LoopRestorationType Type { get; init; }

    /// <summary>LrWiener[ 0 ], the three coded coefficients of the vertical filter.</summary>
    public (sbyte C0, sbyte C1, sbyte C2) Vertical { get; init; }

    /// <summary>LrWiener[ 1 ], the three coded coefficients of the horizontal filter.</summary>
    public (sbyte C0, sbyte C1, sbyte C2) Horizontal { get; init; }

    /// <summary>LrSgrSet, 0 to 15.</summary>
    public byte SgrSet { get; init; }

    /// <summary>LrSgrXqd[ 0 ], as section 5.11.58 leaves it (also when its radius is 0).</summary>
    public sbyte SgrXqd0 { get; init; }

    /// <summary>LrSgrXqd[ 1 ], as section 5.11.58 leaves it (also when its radius is 0).</summary>
    public sbyte SgrXqd1 { get; init; }
}

/// <summary>The loop restoration settings of one plane.</summary>
internal readonly record struct LoopRestorationPlane
{
    public LoopRestorationType FrameRestorationType { get; init; }

    /// <summary>LoopRestorationSize: 32, 64, 128 or 256 samples of this plane. Unused when the type is None.</summary>
    public int LoopRestorationSize { get; init; }

    /// <summary>
    /// The units in raster order: unit (unitRow, unitCol) is at <c>unitRow * UnitStride + unitCol</c>. Unused when the type
    /// is None.
    /// </summary>
    public ReadOnlyMemory<LoopRestorationUnit> Units { get; init; }

    public int UnitStride { get; init; }
}

/// <summary>Inputs of the loop restoration process (AV1 section 7.17).</summary>
internal readonly record struct LoopRestorationParams
{
    public required int UpscaledWidth { get; init; }

    public required int FrameHeight { get; init; }

    public required LoopRestorationPlane Y { get; init; }

    public LoopRestorationPlane U { get; init; }

    public LoopRestorationPlane V { get; init; }

    public LoopRestorationPlane this[VideoPlane plane] => plane switch
    {
        VideoPlane.Y => Y,
        VideoPlane.U => U,
        _ => V,
    };
}
