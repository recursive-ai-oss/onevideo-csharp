using System.Diagnostics;
using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>
/// Files played from a stream whose reads block until the bytes have arrived, as a network stream's do. Eight seconds at
/// 30 fps: one WebM with sound and one MP4 without.
/// </summary>
public class StreamStallTests
{
    // About three seconds of either file.
    private const long Some = 100_000;

    private static string Sample(string name) => Path.Combine(AppContext.BaseDirectory, "Playback", "Data", name);

    [Theory]
    [InlineData("long.webm")]
    [InlineData("long.mp4")]
    public void WaitsForTheStreamAndCarriesOn(string name)
    {
        using var stream = new StallingStream(Sample(name), Some);
        using var rig = new Rig(threads: true);
        MediaPlayer player = rig.Player;
        player.Open(stream);
        Task play = player.Play();
        UntilStalled(rig, stream);
        Assert.True(play.IsCompletedSuccessfully);
        Assert.Equal(MediaReadyState.HaveCurrentData, player.ReadyState);
        Assert.False(player.Paused);
        Assert.Equal([MediaPlayerEvent.TimeUpdate, MediaPlayerEvent.Waiting], rig.Events.TakeLast(2));
        TimeSpan held = player.CurrentTime;
        Assert.InRange(held.TotalSeconds, 1.5, 4.5);

        // The clock stands still, however long it takes.
        rig.Events.Clear();
        Run(rig, 4000);
        Assert.Equal(held, player.CurrentTime);
        Assert.InRange(held.TotalSeconds - (rig.Frame() / 30.0), -0.002, 0.040);
        Assert.Equal([MediaPlayerEvent.Stalled], rig.Events);

        rig.Events.Clear();
        stream.Arrive(long.MaxValue);
        Until(rig, () => player.CurrentTime > held + TimeSpan.FromSeconds(1));
        Assert.Equal(
            [MediaPlayerEvent.CanPlay, MediaPlayerEvent.Playing, MediaPlayerEvent.CanPlayThrough],
            rig.Events.Where(e => e != MediaPlayerEvent.TimeUpdate));
        Until(rig, () => player.Ended);
        Assert.Equal(239, rig.Frame());
        Assert.Null(player.Error);
    }

    [Theory]
    [InlineData("long.webm")]
    [InlineData("long.mp4")]
    public void SeeksAndPausesWhileStalled(string name)
    {
        using var stream = new StallingStream(Sample(name), Some);
        using var rig = new Rig(threads: true);
        MediaPlayer player = rig.Player;
        player.Open(stream);
        _ = player.Play();
        UntilStalled(rig, stream);

        rig.Events.Clear();
        player.Seek(TimeSpan.FromSeconds(6));
        player.Pause();
        _ = player.Play();
        player.Pause();
        Run(rig, 200);
        Assert.True(player is { Seeking: true, Paused: true });
        Assert.Equal(6, player.CurrentTime.TotalSeconds);
        Assert.Contains(MediaPlayerEvent.Seeking, rig.Events);
        Assert.Contains(MediaPlayerEvent.Pause, rig.Events);
        Assert.DoesNotContain(MediaPlayerEvent.Seeked, rig.Events);

        stream.Arrive(long.MaxValue);
        Until(rig, () => rig.Events.Contains(MediaPlayerEvent.Seeked));
        Assert.Equal(180, rig.Frame());
        _ = player.Play();
        Until(rig, () => player.CurrentTime > TimeSpan.FromSeconds(6.5));
        Assert.Null(player.Error);
    }

    [Theory]
    [InlineData("long.webm")]
    [InlineData("long.mp4")]
    public void ClosingDoesNotWaitForABlockedRead(string name)
    {
        using var stream = new StallingStream(Sample(name), Some);
        var rig = new Rig(threads: true);
        rig.Player.Open(stream);
        _ = rig.Player.Play();
        UntilStalled(rig, stream);

        var watch = Stopwatch.StartNew();
        rig.Player.Seek(TimeSpan.FromSeconds(1));
        rig.Dispose();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
        Assert.True(stream.Disposed);
        Assert.True(stream.Reading);
        stream.Arrive(long.MaxValue);
    }

    [Theory]
    [InlineData("long.webm")]
    [InlineData("long.mp4")]
    public void OpeningAStalledStreamDoesNotBlock(string name)
    {
        using var stream = new StallingStream(Sample(name), 10);
        using var rig = new Rig(threads: true);
        MediaPlayer player = rig.Player;
        var watch = Stopwatch.StartNew();
        player.Open(stream);
        Task play = player.Play();
        player.Seek(TimeSpan.FromSeconds(2));
        Run(rig, 4000);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal(MediaReadyState.HaveNothing, player.ReadyState);
        Assert.Equal(MediaNetworkState.Loading, player.NetworkState);
        Assert.Equal(2, player.CurrentTime.TotalSeconds);
        Assert.Equal([MediaPlayerEvent.LoadStart, MediaPlayerEvent.Play, MediaPlayerEvent.Waiting, MediaPlayerEvent.Stalled], rig.Events);

        stream.Arrive(long.MaxValue);
        Until(rig, () => player.CurrentTime > TimeSpan.FromSeconds(2.5));
        Assert.Contains(MediaPlayerEvent.LoadedMetadata, rig.Events);
        Assert.Contains(MediaPlayerEvent.Seeked, rig.Events);
        Assert.True(play.IsCompletedSuccessfully);
        Assert.Null(player.Error);
    }

