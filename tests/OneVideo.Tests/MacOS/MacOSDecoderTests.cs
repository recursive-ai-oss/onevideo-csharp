using RecursiveAI.OneVideo.MacOS;

namespace RecursiveAI.OneVideo.Tests.MacOS;

/// <summary>The macOS decoder against a system made up here: refusal, failure and order, on any machine.</summary>
public class MacOSDecoderTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(10);

    // The counts of a group of pictures in decoding order: I P B B P B B.
    private static readonly int[] Order = [0, 6, 2, 4, 12, 8, 10];

    [Fact]
    public async Task SwitchedOffNothingIsSupportedAndTheSystemIsNotAsked()
    {
        var system = new FakeSystem();
        var factory = new MacOSVideoDecoderFactory(system);
        await factory.Prepare();
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264)));
        Assert.Throws<UnsupportedVideoException>(() => factory.Create(Configuration(), VideoDecoderOptions.Default));
        Assert.Equal(0, system.Probes);
    }

    [Fact]
    public async Task OnAnotherSystemH264IsNotSupported()
    {
        Assert.SkipWhen(OperatingSystem.IsMacOS(), "This is about other systems.");
        var factory = new MacOSVideoDecoderFactory { H264 = true };
        await factory.Prepare();
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264)));
        Assert.Throws<UnsupportedVideoException>(() => factory.Create(Configuration(), VideoDecoderOptions.Default));
    }

    [Fact]
    public async Task SupportFollowsProfileLevelDepthAndSize()
    {
        var factory = new MacOSVideoDecoderFactory(new FakeSystem()) { H264 = true };
        await factory.Prepare();
        var query = new VideoFormatQuery(VideoCodec.H264) { Profile = 100, Level = 41, BitDepth = 8, Width = 1920, Height = 1080 };
        Assert.True(factory.Supports(query));
        Assert.False(factory.Supports(query with { Profile = 110 }));
        Assert.False(factory.Supports(query with { Level = 63 }));
        Assert.False(factory.Supports(query with { BitDepth = 10 }));
        Assert.False(factory.Supports(query with { Subsampling = ChromaSubsampling.Yuv422 }));
        Assert.False(factory.Supports(query with { Width = 8192, Height = 8192 }));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.Vp9)));
    }

    [Fact]
    public void PicturesComeInPresentationOrderAndASeekKeepsTheDecoder()
    {
        var system = new FakeSystem();
        using IVideoDecoder decoder = Create(system);
        List<int> expected = [.. Enumerable.Range(0, 3).SelectMany(g => Order.Index().OrderBy(o => o.Item).Select(o => (g * 7) + o.Index))];
        Assert.Equal(expected, Play(decoder, 0, 21));
        decoder.Flush();
        Assert.Equal(expected[7..], Play(decoder, 7, 21));
        Assert.Equal(1, system.Opened);
        Assert.Equal(0, system.Held);
    }

    [Fact]
    public void ALostDecoderIsReplacedAndNoPictureComesTwice()
    {
        var system = new FakeSystem();
        using IVideoDecoder decoder = Create(system);
        List<int> all = Play(decoder, 0, 21);
        decoder.Flush();
        system.FailAt = system.Decoded + 10;
        Assert.Equal(all, Play(decoder, 0, 21));
        Assert.Equal(2, system.Opened);
        Assert.Equal(0, system.Held);
    }

    [Fact]
    public void ADamagedPictureIsLeftOutAndARefusedKeyframeIsAnError()
    {
        var system = new FakeSystem { RefuseAt = 3, Refusal = VtFailure.Data };
        using IVideoDecoder decoder = Create(system);
        Assert.Equal([0, 3, 1, 5, 6, 4], Play(decoder, 0, 7));
        decoder.Flush();
        system.RefuseAt = system.Decoded + 1;
        Assert.Throws<VideoDataException>(() => decoder.TrySend(Packet(7)));
        Assert.True(decoder.TrySend(Packet(8))); // nothing to start from
        Assert.Equal(7, Play(decoder, 14, 21).Count);
    }

    [Fact]
    public void WithNoDecoderToGiveTheCallMayBeMadeAgain()
    {
        var system = new FakeSystem { RefuseAt = 1, Refusal = VtFailure.Busy };
        using IVideoDecoder decoder = Create(system);
        Assert.Throws<VideoDecoderBusyException>(() => decoder.TrySend(Packet(0)));
        decoder.Flush();
        Assert.Equal(7, Play(decoder, 0, 7).Count);
    }

    private static IVideoDecoder Create(FakeSystem system)
    {
        var factory = new MacOSVideoDecoderFactory(system) { H264 = true, ProbeWait = TimeSpan.FromSeconds(10) };
        return factory.Create(Configuration(), VideoDecoderOptions.Default);
    }

    private static VideoCodecConfiguration Configuration() => new(VideoCodec.H264);

    // Sends packets and drains; returns the numbers of the pictures in the order they come.
    private static List<int> Play(IVideoDecoder decoder, int from, int to)
    {
        var numbers = new List<int>();
        void Receive()
        {
            while (true)
            {
                if (decoder.TryReceive(out VideoFrame? frame))
                {
                    using (frame)
                    {
                        int number = frame.GetVisibleRow(VideoPlane.Y, 0)[0];
                        Assert.Equal(number * Tick, frame.Timestamp);
                        numbers.Add(number);
                    }
                }
                else if (!decoder.IsCatchingUp)
                {
                    return;
                }
            }
        }

        for (int i = from; i < to; i++)
        {
            while (!decoder.TrySend(Packet(i)))
            {
                Receive();
            }

            Receive();
        }

        decoder.Drain();
        Receive();
        return numbers;
    }

    // Baseline 64x48 in Annex B, pictures in groups of seven. After the slice header comes the packet's number, plus one.
    private static VideoPacket Packet(int number)
    {
        var data = new List<byte>();
        bool key = number % Order.Length == 0;
        if (key)
        {
            var sps = new Bits();
            sps.Put(66, 8);
            sps.Put(0, 8);
            sps.Put(30, 8);
            sps.Code(0); // id
            sps.Code(0); // frame_num of 4 bits
            sps.Code(0); // order count type 0
            sps.Code(2); // of 6 bits
            sps.Code(2); // reference frames
            sps.Put(0, 1);
            sps.Code(3);
            sps.Code(2);
            sps.Put(0b1100, 4); // frames only, direct 8x8, no cropping, no VUI
            var pps = new Bits();
            pps.Code(0);
            pps.Code(0);
            pps.Put(0, 2);
            pps.Code(0); // one slice group
            pps.Code(0);
            pps.Code(0);
            pps.Put(0, 3);
            pps.Code(0);
            pps.Code(0);
            pps.Code(0);
            pps.Put(0, 3);
            data.AddRange([0, 0, 0, 1, 0x67, .. sps.Bytes()]);
            data.AddRange([0, 0, 0, 1, 0x68, .. pps.Bytes()]);
        }

        var slice = new Bits();
        slice.Code(0); // first_mb_in_slice
        slice.Code(key ? 7 : 5); // I or P
        slice.Code(0);
        slice.Put(0, 4);
        if (key)
        {
            slice.Code(0); // idr_pic_id
        }

        slice.Put(Order[number % Order.Length], 6);
        slice.Put(0, key ? 2 : 3); // no override, modification or marking
        data.AddRange([0, 0, 0, 1, key ? (byte)0x65 : (byte)0x41, .. slice.Bytes(), (byte)(number + 1)]);
        return new VideoPacket(data.ToArray(), number * Tick, Tick, key);
    }

    private sealed class Bits
    {
        private readonly List<bool> _bits = [];

        public void Put(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                _bits.Add(((value >> i) & 1) != 0);
            }
        }

        public void Code(int value)
        {
            int length = 32 - int.LeadingZeroCount(value + 1);
            Put(0, length - 1);
            Put(value + 1, length);
        }

        // With the stop bit and emulation prevention.
        public byte[] Bytes()
        {
            var bytes = new List<byte>();
            List<bool> bits = [.. _bits, true];
            for (int at = 0; at < bits.Count; at += 8)
            {
                int value = 0;
                for (int i = 0; i < 8; i++)
                {
                    value = (value << 1) | (at + i < bits.Count && bits[at + i] ? 1 : 0);
                }

                if (value <= 3 && bytes.Count >= 2 && bytes[^1] == 0 && bytes[^2] == 0)
                {
                    bytes.Add(3);
                }

                bytes.Add((byte)value);
            }

            return [.. bytes];
        }
    }

    // A picture is its number: the last byte of the sample, less one.
    private sealed class FakeSystem : IVtApi
    {
        public int Probes { get; private set; }

        public int Opened { get; private set; }

        public int Decoded { get; private set; }

        public int Held { get; private set; }

        public int FailAt { get; set; }

        public int RefuseAt { get; set; }

        public VtFailure Refusal { get; set; }

        public VtCaps Probe()
        {
            Probes++;
            return new VtCaps(true);
        }

        public IVtDevice Open(bool hardware)
        {
            Opened++;
            return new Device(this);
        }

        public void Release(nint picture) => Held -= picture == 0 ? 0 : 1;

        private sealed class Device(FakeSystem system) : IVtDevice
        {
            public bool IsHardware => true;

            public void Configure(IReadOnlyList<byte[]> sets, bool fullRange, bool fresh)
            {
            }

            public nint Decode(ReadOnlySpan<byte> sample)
            {
                system.Decoded++;
                if (system.Decoded == system.FailAt)
                {
                    throw new VtException("lost");
                }

                if (system.Decoded == system.RefuseAt)
                {
                    throw new VtException("refused", system.Refusal);
                }

                system.Held++;
                return sample[^1];
            }

            public VtPicture Describe(nint picture) => new(64, 48);

            public void Copy(nint picture, int left, int top, int width, int height, Span<byte> luma, int lumaStride, Span<byte> chroma, int chromaStride) =>
                luma[0] = (byte)(picture - 1);

            public void Dispose()
            {
            }
        }
    }
}
