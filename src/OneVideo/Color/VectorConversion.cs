using System.Runtime.CompilerServices;

namespace RecursiveAI.OneVideo;

/// <summary>
/// The conversion, a vector at a time. A row is done in two steps: the chroma is interpolated into two rows at luma
/// resolution, scaled by 16, and those are combined with the luma.
/// </summary>
internal static unsafe class VectorConversion
{
    /// <summary>Converts the leading pixels of a row and returns how many.</summary>
    /// <param name="plan">The format's coefficients and tables.</param>
    /// <param name="planes">The frame.</param>
    /// <param name="row">Visible row.</param>
    /// <param name="pixels">Output row, of the visible width.</param>
    /// <param name="u">Scratch of at least the visible width plus two.</param>
    /// <param name="v">As <paramref name="u"/>.</param>
    public static int Row<L, T>(ColorPlan plan, in FramePlanes planes, int row, uint* pixels, ushort* u, ushort* v)
        where L : unmanaged, ILanes<L>
        where T : unmanaged
    {
        VideoRect visible = planes.Visible;
        int width = visible.Width - (visible.Width % L.Count);
        if (width == 0)
        {
            return 0;
        }

        int y = visible.Y + row;
        int offset = planes.ShiftX == 0 ? 0 : visible.X & 1;
        if (plan.Key.Monochrome)
        {
            new Span<ushort>(u, visible.Width).Fill((ushort)plan.ChromaOffset);
            new Span<ushort>(v, visible.Width).Fill((ushort)plan.ChromaOffset);
            offset = 0;
        }
        else
        {
            ChromaRow<L, T>(plan, planes, planes.U, y, u);
            ChromaRow<L, T>(plan, planes, planes.V, y, v);
        }

        T* luma = planes.Y.Row<T>(y) + visible.X;
        if (plan.Mapped)
        {
            MappedRow<L, T>(plan, luma, u + offset, v + offset, pixels, width);
        }
        else
        {
            DirectRow<L, T>(plan, luma, u + offset, v + offset, pixels, width);
        }

        return width;
    }

    private static void DirectRow<L, T>(ColorPlan plan, T* luma, ushort* u, ushort* v, uint* pixels, int width)
        where L : unmanaged, ILanes<L>
        where T : unmanaged
    {
        Matrix<L> matrix = new(plan);
        L alpha = L.Create(255 << 24);
        bool bgra = plan.Bgra;
        for (int x = 0; x < width; x += L.Count)
        {
            matrix.Apply(Load<L, T>(luma + x), L.Load16(u + x), L.Load16(v + x), out L r, out L g, out L b);
            L.Store((bgra ? b : r) | (g << 8) | ((bgra ? r : b) << 16) | alpha, pixels + x);
        }
    }

