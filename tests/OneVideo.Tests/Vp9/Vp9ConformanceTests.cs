using RecursiveAI.OneVideo.Tests.Conformance;
using RecursiveAI.OneVideo.Vp9;

namespace RecursiveAI.OneVideo.Tests.Vp9;

/// <summary>
/// The WebM project's VP9 profile 0 and profile 2 test vectors (<c>vp90-2-*</c>, <c>vp92-2-*</c>), compared frame by frame with the published MD5s. Each frame
/// is hashed at its own size, so the resizing vectors check the size of every frame too.
/// </summary>
/// <remarks>The <c>vp90-0*</c> files published beside them predate the final bitstream and are not decodable as VP9.</remarks>
public sealed class Vp9ConformanceTests
{
    public static TheoryData<string> Vectors()
    {
        TheoryData<string> data = [];
        string? root = Environment.GetEnvironmentVariable("ONEVIDEO_CORPUS");
        string directory = Path.Combine(root ?? "", "vp9");
        if (!string.IsNullOrEmpty(root) && Directory.Exists(directory))
        {
            foreach (string path in Directory.EnumerateFiles(directory, "vp9?-2-*.md5")
                .Where(path => Path.GetFileName(path)[3] is '0' or '2').Order(StringComparer.Ordinal))
            {
                data.Add(Path.GetFileNameWithoutExtension(path));
            }
        }

        if (data.Count == 0)
        {
            // So that a run without the corpus reports a skipped test.
            data.Add("vp90-2-02-layout.webm");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Vectors))]
    public void MatchesPublishedFrameChecksums(string vector)
    {
        string stream = Corpus.Require($"vp9/{vector}");
        string[] expected = ConformanceHarness.ParseChecksums(File.ReadAllText(Corpus.Require($"vp9/{vector}.md5")));

        // The large scaling vector is 20400 samples wide, and one of its copies is WebM under an .ivf name.
        VideoDecoderOptions options = new()
        {
            ThreadCount = int.TryParse(Environment.GetEnvironmentVariable("ONEVIDEO_THREADS"), out int threads) ? threads : 0,
            MaxWidth = vector.Contains("largescaling", StringComparison.Ordinal) ? 32768 : VideoDecoderOptions.Default.MaxWidth,
        };
        using IVideoDecoder decoder = Vp9TestStreams.CreateDecoder(options);

        Assert.Null(ConformanceHarness.CompareFrameMd5(Vp9TestStreams.Packets(stream), decoder, expected));
    }
}
