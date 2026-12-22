using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests;

/// <summary>In these vectors every packet shows one frame, so the readers must yield as many packets as there are checksums.</summary>
public class CorpusReaderTests
{
    [Theory]
    [InlineData("vp8/vp80-00-comprehensive-001.ivf")]
    [InlineData("vp9/vp90-2-08-tile-4x4.webm")]
    [InlineData("av1/av1-1-b8-00-quantizer-00.ivf")]
    public void ReadsOnePacketPerFrame(string name)
    {
        string path = Corpus.Require(name);
        int checksums = ConformanceHarness.ParseChecksums(File.ReadAllText(Corpus.Require(name + ".md5"))).Length;
        IEnumerable<TestPacket> packets = path.EndsWith(".ivf", StringComparison.Ordinal)
            ? PacketReaders.Ivf(File.ReadAllBytes(path))
            : PacketReaders.WebM(path);
        Assert.Equal(checksums, packets.Count());
    }
}
