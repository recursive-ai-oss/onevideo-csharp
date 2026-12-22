using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace RecursiveAI.OneVideo;

/// <summary>
/// Reads bits, most significant first, from a span. Reading past the end throws <see cref="VideoDataException"/>.
/// Pass it by <c>ref</c>: a copy has its own position.
/// </summary>
public ref struct BitReader
{
    private readonly ReadOnlySpan<byte> _data;
    private readonly long _length;
    private long _position;

    public BitReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _length = data.Length * 8L;
        _position = 0;
    }

    /// <summary>Bits consumed so far.</summary>
    public readonly long BitPosition => _position;

    public readonly long BitsRemaining => _length - _position;

    public readonly bool IsByteAligned => (_position & 7) == 0;

    /// <summary>The next <paramref name="count"/> bits (0 to 32) without consuming them; bits past the end read as zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly uint PeekBits(int count)
    {
        if ((uint)count > 32)
        {
            ThrowCount();
        }

        return count == 0 ? 0 : (uint)(Window() >> (64 - count));
    }

    /// <summary>Reads an unsigned value of 0 to 32 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint ReadBits(int count)
    {
        uint value = PeekBits(count);
        SkipBits(count);
        return value;
    }

    public bool ReadBit() => ReadBits(1) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SkipBits(long count)
    {
        // As unsigned, a negative count is larger than anything that remains.
        if ((ulong)count > (ulong)(_length - _position))
        {
            ThrowEnd();
        }

        _position += count;
    }

    /// <summary>Skips to the next byte boundary; does nothing when on one.</summary>
    public void ByteAlign() => _position = (_position + 7) & ~7L;

    /// <summary>The bytes not yet consumed. The reader must be byte aligned.</summary>
    public readonly ReadOnlySpan<byte> RemainingBytes()
    {
        if (!IsByteAligned)
        {
            throw new InvalidOperationException("The reader is not byte aligned.");
        }

        return _data[(int)(_position >> 3)..];
    }

    /// <summary>An unsigned Exp-Golomb code, <c>ue(v)</c> (H.264 clause 9.1).</summary>
    public uint ReadUnsignedExpGolomb()
    {
        int zeros = BitOperations.LeadingZeroCount(PeekBits(32));
        if (zeros > 31)
        {
            // Either the data ends here or the value does not fit 32 bits.
            throw new VideoDataException("Invalid or truncated Exp-Golomb code.");
        }

        SkipBits(zeros);
        return ReadBits(zeros + 1) - 1;
    }

    /// <summary>A signed Exp-Golomb code, <c>se(v)</c> (H.264 clause 9.1.1).</summary>
    public int ReadSignedExpGolomb()
    {
        uint code = ReadUnsignedExpGolomb();
        int magnitude = (int)((code >> 1) + (code & 1));
        return (code & 1) != 0 ? magnitude : -magnitude;
    }

    // The bits from the current position on, left aligned: at least 57 are meaningful unless the data ends first.
    private readonly ulong Window()
    {
        int index = (int)(_position >> 3);
        ulong window = 0;
        if (_data.Length - index >= 8)
        {
            window = BinaryPrimitives.ReadUInt64BigEndian(_data[index..]);
        }
        else
        {
            for (int i = index, shift = 56; i < _data.Length; i++, shift -= 8)
            {
                window |= (ulong)_data[i] << shift;
            }
        }

        return window << (int)(_position & 7);
    }

    private static void ThrowEnd() => throw new VideoDataException("Unexpected end of data.");

    private static void ThrowCount() => throw new ArgumentOutOfRangeException("count");
}
