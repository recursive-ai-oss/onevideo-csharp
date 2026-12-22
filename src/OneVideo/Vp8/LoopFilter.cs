namespace RecursiveAI.OneVideo.Vp8;

/// <summary>
/// The deblocking filters of RFC 6386 section 15. An edge is given by the index of its first sample after the edge, the step
/// across the edge and the step along it.
/// </summary>
internal static class LoopFilter
{
    public static void Simple(Span<byte> plane, int at, int across, int along, int edgeLimit)
    {
        for (int i = 0; i < 16; i++, at += along)
        {
            int p1 = plane[at - (2 * across)];
            int p0 = plane[at - across];
            int q0 = plane[at];
            int q1 = plane[at + across];
            if ((Math.Abs(p0 - q0) * 2) + (Math.Abs(p1 - q1) >> 1) <= edgeLimit)
            {
                Adjust(plane, at, across, useOuterTaps: true);
            }
        }
    }

    /// <summary>The normal filter for an edge between macroblocks.</summary>
    public static void Macroblock(Span<byte> plane, int at, int across, int along, int length, int edgeLimit, int interiorLimit, int threshold)
    {
        for (int i = 0; i < length; i++, at += along)
        {
            if (!ShouldFilter(plane, at, across, edgeLimit, interiorLimit))
            {
                continue;
            }

            if (HighVariance(plane, at, across, threshold))
            {
                Adjust(plane, at, across, useOuterTaps: true);
                continue;
            }

            int p2 = plane[at - (3 * across)] - 128;
            int p1 = plane[at - (2 * across)] - 128;
            int p0 = plane[at - across] - 128;
            int q0 = plane[at] - 128;
            int q1 = plane[at + across] - 128;
            int q2 = plane[at + (2 * across)] - 128;
            int w = Clamp(Clamp(p1 - q1) + (3 * (q0 - p0)));
            int a = Clamp(((27 * w) + 63) >> 7);
            plane[at] = Unsigned(q0 - a);
            plane[at - across] = Unsigned(p0 + a);
            a = Clamp(((18 * w) + 63) >> 7);
            plane[at + across] = Unsigned(q1 - a);
            plane[at - (2 * across)] = Unsigned(p1 + a);
            a = Clamp(((9 * w) + 63) >> 7);
            plane[at + (2 * across)] = Unsigned(q2 - a);
            plane[at - (3 * across)] = Unsigned(p2 + a);
        }
    }

    /// <summary>The normal filter for an edge between subblocks.</summary>
    public static void Subblock(Span<byte> plane, int at, int across, int along, int length, int edgeLimit, int interiorLimit, int threshold)
    {
        for (int i = 0; i < length; i++, at += along)
        {
            if (!ShouldFilter(plane, at, across, edgeLimit, interiorLimit))
            {
                continue;
            }

            bool high = HighVariance(plane, at, across, threshold);
            int p1 = plane[at - (2 * across)] - 128;
            int q1 = plane[at + across] - 128;
            int a = (Adjust(plane, at, across, high) + 1) >> 1;
            if (!high)
            {
                plane[at + across] = Unsigned(q1 - a);
                plane[at - (2 * across)] = Unsigned(p1 + a);
            }
        }
    }

    private static bool ShouldFilter(Span<byte> plane, int at, int across, int edgeLimit, int interiorLimit)
    {
        int p3 = plane[at - (4 * across)];
        int p2 = plane[at - (3 * across)];
        int p1 = plane[at - (2 * across)];
        int p0 = plane[at - across];
        int q0 = plane[at];
        int q1 = plane[at + across];
        int q2 = plane[at + (2 * across)];
        int q3 = plane[at + (3 * across)];
        return (Math.Abs(p0 - q0) * 2) + (Math.Abs(p1 - q1) >> 1) <= edgeLimit
            && Math.Abs(p3 - p2) <= interiorLimit && Math.Abs(p2 - p1) <= interiorLimit && Math.Abs(p1 - p0) <= interiorLimit
            && Math.Abs(q3 - q2) <= interiorLimit && Math.Abs(q2 - q1) <= interiorLimit && Math.Abs(q1 - q0) <= interiorLimit;
    }

    private static bool HighVariance(Span<byte> plane, int at, int across, int threshold) =>
        Math.Abs(plane[at - (2 * across)] - plane[at - across]) > threshold || Math.Abs(plane[at + across] - plane[at]) > threshold;

    // common_adjust of section 15.2.
    private static int Adjust(Span<byte> plane, int at, int across, bool useOuterTaps)
    {
        int p1 = plane[at - (2 * across)] - 128;
        int p0 = plane[at - across] - 128;
        int q0 = plane[at] - 128;
        int q1 = plane[at + across] - 128;
        int a = Clamp((useOuterTaps ? Clamp(p1 - q1) : 0) + (3 * (q0 - p0)));
        int b = Clamp(a + 3) >> 3;
        a = Clamp(a + 4) >> 3;
        plane[at] = Unsigned(q0 - a);
        plane[at - across] = Unsigned(p0 + b);
        return a;
    }

    private static int Clamp(int value) => Math.Clamp(value, -128, 127);

    private static byte Unsigned(int value) => (byte)(Clamp(value) + 128);
}
