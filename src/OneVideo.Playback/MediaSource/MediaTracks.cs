using RecursiveAI.OneMedia;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>What OneMedia says of a track, in this library's terms.</summary>
internal static class MediaTracks
{
    public static VideoCodecConfiguration VideoConfiguration(MediaTrack track)
    {
        VideoTrackInfo info = track.Video ?? default;
        var color = track.DescribeCodec()?.Color;
        return new VideoCodecConfiguration(new VideoCodec(track.Codec.Name))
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
    }
}
