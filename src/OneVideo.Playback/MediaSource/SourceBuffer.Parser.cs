using RecursiveAI.OneMedia;

namespace RecursiveAI.OneVideo.Playback;

public sealed partial class SourceBuffer
{
    // Compiled when the build has OneMedia's segment parser; see the project file.
    static partial void CreateOneMediaParser(bool webm, MediaLimits limits, ref ISegmentStream? parser) =>
        parser = new OneMediaSegmentStream(webm, limits);
}