    // The float steps mirror ScalarConversion.Map operation for operation.
    private static void MappedRow<L, T>(ColorPlan plan, T* luma, ushort* u, ushort* v, uint* pixels, int width)
        where L : unmanaged, ILanes<L>
        where T : unmanaged
    {
        Matrix<L> matrix = new(plan);
        L alpha = L.Create(255 << 24);
        bool bgra = plan.Bgra;
        bool hlg = plan.Hlg;
        float[] m = plan.Gamut;
        L m0 = Float<L>(m[0]), m1 = Float<L>(m[1]), m2 = Float<L>(m[2]);
        L m3 = Float<L>(m[3]), m4 = Float<L>(m[4]), m5 = Float<L>(m[5]);
        L m6 = Float<L>(m[6]), m7 = Float<L>(m[7]), m8 = Float<L>(m[8]);
        L zero = L.Create(0);
        L one = Float<L>(1f);

        fixed (int* decode = plan.Decode)
        fixed (int* tone = plan.Tone)
        fixed (int* encode = plan.Encode)
        fixed (int* ootfTable = plan.Ootf)
        {
            for (int i = 0; i < width; i += L.Count)
            {
                matrix.Apply(Load<L, T>(luma + i), L.Load16(u + i), L.Load16(v + i), out L r, out L g, out L b);
                L lr = L.Gather(decode, r);
                L lg = L.Gather(decode, g);
                L lb = L.Gather(decode, b);

                if (hlg)
                {
                    L scene = Dot(Float<L>(0.2627f), lr, Float<L>(0.6780f), lg, Float<L>(0.0593f), lb);
                    L ootf = Lookup(ootfTable, scene, ColorPlan.OotfBase, ColorPlan.OotfShift, ColorPlan.OotfLength);
                    lr = L.MultiplyFloat(lr, ootf);
                    lg = L.MultiplyFloat(lg, ootf);
                    lb = L.MultiplyFloat(lb, ootf);
                }

                L x = Dot(m0, lr, m1, lg, m2, lb);
                L y = Dot(m3, lr, m4, lg, m5, lb);
                L z = Dot(m6, lr, m7, lg, m8, lb);

                L luminance = L.MaxFloat(Dot(Float<L>(0.2126f), x, Float<L>(0.7152f), y, Float<L>(0.0722f), z), zero);
                L lowest = L.MinFloat(L.MinFloat(x, y), z);
                L keep = L.SelectNegative(lowest, L.DivideFloat(luminance, L.SubtractFloat(luminance, lowest)), one);
                x = L.AddFloat(luminance, L.MultiplyFloat(L.SubtractFloat(x, luminance), keep));
                y = L.AddFloat(luminance, L.MultiplyFloat(L.SubtractFloat(y, luminance), keep));
                z = L.AddFloat(luminance, L.MultiplyFloat(L.SubtractFloat(z, luminance), keep));

                L highest = L.MaxFloat(L.MaxFloat(x, y), z);
                L gain = Lookup(tone, highest, ColorPlan.ToneBase, ColorPlan.ToneShift, ColorPlan.ToneLength);
                r = Lookup(encode, L.MultiplyFloat(x, gain), ColorPlan.EncodeBase, ColorPlan.EncodeShift, ColorPlan.EncodeLength);
                g = Lookup(encode, L.MultiplyFloat(y, gain), ColorPlan.EncodeBase, ColorPlan.EncodeShift, ColorPlan.EncodeLength);
                b = Lookup(encode, L.MultiplyFloat(z, gain), ColorPlan.EncodeBase, ColorPlan.EncodeShift, ColorPlan.EncodeLength);
                L.Store((bgra ? b : r) | (g << 8) | ((bgra ? r : b) << 16) | alpha, pixels + i);
            }
        }
    }

    /// <summary>Interpolates one chroma plane for luma row <paramref name="y"/>; see ScalarConversion.Chroma.</summary>
    private static void ChromaRow<L, T>(ColorPlan plan, in FramePlanes planes, PlanePointer plane, int y, ushort* output)
        where L : unmanaged, ILanes<L>
        where T : unmanaged
    {
        VideoRect visible = planes.Visible;
        bool coSitedX = plan.Key.ChromaLocation is ChromaLocation.Left or ChromaLocation.TopLeft;

        // Vertical taps: rows and weights in quarters.
        int near = y >> planes.ShiftY;
        int far = near;
        int nearWeight = 4;
        if (planes.ShiftY != 0)
        {
            bool odd = (y & 1) != 0;
            if (plan.Key.ChromaLocation != ChromaLocation.TopLeft)
            {
                far = odd ? near + 1 : near - 1;
                nearWeight = 3;
            }
            else if (odd)
            {
                far = near + 1;
                nearWeight = 2;
            }

            far = Math.Clamp(far, visible.Y >> 1, (visible.Y + visible.Height - 1) >> 1);
        }

        int first = visible.X >> planes.ShiftX;
        int count = ((visible.X + visible.Width - 1) >> planes.ShiftX) - first + 1;
        T* a = plane.Row<T>(near) + first;
        T* b = plane.Row<T>(far) + first;
        int farWeight = 4 - nearWeight;

        L wa = L.Create(nearWeight);
        L wb = L.Create(farWeight);
        L mask = L.Create(plan.SampleMask);
        int i = 0;

        if (planes.ShiftX == 0)
        {
            L four = L.Create(4);
            for (; i + L.Count <= count; i += L.Count)
            {
                L value = (((Load<L, T>(a + i) & mask) * wa) + ((Load<L, T>(b + i) & mask) * wb)) * four;
                Narrow(value, output + i);
            }

            for (; i < count; i++)
            {
                output[i] = (ushort)(4 * Blend(plan, a, b, i, nearWeight));
            }

            return;
        }

        // Two outputs per chroma sample. The vector loop leaves the first and last samples, which clamp, to the scalar code.
        Horizontal(plan, a, b, nearWeight, 0, count, coSitedX, output);
        for (i = 1; i + L.Count < count; i += L.Count)
        {
            L current = Vertical(a + i, b + i, wa, wb, mask);
            L next = Vertical(a + i + 1, b + i + 1, wa, wb, mask);
            L even, oddOutput;
            if (coSitedX)
            {
                even = current << 2;
                oddOutput = (current + next) << 1;
            }
            else
            {
                L previous = Vertical(a + i - 1, b + i - 1, wa, wb, mask);
                L three = current + (current << 1);
                even = three + previous;
                oddOutput = three + next;
            }

            // Little-endian: the low half of each lane is the even output.
            L.Store(even | (oddOutput << 16), output + (2 * i));
        }

        for (; i < count; i++)
        {
            Horizontal(plan, a, b, nearWeight, i, count, coSitedX, output);
        }
    }

