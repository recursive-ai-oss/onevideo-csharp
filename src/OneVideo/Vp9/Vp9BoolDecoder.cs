using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace RecursiveAI.OneVideo.Vp9;

/// <summary>
/// The boolean entropy decoder (VP9 specification 9.2). The window keeps BoolValue in its top eight bits with the following
/// bits of the stream below it; past the end of the data the stream reads as zeros.
/// </summary>
internal struct Vp9BoolDecoder
{
    private readonly byte[] _data;
    private readonly int _end;
    private int _position;
    private ulong _window;
    private int _bits;
    private uint _range;

    /// <param name="data">The buffer holding the partition, which starts at <paramref name="start"/>.</param>
    public Vp9BoolDecoder(byte[] data, int start, int length)
    {
        if (length <= 0)
        {
            throw new VideoDataException("An empty entropy coded partition.");
        }

        _data = data;
        _position = start;
        _end = start + length;
        _window = 0;
        _bits = 0;
        _range = 255;
        Fill();
        if (ReadBit())
        {
            throw new VideoDataException("Invalid marker bit.");
        }
    }

    /// <summary>A boolean that is zero with probability <paramref name="probability"/> / 256.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Read(int probability)
    {
        uint split = 1 + (((_range - 1) * (uint)probability) >> 8);
        ulong bigSplit = (ulong)split << 56;
        bool result = _window >= bigSplit;
        if (result)
        {
            _range -= split;
            _window -= bigSplit;
        }
        else
        {
            _range = split;
        }

        int shift = BitOperations.LeadingZeroCount(_range) - 24;
        _range <<= shift;
        _window <<= shift;
        _bits -= shift;
        if (_bits < 8)
        {
            Fill();
        }

        return result;
    }

    public bool ReadBit() => Read(128);

    public int ReadLiteral(int count)
    {
        int value = 0;
        for (int i = 0; i < count; i++)
        {
            value = (value << 1) | (ReadBit() ? 1 : 0);
        }

        return value;
    }

    /// <summary>Decodes a tree coded value (VP9 specification 9.3.3) with one probability per inner node.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadTree(ReadOnlySpan<sbyte> tree, ReadOnlySpan<byte> probabilities)
    {
        int node = 0;
        do
        {
            node = tree[node + (Read(probabilities[node >> 1]) ? 1 : 0)];
        }
        while (node > 0);

        return -node;
    }

    // Tops the window up to at least 56 bits, several bytes at once while there are eight left to load.
    private void Fill()
    {
        if (_end - _position >= 8)
        {
            int bytes = (64 - _bits) >> 3;
            ulong next = BinaryPrimitives.ReadUInt64BigEndian(_data.AsSpan(_position));
            _window |= (next >> (64 - (bytes * 8))) << (64 - _bits - (bytes * 8));
            _position += bytes;
            _bits += bytes * 8;
            return;
        }

        while (_bits <= 56 && _position < _end)
        {
            _window |= (ulong)_data[_position++] << (56 - _bits);
            _bits += 8;
        }
    }
}