    [Fact]
    public void SoundAloneWaitsAndCarriesOn()
    {
        // Three seconds of 16 bit mono at 8 kHz, of which half has arrived.
        using var stream = new StallingStream(Sample("steps.wav"), 24_000);
        using var rig = new Rig(threads: true);
        rig.Player.Open(stream);
        _ = rig.Player.Play();
        UntilStalled(rig, stream);
        TimeSpan held = rig.Player.CurrentTime;
        Run(rig, 1000);
        Assert.Equal(held, rig.Player.CurrentTime);
        Assert.InRange(held.TotalSeconds, 0.5, 1.6);

        rig.Events.Clear();
        stream.Arrive(long.MaxValue);
        Until(rig, () => rig.Player.Ended);
        Assert.Contains(MediaPlayerEvent.Playing, rig.Events);
        Assert.InRange(rig.Player.CurrentTime.TotalSeconds, 2.95, 3.05);
    }

    [Fact]
    public void ClosesWhileStillOpening()
    {
        using var stream = new StallingStream(Sample("long.webm"), 10);
        using var rig = new Rig(threads: true);
        rig.Player.Open(stream, leaveOpen: true);
        Task play = rig.Player.Play();
        rig.Player.Close();
        rig.Player.Update();
        Assert.True(play.IsCanceled);
        Assert.False(stream.Disposed);
        Assert.Equal(MediaReadyState.HaveNothing, rig.Player.ReadyState);
        stream.Arrive(long.MaxValue);
        rig.Player.Open(Sample("long.webm"));
        rig.Player.Update();
        Assert.True(rig.Player.ReadyState >= MediaReadyState.HaveMetadata);
    }

    [Theory]
    [InlineData("long.webm")]
    [InlineData("long.mp4")]
    public void AStreamThatFailsIsANetworkError(string name)
    {
        using var stream = new StallingStream(Sample(name), Some);
        using var rig = new Rig(threads: true);
        rig.Player.Open(stream);
        _ = rig.Player.Play();
        UntilStalled(rig, stream);
        stream.Break();
        Until(rig, () => rig.Player.Error is not null);
        Assert.Equal(MediaErrorCode.Network, rig.Player.Error!.Code);
    }

    // Time on the manual clock, with a little real time in each step for the decoding threads.
    private static void Run(Rig rig, int milliseconds) => rig.Run(milliseconds, static () => Thread.Sleep(2));

    // Playing, and then out of data: the stream is being waited on and playback has had time to use up what it had. A
    // decoding thread that is merely slow lowers the state too, for a moment.
    private static void UntilStalled(Rig rig, StallingStream stream)
    {
        Until(rig, () => rig.Events.Contains(MediaPlayerEvent.Playing));
        Until(rig, () => stream.Reading && rig.Player.ReadyState < MediaReadyState.HaveFutureData);
        Run(rig, 500);
        Assert.True(rig.Player.ReadyState < MediaReadyState.HaveFutureData);
    }

    private static void Until(Rig rig, Func<bool> done)
    {
        var watch = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"Gave up: {rig.Player.ReadyState} at {rig.Player.CurrentTime}, {rig.Player.Error}; {string.Join(' ', rig.Events)}");
            Run(rig, 10);
        }
    }

    /// <summary>A file of which only the first so many bytes have arrived; a read blocks until it can be filled.</summary>
    private sealed class StallingStream(string path, long arrived) : Stream
    {
        private readonly byte[] _data = File.ReadAllBytes(path);
        private readonly object _lock = new();
        private long _arrived = arrived;
        private long _position;
        private bool _broken;
        private volatile bool _reading;

        public bool Disposed { get; private set; }

        public bool Reading => _reading;

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => _data.Length;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public void Arrive(long bytes)
        {
            lock (_lock)
            {
                _arrived = bytes;
                Monitor.PulseAll(_lock);
            }
        }

        public void Break()
        {
            lock (_lock)
            {
                _broken = true;
                Monitor.PulseAll(_lock);
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            lock (_lock)
            {
                int count = (int)Math.Clamp(_data.Length - _position, 0, buffer.Length);
                _reading = true;
                while (_position + count > _arrived && !_broken)
                {
                    Monitor.Wait(_lock);
                }

                _reading = false;
                ObjectDisposedException.ThrowIf(Disposed, this);
                if (_broken)
                {
                    throw new IOException("The connection was lost.");
                }

                _data.AsSpan((int)_position, count).CopyTo(buffer);
                _position += count;
                return count;
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => _position =
            offset + (origin == SeekOrigin.Begin ? 0 : origin == SeekOrigin.Current ? _position : _data.Length);

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        // Disposing does not wake a read that is waiting; it fails once it wakes.
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
