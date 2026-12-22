using OneAudio;
using RecursiveAI.OneMedia;
using RecursiveAI.OneMedia.Audio;
using RecursiveAI.OneMedia.Matroska;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>The video track of a file, demuxed by OneMedia on its own reader so audio and video read independently.</summary>
internal sealed class FileVideoFeed : IVideoFeed
{
    private readonly MediaFile _file;
    private readonly IDemuxer _demuxer;
    private readonly MediaTrack _track;
    private byte[] _data = new byte[64 * 1024];
    private byte[] _alpha = [];
    private int _length;
    private int _alphaLength;
    private TimeSpan _timestamp;
    private TimeSpan _duration;
    private bool _keyframe;

    public FileVideoFeed(MediaFile file, MediaTrack track)
    {
        _file = file;
        _demuxer = file.Demuxer!;
        _track = track;
        foreach (MediaTrack other in file.Tracks)
        {
            _demuxer.SetTrackEnabled(other.Index, other.Index == track.Index);
        }

        VideoTrackInfo info = track.Video ?? default;
        var color = track.DescribeCodec()?.Color;
        Configuration = new VideoCodecConfiguration(new VideoCodec(track.Codec.Name))
        {
            Data = track.Configuration.Data,
            Width = info.Width,
            Height = info.Height,
            PixelAspectRatio = info.PixelAspectNumerator > 0 && info.PixelAspectDenominator > 0
                ? new PixelAspectRatio(info.PixelAspectNumerator, info.PixelAspectDenominator)
                : PixelAspectRatio.Square,
            Color = color is { IsSignalled: true } c
                ? new VideoColorDescription((ColorPrimaries)c.Primaries, (TransferCharacteristics)c.Transfer, (MatrixCoefficients)c.Matrix, c.FullRange)
                : VideoColorDescription.Unspecified,
        };
        RotationDegrees = info.RotationDegrees;
    }

    public VideoCodecConfiguration Configuration { get; }

    public int RotationDegrees { get; }

    public bool IsDisposable { get; private set; }

    public VideoPacket Current => new(_data.AsSpan(0, _length), _timestamp, _duration, _keyframe, _alpha.AsSpan(0, _alphaLength));

    public FeedStatus Next()
    {
        while (_demuxer.TryReadPacket(out var packet))
        {
            PacketInfo info = packet.Info;
            if (info.TrackIndex != _track.Index)
            {
                continue;
            }

            _length = Copy(packet.Data, ref _data);
            _alphaLength = _demuxer is MatroskaDemuxer matroska ? Copy(matroska.LastBlockAdditional, ref _alpha) : 0;
            _timestamp = _track.PresentationTime(info.Pts.IsKnown ? info.Pts : info.Dts).ToTimeSpan();
            _duration = info.Duration.IsKnown ? info.Duration.ToTimeSpan() : default;
            _keyframe = info.IsKeyframe;
            IsDisposable = (info.Flags & PacketAttributes.Disposable) != 0;
            return FeedStatus.Data;
        }

        return FeedStatus.Ended;
    }

    public void Seek(TimeSpan time)
    {
        // The demuxer seeks in packet time; take the edit list's shift back off.
        TimeSpan shift = _track.PresentationTime(MediaTime.FromTimeSpan(TimeSpan.Zero)).ToTimeSpan();
        _demuxer.Seek(MediaTime.FromTimeSpan(time - shift));
    }

    public void Dispose() => _file.Dispose();

    private static int Copy(ReadOnlySpan<byte> source, ref byte[] target)
    {
        if (source.Length > target.Length)
        {
            target = new byte[Math.Max(source.Length, target.Length * 2)];
        }

        source.CopyTo(target);
        return source.Length;
    }
}

/// <summary>The audio track of a file, decoded by OneAudio.</summary>
/// <remarks>
/// A seek uses the decoder's own when that works. Where it does not (Vorbis from a container has none; a track whose
/// packets start late seeks by packet time, not by frames of sound; a damaged index can make it search for ever, which
/// <see cref="GuardedPacketSource"/> stops), a new decoder is read forward to the target.
/// </remarks>
internal sealed class FileAudioFeed : IAudioFeed
{
    private const int SkipFrames = 4096;

    private readonly Func<MediaFile> _open;
    private readonly int _trackIndex;
    private readonly long _start; // frames of silence before the track begins
    private readonly bool _packetsStartAtZero;
    private MediaFile? _file;
    private IAudioDecoder _decoder;
    private GuardedPacketSource? _packets;
    private float[]? _discard;
    private long _silence;
    private long _skip;