    private static void Horizontal<T>(ColorPlan plan, T* a, T* b, int nearWeight, int i, int count, bool coSited, ushort* output)
        where T : unmanaged
    {
        int current = Blend(plan, a, b, i, nearWeight);
        int next = Blend(plan, a, b, Math.Min(i + 1, count - 1), nearWeight);
        int previous = Blend(plan, a, b, Math.Max(i - 1, 0), nearWeight);
        output[2 * i] = (ushort)(coSited ? 4 * current : (3 * current) + previous);
        output[(2 * i) + 1] = (ushort)(coSited ? 2 * (current + next) : (3 * current) + next);
    }

    private static int Blend<T>(ColorPlan plan, T* a, T* b, int i, int nearWeight)
        where T : unmanaged
        => (nearWeight * ScalarConversion.Sample(a, i, plan)) + ((4 - nearWeight) * ScalarConversion.Sample(b, i, plan));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static L Vertical<L, T>(T* a, T* b, L wa, L wb, L mask)
        where L : unmanaged, ILanes<L>
        where T : unmanaged
        => ((Load<L, T>(a) & mask) * wa) + ((Load<L, T>(b) & mask) * wb);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Narrow<L>(L value, ushort* output)
        where L : unmanaged, ILanes<L>
    {
        int* lanes = stackalloc int[16];
        L.Store(value, lanes);
        for (int i = 0; i < L.Count; i++)
        {
            output[i] = (ushort)lanes[i];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static L Load<L, T>(T* source)
        where L : unmanaged, ILanes<L>
        where T : unmanaged
        => typeof(T) == typeof(byte) ? L.Load8((byte*)source) : L.Load16((ushort*)source);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static L Float<L>(float value)
        where L : unmanaged, ILanes<L>
        => L.Create(BitConverter.SingleToInt32Bits(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static L Dot<L>(L a, L x, L b, L y, L c, L z)
        where L : unmanaged, ILanes<L>
        => L.AddFloat(L.AddFloat(L.MultiplyFloat(a, x), L.MultiplyFloat(b, y)), L.MultiplyFloat(c, z));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static L Lookup<L>(int* table, L value, int baseBits, int shift, int length)
        where L : unmanaged, ILanes<L>
    {
        L lowest = L.Create(baseBits);
        L index = (L.Max(value, lowest) - lowest) >> shift;
        return L.Gather(table, L.Min(index, L.Create(length - 1)));
    }

    /// <summary>The integer matrix of a plan, broadcast.</summary>
    private readonly struct Matrix<L>
        where L : unmanaged, ILanes<L>
    {
        private readonly L _ry, _ru, _rv, _gy, _gu, _gv, _by, _bu, _bv, _luma, _chroma, _half, _max, _mask, _zero;
        private readonly int _shift;

        public Matrix(ColorPlan plan)
        {
            int[] m = plan.Matrix;
            _ry = L.Create(m[0]);
            _ru = L.Create(m[1]);
            _rv = L.Create(m[2]);
            _gy = L.Create(m[3]);
            _gu = L.Create(m[4]);
            _gv = L.Create(m[5]);
            _by = L.Create(m[6]);
            _bu = L.Create(m[7]);
            _bv = L.Create(m[8]);
            _luma = L.Create(plan.LumaOffset);
            _chroma = L.Create(plan.ChromaOffset);
            _half = L.Create(1 << (plan.Shift - 1));
            _max = L.Create(plan.OutputMax);
            _mask = L.Create(plan.SampleMask);
            _zero = L.Create(0);
            _shift = plan.Shift;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Apply(L y, L u, L v, out L r, out L g, out L b)
        {
            y = (y & _mask) - _luma;
            u -= _chroma;
            v -= _chroma;
            r = Clamp((_ry * y) + (_ru * u) + (_rv * v) + _half);
            g = Clamp((_gy * y) + (_gu * u) + (_gv * v) + _half);
            b = Clamp((_by * y) + (_bu * u) + (_bv * v) + _half);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private L Clamp(L value) => L.Min(L.Max(value >> _shift, _zero), _max);
    }
}
