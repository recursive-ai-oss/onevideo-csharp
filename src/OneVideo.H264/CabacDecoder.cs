using System.Numerics;
using System.Runtime.CompilerServices;

namespace RecursiveAI.OneVideo.H264;

/// <summary>The arithmetic decoding engine (clause 9.3.3.2) and its context variables.</summary>
/// <remarks>
/// <c>_value</c> holds codIOffset followed by <c>_bits</c> bits already fetched but not yet shifted in, so that a
/// renormalisation is a subtraction from <c>_bits</c>.
/// </remarks>
internal sealed class CabacDecoder
{
    private const int Contexts = 460;

    private readonly byte[] _states = new byte[Contexts];
    private byte[] _data = [];
    private int _end;
    private int _next;
    private ulong _value;
    private int _bits;
    private uint _range;

    /// <summary>Initialisation of the context variables (clause 9.3.1.1).</summary>
    public void InitContexts(SliceType type, int cabacInitIdc, int qp)
    {
        ReadOnlySpan<sbyte> table = Tables.CabacInit.Slice((type == SliceType.I ? 0 : 1 + cabacInitIdc) * Contexts * 2, Contexts * 2);
        for (int i = 0; i < Contexts; i++)
        {
            int pre = Math.Clamp(((table[2 * i] * Math.Clamp(qp, 0, 51)) >> 4) + table[(2 * i) + 1], 1, 126);
            _states[i] = (byte)(pre <= 63 ? (63 - pre) << 1 : ((pre - 64) << 1) | 1);
        }
    }

    /// <summary>Initialisation of the decoding engine (clause 9.3.1.2) at a byte offset into an RBSP.</summary>
    public void Start(byte[] data, int length, int offset)
    {
        _data = data;
        _end = length;
        _next = offset;
        _value = 0;
        _bits = -9;
        _range = 510;
        Refill();
    }

    /// <summary>The offset of the first byte after the arithmetic code word, once a terminate bin has ended it.</summary>
    public int BytePosition => _next - (_bits >> 3);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Refill()
    {
        // Reading beyond the data supplies zeros; a slice that keeps doing so has lost its end.
        uint word = 0;
        if (_next + 4 <= _end)
        {
            word = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(_next));
        }
        else
        {
            if (_next > _end + 16)
            {
                throw new VideoDataException("CABAC data ends early.");
            }

            for (int i = 0; i < 4; i++)
            {
                word = (word << 8) | (uint)(_next + i < _end ? _data[_next + i] : 0);
            }
        }

        _next += 4;
        _value = (_value << 32) | word;
        _bits += 32;
    }

    /// <summary>DecodeDecision (clause 9.3.3.2.1).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Decision(int context)
    {
        int state = _states[context];
        int index = state >> 1;
        int bin = state & 1;
        uint lps = Tables.RangeLps[(index * 4) + (int)((_range >> 6) & 3)];
        uint range = _range - lps;
        ulong scaled = (ulong)range << _bits;
        if (_value >= scaled)
        {
            _value -= scaled;
            range = lps;
            _states[context] = (byte)((Tables.TransitionLps[index] << 1) | (index == 0 ? bin ^ 1 : bin));
            bin ^= 1;
        }
        else
        {
            _states[context] = (byte)((Tables.TransitionMps[index] << 1) | bin);
        }

        // RenormD (clause 9.3.3.2.2).
        int shift = BitOperations.LeadingZeroCount(range) - 23;
        _range = range << shift;
        _bits -= shift;
        if (_bits < 0)
        {
            Refill();
        }

        return bin;
    }

    /// <summary>DecodeBypass (clause 9.3.3.2.3).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Bypass()
    {
        if (--_bits < 0)
        {
            Refill();
        }

        ulong scaled = (ulong)_range << _bits;
        if (_value >= scaled)
        {
            _value -= scaled;
            return 1;
        }

        return 0;
    }

    /// <summary>DecodeTerminate (clause 9.3.3.2.4).</summary>
    public int Terminate()
    {
        _range -= 2;
        if (_value >= (ulong)_range << _bits)
        {
            return 1;
        }

        int shift = BitOperations.LeadingZeroCount(_range) - 23;
        _range <<= shift;
        _bits -= shift;
        if (_bits < 0)
        {
            Refill();
        }

        return 0;
    }

    /// <summary>A k-th order Exp-Golomb suffix in bypass bins (clause 9.3.2.3).</summary>
    public int ExpGolombBypass(int k)
    {
        int value = 0;
        while (Bypass() != 0)
        {
            value += 1 << k;
            if (++k > 24)
            {
                throw new VideoDataException("A CABAC suffix is too long.");
            }
        }

        while (k > 0)
        {
            value += Bypass() << --k;
        }

        return value;
    }
}
