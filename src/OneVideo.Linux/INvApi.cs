namespace RecursiveAI.OneVideo.Linux;

/// <summary>A call into the driver that failed, or did not return.</summary>
internal sealed class NvException(string message, bool outOfMemory = false, bool hung = false) : Exception(message)
{
    public bool OutOfMemory { get; } = outOfMemory;

    /// <summary>The call never returned.</summary>
    public bool Hung { get; } = hung;
}

/// <summary>What the graphics card says it decodes of H.264 in 8-bit 4:2:0 (CUVIDDECODECAPS).</summary>
internal readonly record struct NvCaps(int MinWidth, int MinHeight, int MaxWidth, int MaxHeight, long MaxMacroblocks)
{
    public bool Takes(int codedWidth, int codedHeight) =>
        codedWidth >= MinWidth && codedWidth <= MaxWidth && codedHeight >= MinHeight && codedHeight <= MaxHeight
        && (long)((codedWidth + 15) / 16) * ((codedHeight + 15) / 16) <= MaxMacroblocks;
}

/// <summary>What the parser found the stream to be (CUVIDEOFORMAT). The numbers are the driver's and unchecked.</summary>
internal readonly record struct NvFormat(
    int Codec, int BitDepth, int ChromaFormat, int CodedWidth, int CodedHeight, int Left, int Top, int Right, int Bottom, int MinSurfaces);

/// <summary>A picture to show (CUVIDPARSERDISPINFO), unchecked.</summary>
internal readonly record struct NvDisplay(int Index, bool Progressive, bool TopFieldFirst, int RepeatFirstField, long Timestamp);

/// <summary>What the parser calls while it reads. An implementation must not throw: false stops the parsing.</summary>
internal interface INvSink
{
    /// <returns>The number of decode surfaces the parser is to use, or 0 to fail.</returns>
    int Sequence(in NvFormat format);

    bool Decode(int widthInMacroblocks, int heightInMacroblocks, int index, nint picture);

    bool Display(in NvDisplay display);
}

/// <summary>The driver's libraries.</summary>
internal interface INvApi
{
    /// <exception cref="NvException">There is no usable driver, or the card does not decode H.264.</exception>
    NvCaps Probe();

    /// <summary>A device for one decoder. It and all it does belong to the calling thread.</summary>
    /// <exception cref="NvException">It cannot be had.</exception>
    INvDevice Open(INvSink sink);
}

/// <summary>One parser and its decoder. Every member throws <see cref="NvException"/> when the driver refuses.</summary>
internal interface INvDevice : IDisposable
{
    /// <summary>Makes a new parser in place of the one there is, if any. The decoder stays.</summary>
    void CreateParser();

    /// <summary>Gives the parser one access unit, or the end of the stream. The sink is called before this returns.</summary>
    void Parse(ReadOnlySpan<byte> data, long timestamp, bool endOfStream);

    /// <summary>Makes a decoder for the checked format, in place of the one there is, if any.</summary>
    void CreateDecoder(in NvFormat format, int surfaces);

    void Decode(nint picture);

    /// <summary>Copies a picture of the decoder's size, NV12, into host memory.</summary>
    /// <returns>False when the card reports an error in decoding it.</returns>
    bool Copy(in NvDisplay display, Span<byte> luma, int lumaStride, Span<byte> chroma, int chromaStride);
}
