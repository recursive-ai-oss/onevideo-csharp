using System.Numerics;

namespace RecursiveAI.OneVideo.H264;

/// <summary>A prefix code, looked up by the number of leading zeros and then by the bits that follow them.</summary>
internal sealed class Vlc
{
    // For each count of leading zeros: where its entries start and how many bits after the zeros index them.
    private readonly int[] _start = new int[33];
    private readonly byte[] _extra = new byte[33];
    private readonly ushort[] _entries; // length << 8 | symbol; 0 where no code exists.

    /// <param name="codes">By symbol: length &lt;&lt; 8 | code, or 0 where the symbol has no code.</param>
    public Vlc(ReadOnlySpan<ushort> codes)
    {
        // The bits after the leading zeros, the first of which is the one that ends them.
        for (int i = 0; i < codes.Length; i++)
        {
            (int length, uint code) = (codes[i] >> 8, (uint)(codes[i] & 0xff));
            if (length == 0 || code == 0)
            {
                continue;
            }

            int zeros = length - (32 - BitOperations.LeadingZeroCount(code));
            _extra[zeros] = Math.Max(_extra[zeros], (byte)(length - zeros - 1));
        }

        int size = 0;
        for (int z = 0; z <= 32; z++)
        {
            _start[z] = size;
            size += 1 << _extra[z];
        }

        _entries = new ushort[size];
        for (int i = 0; i < codes.Length; i++)
        {
            (int length, uint code) = (codes[i] >> 8, (uint)(codes[i] & 0xff));
            if (length == 0)
            {
                continue;
            }

            ushort entry = (ushort)((length << 8) | i);
            if (code == 0)
            {
                // All zeros: it matches any run of at least this many.
                for (int z = length; z <= 32; z++)
                {
                    _entries.AsSpan(_start[z], 1 << _extra[z]).Fill(entry);
                }

                continue;
            }

            int zeros = length - (32 - BitOperations.LeadingZeroCount(code));
            int used = length - zeros - 1;
            int first = (int)(code & ((1u << used) - 1)) << (_extra[zeros] - used);
            _entries.AsSpan(_start[zeros] + first, 1 << (_extra[zeros] - used)).Fill(entry);
        }
    }

    public int Read(ref RbspReader r)
    {
        uint bits = r.Peek32();
        int zeros = BitOperations.LeadingZeroCount(bits);
        int extra = _extra[zeros];
        int index = extra == 0 ? 0 : (int)((bits << (zeros + 1)) >> (32 - extra));
        int entry = _entries[_start[zeros] + index];
        if (entry == 0)
        {
            throw new VideoDataException("Invalid variable length code.");
        }

        r.Skip(entry >> 8);
        return entry & 0xff;
    }
}

/// <summary>residual_block_cavlc() (clauses 7.3.5.3.2 and 9.2).</summary>
internal static class Cavlc
{
    /// <summary>coeff_token tables by nC class; the symbol is TotalCoeff * 4 + TrailingOnes.</summary>
    private static readonly Vlc[] CoeffToken = Create(Tables.CoeffToken, 68);
    private static readonly Vlc[] TotalZeros = Create(Tables.TotalZeros, 16);
    private static readonly Vlc[] TotalZerosChroma = Create(Tables.TotalZerosChroma, 4);
    private static readonly Vlc[] RunBefore = Create(Tables.RunBefore, 15);

    private static Vlc[] Create(ReadOnlySpan<ushort> codes, int width)
    {
        Vlc[] result = new Vlc[codes.Length / width];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = new Vlc(codes.Slice(i * width, width));
        }

        return result;
    }

    /// <summary>
    /// Reads one block. Writes each non-zero level to <paramref name="coefficients"/> at
    /// <c>scan[i] + 0</c> for its index i in the block, and returns TotalCoeff.
    /// </summary>
    /// <param name="r">The slice data.</param>
    /// <param name="nc">nC; -1 for 4:2:0 chroma DC.</param>
    /// <param name="maxCoefficients">4, 15 or 16.</param>
    /// <param name="scan">The position of each index of the block, <paramref name="maxCoefficients"/> long.</param>
    /// <param name="coefficients">Zeroed by the caller.</param>
    public static int ReadBlock(ref RbspReader r, int nc, int maxCoefficients, ReadOnlySpan<byte> scan, Span<int> coefficients)
    {
        int table = nc < 0 ? 4 : nc < 2 ? 0 : nc < 4 ? 1 : nc < 8 ? 2 : 3;
        int token = CoeffToken[table].Read(ref r);
        int total = token >> 2;
        int trailingOnes = token & 3;
        if (total == 0)
        {
            return 0;
        }

        if (total > maxCoefficients)
        {
            throw new VideoDataException("Too many coefficients in a block.");
        }

        Span<int> levels = stackalloc int[16];
        int suffixLength = total > 10 && trailingOnes < 3 ? 1 : 0;
        for (int i = 0; i < total; i++)
        {
            if (i < trailingOnes)
            {
                levels[i] = 1 - (2 * (int)r.Bits(1));
                continue;
            }

            int prefix = BitOperations.LeadingZeroCount(r.Peek32());
            // Enough for the largest level of 10-bit video.
            if (prefix > 22)
            {
                throw new VideoDataException("A coefficient level is out of range.");
            }

            r.Skip(prefix + 1);
            int suffixSize = prefix == 14 && suffixLength == 0 ? 4 : prefix >= 15 ? prefix - 3 : suffixLength;
            int code = (Math.Min(15, prefix) << suffixLength) + (int)r.Bits(suffixSize);
            if (prefix >= 15 && suffixLength == 0)
            {
                code += 15;
            }

            if (prefix >= 16)
            {
                code += (1 << (prefix - 3)) - 4096;
            }

            if (i == trailingOnes && trailingOnes < 3)
            {
                code += 2;
            }

            int level = (code & 1) == 0 ? (code + 2) >> 1 : (-code - 1) >> 1;
            levels[i] = level;
            if (suffixLength == 0)
            {
                suffixLength = 1;
            }

            if (Math.Abs(level) > 3 << (suffixLength - 1) && suffixLength < 6)
            {
                suffixLength++;
            }
        }

        int zerosLeft = 0;
        if (total < maxCoefficients)
        {
            zerosLeft = maxCoefficients == 4 ? TotalZerosChroma[total - 1].Read(ref r) : TotalZeros[total - 1].Read(ref r);
            if (total + zerosLeft > maxCoefficients)
            {
                throw new VideoDataException("total_zeros runs past the block.");
            }
        }

        int position = total + zerosLeft - 1;
        for (int i = 0; i < total; i++)
        {
            coefficients[scan[position]] = levels[i];
            int run = 0;
            if (i < total - 1 && zerosLeft > 0)
            {
                run = RunBefore[Math.Min(zerosLeft, 7) - 1].Read(ref r);
                if (run > zerosLeft)
                {
                    throw new VideoDataException("run_before is longer than the zeros left.");
                }

                zerosLeft -= run;
            }

            position -= 1 + run;
        }

        return total;
    }
}
