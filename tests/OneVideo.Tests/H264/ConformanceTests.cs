using RecursiveAI.OneVideo.H264;
using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests.H264;

/// <summary>
/// The ITU-T H.264 conformance suite (draft_conformance, AVCv1 and FRExt), from ONEVIDEO_CORPUS/h264. Every stream either
/// decodes to its published frames or is refused with a typed error naming what it needs.
/// </summary>
public sealed class ConformanceTests
{
    /// <summary>The streams outside the decoder's scope, by what each needs.</summary>
    private static readonly (string Feature, string Streams)[] Excluded =
    [
        ("H.264 flexible macroblock ordering (FMO)",
            "FM1_BT_B FM1_FT_E FM2_SVA_C"),
        ("H.264 SP and SI slices",
            "SP1_BT_A sp2_bt_b"),
        ("H.264 10-bit video (High 10 and above)",
            "FREH10-1 FREH10-2 PPH10I1_Panasonic_A PPH10I2_Panasonic_A PPH10I3_Panasonic_A PPH10I4_Panasonic_A " +
            "PPH10I5_Panasonic_A PPH10I6_Panasonic_A PPH10I7_Panasonic_A"),
    ];

    public static TheoryData<string> Streams
    {
        get
        {
            string? root = Environment.GetEnvironmentVariable("ONEVIDEO_CORPUS");
            string directory = Path.Combine(root ?? "", "h264");
            TheoryData<string> names = [];
            if (!string.IsNullOrEmpty(root) && Directory.Exists(directory))
            {
                foreach (string name in Directory.GetDirectories(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal)!)
                {
                    names.Add(name!);
                }
            }
            else
            {
                names.Add("(no corpus)");
            }

            return names;
        }
    }

    [Theory]
    [MemberData(nameof(Streams))]
    public void StreamMatchesOrIsRefused(string name)
    {
        Assert.SkipWhen(name == "alphaconformanceG", "Holds several streams; see AlphaStreams.");
        Assert.SkipWhen(name == "(no corpus)", "ONEVIDEO_CORPUS is not set.");
        string directory = Path.Combine(Environment.GetEnvironmentVariable("ONEVIDEO_CORPUS")!, "h264", name);
        string[] files = [.. Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Where(f => !f.Contains("__MACOSX", StringComparison.Ordinal))];
        string? stream = files.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".264" or ".h264" or ".jsv" or ".jvt" or ".avc" or ".26l" or ".bit" or ".jm").Order(StringComparer.Ordinal).FirstOrDefault();
        Assert.SkipWhen(stream is null, "No bitstream in the folder.");

        // Where a stream publishes output with and without field or frame repetition, the frames decoded once each are wanted.
        string? frames = files.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".yuv" or ".qcif")
            .OrderByDescending(f => f.Contains("norpt", StringComparison.Ordinal))
            .ThenByDescending(f => f.Contains("nogray", StringComparison.Ordinal))
            .FirstOrDefault();

        using IVideoDecoder decoder = Create();
        IEnumerable<TestPacket> packets = PacketReaders.AnnexB(File.ReadAllBytes(stream!));
        using Stream expected = frames is null ? Stream.Null : File.OpenRead(frames);
        string? excluded = Excluded.FirstOrDefault(e => e.Streams.Split(' ').Contains(name)).Feature;
        if (excluded is not null)
        {
            UnsupportedVideoException refusal = Assert.Throws<UnsupportedVideoException>(() => ConformanceHarness.CompareYuv(packets, decoder, expected));
            Assert.Equal(excluded, refusal.Feature);
            return;
        }

        Mismatch? mismatch = ConformanceHarness.CompareYuv(packets, decoder, expected);
        Assert.True(mismatch is null, $"{name}: {mismatch}");
    }

    [Fact]
    public void AlphaStreams()
    {
        string primary = Corpus.Require("h264/alphaconformanceG/alphaconformanceG/test8b43.264");
        string folder = Path.GetDirectoryName(primary)!;
        using (IVideoDecoder decoder = Create())
        using (FileStream expected = File.OpenRead(Path.Combine(folder, "test8b43.yuv")))
        {
            Assert.Null(ConformanceHarness.CompareYuv(PacketReaders.AnnexB(File.ReadAllBytes(primary)), decoder, expected));
        }

        // The combined stream: the auxiliary (alpha) pictures are not decoded, leaving the primary ones.
        using (IVideoDecoder decoder = Create())
        using (MemoryStream expected = new(File.ReadAllBytes(Path.Combine(folder, "test8b43.yuv"))[..(40 * 960 * 544 * 3 / 2)]))
        {
            IEnumerable<TestPacket> packets = PacketReaders.AnnexB(File.ReadAllBytes(Path.Combine(folder, "alphaconformanceG.264")));
            Mismatch? mismatch = ConformanceHarness.CompareYuv(packets, decoder, expected);
            Assert.True(mismatch is null, $"combined: {mismatch}");
        }

        using (IVideoDecoder decoder = Create())
        {
            IEnumerable<TestPacket> packets = PacketReaders.AnnexB(File.ReadAllBytes(Path.Combine(folder, "test7a43.264patched")));
            using FileStream expected = File.OpenRead(Path.Combine(folder, "test7a43.yuv"));
            Mismatch? mismatch = ConformanceHarness.CompareYuv(packets, decoder, expected);
            Assert.True(mismatch is null, $"monochrome: {mismatch}");
        }
    }

    // ONEVIDEO_THREADS sets the thread count; without it the decoder uses every processor.
    private static IVideoDecoder Create() =>
        new H264DecoderFactory().Create(
            new VideoCodecConfiguration(VideoCodec.H264),
            new VideoDecoderOptions { ThreadCount = int.TryParse(Environment.GetEnvironmentVariable("ONEVIDEO_THREADS"), out int threads) ? threads : 0 });
}
