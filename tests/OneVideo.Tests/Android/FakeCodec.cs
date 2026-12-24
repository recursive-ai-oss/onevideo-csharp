using System.Runtime.InteropServices;
using RecursiveAI.OneVideo.Android;

namespace RecursiveAI.OneVideo.Tests.Android;

// Stands in for a device's codec: decodes with a managed decoder and lays pictures out as codecs do, with padded rows.
internal sealed unsafe class FakeCodec(IVideoDecoderFactory inner, VideoCodec video, FakeCodec.Faults faults) : ICodec
{
    public sealed class Faults
    {
        public int FailAtInput = -1; // the packet, counted over all codecs, whose queueing fails
        public int FailAtOutput = -1;
        public int HangAtInput = -1;
        public bool EightBitOnly;
        public int Lag; // pictures held back until the end of the stream, as a pipeline does
        public bool Silent; // takes packets and gives nothing
        public int Inputs;
        public int Outputs;
        public int Opened;
        public readonly TaskCompletionSource Release = new();
    }

    private readonly IVideoDecoder _decoder = Opened(inner, video, faults);
    private readonly nint _input = (nint)NativeMemory.Alloc(1 << 22);
    private readonly Queue<(long Time, byte[] Data, OutputLayout Layout)> _out = new();
    private byte[]? _current;
    private nint _pinned;
    private OutputLayout _layout;
    private bool _end;

    public string Name => "c2.fake.decoder";

    private static IVideoDecoder Opened(IVideoDecoderFactory inner, VideoCodec video, Faults faults)
    {
        faults.Opened++;
        return inner.Create(new VideoCodecConfiguration(video), new VideoDecoderOptions { ThreadCount = 1 });
    }

    public void Start(CodecSettings settings)
    {
    }

    public int DequeueInput(long timeoutUs) => _out.Count < 4 + faults.Lag && !_end ? 0 : -1;

    public nint GetInput(int index, out int capacity)
    {
        capacity = 1 << 22;
        return _input;
    }

    public void QueueInput(int index, int size, long presentationTimeUs, bool endOfStream)
    {
        if (endOfStream && faults.Silent)
        {
            return;
        }

        if (endOfStream)
        {
            _decoder.Drain();
            _end = true;
            Collect();
            return;
        }

        int number = faults.Inputs++;
        if (number == faults.FailAtInput)
        {
            throw new CodecException("injected");
        }

        if (number == faults.HangAtInput)
        {
            faults.Release.Task.Wait();
        }

        if (faults.Silent)
        {
            return;
        }

        VideoPacket packet = new(new ReadOnlySpan<byte>((void*)_input, size), TimeSpan.FromMicroseconds(presentationTimeUs));
        Assert.True(_decoder.TrySend(packet));
        Collect();
    }

    public bool DequeueOutput(long timeoutUs, out CodecOutput output)
    {
        output = default;
        if ((_out.Count > faults.Lag || _end) && _out.TryDequeue(out var next))
        {
            if (faults.Outputs++ == faults.FailAtOutput)
            {
                throw new CodecException("injected");
            }

            (long time, _current, _layout) = next;
            output = new CodecOutput(0, time, false, true);
            return true;
        }

        if (_end)
        {
            output = new CodecOutput(0, 0, true, false);
            return true;
        }

        Thread.Sleep(TimeSpan.FromMicroseconds(timeoutUs));
        return false;
    }

    public nint GetOutput(int index, out int length, out OutputLayout layout)
    {
        Unpin();
        _pinned = (nint)NativeMemory.Alloc((nuint)_current!.Length);
        _current.CopyTo(new Span<byte>((void*)_pinned, _current.Length));
        length = _current.Length;
        layout = _layout;
        return _pinned;
    }

    public void ReleaseOutput(int index) => Unpin();

    public void Flush()
    {
        _decoder.Flush();
        _out.Clear();
        _end = false;
    }

    public void Dispose()
    {
        _decoder.Dispose();
        Unpin();
        NativeMemory.Free((void*)_input);
    }

    private void Unpin()
    {
        NativeMemory.Free((void*)_pinned);
        _pinned = 0;
    }

    private void Collect()
    {
        while (_decoder.TryReceive(out VideoFrame? frame))
        {
            using (frame)
            {
                VideoRect visible = frame.Visible;
                int depth = faults.EightBitOnly ? 8 : frame.Format.BitDepth;
                (byte[] data, OutputLayout layout) = Lay(frame, depth, depth == 10 ? OutputCopy.P010 : OutputCopy.SemiPlanar, 32, 8);
                _out.Enqueue(((long)frame.Timestamp.TotalMicroseconds, data, layout));
            }
        }
    }

    // The frame's visible 4:2:0 picture in a buffer of the colour format, with padding after rows and planes.
    internal static (byte[] Data, OutputLayout Layout) Lay(VideoFrame frame, int depth, int format, int padX, int padY)
    {
        int width = frame.Visible.Width;
        int height = frame.Visible.Height;
        int bytes = depth > 8 ? 2 : 1;
        bool planar = format == OutputCopy.Planar;
        int stride = ((width + 1) * bytes) + padX;
        stride += stride & 1;
        int slice = height + padY;
        int chromaStride = planar ? (stride + 1) / 2 : stride;
        int chromaSlice = (slice + 1) / 2;
        byte[] data = new byte[(stride * slice) + (chromaStride * chromaSlice * (planar ? 2 : 1))];
        data.AsSpan().Fill(0xAB);
        for (int row = 0; row < height; row++)
        {
            for (int x = 0; x < width; x++)
            {
                Put((row * stride) + (x * bytes), VideoPlane.Y, x, row);
            }
        }

        for (int row = 0; row < (height + 1) / 2; row++)
        {
            for (int x = 0; x < (width + 1) / 2; x++)
            {
                int u = (stride * slice) + (row * chromaStride) + (planar ? x : 2 * x * bytes);
                Put(u, VideoPlane.U, x, row);
                Put(planar ? u + (chromaStride * chromaSlice) : u + bytes, VideoPlane.V, x, row);
            }
        }

        return (data, new OutputLayout(format, width, height, stride, slice, 0, 0, width - 1, height - 1));

        void Put(int at, VideoPlane plane, int x, int row)
        {
            int sample = frame.Format.BytesPerSample == 1
                ? frame.GetVisibleRow(plane, row)[x]
                : MemoryMarshal.Cast<byte, ushort>(frame.GetVisibleRow(plane, row))[x];
            if (bytes == 1)
            {
                data[at] = (byte)(frame.Format.BytesPerSample == 1 ? sample : sample >> 2);
            }
            else
            {
                // The low six bits are not part of the sample.
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), (ushort)((sample << 6) | 0x2A));
            }
        }
    }
}