    /// <param name="open">Opens the file again, with its own reader.</param>
    /// <param name="trackIndex">The audio track.</param>
    public FileAudioFeed(Func<MediaFile> open, int trackIndex)
    {
        _open = open;
        _trackIndex = trackIndex;
        TimeSpan first = TimeSpan.Zero;
        using (MediaFile probe = open())
        {
            MediaTrack track = probe.Tracks[trackIndex];
            Only(probe, trackIndex);
            if (probe.Demuxer!.TryReadPacket(out var packet))
            {
                first = track.PresentationTime(packet.Info).ToTimeSpan();
                _packetsStartAtZero = packet.Info.Pts.ToTimeSpan() <= TimeSpan.FromMilliseconds(1);
            }
        }

        _decoder = CreateDecoder();
        _start = Math.Max(0, Frames(first));
        _silence = _start;
    }

    public int SampleRate => _decoder.Format.SampleRate;

    public int Channels => _decoder.Format.Channels;

    public FeedStatus Read(Span<float> destination, out int frames)
    {
        int room = destination.Length / Channels;
        if (_silence > 0)
        {
            frames = (int)Math.Min(room, _silence);
            destination[..(frames * Channels)].Clear();
            _silence -= frames;
            return FeedStatus.Data;
        }

        if (_skip > 0)
        {
            // A piece at a time, so a long skip can be abandoned.
            _discard ??= new float[SkipFrames * Channels];
            int skipped = _decoder.Read(_discard.AsSpan(0, (int)Math.Min(SkipFrames, _skip) * Channels));
            _skip = skipped > 0 ? _skip - skipped : 0;
            frames = 0;
            return FeedStatus.Data;
        }

        frames = _decoder.Read(destination[..(room * Channels)]);
        return frames > 0 ? FeedStatus.Data : FeedStatus.Ended;
    }

    public void Seek(TimeSpan time)
    {
        long frame = Frames(time) - _start;
        _silence = Math.Max(0, -frame);
        _skip = 0;
        frame = Math.Max(0, frame);
        if (_decoder.LengthFrames >= 0)
        {
            frame = Math.Min(frame, _decoder.LengthFrames);
        }

        if (frame == _decoder.PositionFrames)
        {
            return;
        }

        if (frame > 0 && _decoder.CanSeek && _packetsStartAtZero)
        {
            _packets?.Rearm();
            try
            {
                _decoder.Seek(frame);
                return;
            }
            catch (InvalidDataException)
            {
                // Fall through to reading forward.
            }
        }

        CloseDecoder();
        _decoder = CreateDecoder();
        _skip = frame;
    }

    public void Dispose() => CloseDecoder();

    private static void Only(MediaFile file, int trackIndex)
    {
        foreach (MediaTrack other in file.Tracks)
        {
            file.Demuxer!.SetTrackEnabled(other.Index, other.Index == trackIndex);
        }
    }

    private IAudioDecoder CreateDecoder()
    {
        _file = _open();
        MediaTrack track = _file.Tracks[_trackIndex];
        Only(_file, _trackIndex);
        if (!MediaTrackPacketSource.IsSupported(track.Codec))
        {
            _packets = null;
            return _file.Decode(track);
        }

        _packets = new GuardedPacketSource(MediaTrackPacketSource.Create(_file.Demuxer!, track));
        return MediaAudioExtensions.CreateRegistry().GetCodec(_packets.Codec).CreateDecoder(_packets, new AudioLimits());
    }

    private void CloseDecoder()
    {
        _decoder.Dispose();
        _file?.Dispose();
    }

    private long Frames(TimeSpan time) => (long)Math.Round(time.TotalSeconds * _decoder.Format.SampleRate);
}

/// <summary>A packet source that gives up on a decoder which keeps asking it to seek instead of looping with it for ever.</summary>
internal sealed class GuardedPacketSource(IPacketSource inner) : IPacketSource
{
    private const int Limit = 64;
    private int _seeks;

    public OneAudio.CodecId Codec => inner.Codec;

    public long LengthFrames => inner.LengthFrames;

    public bool CanSeek => inner.CanSeek;

    public ReadOnlyMemory<byte> CodecConfig => inner.CodecConfig;

    public int SampleRate => inner.SampleRate;

    public int Channels => inner.Channels;

    public int TimeScale => inner.TimeScale;

    public int PrimingFrames => inner.PrimingFrames;

    public void Rearm() => _seeks = 0;

    public bool TryReadPacket(out OneAudio.PacketView packet) => inner.TryReadPacket(out packet);

    public void SeekToFrame(long frame, out long startFrame)
    {
        if (++_seeks > Limit)
        {
            throw new InvalidDataException("The audio index does not lead to the target.");
        }

        inner.SeekToFrame(frame, out startFrame);
    }

    public void Dispose() => inner.Dispose();
}
