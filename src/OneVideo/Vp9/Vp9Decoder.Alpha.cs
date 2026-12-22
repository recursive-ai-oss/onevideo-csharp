using System.Runtime.InteropServices;

namespace RecursiveAI.OneVideo.Vp9;

// WebM alpha: a second VP9 stream, carried beside the colour one, whose luma is the alpha plane. It has a decoder and key
// frames of its own. A missing or damaged alpha frame leaves the picture opaque and marked, until the next alpha key frame.
internal sealed partial class Vp9Decoder
{
    // More than the pictures either decoder holds; beyond it, alpha pictures whose colour never came are dropped.
    private const int MaxWaitingAlpha = 4 * MaxDepth;

    private Vp9Decoder? _alpha;

    // Decoded alpha pictures waiting for their colour, each with the number of its packet.
    private readonly Queue<(long Sequence, VideoFrame Frame)> _alphaFrames = new(MaxWaitingAlpha + 1);

    // Alpha packets that gave no usable picture, and the number of the last alpha key frame sent.
    private readonly List<long> _damagedAlpha = new(16);
    private long _alphaKey;

    // Hands the packet's alpha data to the alpha decoder, under the packet's number.
    private void SendAlpha(ReadOnlySpan<byte> data, long sequence)
    {
        _alpha ??= new Vp9Decoder(
            new VideoCodecConfiguration(VideoCodec.Vp9),
            _options with { MaxFrameMemory = Math.Max(1, _options.MaxFrameMemory / 4) });
        if (data.IsEmpty)
        {
            _damagedAlpha.Add(sequence);
            return;
        }

        // frame_type and show_existing_frame, both zero in a key frame of profile 0 (6.2).
        if ((data[0] & 0x0C) == 0)
        {
            _alphaKey = sequence;
        }

        try
        {
            VideoPacket packet = new(data, new TimeSpan(sequence));
            while (!_alpha.TrySend(packet))
            {
                TakeAlpha();
            }
        }
        catch (VideoException)
        {
            _damagedAlpha.Add(sequence);
        }
    }

    // Moves the alpha decoder's next picture to the queue, waiting for it. False when it holds none.
    private bool TakeAlpha()
    {
        while (true)
        {
            try
            {
                if (!_alpha!.Receive(wait: true, out VideoFrame? frame))
                {
                    return false;
                }

                if (_alphaFrames.Count == MaxWaitingAlpha)
                {
                    _alphaFrames.Dequeue().Frame.Dispose();
                }

                _alphaFrames.Enqueue((frame.Timestamp.Ticks, frame));
                return true;
            }
            catch (VideoException)
            {
                _damagedAlpha.Add(_alpha!._errorTimestamp.Ticks);
            }
        }
    }

    // Puts the alpha of packet `sequence` on the colour picture, which may have to be copied first.
    private VideoFrame AddAlpha(VideoFrame picture, long sequence, long keySequence, bool repeat)
    {
        VideoFrame? alpha = null;
        while (_alphaFrames.Count > 0 || TakeAlpha())
        {
            (long at, VideoFrame frame) = _alphaFrames.Peek();
            if (at > sequence)
            {
                break;
            }

            _alphaFrames.Dequeue();
            if (at == sequence)
            {
                alpha = frame;
                break;
            }

            frame.Dispose();
        }

        bool damaged = false;
        for (int i = _damagedAlpha.Count - 1; i >= 0; i--)
        {
            long at = _damagedAlpha[i];
            if (at < keySequence)
            {
                _damagedAlpha.RemoveAt(i);
            }
            else
            {
                damaged |= at <= sequence;
            }
        }

        using (alpha)
        {
            // A picture shown before has been handed out with its buffer, which must not change under its holder.
            if (repeat || !picture.Format.HasAlpha)
            {
                picture = CopyWithAlphaPlane(picture);
            }

            VideoFrameFormat format = picture.Format;
            bool usable = !damaged && alpha is not null && alpha.Visible == picture.Visible && alpha.Format.BitDepth == format.BitDepth;
            if (usable)
            {
                CopyPlane(alpha!, VideoPlane.Y, picture, VideoPlane.Alpha);
                picture.IsCorrupt |= alpha!.IsCorrupt;
            }
            else
            {
                if (format.BytesPerSample == 1)
                {
                    picture.GetPlane(VideoPlane.Alpha).Fill(255);
                }
                else
                {
                    picture.GetPlane16(VideoPlane.Alpha).Fill((ushort)((1 << format.BitDepth) - 1));
                }

                picture.IsCorrupt = true;
            }
        }

        return picture;
    }

    private VideoFrame CopyWithAlphaPlane(VideoFrame picture)
    {
        VideoFrame copy = _pool.Rent(picture.Format with { HasAlpha = true });
        for (VideoPlane plane = VideoPlane.Y; plane <= VideoPlane.V; plane++)
        {
            CopyPlane(picture, plane, copy, plane);
        }

        copy.SetVisible(picture.Visible);
        copy.Color = picture.Color;
        copy.PixelAspectRatio = picture.PixelAspectRatio;
        copy.Timestamp = picture.Timestamp;
        copy.Duration = picture.Duration;
        copy.IsCorrupt = picture.IsCorrupt;
        picture.Dispose();
        return copy;
    }

    // The whole coded plane, so that nothing left in the buffer by an earlier picture survives.
    private static void CopyPlane(VideoFrame source, VideoPlane sourcePlane, VideoFrame target, VideoPlane targetPlane)
    {
        int bytes = target.Format.BytesPerSample;
        VideoPlaneLayout from = source.GetLayout(sourcePlane);
        VideoPlaneLayout to = target.GetLayout(targetPlane);
        ReadOnlySpan<byte> read = bytes == 1 ? source.GetPlane(sourcePlane) : MemoryMarshal.AsBytes(source.GetPlane16(sourcePlane));
        Span<byte> write = bytes == 1 ? target.GetPlane(targetPlane) : MemoryMarshal.AsBytes(target.GetPlane16(targetPlane));
        for (int y = 0; y < to.Height; y++)
        {
            read.Slice((from.Origin + (y * from.Stride)) * bytes, to.Width * bytes).CopyTo(write[((to.Origin + (y * to.Stride)) * bytes)..]);
        }
    }

    private void ResetAlpha()
    {
        _alpha?.Flush();
        while (_alphaFrames.TryDequeue(out (long, VideoFrame Frame) waiting))
        {
            waiting.Frame.Dispose();
        }

        _damagedAlpha.Clear();
        _alphaKey = 0;
    }
}
