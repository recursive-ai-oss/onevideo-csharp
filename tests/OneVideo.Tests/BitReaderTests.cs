namespace RecursiveAI.OneVideo.Tests;

public class BitReaderTests
{
    [Fact]
    public void ReadsToTheLastBitAndNoFurther()
    {
        for (int length = 0; length <= 12; length++)
        {
            byte[] data = [.. Enumerable.Range(0, length).Select(i => (byte)(0xa5 + i))];
            BitReader reader = new(data);
            foreach (byte expected in data)
            {
                Assert.Equal((uint)expected >> 5, reader.ReadBits(3));
                Assert.Equal(expected & 31u, reader.ReadBits(5));
            }

            Assert.Equal(0, reader.BitsRemaining);
            Assert.Equal(0u, reader.PeekBits(32));
            Assert.Equal(0u, reader.ReadBits(0));
            try
            {
                reader.ReadBit();
                Assert.Fail("Read past the end.");
            }
            catch (VideoDataException)
            {
            }
        }
    }

    [Fact]
    public void ReadsThirtyTwoBitsAtAnyOffset()
    {
        byte[] data = [0x12, 0x34, 0x56, 0x78, 0x9a, 0xbc];
        for (int offset = 0; offset <= 16; offset++)
        {
            BitReader reader = new(data);
            reader.SkipBits(offset);
            Assert.Equal((uint)(0x123456789abcUL >> (16 - offset)), reader.ReadBits(32));
        }
    }

    [Fact]
    public void ReadsExpGolombCodes()
    {
        // 1, 010, 011, 00100, 00101, then alignment.
        BitReader reader = new([0b1_010_011_0, 0b0100_0010, 0b1_0000000, 0xff]);
        Assert.Equal(0u, reader.ReadUnsignedExpGolomb());
        Assert.Equal(1u, reader.ReadUnsignedExpGolomb());
        Assert.Equal(-1, reader.ReadSignedExpGolomb());
        Assert.Equal(2, reader.ReadSignedExpGolomb());
        Assert.Equal(-2, reader.ReadSignedExpGolomb());
        Assert.False(reader.IsByteAligned);
        reader.ByteAlign();
        Assert.Equal(new byte[] { 0xff }, reader.RemainingBytes().ToArray());
    }

    [Fact]
    public void ReadsTheLargestExpGolombCodesAndRejectsLongerOnes()
    {
        // 31 zeros, then 32 ones: 2^32 - 2.
        BitReader reader = new([0, 0, 0, 1, 0xff, 0xff, 0xff, 0xfe]);
        Assert.Equal(uint.MaxValue - 1, reader.ReadUnsignedExpGolomb());
        reader = new([0, 0, 0, 1, 0xff, 0xff, 0xff, 0xfe]);
        Assert.Equal(-int.MaxValue, reader.ReadSignedExpGolomb());
        Assert.Throws<VideoDataException>(() => new BitReader([0, 0, 0, 0, 0xff, 0, 0, 0, 0]).ReadUnsignedExpGolomb());
        Assert.Throws<VideoDataException>(() => new BitReader([0, 1]).ReadUnsignedExpGolomb());
        Assert.Throws<VideoDataException>(() => new BitReader([]).ReadUnsignedExpGolomb());
    }
}
