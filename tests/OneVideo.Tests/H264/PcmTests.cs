using System.Runtime.InteropServices;
using RecursiveAI.OneVideo.H264;

namespace RecursiveAI.OneVideo.Tests.H264;

/// <summary>
/// I_PCM at 9 and 10 bits, in streams written here: no conformance stream or encoder at hand produces them, and 9-bit video
/// has no other source at all.
/// </summary>
public sealed class PcmTests
{
    [Theory]
    [InlineData(9, 1)]
    [InlineData(10, 1)]
    [InlineData(10, 0)]
    public void SamplesComeOutAsCoded(int depth, int chromaFormat)
    {
        const int Width = 32, Height = 16;
        Random random = new(depth);
        Writer sps = new(0x67);
        sps.Bits(110, 8);
        sps.Bits(0, 8);
        sps.Bits(30, 8);
        sps.Ue(0); // seq_parameter_set_id
        sps.Ue(chromaFormat);
        sps.Ue(depth - 8);
        sps.Ue(depth - 8);
        sps.Bits(0, 2); // transform bypass, scaling matrix
        sps.Ue(0); // log2_max_frame_num_minus4
        sps.Ue(2); // pic_order_cnt_type
        sps.Ue(1); // max_num_ref_frames
        sps.Bits(0, 1);
        sps.Ue((Width / 16) - 1);
        sps.Ue((Height / 16) - 1);
        sps.Bits(0b1100, 4); // frame MBs only, 8x8 inference, no cropping, no VUI

        Writer pps = new(0x68);
        pps.Ue(0);
        pps.Ue(0);
        pps.Bits(0, 2);
        pps.Ue(0);
        pps.Ue(0);
        pps.Ue(0);
        pps.Bits(0, 3);
        pps.Ue(0); // pic_init_qp_minus26, qs and the chroma offset, all 0
        pps.Ue(0);
        pps.Ue(0);
        pps.Bits(0, 3);

        Writer slice = new(0x65);
        slice.Ue(0); // first_mb_in_slice
        slice.Ue(7); // I
        slice.Ue(0);
        slice.Bits(0, 4); // frame_num
        slice.Ue(0); // idr_pic_id
        slice.Bits(0, 2);
        slice.Ue(0); // slice_qp_delta

        int chromaWidth = Width / 2, chromaHeight = Height / 2;
        ushort[] luma = [.. Enumerable.Range(0, Width * Height).Select(i => (ushort)(i % 3 == 0 ? 0 : random.Next(1 << depth)))];
        ushort[][] chroma = [.. Enumerable.Range(0, 2).Select(_ => Enumerable.Range(0, chromaWidth * chromaHeight)
            .Select(_ => (ushort)(chromaFormat == 0 ? 1 << (depth - 1) : random.Next(1 << depth))).ToArray())];
        for (int mb = 0; mb < Width / 16; mb++)
        {
            slice.Ue(25); // I_PCM
            slice.Align();
            for (int i = 0; i < 256; i++)
            {
                slice.Bits(luma[(i / 16 * Width) + (mb * 16) + (i % 16)], depth);
            }

            for (int i = 0; i < (chromaFormat == 0 ? 0 : 128); i++)
            {
                slice.Bits(chroma[i / 64][(i % 64 / 8 * chromaWidth) + (mb * 8) + (i % 8)], depth);
            }
        }

        byte[] stream = [.. sps.Finish(), .. pps.Finish(), .. slice.Finish()];
        using IVideoDecoder decoder = new H264DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.H264), new VideoDecoderOptions { ThreadCount = 1 });
        Assert.True(decoder.TrySend(new VideoPacket(stream, default)));
        decoder.Drain();
        Assert.True(decoder.TryReceive(out VideoFrame? frame));
        using (frame)
        {
            Assert.Equal(depth, frame.Format.BitDepth);
            Assert.False(frame.IsCorrupt);
            Assert.Equal(luma, Plane(frame, VideoPlane.Y));
            if (chromaFormat != 0)
            {
                Assert.Equal(chroma[0], Plane(frame, VideoPlane.U));
                Assert.Equal(chroma[1], Plane(frame, VideoPlane.V));
            }
        }
    }

    private static ushort[] Plane(VideoFrame frame, VideoPlane plane)
    {
        List<ushort> samples = [];
        for (int y = 0; y < frame.GetVisible(plane).Height; y++)
        {
            samples.AddRange(MemoryMarshal.Cast<byte, ushort>(frame.GetVisibleRow(plane, y)));
        }

        return [.. samples];
    }

    /// <summary>One NAL unit in an Annex B stream.</summary>
    private sealed class Writer(byte header)
    {
        private readonly List<bool> _bits = [];

        public void Bits(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                _bits.Add((value >> i & 1) != 0);
            }
        }

        public void Ue(int value) => Bits(value + 1, (2 * int.Log2(value + 1)) + 1);

        public void Align()
        {
            while (_bits.Count % 8 != 0)
            {
                _bits.Add(false);
            }
        }

        public byte[] Finish()
        {
            _bits.Add(true);
            Align();
            List<byte> bytes = [0, 0, 0, 1, header];
            int zeros = 0;
            foreach (bool[] eight in _bits.Chunk(8))
            {
                byte value = (byte)eight.Aggregate(0, (sum, bit) => (sum << 1) | (bit ? 1 : 0));
                if (zeros >= 2 && value <= 3)
                {
                    bytes.Add(3); // emulation prevention
                    zeros = 0;
                }

                bytes.Add(value);
                zeros = value == 0 ? zeros + 1 : 0;
            }

            return [.. bytes];
        }
    }
}
