using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RecursiveAI.OneVideo.Av1.Kernels;

namespace RecursiveAI.OneVideo.Av1.PostFilter;

// Vector forms of the add noise synthesis process (section 7.18.3.5). A row takes several passes over 16-bit buffers: the
// noise, the luma average and merged value of chroma, the table lookup, and the addition. Output is computed from input
// only, so the last vector of a row overlaps the one before it instead of leaving a tail.
internal sealed partial class FilmGrain
{
    // The scaling function at every sample value, shifted so that a rounding high multiply by the noise gives
    // Round2( scale * noise, scalingShift ): 255 << (15 - 8) still fits 16 bits.
    private readonly short[][] _scale = [new short[1024], new short[1024], new short[1024]];

    /// <summary>The vector width of the kernels: 128, 256 or 512, or 0 for the scalar code that follows the specification.</summary>
    public int VectorBits { get; set; } = Av1InterKernels.VectorBits;

    private void InitializeScaleTable(int plane)
    {
        int shift = 15 - (_params.GrainScalingMinus8 + 8);
        byte[] lut = _scalingLut[plane];
        short[] scale = _scale[plane];
        for (int i = 0; i < 1 << _bitDepth; i++)
        {
            scale[i] = (short)(ScaleLut(lut, i) << shift);
        }
    }

    /// <summary>One row of noiseImage as 16-bit values, blended with the stripe above where they overlap.</summary>
    private ReadOnlySpan<short> NoiseRow<TLanes>(FilmGrainScratch scratch, int plane, int lumaNum, int i, int stripeStride, int width)
        where TLanes : struct, IAv1Lanes<TLanes>
    {
        int subY = plane > 0 ? _chromaShiftY : 0;
        ReadOnlySpan<short> current = scratch.Current[plane].AsSpan(i * stripeStride, width);
        if (!_params.OverlapFlag || lumaNum == 0 || i >= (subY != 0 ? 1 : 2))
        {
            return current;
        }

        int grainCenter = 128 << (_bitDepth - 8);
        int grainMin = -grainCenter;
        int grainMax = (256 << (_bitDepth - 8)) - 1 - grainCenter;
        ReadOnlySpan<short> above = scratch.Previous[plane].AsSpan((i + (32 >> subY)) * stripeStride, width);
        int oldWeight = subY != 0 ? 23 : (i == 0 ? 27 : 17);
        int newWeight = subY != 0 ? 22 : (i == 0 ? 17 : 27);
        Span<short> row = scratch.Blend.AsSpan(0, width);
        int x = 0;
        if (width >= TLanes.Count)
        {
            // At most 512 * 45 + 16 in magnitude: 16 bits are enough.
            TLanes old = TLanes.Create((short)oldWeight), now = TLanes.Create((short)newWeight), half = TLanes.Create(16);
            TLanes min = TLanes.Create((short)grainMin), max = TLanes.Create((short)grainMax);
            ref short a = ref MemoryMarshal.GetReference(above);
            ref short c = ref MemoryMarshal.GetReference(current);
            ref short r = ref MemoryMarshal.GetReference(row);
            for (; x < width; x += TLanes.Count)
            {
                int at = Math.Min(x, width - TLanes.Count);
                TLanes sum = TLanes.Add(
                    TLanes.Multiply(TLanes.Load(ref Unsafe.Add(ref a, at)), old),
                    TLanes.Multiply(TLanes.Load(ref Unsafe.Add(ref c, at)), now));
                sum = TLanes.ShiftRight(TLanes.Add(sum, half), 5);
                TLanes.Store(TLanes.Min(TLanes.Max(sum, min), max), ref Unsafe.Add(ref r, at));
            }
        }
        else
        {
            for (; x < width; x++)
            {
                row[x] = (short)Math.Clamp(Round2((above[x] * oldWeight) + (current[x] * newWeight), 5), grainMin, grainMax);
            }
        }

        return row;
    }

    /// <summary>scale[ i ] = table[ index[ i ] ], with indices of the stream's bit depth.</summary>
    private static void Lookup<T>(ReadOnlySpan<T> index, short[] table, Span<short> scale)
        where T : unmanaged
    {
        // The mask keeps every index inside the table.
        int mask = table.Length - 1;
        ref short values = ref MemoryMarshal.GetArrayDataReference(table);
        scale = scale[..index.Length];
        for (int x = 0; x < index.Length; x++)
        {
            scale[x] = Unsafe.Add(ref values, Sample.Load(index[x]) & mask);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TLanes LoadSamples<TLanes, T>(ref T source, int at)
        where TLanes : struct, IAv1Lanes<TLanes>
        where T : unmanaged =>
        Unsafe.SizeOf<T>() == 1
            ? TLanes.Widen(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref source, at)))
            : TLanes.Load(ref Unsafe.As<T, short>(ref Unsafe.Add(ref source, at)));

