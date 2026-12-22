using System.Diagnostics.CodeAnalysis;

namespace RecursiveAI.OneVideo.Vp8;

/// <summary>Turns packets into frames: the colour stream and, for WebM alpha, a second VP8 stream whose luma is the alpha.</summary>
internal sealed class Vp8Decoder : IVideoDecoder
{
    private readonly VideoCodecConfiguration _configuration;
    private readonly VideoDecoderOptions _options;
    private readonly VideoColorDescription _color;
    private readonly VideoFramePool _pool;
    private readonly FrameDecoder _main;
    private FrameDecoder? _alpha;
    private VideoFrame? _ready;
    private bool _draining;
    private bool _disposed;

    public Vp8Decoder(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        _configuration = configuration;
        _options = options;
        _pool = new VideoFramePool(options.MaxFrameMemory);
        _main = new FrameDecoder(_pool, options);

        // The stream only knows BT.601 (section 9.2); the container may say more about primaries, transfer and siting.
        VideoColorDescription container = configuration.Color;
        _color = new VideoColorDescription(
            container.Primaries,
            container.Transfer,
            MatrixCoefficients.Smpte170M,
            false,
            container.ChromaLocation == ChromaLocation.Unspecified ? ChromaLocation.Center : container.ChromaLocation);
    }

    public bool TrySend(in VideoPacket packet)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_draining)
        {
            throw new InvalidOperationException("Flush the decoder before sending after Drain.");
        }

        if (_ready is not null)
        {
            return false;
        }

        // An empty packet is a dropped frame: the previous picture stays.
        if (packet.Data.IsEmpty)
        {
            return true;
        }

        bool hasAlpha = _configuration.HasAlpha || !packet.AlphaData.IsEmpty;
        VideoFrame frame = _main.Decode(packet.Data, hasAlpha, out bool show);
        try
        {
            if (hasAlpha)
            {
                DecodeAlpha(packet.AlphaData, frame);
            }

            if (show)
            {
                // The decoder keeps the pixels as a reference, so the caller gets its own view of them.
                VideoFrame output = frame.ShareBuffer();
                output.Timestamp = packet.Timestamp;
                output.Duration = packet.Duration;
                output.PixelAspectRatio = _configuration.PixelAspectRatio;
                output.Color = _color;
                _ready = output;
            }
        }
        finally
        {
            frame.Dispose();
        }

        return true;
    }

    public bool TryReceive([NotNullWhen(true)] out VideoFrame? frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        frame = _ready;
        _ready = null;
        return frame is not null;
    }

    public void Drain()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _draining = true;
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ready?.Dispose();
        _ready = null;
        _main.Reset();
        _alpha?.Reset();
        _draining = false;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            Flush();
            _pool.Dispose();
            _disposed = true;
        }
    }

    // A bad or missing alpha frame leaves the picture opaque and marked, and the alpha stream waits for its next key frame.
    private void DecodeAlpha(ReadOnlySpan<byte> data, VideoFrame frame)
    {
        VideoFrame? alpha = null;
        try
        {
            if (!data.IsEmpty)
            {
                _alpha ??= new FrameDecoder(_pool, _options);
                alpha = _alpha.Decode(data, false, out _);
                if (alpha.Visible != frame.Visible)
                {
                    throw new VideoDataException("The alpha picture's size differs from the colour picture's.");
                }
            }
        }
        catch (Exception exception) when (exception is VideoDataException or UnsupportedVideoException or VideoLimitExceededException)
        {
            alpha?.Dispose();
            alpha = null;
        }

        VideoPlaneLayout to = frame.GetLayout(VideoPlane.Alpha);
        Span<byte> destination = frame.GetPlane(VideoPlane.Alpha);
        if (alpha is null)
        {
            _alpha?.Reset();
            destination.Fill(255);
            frame.IsCorrupt = true;
            return;
        }

        using (alpha)
        {
            VideoPlaneLayout from = alpha.GetLayout(VideoPlane.Y);
            ReadOnlySpan<byte> source = alpha.GetPlane(VideoPlane.Y);
            // The whole coded plane, so that nothing left in the buffer by an earlier picture survives.
            for (int y = 0; y < to.Height; y++)
            {
                source.Slice(from.Origin + (y * from.Stride), to.Width)
                    .CopyTo(destination.Slice(to.Origin + (y * to.Stride), to.Width));
            }

            frame.IsCorrupt |= alpha.IsCorrupt;
        }
    }
}
