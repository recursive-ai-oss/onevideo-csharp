using System.Diagnostics;
using RecursiveAI.OneVideo.Windows;

namespace RecursiveAI.OneVideo.Tests.Windows;

/// <summary>The Windows decoder against a system made up here: refusal, failure and order, on any machine.</summary>
public class WindowsDecoderTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(10);

    [Fact]
    public async Task SwitchedOffNothingIsSupportedAndTheSystemIsNotTouched()
    {
        var system = new FakeSystem();
        var factory = new WindowsVideoDecoderFactory(system);
        await factory.Prepare();
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264)));
        Assert.Throws<UnsupportedVideoException>(() => factory.Create(Configuration(), VideoDecoderOptions.Default));
        Assert.Equal(0, system.Probes);
    }

    [Fact]
    public async Task WithoutADecoderInTheSystemH264IsNotSupported()
    {
        var log = new List<string>();
        var factory = new WindowsVideoDecoderFactory(new FakeSystem { Missing = "no media features" }) { H264 = true, Log = log.Add };
        await factory.Prepare();
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264)));
        var refusal = Assert.Throws<UnsupportedVideoException>(() => factory.Create(Configuration(), VideoDecoderOptions.Default));
        Assert.Contains("no media features", refusal.Message);
        Assert.Contains(log, l => l.Contains("no media features", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OffWindowsTheRealFactoryOnlySaysNo()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "This is about other systems.");
        var factory = new WindowsVideoDecoderFactory { H264 = true };
        await factory.Prepare();
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264)));
        Assert.Throws<UnsupportedVideoException>(() => factory.Create(Configuration(), VideoDecoderOptions.Default));
    }

    [Fact]
    public async Task TheAnswerComesQuicklyWhileTheSystemIsBeingAsked()
    {
        using var release = new ManualResetEventSlim();
        var factory = new WindowsVideoDecoderFactory(new FakeSystem { ProbeBlock = release }) { H264 = true };
        Task prepared = factory.Prepare();
        long start = Stopwatch.GetTimestamp();
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264)));
        Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(1));
        release.Set();
        await prepared;
        Assert.True(factory.Supports(new VideoFormatQuery(VideoCodec.H264)));
    }

    [Fact]
    public async Task SupportFollowsProfileLevelSizeAndHardware()
    {
        var factory = new WindowsVideoDecoderFactory(new FakeSystem()) { H264 = true };
        await factory.Prepare();
        var query = new VideoFormatQuery(VideoCodec.H264) { Profile = 100, Level = 41, BitDepth = 8, Width = 1920, Height = 1080 };
        Assert.True(factory.Supports(query));
        Assert.True(factory.IsPowerEfficient(query));
        Assert.False(factory.Supports(query with { Profile = 110 }));
        Assert.False(factory.Supports(query with { Level = 52 }));
        Assert.False(factory.Supports(query with { BitDepth = 10 }));
        Assert.False(factory.Supports(query with { Subsampling = ChromaSubsampling.Yuv422 }));
        Assert.False(factory.Supports(query with { Width = 7680, Height = 4320 }));
        Assert.False(factory.Supports(query with { Width = 40, Height = 40 }));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.Vp9)));

        // Beyond what the card takes, the system's software decoder does it.
        Assert.True(factory.Supports(query with { Width = 4096, Height = 2304 }));
        Assert.False(factory.IsPowerEfficient(query with { Width = 4096, Height = 2304 }));

        var software = new WindowsVideoDecoderFactory(new FakeSystem { NoHardware = true }) { H264 = true };
        await software.Prepare();
        Assert.True(software.Supports(query));
        Assert.False(software.IsPowerEfficient(query));
    }

    [Theory]
    [InlineData(110, 64, 48)]
    [InlineData(66, 8192, 4320)]
    public void AStreamBeyondTheDecoderIsRefusedBeforeItReachesTheSystem(int profile, int width, int height)
    {
        var system = new FakeSystem();
        using IVideoDecoder decoder = Create(system);
        Assert.ThrowsAny<VideoException>(() => decoder.TrySend(Packet(0, true, profile: profile, width: width, height: height)));
        Assert.Equal(0, system.Opened);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void FramesComeInPresentationOrderAndASeekKeepsTheDecoder(int delay)
    {
        var system = new FakeSystem { Delay = delay };
        using IVideoDecoder decoder = Create(system);
        Assert.Equal(Times(0, 30), Play(decoder, 0, 30, drain: true));
        decoder.Flush();
        Assert.Equal(Times(10, 20), Play(decoder, 10, 20, drain: true));
        Assert.Equal(1, system.Opened);
        decoder.Dispose();
        Assert.Equal(1, system.Closed);
    }

    [Fact]
    public void ANewSizeLosesNoPicture()
    {
        var system = new FakeSystem { Delay = 3 };
        using IVideoDecoder decoder = Create(system);
        var widths = new List<int>();
        Assert.Equal(Times(0, 20), Play(decoder, 0, 20, drain: true, widths: widths, width: i => i < 10 ? 64 : 128));
        Assert.Equal([64, 128], widths.Distinct());
        Assert.Equal(1, system.Opened);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(27)]
    public void ALostDeviceIsReplacedAndNoPictureIsLostOrRepeated(int failAt)
    {
        var system = new FakeSystem { Delay = 2, FailOnInput = failAt };
        using IVideoDecoder decoder = Create(system);
        Assert.Equal(Times(0, 30), Play(decoder, 0, 30, drain: true));
        Assert.Equal([true, true], system.Asked);
        decoder.Dispose();
        Assert.Equal(2, system.Closed);
    }

    [Fact]
    public void ADeviceLostAtTheEndOfTheStreamLosesNothing()
    {
        var system = new FakeSystem { Delay = 3, FailOnDrain = true };
        using IVideoDecoder decoder = Create(system);
        Assert.Equal(Times(0, 25), Play(decoder, 0, 25, drain: true));
        Assert.Equal(2, system.Opened);
    }

    [Fact]
    public void AStreamTheCardGoesOnFailingIsDecodedInSoftware()
    {
        var system = new FakeSystem { Delay = 2, HardwareFailsFrom = 13 };
        using IVideoDecoder decoder = Create(system);
        Assert.Equal(Times(0, 30), Play(decoder, 0, 30, drain: true));
        Assert.Equal([true, true, false], system.Asked);
    }

    [Fact]
    public void ACardWithNothingToGiveLeavesTheStreamToSoftware()
    {
        var system = new FakeSystem { HardwareBusy = true };
        using IVideoDecoder decoder = Create(system);
        Assert.Equal(Times(0, 20), Play(decoder, 0, 20, drain: true));
        Assert.Equal([true, false], system.Asked);
    }

    [Fact]
    public void WithoutADecoderToHaveTheErrorSaysSoAndALaterCallSucceeds()
    {
        var system = new FakeSystem { NoHardware = true, Busy = true };
        using IVideoDecoder decoder = Create(system);
        Assert.Throws<VideoDecoderBusyException>(() => decoder.TrySend(Packet(0, true)));
        system.Busy = false;
        var times = new List<TimeSpan>();
        for (int i = 1; i < 10; i++)
        {
            Send(decoder, Packet(i, false), times);
        }

        decoder.Drain();
        Receive(decoder, times);
        Assert.Equal(Times(0, 10), times);
        decoder.Dispose();
        Assert.Equal(system.Opened, system.Closed);
    }

    [Fact]
    public void ADecoderThatKeepsFailingEndsInADataErrorAndTheNextKeyframeIsTried()
    {
        var system = new FakeSystem { FailAlways = true };
        using IVideoDecoder decoder = Create(system);
        // Decoding again takes several calls where each is slow.
        Assert.Throws<VideoDataException>(() =>
        {
            decoder.TrySend(Packet(0, true));
            Receive(decoder, []);
        });
        Assert.Equal(system.Opened, system.Closed);
        system.FailAlways = false;
        Assert.True(decoder.TrySend(Packet(1, false))); // nothing to start from
        Assert.Equal(Times(30, 40), Play(decoder, 30, 40, drain: true));
    }

    [Fact]
    public async Task ACallThatNeverReturnsEndsInAnError()
    {
        using var release = new ManualResetEventSlim();
        var system = new FakeSystem { InputBlock = release };
        var factory = new WindowsVideoDecoderFactory(system) { H264 = true, CodecTimeout = TimeSpan.FromMilliseconds(200) };
        await factory.Prepare();
        IVideoDecoder decoder = factory.Create(Configuration(), VideoDecoderOptions.Default);
        Assert.Throws<UnsupportedVideoException>(() => decoder.TrySend(Packet(0, true)));
        Assert.Throws<UnsupportedVideoException>(() => decoder.TrySend(Packet(1, false)));
        Assert.False(factory.Supports(new VideoFormatQuery(VideoCodec.H264)));
        decoder.Dispose();
        release.Set();

        // The call returns after all: what it held is freed and the factory is usable again.
        Assert.True(SpinWait.SpinUntil(() => system.Closed == 1 && !factory.IsStuck, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void ForAnExactSeekTheFramesBeforeAreNotCopied()
    {
        var system = new FakeSystem { Delay = 1 };
        using IVideoDecoder decoder = Create(system);
        decoder.SkipTo(20 * Tick);
        Assert.Equal(Times(20, 30), Play(decoder, 0, 30, drain: true));
        Assert.Equal(10, system.Copies);
    }

    [Fact]
    public void WhatTheSystemReportsIsChecked()
    {
        var system = new FakeSystem { ReportedLeft = 1000 };
        using IVideoDecoder decoder = Create(system);
        Assert.Throws<VideoDataException>(() => Play(decoder, 0, 5, drain: true));
    }

    private static IVideoDecoder Create(FakeSystem system)
    {
        var factory = new WindowsVideoDecoderFactory(system) { H264 = true };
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

    /// <summary>A decoder that gives each picture after <see cref="Delay"/> more, and fails when told to.</summary>
    private sealed class FakeSystem : IMfApi
    {
        private int _closed;

        public string? Missing { get; init; }

        public ManualResetEventSlim? ProbeBlock { get; init; }

        public ManualResetEventSlim? InputBlock { get; init; }

        public int Delay { get; init; }

        public bool NoHardware { get; init; }

        public int FailOnInput { get; init; }

        public bool FailOnDrain { get; set; }

        public bool FailAlways { get; set; }

        public int HardwareFailsFrom { get; init; }

        public bool HardwareBusy { get; init; }

        public bool Busy { get; set; }

        public int? ReportedLeft { get; init; }

        public int Probes { get; private set; }

        public List<bool> Asked { get; } = [];

        public int Opened => Asked.Count;

        public int Closed => Volatile.Read(ref _closed);

        public int Copies { get; private set; }

        private int Inputs { get; set; }

        public MfCaps Probe()
        {
            Probes++;
            ProbeBlock?.Wait();
            return Missing is not null ? throw new MfException(Missing)
                : NoHardware ? new MfCaps(4096, 2304, 0, 0) : new MfCaps(4096, 2304, 1920, 1088);
        }

        public IMfDevice Open(int width, int height, bool hardware)
        {
            Asked.Add(hardware && !NoHardware);
            return new Device(this, hardware && !NoHardware);
        }

        private sealed class Device(FakeSystem system, bool hardware) : IMfDevice
        {
            private readonly Queue<(MfPicture Picture, byte Number)> _waiting = new();
            private byte _number;
            private bool _draining;

            public bool IsHardware => hardware;

            public bool TryInput(ReadOnlySpan<byte> data, long time)
            {
                system.InputBlock?.Wait();
                if ((hardware && system.HardwareBusy) || system.Busy)
                {
                    throw new MfException("out of memory", outOfMemory: true);
                }

                _draining = false;
                int input = ++system.Inputs;
                if (system.FailAlways || input == system.FailOnInput
                    || (hardware && system.HardwareFailsFrom > 0 && input >= system.HardwareFailsFrom))
                {
                    throw new MfException("lost");
                }

                // The made-up packets end with their number and the width in macroblocks.
                int width = data[^1] * 16;
                _waiting.Enqueue((new MfPicture(width, 48, system.ReportedLeft ?? 0, 0, width, 48, time, false, false), (byte)(data[^2] - 1)));
                return true;
            }

            public bool TryOutput(out MfPicture picture)
            {
                int keep = _draining ? 0 : system.Delay;
                if (_waiting.Count <= keep)
                {
                    picture = default;
                    return false;
                }

                (picture, _number) = _waiting.Dequeue();
                return true;
            }

            public void Copy(Span<byte> luma, int lumaStride, Span<byte> chroma, int chromaStride)
            {
                system.Copies++;
                luma.Fill(_number);
                chroma.Fill(128);
            }

            public void Drain()
            {
                if (system.FailOnDrain)
                {
                    system.FailOnDrain = false;
                    throw new MfException("lost");
                }

                _draining = true;
            }

            public void Flush()
            {
                _waiting.Clear();
                _draining = false;
            }

            public void Dispose() => Interlocked.Increment(ref system._closed);
        }
    }
}
