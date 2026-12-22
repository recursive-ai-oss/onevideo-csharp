using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace RecursiveAI.OneVideo;

/// <summary>
/// A decoder that draws its frames, for testing players and anything else downstream of decoding. Register it like any other.
/// </summary>
/// <remarks>
/// Each packet yields one 4:2:0 frame. The packet is the frame number (32 bits, little endian), optionally followed by a new
/// width and height (16 bits each). The number is drawn as 32 black or white blocks across the top, most significant first, so
/// <see cref="ReadFrameNumber"/> can recover it. The configuration gives the size (320x240 if none) and, as one optional byte
/// of <see cref="VideoCodecConfiguration.Data"/>, the bit depth.
/// </remarks>
public sealed class TestPatternDecoderFactory : IVideoDecoderFactory
{
    /// <summary>Frames a decoder holds before <see cref="IVideoDecoder.TrySend"/> returns false.</summary>
    public const int Capacity = 4;

    public string Name => "Test pattern";

    public bool Supports(in VideoFormatQuery query) => query.Codec == VideoCodec.TestPattern
        && query.BitDepth is null or (>= 8 and <= 16)
        && query.Subsampling is null or ChromaSubsampling.Yuv420;

    public IVideoDecoder Create(VideoCodecConfiguration configuration, VideoDecoderOptions options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);
        int depth = configuration.Data.IsEmpty ? 8 : configuration.Data.Span[0];
        if (depth is < 8 or > 16)
        {
            throw new UnsupportedVideoException($"test pattern bit depth {depth}");
        }

        return new Decoder(configuration, options, depth);
    }

    /// <summary>The number drawn in a test pattern frame.</summary>
    public static uint ReadFrameNumber(VideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        VideoPlaneLayout layout = frame.GetLayout(VideoPlane.Y);
        uint number = 0;
        for (int bit = 0; bit < 32; bit++)
        {
            int x = (int)((((2L * bit) + 1) * layout.Width) / 64);
            int sample = frame.Format.BytesPerSample == 1
                ? frame.GetPlane(VideoPlane.Y)[layout.Origin + x]
                : frame.GetPlane16(VideoPlane.Y)[layout.Origin + x] >> (frame.Format.BitDepth - 8);
            number = (number << 1) | (sample > 128 ? 1u : 0u);
        }

        return number;
    }

    private sealed class Decoder(VideoCodecConfiguration configuration, VideoDecoderOptions options, int depth) : IVideoDecoder
    {
        private readonly VideoFramePool _pool = new(options.MaxFrameMemory);
        private readonly Queue<VideoFrame> _ready = new(Capacity);
        private int _width = configuration.Width > 0 ? configuration.Width : 320;
        private int _height = configuration.Height > 0 ? configuration.Height : 240;
        private bool _draining;
        private bool _disposed;

        public bool TrySend(in VideoPacket packet)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_draining)
            {
                throw new InvalidOperationException("Flush the decoder before sending after Drain.");
            }

            if (_ready.Count == Capacity)
            {
                return false;
            }

            ReadOnlySpan<byte> data = packet.Data;
            if (data.Length is not (4 or 8))
            {
                throw new VideoDataException("A test pattern packet is 4 or 8 bytes.");
            }

            int width = _width;
            int height = _height;
            if (data.Length == 8)
            {
                width = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
                height = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);
            }

            options.CheckPictureSize(width, height);
            if (width < 32)
            {
                throw new UnsupportedVideoException("test pattern narrower than 32 samples");
            }

            (_width, _height) = (width, height);
            VideoFrame frame = _pool.Rent(new VideoFrameFormat(width, height, BitDepth: depth), clear: false);
            Draw(frame, BinaryPrimitives.ReadUInt32LittleEndian(data));
            frame.Timestamp = packet.Timestamp;
            frame.Duration = packet.Duration;
            frame.PixelAspectRatio = configuration.PixelAspectRatio;
            frame.Color = configuration.Color.Matrix == MatrixCoefficients.Unspecified
                ? new VideoColorDescription(ColorPrimaries.Bt709, TransferCharacteristics.Bt709, MatrixCoefficients.Bt709, false, ChromaLocation.Left)
                : configuration.Color;
            _ready.Enqueue(frame);
            return true;
        }

        public bool TryReceive([NotNullWhen(true)] out VideoFrame? frame)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _ready.TryDequeue(out frame);
        }

        public void Drain()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _draining = true;
        }

        public void Flush()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            while (_ready.TryDequeue(out VideoFrame? frame))
            {
                frame.Dispose();
            }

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

        // Luma: the number blocks over a ramp that moves with the number. Chroma: flat, stepping with the number.
        private static void Draw(VideoFrame frame, uint number)
        {
            for (VideoPlane plane = VideoPlane.Y; plane <= VideoPlane.V; plane++)
            {
                if (frame.Format.BytesPerSample == 1)
                {
                    Draw(frame.GetPlane(plane), frame.GetLayout(plane), plane, number, 0);
                }
                else
                {
                    Draw(frame.GetPlane16(plane), frame.GetLayout(plane), plane, number, frame.Format.BitDepth - 8);
                }
            }
        }

        private static void Draw<T>(Span<T> samples, VideoPlaneLayout layout, VideoPlane plane, uint number, int shift)
            where T : struct, INumber<T>
        {
            for (int y = 0; y < layout.Height; y++)
            {
                Span<T> row = samples.Slice(layout.Origin + (y * layout.Stride), layout.Width);
                if (plane != VideoPlane.Y)
                {
                    int flat = 64 + (int)((number * (plane == VideoPlane.U ? 8u : 24u)) % 128);
                    row.Fill(T.CreateTruncating(flat << shift));
                    continue;
                }

                bool blocks = y < (layout.Height + 7) / 8;
                for (int x = 0; x < row.Length; x++)
                {
                    int value = !blocks ? 16 + (int)((x + y + (number * 4L)) % 220)
                        : ((number >> (31 - (int)(x * 32L / row.Length))) & 1) != 0 ? 235 : 16;
                    row[x] = T.CreateTruncating(value << shift);
                }
            }
        }
    }
}
