using RecursiveAI.OneVideo.Av1.PostFilter;

namespace RecursiveAI.OneVideo.Tests.Av1.PostFilter;

public class CdefTests
{
    [Theory]
    [InlineData(1, 1, 8, false)]
    [InlineData(17, 9, 10, false)]
    [InlineData(130, 66, 8, true)]
    public void NoStrengthNoSkipFilterAndNoIndexAllCopy(int width, int height, int depth, bool mono)
    {
        using TestFrames frames = new();
        Random random = new(1);
        VideoFrame input = frames.Rent(width, height, depth, mono);
        TestFrames.Randomize(input, random);
        CdefParams some = TestFrames.Cdef(width, height, random);
        int miCols = some.MiCols;
        CdefParams[] identities =
        [
            some with { CdefYPriStrength = new int[8], CdefYSecStrength = new int[8], CdefUvPriStrength = new int[8], CdefUvSecStrength = new int[8] },
            some with { CdefIdx = Enumerable.Repeat((sbyte)-1, some.CdefIdx.Length).ToArray() },
            some with { Skips = Enumerable.Repeat(true, some.MiRows * miCols).ToArray() },
        ];
        foreach (CdefParams parameters in identities)
        {
            VideoFrame output = frames.Rent(width, height, depth, mono);
            Cdef.Apply(parameters, input, output);
            TestFrames.AssertSame(input, output, miCols * 4, some.MiRows * 4);
        }
    }

    // Each pattern is constant along one of the eight directions, so the detected direction is that one and the primary
    // filter, which only compares samples along it, changes nothing.
    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    [InlineData(1, 0)]
    [InlineData(-1, 2)]
    [InlineData(-1, 1)]
    [InlineData(-2, 1)]
    [InlineData(0, 1)]
    [InlineData(2, 1)]
    public void PrimaryFilterRunsAlongTheDetectedDirection(int a, int b)
    {
        using TestFrames frames = new();
        VideoFrame input = frames.Rent(64, 64, mono: true);

        // Constant where a * y + b * x is: the half-sample slopes round as the direction process's partial sums do.
        int[] levels = [20, 230, 90, 160, 40, 200, 120];
        TestFrames.Fill(input, (_, x, y) =>
        {
            int line = (a, Math.Abs(b)) switch
            {
                (1, 2) => y + (x >> 1),
                (-1, 2) => y - (x >> 1),
                (2, 1) => x + (y >> 1),
                (-2, 1) => x - (y >> 1),
                _ => (a * y) + (b * x),
            };
            return levels[(((line % 7) + 7) % 7)];
        });

        VideoFrame output = frames.Rent(64, 64, mono: true);
        CdefParams parameters = TestFrames.Cdef(64, 64, new Random(2)) with
        {
            CdefDamping = 6,
            CdefYPriStrength = new[] { 15 },
            CdefYSecStrength = new[] { 0 },
            CdefIdx = new sbyte[] { 0 },
            Skips = new bool[256],
        };
        Cdef.Apply(parameters, input, output);

        if (Math.Abs(a) + Math.Abs(b) <= 2 && a * b != 2)
        {
            TestFrames.AssertSame(input, output, 64, 64);
        }
        else
        {
            // The half-sample directions use two whole-sample taps, exact only where the pattern's steps line up.
            int changed = 0;
            for (int y = 8; y < 56; y++)
            {
                for (int x = 8; x < 56; x++)
                {
                    changed += TestFrames.Get(input, 0, x, y) == TestFrames.Get(output, 0, x, y) ? 0 : 1;
                }
            }

            Assert.True(changed < 48 * 48 / 2, $"{changed} samples changed");
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    public void OutputStaysWithinTheNeighbourhoodAndRowsCanRunInAnyOrder(int depth)
    {
        using TestFrames frames = new();
        Random random = new(depth);
        for (int trial = 0; trial < 40; trial++)
        {
            int width = 1 + random.Next(150);
            int height = 1 + random.Next(150);
            bool mono = trial % 5 == 0;
            ChromaSubsampling chroma = TestFrames.Chroma(trial);

            // No border beyond what the stage needs: the frame size rounded up to 8.
            int codedWidth = (width + 7) & ~7;
            int codedHeight = (height + 7) & ~7;
            VideoFrame input = frames.Rent(codedWidth, codedHeight, depth, mono, border: 0, chroma: chroma);
            TestFrames.Randomize(input, random);
            CdefParams parameters = TestFrames.Cdef(width, height, random);
            VideoFrame whole = frames.Rent(codedWidth, codedHeight, depth, mono, border: 0, chroma: chroma);
            VideoFrame byRows = frames.Rent(codedWidth, codedHeight, depth, mono, border: 0, chroma: chroma);
            Cdef.Apply(parameters, input, whole);
            for (int row = Cdef.RowCount(height) - 1; row >= 0; row--)
            {
                Cdef.ApplyRow(parameters, input, byRows, row);
            }

            TestFrames.AssertSame(whole, byRows, codedWidth, codedHeight);
            for (int plane = 0; plane < TestFrames.Planes(input); plane++)
            {
                int w = codedWidth >> (plane == 0 ? 0 : input.Format.ChromaShiftX);
                int h = codedHeight >> (plane == 0 ? 0 : input.Format.ChromaShiftY);
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int min = int.MaxValue;
                        int max = 0;
                        for (int ny = Math.Max(0, y - 2); ny <= Math.Min(h - 1, y + 2); ny++)
                        {
                            for (int nx = Math.Max(0, x - 3); nx <= Math.Min(w - 1, x + 3); nx++)
                            {
                                int sample = TestFrames.Get(input, plane, nx, ny);
                                min = Math.Min(min, sample);
                                max = Math.Max(max, sample);
                            }
                        }

                        Assert.InRange(TestFrames.Get(whole, plane, x, y), min, max);
                    }
                }
            }
        }
    }
}
