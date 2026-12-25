using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace RecursiveAI.OneVideo.Av1;

/// <summary>The symbol decoder of section 8.2: an arithmetic decoder over CDFs of up to 16 symbols that adapt as they are used.</summary>
/// <remarks>
/// <c>_window</c> holds the specification's SymbolValue above <c>_count</c> further bits of the stream, inverted as it is.
/// Past the end of the data the stream reads as zero bits.
/// </remarks>
internal struct SymbolDecoder
{
    private byte[] _data;
    private int _position;
    private int _end;
    private ulong _window;
    private int _count;
    private uint _range;
    private bool _update;

    public void Init(byte[] data, int offset, int size, bool disableCdfUpdate)
    {
        _data = data;
        _position = offset;
        _end = offset + size;
        _window = 0;
        _count = -15;
        _range = 1 << 15;
        _update = !disableCdfUpdate;
        Refill();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Refill()
    {
        while (_count <= 40)
        {
            uint next = _position < _end ? (uint)(_data[_position++] ^ 0xFF) : 0xFFu;
            _window = (_window << 8) | next;
            _count += 8;
        }
    }

    /// <summary>read_symbol(): <paramref name="cdf"/> holds N increasing values ending in 32768, then the adaptation counter.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public int ReadSymbol(Span<ushort> cdf)
    {
        int n = cdf.Length - 1;
        uint cur = _range;
        uint prev;
        int symbol = -1;
        uint value = (uint)(_window >> _count);
        do
        {
            symbol++;
            prev = cur;
            uint f = (uint)((1 << 15) - cdf[symbol]);
            cur = ((_range >> 8) * (f >> 6)) >> 1;
            cur += (uint)(4 * (n - symbol - 1));
        }
        while (value < cur && symbol < n - 1);

        Normalize(prev, cur);
        if (_update)
        {
            int count = cdf[n];
            int rate = 3 + (count > 15 ? 1 : 0) + (count > 31 ? 1 : 0) + Math.Min(BitOperations.Log2((uint)n), 2);
            if (n >= 8 && Vector128.IsHardwareAccelerated)
            {
                Adapt(cdf, n, symbol, rate);
            }
            else
            {
                for (int i = 0; i < n - 1; i++)
                {
                    int c = cdf[i];
                    cdf[i] = (ushort)(i < symbol ? c - (c >> rate) : c + ((32768 - c) >> rate));
                }
            }

            if (count < 32)
            {
                cdf[n] = (ushort)(count + 1);
            }
        }

        return symbol;
    }

    // The adaptation of 8 to 16 symbols, as the first eight values and the last eight. Where the two overlap both compute the
    // same from the same values. The value at n - 1 is 32768, which this leaves as it is.
    private static void Adapt(Span<ushort> cdf, int n, int symbol, int rate)
    {
        ref ushort first = ref MemoryMarshal.GetReference(cdf[..n]);
        ref ushort last = ref Unsafe.Add(ref first, n - 8);
        Vector128<ushort> a = Vector128.LoadUnsafe(ref first);
        Vector128<ushort> b = Vector128.LoadUnsafe(ref last);
        Vector128<ushort> index = Vector128.Create((ushort)0, 1, 2, 3, 4, 5, 6, 7);
        Vector128<ushort> chosen = Vector128.Create((ushort)symbol);
        Adapted(a, Vector128.LessThan(index, chosen), rate).StoreUnsafe(ref first);
        Adapted(b, Vector128.LessThan(index + Vector128.Create((ushort)(n - 8)), chosen), rate).StoreUnsafe(ref last);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Adapted(Vector128<ushort> values, Vector128<ushort> below, int rate) => Vector128.ConditionalSelect(
        below,
        values - Vector128.ShiftRightLogical(values, rate),
        values + Vector128.ShiftRightLogical(Vector128.Create((ushort)32768) - values, rate));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Normalize(uint prev, uint cur)
    {
        uint range = prev - cur;
        _window -= (ulong)cur << _count;
        int bits = 15 - BitOperations.Log2(range);
        _range = range << bits;
        _count -= bits;
        if (_count < 16)
        {
            Refill();
        }
    }

    /// <summary>read_bool(): a bit of even probability.</summary>
    public int ReadBool()
    {
        uint cur = ((_range >> 8) * ((1 << 14) >> 6) >> 1) + 4;
        uint value = (uint)(_window >> _count);
        if (value < cur)
        {
            Normalize(cur, 0);
            return 1;
        }

        Normalize(_range, cur);
        return 0;
    }

    public int ReadLiteral(int bits)
    {
        int x = 0;
        for (int i = 0; i < bits; i++)
        {
            x = (x << 1) | ReadBool();
        }

        return x;
    }
}
