using System.Numerics;
using System.Runtime.CompilerServices;

namespace RecursiveAI.OneVideo.Vp8;

/// <summary>
/// The boolean entropy decoder of RFC 6386 section 7, reading ahead up to eight bytes. Past the end of its partition it reads
/// zeros, so truncated data gives a wrong picture, never a fault.
/// </summary>
internal struct BoolDecoder
{
    private const int Exhausted = 0x40000000;

    private byte[] _data;
    private int _position;
    private int _end;
    private ulong _value; // the next bits, left aligned; the top byte is compared with the split
    private uint _range;
    private int _count; // loaded bits below the top byte

    /// <summary>Starts on <c>data[start..end]</c>, which the caller has validated.</summary>
    public void Initialize(byte[] data, int start, int end)
    {
        _data = data;
        _position = start;
        _end = end;
        _value = 0;
        _range = 255;
        _count = -8;
        Fill();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadBool(int probability)
    {
        uint split = 1 + (((_range - 1) * (uint)probability) >> 8);
        if (_count < 0)
        {
            Fill();
        }

        ulong bigSplit = (ulong)split << 56;
        int result;
        if (_value >= bigSplit)
        {
            _range -= split;
            _value -= bigSplit;
            result = 1;
        }
        else
        {
            _range = split;
            result = 0;
        }

        int shift = BitOperations.LeadingZeroCount(_range) - 24;
        _range <<= shift;
        _value <<= shift;
        _count -= shift;
        return result;
    }

    public bool ReadFlag() => ReadBool(128) != 0;

    public int ReadLiteral(int bits)
    {
        int value = 0;
        while (bits-- > 0)
        {
            value = (value << 1) | ReadBool(128);
        }

        return value;
    }

    /// <summary>A magnitude followed by a sign bit.</summary>
    public int ReadSigned(int bits)
    {
        int magnitude = ReadLiteral(bits);
        return ReadFlag() ? -magnitude : magnitude;
    }

    /// <summary>A flag, then <see cref="ReadSigned"/> if it is set; zero otherwise.</summary>
    public int ReadOptionalSigned(int bits) => ReadFlag() ? ReadSigned(bits) : 0;

    private void Fill()
    {
        while (_count <= 48 && _position < _end)
        {
            _value |= (ulong)_data[_position++] << (48 - _count);
            _count += 8;
        }

        if (_position >= _end && _count < 48)
        {
            _count = Exhausted;
        }
    }
}
