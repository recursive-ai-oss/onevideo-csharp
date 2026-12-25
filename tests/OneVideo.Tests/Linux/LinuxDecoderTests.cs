using System.Collections.Concurrent;
using System.Diagnostics;
using RecursiveAI.OneVideo.Linux;

namespace RecursiveAI.OneVideo.Tests.Linux;

/// <summary>The Linux decoder against a driver made up here: refusal, failure and order, without a graphics card.</summary>
public class LinuxDecoderTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(10);

    [Fact]
    public async Task SwitchedOffNothingIsSupportedAndNoDriverIsTouched()
    {
        var driver = new FakeDriver();
        var factory = new LinuxVideoDecoderFactory(driver);
        await factory.Prepare();
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264)));
        Assert.Throws<UnsupportedVideoException>(() => factory.Create(Configuration(), VideoDecoderOptions.Default));
        Assert.Equal(0, driver.Probes);
    }

    [Fact]
    public async Task WithoutLibrariesH264IsNotSupported()
    {
        var log = new List<string>();
        var factory = new LinuxVideoDecoderFactory(new FakeDriver { Missing = "not installed" }) { H264 = true, Log = log.Add };
        await factory.Prepare();
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264)));
        var refusal = Assert.Throws<UnsupportedVideoException>(() => factory.Create(Configuration(), VideoDecoderOptions.Default));
        Assert.Contains("not installed", refusal.Message);
        Assert.Contains(log, l => l.Contains("not installed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheAnswerComesQuicklyWhileTheDriverIsBeingAsked()
    {
        using var release = new ManualResetEventSlim();
        var factory = new LinuxVideoDecoderFactory(new FakeDriver { ProbeBlock = release }) { H264 = true };
        Task prepared = factory.Prepare();
        long start = Stopwatch.GetTimestamp();
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264)));
        Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(1));
        release.Set();
        await prepared;
        Assert.True(factory.Supports(new VideoFormatQuery(VideoCodec.H264)));
    }

    [Fact]
    public async Task SupportFollowsProfileLevelAndSize()
    {
        var factory = new LinuxVideoDecoderFactory(new FakeDriver()) { H264 = true };
        await factory.Prepare();
        var query = new VideoFormatQuery(VideoCodec.H264) { Profile = 100, Level = 41, BitDepth = 8, Width = 1920, Height = 1080 };
        Assert.True(factory.Supports(query));
        Assert.False(factory.Supports(query with { Profile = 110 }));
        Assert.False(factory.Supports(query with { Level = 61 }));
        Assert.False(factory.Supports(query with { BitDepth = 10 }));
        Assert.False(factory.Supports(query with { Subsampling = ChromaSubsampling.Yuv422 }));
        Assert.False(factory.Supports(query with { Width = 7680, Height = 4320 }));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.Vp9)));
    }

    [Theory]
    [InlineData(110, 64, 48)]
    [InlineData(66, 8192, 4320)]
    public void AStreamBeyondTheCardIsRefusedBeforeItReachesTheDriver(int profile, int width, int height)
    {
        var driver = new FakeDriver();
        var factory = new LinuxVideoDecoderFactory(driver) { H264 = true };
        SpinWait.SpinUntil(() => factory.Prepare().IsCompleted);
        using IVideoDecoder decoder = factory.Create(Configuration(), VideoDecoderOptions.Default);
        Assert.ThrowsAny<VideoException>(() => decoder.TrySend(Packet(0, true, profile: profile, width: width, height: height)));
        Assert.Equal(0, driver.Opened);
    }

    [Fact]
    public void AStartCodeInsideALengthPrefixedUnitIsDamage()
    {
        var driver = new FakeDriver();
        var factory = new LinuxVideoDecoderFactory(driver) { H264 = true };
        byte[] record = [1, 66, 0, 30, 0xFF, 0xE0, 0];
        using IVideoDecoder decoder = factory.Create(Configuration() with { Data = record }, VideoDecoderOptions.Default);
        byte[] packet = [0, 0, 0, 6, 0x65, 0x88, 0, 0, 1, 0x67];
        Assert.Throws<VideoDataException>(() => decoder.TrySend(new VideoPacket(packet, default, isKeyframe: true)));
        Assert.Equal(0, driver.Opened);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void FramesComeInPresentationOrderAndASeekKeepsTheDecoder(int delay)
    {
        var driver = new FakeDriver { Delay = delay };
        using IVideoDecoder decoder = Create(driver);
        Assert.Equal(Times(0, 30), Play(decoder, 0, 30, drain: true));
        decoder.Flush();
        Assert.Equal(Times(10, 20), Play(decoder, 10, 20, drain: true));
        Assert.Equal(1, driver.Opened);
        Assert.Equal(1, driver.Decoders);
        decoder.Dispose();
        Assert.Equal(1, driver.Closed);
    }

    [Fact]
    public void ANewSizeLosesNoPicture()
    {
        var driver = new FakeDriver { Delay = 3 };
        using IVideoDecoder decoder = Create(driver);
        var widths = new List<int>();
        Assert.Equal(Times(0, 20), Play(decoder, 0, 20, drain: true, widths: widths, width: i => i < 10 ? 64 : 128));
        Assert.Equal([64, 128], widths.Distinct());
        Assert.Equal(2, driver.Decoders);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(15, false)]
    [InlineData(27, false)]
    [InlineData(27, true)]
    public void ALostDeviceIsReplacedAndNoPictureIsLostOrRepeated(int failAt, bool slow)
    {
        var driver = new FakeDriver { Delay = 2, FailOnParse = failAt };
        using IVideoDecoder decoder = Create(driver, slow);
        Assert.Equal(Times(0, 30), Play(decoder, 0, 30, drain: true));
        Assert.Equal(2, driver.Opened);
        decoder.Dispose();
        Assert.Equal(2, driver.Closed);
    }

    [Fact]
    public void ADeviceLostAtTheEndOfTheStreamLosesNothing()
    {
        var driver = new FakeDriver { Delay = 3, FailOnEnd = true };
        using IVideoDecoder decoder = Create(driver);
        Assert.Equal(Times(0, 25), Play(decoder, 0, 25, drain: true));
        Assert.Equal(2, driver.Opened);
    }

    [Fact]
    public void WithoutADecoderToHaveTheErrorSaysSoAndALaterCallSucceeds()
    {
        var driver = new FakeDriver { Busy = true };
        using IVideoDecoder decoder = Create(driver);
        Assert.Throws<VideoDecoderBusyException>(() => decoder.TrySend(Packet(0, true)));
        driver.Busy = false;
        var times = new List<TimeSpan>();
        for (int i = 1; i < 10; i++)
        {
            Send(decoder, Packet(i, false), times);
        }

        decoder.Drain();
        Receive(decoder, times);
        Assert.Equal(Times(0, 10), times);
        decoder.Dispose();
        Assert.Equal(driver.Opened, driver.Closed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADriverThatKeepsFailingEndsInADataErrorAndTheNextKeyframeIsTried(bool slow)
    {
        var driver = new FakeDriver { FailAlways = true };
        using IVideoDecoder decoder = Create(driver, slow);

        // Where decoding again is slow, the error comes from a later call than the one that sent the packet.
        Assert.Throws<VideoDataException>(() => Send(decoder, Packet(0, true), []));
        Assert.Equal(4, driver.Opened); // the first, and three more
        Assert.Equal(4, driver.Closed);
        driver.FailAlways = false;
        Assert.True(decoder.TrySend(Packet(1, false))); // nothing to start from
        Assert.Equal(Times(30, 40), Play(decoder, 30, 40, drain: true));
    }

    [Fact]
    public async Task ACallThatNeverReturnsEndsInAnError()
    {
        using var release = new ManualResetEventSlim();
        var driver = new FakeDriver { ParseBlock = release };
        var factory = new LinuxVideoDecoderFactory(driver) { H264 = true, CodecTimeout = TimeSpan.FromMilliseconds(200) };
        await factory.Prepare();
        IVideoDecoder decoder = factory.Create(Configuration(), VideoDecoderOptions.Default);
        Assert.Throws<UnsupportedVideoException>(() => decoder.TrySend(Packet(0, true)));
        Assert.Throws<UnsupportedVideoException>(() => decoder.TrySend(Packet(1, false)));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264)));
        decoder.Dispose();
        release.Set();

        // The call returns after all: what it held is freed and the factory is usable again.
        Assert.True(SpinWait.SpinUntil(() => driver.Closed == 1 && !factory.IsStuck, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void ForAnExactSeekTheFramesBeforeAreNotCopied()
    {
        var driver = new FakeDriver { Delay = 1 };
        using IVideoDecoder decoder = Create(driver);
        decoder.SkipTo(20 * Tick);
        Assert.Equal(Times(20, 30), Play(decoder, 0, 30, drain: true));
        Assert.Equal(10, driver.Copies);
    }

    [Fact]
    public void WhatTheDriverReportsIsChecked()
    {
        var driver = new FakeDriver { ReportedIndex = 1000 };
        using IVideoDecoder decoder = Create(driver);
        Assert.Throws<VideoDataException>(() => Play(decoder, 0, 5, drain: true));
    }

    // Slow: every call that is decoding packets again returns after one, as it does where one takes long. Otherwise no
    // machine is slow enough for a call to return early, so that what a test sees does not depend on its speed.
    private static IVideoDecoder Create(FakeDriver driver, bool slow = false)
    {
        var factory = new LinuxVideoDecoderFactory(driver) { H264 = true, CatchUpSlice = slow ? TimeSpan.Zero : TimeSpan.FromMinutes(1) };
        SpinWait.SpinUntil(() => factory.Prepare().IsCompleted);
        return factory.Create(Configuration(), VideoDecoderOptions.Default);
    }

    private static VideoCodecConfiguration Configuration() => new(VideoCodec.H264);

    private static IEnumerable<TimeSpan> Times(int from, int to) => Enumerable.Range(from, to - from).Select(i => i * Tick);

    // Sends packets [from, to), one in every ten a keyframe, and returns the times of the frames given.
    private static List<TimeSpan> Play(IVideoDecoder decoder, int from, int to, bool drain, List<int>? widths = null, Func<int, int>? width = null)
    {
        var times = new List<TimeSpan>();
        for (int i = from; i < to; i++)
        {
            Send(decoder, Packet(i, (i - from) % 10 == 0, width: width?.Invoke(i) ?? 64), times, widths);
        }

        if (drain)
        {
            decoder.Drain();
            Receive(decoder, times, widths);
        }

        return times;
    }

    private static void Send(IVideoDecoder decoder, Sent packet, List<TimeSpan> times, List<int>? widths = null)
    {
        while (!decoder.TrySend(packet))
        {
            Receive(decoder, times, widths);
        }

        Receive(decoder, times, widths);
    }

    private static void Receive(IVideoDecoder decoder, List<TimeSpan> times, List<int>? widths = null)
    {
        while (true)
        {
            if (decoder.TryReceive(out VideoFrame? frame))
            {
                using (frame)
                {
                    // The driver writes the packet's number into the picture.
                    Assert.Equal((byte)(frame.Timestamp / Tick), frame.GetVisibleRow(VideoPlane.Y, 0)[0]);
                    times.Add(frame.Timestamp);
                    widths?.Add(frame.Visible.Width);
                }
            }
            else if (!decoder.IsCatchingUp)
            {
                return;
            }
        }
    }

    private readonly record struct Sent(byte[] Data, TimeSpan Timestamp, bool Key)
    {
        public static implicit operator VideoPacket(Sent sent) => new(sent.Data, sent.Timestamp, Tick, sent.Key);
    }

    // A packet in Annex B: parameter sets before an IDR picture's slice, or the slice of another picture. After the slice
    // header comes the packet's number, for the made-up driver.
    private static Sent Packet(int number, bool key, int profile = 66, int width = 64, int height = 48)
    {
        var data = new List<byte>();
        if (key)
        {
            var sps = new Bits();
            sps.Put(profile, 8);
            sps.Put(0, 8);
            sps.Put(30, 8);
            sps.Code(0); // id
            if (profile >= 100)
            {
                sps.Code(1); // 4:2:0
                sps.Code(2); // 10 bits
                sps.Code(2);
                sps.Put(0, 2);
            }

            sps.Code(0);
            sps.Code(2);
            sps.Code(1);
            sps.Put(0, 1);
            sps.Code((width / 16) - 1);
            sps.Code((height / 16) - 1);
            sps.Put(1, 1); // frames only
            sps.Put(1, 1);
            sps.Put(0, 2); // no cropping, no VUI
            sps.Put(1, 1);
            data.AddRange([0, 0, 0, 1, 0x67, .. sps.Bytes()]);
            data.AddRange([0, 0, 0, 1, 0x68, 0xCE, 0x38, 0x80]);
        }

        data.AddRange([0, 0, 0, 1, key ? (byte)0x65 : (byte)0x41, 0x88, 0x84, (byte)(number + 1), (byte)(width / 16)]);
        return new Sent([.. data], number * Tick, key);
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

        // With emulation prevention (section 7.4.1).
        public byte[] Bytes()
        {
            var bytes = new List<byte>();
            for (int i = 0; i < _bits.Count; i += 8)
            {
                int value = 0;
                for (int j = 0; j < 8; j++)
                {
                    value = (value << 1) | (i + j < _bits.Count && _bits[i + j] ? 1 : 0);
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

    /// <summary>A parser that shows each picture after <see cref="Delay"/> more, and fails when told to.</summary>
    private sealed class FakeDriver : INvApi
    {
        private int _closed;

        public string? Missing { get; init; }

        public ManualResetEventSlim? ProbeBlock { get; init; }

        public ManualResetEventSlim? ParseBlock { get; init; }

        public int Delay { get; init; }

        public int FailOnParse { get; set; }

        public bool FailOnEnd { get; set; }

        public bool FailAlways { get; set; }

        public bool Busy { get; set; }

        public int? ReportedIndex { get; init; }

        public int Probes { get; private set; }

        public int Opened { get; private set; }

        public int Closed => Volatile.Read(ref _closed);

        public int Decoders { get; private set; }

        public int Copies { get; private set; }

        private int Parses { get; set; }

        public NvCaps Probe()
        {
            Probes++;
            ProbeBlock?.Wait();
            return Missing is null ? new NvCaps(48, 16, 4096, 4096, 65536) : throw new NvException(Missing);
        }

        public INvDevice Open(INvSink sink)
        {
            Opened++;
            return new Device(this, sink);
        }

        private sealed class Device(FakeDriver driver, INvSink sink) : INvDevice
        {
            private readonly Queue<NvDisplay> _waiting = new();
            private readonly ConcurrentDictionary<int, byte> _surfaces = new();
            private NvFormat _format;
            private int _index;
            private bool _announced;

            public void CreateParser()
            {
                _waiting.Clear();
                _announced = false;
            }

            public void Parse(ReadOnlySpan<byte> data, long timestamp, bool endOfStream)
            {
                driver.ParseBlock?.Wait();
                if (endOfStream)
                {
                    if (driver.FailOnEnd)
                    {
                        driver.FailOnEnd = false;
                        throw new NvException("lost");
                    }

                    Show(0);
                    return;
                }

                if (driver.FailAlways || ++driver.Parses == driver.FailOnParse)
                {
                    throw new NvException("lost");
                }

                // The made-up packets end with their number and the width in macroblocks.
                int width = data[^1] * 16;
                if (!_announced || _format.CodedWidth != width)
                {
                    var format = new NvFormat(4, 8, 1, width, 48, 0, 0, width, 48, 4);
                    if (sink.Sequence(format) == 0)
                    {
                        throw new NvException("the sequence was refused");
                    }

                    _announced = true;
                }

                int index = driver.ReportedIndex ?? _index++ % 8;
                if (!sink.Decode(width / 16, 3, index, 1))
                {
                    throw new NvException("the picture was refused");
                }

                _surfaces[index] = (byte)(data[^2] - 1);
                _waiting.Enqueue(new NvDisplay(index, true, false, 0, timestamp));
                Show(driver.Delay);
            }

            private void Show(int keep)
            {
                while (_waiting.Count > keep)
                {
                    sink.Display(_waiting.Dequeue());
                }
            }

            public void CreateDecoder(in NvFormat format, int surfaces)
            {
                if (driver.Busy)
                {
                    throw new NvException("out of memory", outOfMemory: true);
                }

                driver.Decoders++;
                _format = format;
            }

            public void Decode(nint picture)
            {
            }

            public bool Copy(in NvDisplay display, Span<byte> luma, int lumaStride, Span<byte> chroma, int chromaStride)
            {
                driver.Copies++;
                luma.Fill(_surfaces[display.Index]);
                chroma.Fill(128);
                return true;
            }

            public void Dispose() => Interlocked.Increment(ref driver._closed);
        }
    }
}
