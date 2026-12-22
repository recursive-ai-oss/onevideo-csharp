using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests;

public class PacketReaderTests
{
    [Fact]
    public void AnnexBSplitsAtAccessUnits()
    {
        // SPS, PPS, IDR in two slices; a P slice; a delimiter and another P slice.
        byte[] stream =
        [
            0, 0, 0, 1, 0x67, 1, 0, 0, 0, 1, 0x68, 2, 0, 0, 1, 0x65, 0x80, 0, 0, 1, 0x65, 0x40,
            0, 0, 0, 1, 0x41, 0x80,
            0, 0, 0, 1, 0x09, 0x10, 0, 0, 1, 0x41, 0x80,
        ];
        TestPacket[] units = [.. PacketReaders.AnnexB(stream)];
        Assert.Equal([22, 6, 11], units.Select(u => u.Data.Length));
        Assert.Equal([true, false, false], units.Select(u => u.IsKeyframe));
        Assert.Equal(stream, units.SelectMany(u => u.Data));
    }

    [Fact]
    public void ObuSplitsAtTemporalDelimiters()
    {
        // Delimiter, sequence header, frame; delimiter, frame with an extension byte.
        byte[] stream = [0x12, 0, 0x0a, 1, 9, 0x32, 2, 8, 8, 0x12, 0, 0x36, 0, 1, 7];
        Assert.Equal([9, 6], PacketReaders.Obu(stream).Select(u => u.Data.Length));
    }
}
