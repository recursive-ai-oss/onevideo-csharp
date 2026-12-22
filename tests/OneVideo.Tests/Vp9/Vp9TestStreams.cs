using RecursiveAI.OneVideo.Tests.Conformance;
using RecursiveAI.OneVideo.Vp9;

namespace RecursiveAI.OneVideo.Tests.Vp9;

internal static class Vp9TestStreams
{
    /// <summary>A corpus vector's packets, by what the file holds rather than what it is called.</summary>
    public static IEnumerable<TestPacket> Packets(string path)
    {
        using FileStream file = File.OpenRead(path);
        Span<byte> magic = stackalloc byte[4];
        file.ReadExactly(magic);
        return magic.SequenceEqual("DKIF"u8) ? PacketReaders.Ivf(File.ReadAllBytes(path)) : PacketReaders.WebM(path);
    }

    /// <summary>The packets of a vector; skips the calling test without the corpus.</summary>
    public static List<TestPacket> Load(string vector) => [.. Packets(Corpus.Require($"vp9/{vector}"))];

    public static IVideoDecoder CreateDecoder(VideoDecoderOptions? options = null) =>
        new Vp9DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.Vp9), options ?? VideoDecoderOptions.Default);
}
