using OneAudio;
using RecursiveAI.OneMedia;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>A container's MP3 packets, one MPEG audio frame each, as OneAudio's MP3 codec takes them.</summary>
internal sealed class Mp3PacketSource(IDemuxer demuxer, MediaTrack track, bool ownsDemuxer) : IPacketSource
{
    private byte[] _data = new byte[2048];
    private int _length;
    private long _start; // the current packet's first frame, counted from the first one heard
    private bool _held; // read by a seek, and not yet given
    private long? _origin; // the first packet's time, in frames

    public OneAudio.CodecId Codec => OneAudio.CodecId.Mp3;

    public int SampleRate => track.Audio?.SampleRate ?? 0;

    public int Channels => track.Audio?.Channels ?? 0;

    public int TimeScale => SampleRate;

    public int PrimingFrames { get; } =
        track.Edit.Priming.IsKnown ? (int)Frames(track.Edit.Priming.ToTimeSpan(), track.Audio?.SampleRate ?? 0) : 0;

    // What an edit list or a tag says is heard; otherwise all there is.
    public long LengthFrames =>
        track.Duration.IsKnown && (track.Edit.Edits is not null || track.Edit.EndPadding is { IsKnown: true, Ticks: > 0 })
            ? Frames(track.Duration.ToTimeSpan() - (track.Edit.StartTime.IsKnown ? track.Edit.StartTime.ToTimeSpan() : default), SampleRate)
            : -1;

    public bool CanSeek => demuxer.CanSeek;

    public bool TryReadPacket(out OneAudio.PacketView packet)
    {
        if (!_held && !Next())
        {
            packet = default;
            return false;
        }

        _held = false;
        packet = new OneAudio.PacketView(_data.AsSpan(0, _length), -1, false);
        return true;
    }

    public void SeekToFrame(long frame, out long startFrame)
    {
        if (_origin is null)
        {
            Next(); // learns the first packet's time
        }

        long packetTime = (_origin ?? 0) + frame + PrimingFrames;
        demuxer.Seek(new MediaTime(Math.Max(0, packetTime), Math.Max(1, SampleRate)));
        _held = Next();
        startFrame = _held ? _start : frame;
    }

    public void Dispose()
    {
        if (ownsDemuxer)
        {
            demuxer.Dispose();
        }
    }

    private bool Next()
    {
        while (demuxer.TryReadPacket(out RecursiveAI.OneMedia.PacketView packet))
        {
            if (packet.Info.TrackIndex != track.Index)
            {
                continue;
            }

            if (packet.Data.Length > _data.Length)
            {
                _data = new byte[Math.Max(packet.Data.Length, _data.Length * 2)];
            }

            packet.Data.CopyTo(_data);
            _length = packet.Data.Length;
            MediaTime time = packet.Info.Pts.IsKnown ? packet.Info.Pts : packet.Info.Dts;
            if (time.IsKnown)
            {
                long at = Frames(time.ToTimeSpan(), SampleRate);
                _origin ??= at;
                _start = at - _origin.Value - PrimingFrames;
            }

            return true;
        }

        return false;
    }

    private static long Frames(TimeSpan time, int rate) => (long)Math.Round(time.TotalSeconds * rate);
}
