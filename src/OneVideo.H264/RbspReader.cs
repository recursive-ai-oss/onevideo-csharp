using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// Reads an RBSP (clause 7.2). The buffer must have at least <see cref="Padding"/> zero bytes after the data, which lets the
/// reader look ahead without bounds tests; consuming past the end throws.
/// </summary>
internal struct RbspReader
{
    public const int Padding = 16;

    private byte[] _data;
    private int _end;
    private int _position;

    public RbspReader(byte[] data, int length)
    {
        _data = data;
        _end = length * 8;
        _position = 0;
    }

    public readonly byte[] Data => _data;

    public readonly int Length => _end / 8;

    public readonly int BitPosition => _position;

    /// <summary>Whether anything precedes the rbsp_trailing_bits() (clause 7.2, more_rbsp_data()).</summary>
    public readonly bool MoreRbspData => _position < StopBitPosition();

    public readonly int StopBitPosition()
    {
        for (int i = (_end / 8) - 1; i >= 0; i--)
        {
            if (_data[i] != 0)
            {
                return (i * 8) + 7 - BitOperations.TrailingZeroCount((uint)_data[i]);
            }
        }

        return 0;
    }

    /// <summary>The next 32 bits, left aligned.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly uint Peek32() =>
        (uint)((BinaryPrimitives.ReadUInt64BigEndian(_data.AsSpan(_position >> 3)) << (_position & 7)) >> 32);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Skip(int count)
    {
        _position += count;
        if (_position > _end)
        {
            ThrowEnd();
        }
    }

    /// <summary>Reads 0 to 32 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Bits(int count)
    {
        uint value = count == 0 ? 0 : Peek32() >> (32 - count);
        Skip(count);
        return value;
    }

    public bool Bit() => Bits(1) != 0;

    public void ByteAlign() => Skip(-_position & 7);

    /// <summary>ue(v), clause 9.1.</summary>
    public uint Ue()
    {
        int zeros = BitOperations.LeadingZeroCount(Peek32());
        if (zeros > 31)
        {
            throw new VideoDataException("Invalid or truncated Exp-Golomb code.");
        }

        Skip(zeros);
        return Bits(zeros + 1) - 1;
    }

    /// <summary>ue(v) that must not exceed <paramref name="max"/>.</summary>
    public int Ue(int max, string name)
    {
        uint value = Ue();
        return value <= (uint)max ? (int)value : throw new VideoDataException($"{name} is {value}, above {max}.");
    }

    /// <summary>se(v), clause 9.1.1.</summary>
    public int Se()
    {
        uint code = Ue();
        int magnitude = (int)((code >> 1) + (code & 1));
        return (code & 1) != 0 ? magnitude : -magnitude;
    }

    public int Se(int min, int max, string name)
    {
        int value = Se();
        return value >= min && value <= max ? value : throw new VideoDataException($"{name} is {value}, outside {min} to {max}.");
    }

    private static void ThrowEnd() => throw new VideoDataException("Unexpected end of a NAL unit.");
}
