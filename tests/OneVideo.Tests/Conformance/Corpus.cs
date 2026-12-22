namespace RecursiveAI.OneVideo.Tests.Conformance;

/// <summary>The downloaded conformance streams, found through the ONEVIDEO_CORPUS environment variable.</summary>
internal static class Corpus
{
    /// <summary>The path of a corpus file; skips the calling test when the corpus or the file is not there.</summary>
    public static string Require(string relativePath)
    {
        string? root = Environment.GetEnvironmentVariable("ONEVIDEO_CORPUS");
        Assert.SkipWhen(string.IsNullOrEmpty(root), "ONEVIDEO_CORPUS is not set.");
        string path = Path.Combine(root!, relativePath);
        Assert.SkipUnless(File.Exists(path), $"Not in the corpus: {relativePath}");
        return path;
    }
}
