using RecursiveAI.OneVideo.Av1;

namespace RecursiveAI.OneVideo.Android;

/// <summary>
/// What a keyframe says of its stream. <see cref="Unsupported"/> names why a codec is not to be given it;
/// <see cref="Restartable"/>, whether a new decoder can start at the packet.
/// </summary>
internal readonly record struct StreamInfo(int Width, int Height, int BitDepth, VideoColorDescription Color, string? Unsupported, bool Restartable);

/// <summary>
/// Reads the start of a packet: whether it is a keyframe, and if so what the stream is. The colour description is put
/// together from stream and container exactly as the managed decoders do it.
/// </summary>
internal struct StreamProbe(VideoCodecConfiguration configuration)
{
    private SequenceHeader? _sequence;

    /// <summary>Returns the stream's description for a keyframe, else null.</summary>
    /// <exception cref="VideoDataException">The packet is damaged.</exception>
    public StreamInfo? Read(ReadOnlySpan<byte> packet)
    {
        if (packet.IsEmpty)
        {
            throw new VideoDataException("Empty packet.");
        }

        return configuration.Codec == VideoCodec.Vp9 ? ReadVp9(packet) : ReadAv1(packet);
    }

    // VP9 specification, section 6.2: uncompressed_header().
    private readonly StreamInfo? ReadVp9(ReadOnlySpan<byte> packet)
    {
        BitReader r = new(packet);
        if (r.ReadBits(2) != 2)
        {
            throw new VideoDataException("Not a VP9 frame.");
        }

        int profile = (int)r.ReadBits(1);
        profile |= (int)r.ReadBits(1) << 1;
        if (profile == 3)
        {
            r.SkipBits(1);
        }

        if (r.ReadBit() || r.ReadBit())
        {
            return null; // shows an earlier frame, or is not a keyframe
        }

        r.SkipBits(2);
        if (r.ReadBits(24) != 0x498342)
        {
            throw new VideoDataException("Invalid VP9 frame sync code.");
        }

        int bitDepth = profile >= 2 ? (r.ReadBit() ? 12 : 10) : 8;
        int colorSpace = (int)r.ReadBits(3);
        bool fullRange = true;
        if (colorSpace != 7)
        {
            fullRange = r.ReadBit();
            if ((profile & 1) != 0)
            {
                r.SkipBits(3);
            }
        }
        else if ((profile & 1) != 0)
        {
            r.SkipBits(1);
        }

        int width = (int)r.ReadBits(16) + 1;
        int height = (int)r.ReadBits(16) + 1;
        (ColorPrimaries primaries, TransferCharacteristics transfer, MatrixCoefficients matrix) = colorSpace switch
        {
            1 or 3 => (ColorPrimaries.Smpte170M, TransferCharacteristics.Smpte170M, MatrixCoefficients.Smpte170M),
            2 => (ColorPrimaries.Bt709, TransferCharacteristics.Bt709, MatrixCoefficients.Bt709),
            4 => (ColorPrimaries.Smpte240M, TransferCharacteristics.Smpte240M, MatrixCoefficients.Smpte240M),
            5 => (ColorPrimaries.Bt2020, bitDepth == 12 ? TransferCharacteristics.Bt2020TwelveBit : TransferCharacteristics.Bt2020TenBit, MatrixCoefficients.Bt2020NonConstant),
            _ => (ColorPrimaries.Unspecified, TransferCharacteristics.Unspecified, MatrixCoefficients.Unspecified),
        };
        VideoColorDescription container = configuration.Color;
        VideoColorDescription color = new(
            container.Primaries == ColorPrimaries.Unspecified ? primaries : container.Primaries,
            container.Transfer == TransferCharacteristics.Unspecified ? transfer : container.Transfer,
            matrix == MatrixCoefficients.Unspecified ? container.Matrix : matrix,
            fullRange,
            container.ChromaLocation);
        string? unsupported = (profile & 1) != 0 ? "a chroma layout other than 4:2:0" : bitDepth > 10 ? "12-bit samples" : null;
        return new StreamInfo(width, height, bitDepth, color, unsupported, true);
    }

    // AV1 specification, sections 5.3 (OBUs) and 5.9.2 (the start of uncompressed_header()).
    private StreamInfo? ReadAv1(ReadOnlySpan<byte> packet)
    {
        bool sequenceHere = false;
        while (!packet.IsEmpty)
        {
            int header = packet[0];
            int type = (header >> 3) & 15;
            int at = 1 + ((header >> 2) & 1);
            long size = packet.Length - at;
            if ((header & 2) != 0)
            {
                size = 0;
                for (int i = 0; ; i++)
                {
                    if (i == 8 || at >= packet.Length)
                    {
                        throw new VideoDataException("Invalid AV1 OBU size.");
                    }

                    int b = packet[at++];
                    size |= (long)(b & 127) << (7 * i);
                    if (b < 128)
                    {
                        break;
                    }
                }
            }

            if (size < 0 || size > packet.Length - at)
            {
                throw new VideoDataException("AV1 OBU is longer than its data.");
            }

            ReadOnlySpan<byte> payload = packet.Slice(at, (int)size);
            if (type == 1)
            {
                _sequence = SequenceHeader.Parse(payload);
                sequenceHere = true;
            }
            else if (type is 3 or 6)
            {
                // The first frame of a temporal unit decides: show_existing_frame, then frame_type.
                if (_sequence is not { } s || payload.IsEmpty || (!s.ReducedStillPictureHeader && (payload[0] & 0xE0) != 0))
                {
                    return null;
                }

                VideoColorDescription color = s.ColorDescription.Matrix == MatrixCoefficients.Unspecified
                    && s.ColorDescription.Primaries == ColorPrimaries.Unspecified
                    && configuration.Color != VideoColorDescription.Unspecified
                    ? configuration.Color
                    : s.ColorDescription;
                string? unsupported = s.MonoChrome ? "monochrome" : s.SubsamplingX == 0 ? "a chroma layout other than 4:2:0" : null;
                return new StreamInfo(s.MaxFrameWidth, s.MaxFrameHeight, s.BitDepth, color, unsupported, sequenceHere && (s.ReducedStillPictureHeader || (payload[0] & 0x10) != 0));
            }

            packet = packet[(at + (int)size)..];
        }

        return null;
    }
}