    /// <summary>destination = clip( source + Round2( scale * noise ) ) over a row.</summary>
    private static void AddRow<TLanes, T>(
        ReadOnlySpan<T> source, ReadOnlySpan<short> noise, ReadOnlySpan<short> scale, Span<T> destination, int min, int max)
        where TLanes : struct, IAv1Lanes<TLanes>
        where T : unmanaged
    {
        int width = destination.Length;
        source = source[..width];
        noise = noise[..width];
        scale = scale[..width];
        if (width < TLanes.Count)
        {
            for (int x = 0; x < width; x++)
            {
                int scaled = ((noise[x] * scale[x]) + (1 << 14)) >> 15;
                destination[x] = Sample.Store<T>(Math.Clamp(Sample.Load(source[x]) + scaled, min, max));
            }

            return;
        }

        TLanes low = TLanes.Create((short)min), high = TLanes.Create((short)max);
        ref T s = ref MemoryMarshal.GetReference(source);
        ref T d = ref MemoryMarshal.GetReference(destination);
        ref short n = ref MemoryMarshal.GetReference(noise);
        ref short k = ref MemoryMarshal.GetReference(scale);
        for (int x = 0; x < width; x += TLanes.Count)
        {
            int at = Math.Min(x, width - TLanes.Count);
            TLanes scaled = TLanes.MultiplyRoundScale(TLanes.Load(ref Unsafe.Add(ref n, at)), TLanes.Load(ref Unsafe.Add(ref k, at)));
            TLanes value = TLanes.Add(LoadSamples<TLanes, T>(ref s, at), scaled);
            value = TLanes.Min(TLanes.Max(value, low), high);
            if (Unsafe.SizeOf<T>() == 1)
            {
                TLanes.Narrow(value, ref Unsafe.As<T, byte>(ref Unsafe.Add(ref d, at)));
            }
            else
            {
                TLanes.Store(value, ref Unsafe.As<T, short>(ref Unsafe.Add(ref d, at)));
            }
        }
    }

    /// <summary>averageLuma of each chroma position of a row: two luma samples, or the last one twice.</summary>
    private static void AverageLuma<TLanes, T>(ReadOnlySpan<T> luma, Span<short> average)
        where TLanes : struct, IAv1Lanes<TLanes>
        where T : unmanaged
    {
        int pairs = luma.Length >> 1;
        average = average[..((luma.Length + 1) >> 1)];
        if (pairs >= TLanes.Count)
        {
            ref T l = ref MemoryMarshal.GetReference(luma);
            ref short a = ref MemoryMarshal.GetReference(average);
            for (int x = 0; x < pairs; x += TLanes.Count)
            {
                int at = Math.Min(x, pairs - TLanes.Count);
                TLanes value = Unsafe.SizeOf<T>() == 1
                    ? TLanes.AveragePairs(ref Unsafe.As<T, byte>(ref Unsafe.Add(ref l, 2 * at)))
                    : TLanes.AveragePairs(ref Unsafe.As<T, short>(ref Unsafe.Add(ref l, 2 * at)));
                TLanes.Store(value, ref Unsafe.Add(ref a, at));
            }
        }
        else
        {
            for (int x = 0; x < pairs; x++)
            {
                average[x] = (short)((Sample.Load(luma[2 * x]) + Sample.Load(luma[(2 * x) + 1]) + 1) >> 1);
            }
        }

        if ((luma.Length & 1) != 0)
        {
            average[pairs] = (short)Sample.Load(luma[^1]);
        }
    }

    /// <summary>The chroma table index: the luma average and the sample, weighed, offset and clipped.</summary>
    private static void Merge<TLanes, T>(
        ReadOnlySpan<short> average, ReadOnlySpan<T> source, Span<short> merged, int lumaMult, int mult, int offset, int max)
        where TLanes : struct, IAv1Lanes<TLanes>
        where T : unmanaged
    {
        int width = source.Length;
        average = average[..width];
        merged = merged[..width];
        if (width < TLanes.Count)
        {
            for (int x = 0; x < width; x++)
            {
                int combined = (average[x] * lumaMult) + (Sample.Load(source[x]) * mult);
                merged[x] = (short)Math.Clamp((combined >> 6) + offset, 0, max);
            }

            return;
        }

        TLanes weights = TLanes.Pair((short)lumaMult, (short)mult);
        TLanes add = TLanes.Create32(offset);
        TLanes zero = TLanes.Create(0), high = TLanes.Create((short)max);
        ref short a = ref MemoryMarshal.GetReference(average);
        ref T s = ref MemoryMarshal.GetReference(source);
        ref short m = ref MemoryMarshal.GetReference(merged);
        for (int x = 0; x < width; x += TLanes.Count)
        {
            int at = Math.Min(x, width - TLanes.Count);
            TLanes luma = TLanes.Load(ref Unsafe.Add(ref a, at));
            TLanes orig = LoadSamples<TLanes, T>(ref s, at);
            TLanes first = TLanes.Add32(TLanes.Shift32(TLanes.Madd(TLanes.UnpackLow(luma, orig), weights), 6), add);
            TLanes second = TLanes.Add32(TLanes.Shift32(TLanes.Madd(TLanes.UnpackHigh(luma, orig), weights), 6), add);
            TLanes value = TLanes.Min(TLanes.Max(TLanes.Pack(first, second), zero), high);
            TLanes.Store(value, ref Unsafe.Add(ref m, at));
        }
    }
}
