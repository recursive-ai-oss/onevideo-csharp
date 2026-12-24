using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests.Vp8;

/// <summary>
/// The WebM project's VP8 test vectors. Each <c>.md5</c> lists one checksum per frame of the visible I420 picture.
/// </summary>
public class Vp8ConformanceTests
{
    public static TheoryData<string> Vectors()
    {
        TheoryData<string> data = [];
        for (int i = 0; i <= 17; i++)
        {
            data.Add($"vp80-00-comprehensive-{i + 1:000}");
        }

        foreach (string name in (ReadOnlySpan<string>)
        [
            "01-intra-1400", "01-intra-1411", "01-intra-1416", "01-intra-1417",
            "02-inter-1402", "02-inter-1412", "02-inter-1418", "02-inter-1424",
            "03-segmentation-01", "03-segmentation-02", "03-segmentation-03", "03-segmentation-04",
            "03-segmentation-1401", "03-segmentation-1403", "03-segmentation-1407", "03-segmentation-1408",
            "03-segmentation-1409", "03-segmentation-1410", "03-segmentation-1413", "03-segmentation-1414",
            "03-segmentation-1415", "03-segmentation-1425", "03-segmentation-1426", "03-segmentation-1427",
            "03-segmentation-1432", "03-segmentation-1435", "03-segmentation-1436", "03-segmentation-1437",
            "03-segmentation-1441", "03-segmentation-1442",
            "04-partitions-1404", "04-partitions-1405", "04-partitions-1406",
            "05-sharpness-1428", "05-sharpness-1429", "05-sharpness-1430", "05-sharpness-1431", "05-sharpness-1433",
            "05-sharpness-1434", "05-sharpness-1438", "05-sharpness-1439", "05-sharpness-1440", "05-sharpness-1443",
            "06-smallsize",
        ])
        {
            data.Add($"vp80-{name}");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Vectors))]
    public void MatchesPublishedChecksums(string name)
    {
        byte[] stream = File.ReadAllBytes(Corpus.Require($"vp8/{name}.ivf"));
        string[] checksums = ConformanceHarness.ParseChecksums(File.ReadAllText(Corpus.Require($"vp8/{name}.ivf.md5")));
        using IVideoDecoder decoder = new Vp8DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.Vp8), new VideoDecoderOptions
        {
            ThreadCount = int.TryParse(Environment.GetEnvironmentVariable("ONEVIDEO_THREADS"), out int threads) ? threads : 0,
        });
        Assert.Null(ConformanceHarness.CompareFrameMd5(PacketReaders.Ivf(stream), decoder, checksums));
    }
}
