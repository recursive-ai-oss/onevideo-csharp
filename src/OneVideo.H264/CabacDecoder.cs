using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RecursiveAI.OneVideo.H264;

/// <summary>
/// The registers of the arithmetic decoding engine. <c>Value</c> holds codIOffset followed by <c>Bits</c> bits already fetched
/// but not yet shifted in, so that a renormalisation is a subtraction from <c>Bits</c>. A struct of its own, so that a loop
/// over many bins can keep a copy in registers.
/// </summary>
internal struct CabacEngine
{
    public ulong Value;
    public uint Range;
    public int Bits;
}

/// <summary>The arithmetic decoding engine (clause 9.3.3.2) and its context variables.</summary>
internal sealed class CabacDecoder
{
    private const int Contexts = 460;

    // rangeTabLPS by qCodIRangeIdx then packed state (pStateIdx and valMPS).
    private static readonly byte[] Lps = CreateLps();

    // The next packed state: at 128 + state after a most probable symbol, at 127 - state after a least probable one.
    private static readonly byte[] Next = CreateNext();

    private readonly byte[] _states = new byte[Contexts];
    private byte[] _data = [];
    private int _end;
    private int _next;

    /// <summary>The engine. A caller that copies it out must store the copy back before anything else decodes.</summary>
    public CabacEngine Engine;

    private static byte[] CreateLps()
    {
        byte[] table = new byte[4 * 128];
        for (int i = 0; i < table.Length; i++)
        {
            table[i] = Tables.RangeLps[(((i & 127) >> 1) * 4) + (i >> 7)];
        }

        return table;
    }

    private static byte[] CreateNext()
    {
        byte[] table = new byte[256];
        for (int state = 0; state < 128; state++)
        {
            (int index, int mps) = (state >> 1, state & 1);
            table[128 + state] = (byte)((Tables.TransitionMps[index] << 1) | mps);
            table[127 - state] = (byte)((Tables.TransitionLps[index] << 1) | (index == 0 ? mps ^ 1 : mps));
        }

        return table;
    }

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
        Engine = new CabacEngine { Range = 510, Bits = -9 };
        Refill(ref Engine.Value, ref Engine.Bits);
    }

    /// <summary>The offset of the first byte after the arithmetic code word, once a terminate bin has ended it.</summary>
    public int BytePosition => _next - (Engine.Bits >> 3);

    private uint NextWord()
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
        return word;
    }

    // Takes the two fields it changes rather than the engine, so that a local copy of the engine stays in registers.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Refill(ref ulong value, ref int bits)
    {
        value = (value << 32) | NextWord();
        bits += 32;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Renormalize(ref CabacEngine engine, uint range)
    {
        // RenormD (clause 9.3.3.2.2).
        int shift = BitOperations.LeadingZeroCount(range) - 23;
        engine.Range = range << shift;
        int bits = engine.Bits - shift;
        if (bits < 0)
        {
            ulong value = engine.Value;
            Refill(ref value, ref bits);
            engine.Value = value;
        }

        engine.Bits = bits;
    }

    /// <summary>DecodeDecision (clause 9.3.3.2.1).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Decision(ref CabacEngine engine, int context)
    {
        ref byte entry = ref _states[context];
        int state = entry;
        uint range = engine.Range;

        // Both tables are indexed by a packed state below 128, which is all that either ever holds.
        uint lps = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Lps), (nint)(((range & 0xc0) << 1) + (uint)state));
        range -= lps;
        ulong scaled = (ulong)range << engine.Bits;

        // All ones for the least probable symbol, without a branch on a bin that is hard to predict.
        int mask = (int)((long)(scaled - engine.Value - 1) >> 63);
        engine.Value -= scaled & (ulong)(long)mask;
        range ^= (range ^ lps) & (uint)mask;
        state ^= mask;
        entry = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Next), 128 + state);
        Renormalize(ref engine, range);
        return state & 1;
    }

    public int Decision(int context) => Decision(ref Engine, context);

    /// <summary>DecodeBypass (clause 9.3.3.2.3).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Bypass(ref CabacEngine engine)
    {
        if (--engine.Bits < 0)
        {
            ulong value = engine.Value;
            int bits = engine.Bits;
            Refill(ref value, ref bits);
            engine.Value = value;
            engine.Bits = bits;
        }

        ulong scaled = (ulong)engine.Range << engine.Bits;
        if (engine.Value >= scaled)
        {
            engine.Value -= scaled;
            return 1;
        }

        return 0;
    }

    public int Bypass() => Bypass(ref Engine);

    /// <summary>DecodeTerminate (clause 9.3.3.2.4).</summary>
    public int Terminate()
    {
        Engine.Range -= 2;
        if (Engine.Value >= (ulong)Engine.Range << Engine.Bits)
        {
            return 1;
        }

        Renormalize(ref Engine, Engine.Range);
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
