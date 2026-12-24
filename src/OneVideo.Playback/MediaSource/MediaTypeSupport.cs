using System.Globalization;
using RecursiveAI.OneMedia;

namespace RecursiveAI.OneVideo.Playback;

/// <summary>The <c>VideoConfiguration</c> of the Media Capabilities API.</summary>
/// <param name="ContentType">MIME type with exactly one codec.</param>
/// <param name="Width">Encoded width in pixels.</param>
/// <param name="Height">Encoded height in pixels.</param>
/// <param name="Bitrate">Average bits per second.</param>
/// <param name="Framerate">Frames per second.</param>
public sealed record VideoMediaConfiguration(string ContentType, int Width, int Height, long Bitrate, double Framerate);

/// <summary>The <c>AudioConfiguration</c> of the Media Capabilities API.</summary>
/// <param name="ContentType">MIME type with exactly one codec.</param>
/// <param name="Channels">Channel count, or 0 when not said.</param>
/// <param name="Bitrate">Average bits per second, or 0.</param>
/// <param name="SampleRate">Samples per second, or 0.</param>
public sealed record AudioMediaConfiguration(string ContentType, int Channels = 0, long Bitrate = 0, int SampleRate = 0);

/// <summary>The answer of <c>navigator.mediaCapabilities.decodingInfo()</c>.</summary>
/// <param name="Supported">It can be decoded.</param>
/// <param name="Smooth">It can be decoded fast enough to play without dropping frames.</param>
/// <param name="PowerEfficient">Decoding is power efficient.</param>
public readonly record struct MediaDecodingInfo(bool Supported, bool Smooth, bool PowerEfficient);

/// <summary>
/// What can be played, from MIME types with codec strings (RFC 6381 and the VP9 and AV1 container bindings), according to the
/// registered video decoders and the audio codecs OneAudio decodes.
/// </summary>
public sealed class MediaTypeSupport
{
    // Taken to be decodable in software until a host has measured better: 1080p at 60 frames a second.
    private const double AssumedPixelRate = 1920.0 * 1080 * 60;

    private static readonly CodecKind Audio = new(true, default);

    private readonly VideoDecoderRegistry _decoders;

    /// <summary>Answers from the decoders registered when asked.</summary>
    /// <param name="decoders">The video decoders.</param>
    public MediaTypeSupport(VideoDecoderRegistry decoders)
    {
        ArgumentNullException.ThrowIfNull(decoders);
        _decoders = decoders;
    }

    /// <summary>
    /// The pixels a second the host has measured its decoder to manage for a format, for <see cref="DecodingInfo"/>; null, or a
    /// result of 0, assumes 1080p at 60 frames a second.
    /// </summary>
    public Func<VideoFormatQuery, double>? MeasuredPixelRate { get; init; }

    /// <summary><c>HTMLMediaElement.canPlayType()</c>, for files and streams; Media Source takes fewer containers.</summary>
    /// <returns><c>""</c>, <c>"maybe"</c> or <c>"probably"</c>.</returns>
    public string CanPlayType(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (!TryParse(type, out string container, out string[]? codecs))
        {
            return "";
        }

        if (container is "video/x-matroska" or "audio/x-matroska")
        {
            return codecs is null ? "maybe" : "";
        }

        if (!IsContainer(container) && !IsFileContainer(container))
        {
            return "";
        }

        return codecs is null ? "maybe" : AllSupported(container, codecs) ? "probably" : "";
    }

    /// <summary><c>MediaSource.isTypeSupported()</c>.</summary>
    public bool IsTypeSupported(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return TryParse(type, out string container, out string[]? codecs) && IsContainer(container)
            && (codecs is null || AllSupported(container, codecs));
    }

    /// <summary><c>navigator.mediaCapabilities.decodingInfo()</c> for types <c>file</c> and <c>media-source</c>.</summary>
    /// <param name="video">The video track, or null.</param>
    /// <param name="audio">The audio track, or null.</param>
    /// <exception cref="ArgumentException">The configuration is not valid; JavaScript throws <c>TypeError</c>.</exception>
    public MediaDecodingInfo DecodingInfo(VideoMediaConfiguration? video, AudioMediaConfiguration? audio = null)
    {
        if (video is null && audio is null)
        {
            throw new ArgumentException("A configuration needs video or audio.");
        }

        bool supported = true;
        bool smooth = true;
        bool efficient = false;
        if (video is not null)
        {
            if (!(video.Framerate > 0 && double.IsFinite(video.Framerate)))
            {
                throw new ArgumentException("The frame rate is not valid.", nameof(video));
            }

            (string container, string codec) = Single(video.ContentType, "video/", nameof(video));
            if (Parse(container, codec) is { IsAudio: false } kind)
            {
                VideoFormatQuery query = kind.Video with { Width = video.Width, Height = video.Height };
                IVideoDecoderFactory? factory = _decoders.Find(query);
                supported = factory is not null;
                efficient = factory?.IsPowerEfficient(query) == true;
                double rate = MeasuredPixelRate?.Invoke(query) is double measured and > 0 ? measured : AssumedPixelRate;
                smooth = (double)video.Width * video.Height * video.Framerate <= rate;
            }
            else
            {
                supported = false;
            }
        }

        if (audio is not null)
        {
            (string container, string codec) = Single(audio.ContentType, "audio/", nameof(audio));
            supported &= (codec.Length == 0 ? IsSingleCodec(container) : Parse(container, codec) is { IsAudio: true })
                && !(codec.StartsWith("mp4a", StringComparison.Ordinal) && audio.Channels > 2);
        }

        return new MediaDecodingInfo(supported, supported && smooth, supported && efficient);
    }

    /// <summary>Whether a track of an initialization segment can be decoded.</summary>
    internal bool Supports(MediaTrack track)
    {
        if (track.IsProtected)
        {
            return false;
        }

        if (track.Kind == TrackKind.Video)
        {
            return _decoders.IsSupported(new VideoFormatQuery(new VideoCodec(track.Codec.Name))
            {
                Width = track.Video?.Width ?? 0,
                Height = track.Video?.Height ?? 0,
            });
        }

        return track.Codec.Name switch
        {
            "opus" or "vorbis" or "flac" or "mp3" => true,
            "aac" => (track.Audio?.Channels ?? 0) <= 2,
            _ => false,
        };
    }

    private static (string Container, string Codec) Single(string type, string prefix, string parameter)
    {
        if (type is null || !TryParse(type, out string container, out string[]? codecs)
            || !container.StartsWith(prefix, StringComparison.Ordinal) || (codecs is null ? !IsSingleCodec(container) : codecs.Length != 1))
        {
            throw new ArgumentException($"The content type must be {prefix.TrimEnd('/')} with one codec.", parameter);
        }

        return (container, codecs is null ? "" : codecs[0]);
    }

    // What Media Source takes.
    private static bool IsContainer(string type) => type is "video/mp4" or "audio/mp4" or "video/webm" or "audio/webm" or "audio/mpeg" or "audio/aac";

    // What plays from a file beside those.
    private static bool IsFileContainer(string type) => type is "audio/mp3" or "audio/ogg" or "application/ogg" or "audio/flac" or "audio/x-flac"
        or "audio/wav" or "audio/wave" or "audio/x-wav";

    // Types that name their codec, so that none need be said.
    private static bool IsSingleCodec(string type) =>
        type is "audio/mpeg" or "audio/mp3" or "audio/aac" or "audio/flac" or "audio/x-flac" or "audio/wav" or "audio/wave" or "audio/x-wav";

    // "type/subtype; name=value; …" with the codecs value a comma separated list, quoted or not.
    private static bool TryParse(string text, out string container, out string[]? codecs)
    {
        codecs = null;
        int semicolon = text.IndexOf(';', StringComparison.Ordinal);
        container = (semicolon < 0 ? text : text[..semicolon]).Trim().ToLowerInvariant();
        int slash = container.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == container.Length - 1 || container.Length > 100 || text.Length > 1000)
        {
            return false;
        }

        int at = semicolon < 0 ? text.Length : semicolon + 1;
        while (at < text.Length)
        {
            int equals = text.IndexOf('=', at);
            if (equals < 0)
            {
                break;
            }

            string name = text[at..equals].Trim();
            int start = equals + 1;
            while (start < text.Length && text[start] == ' ')
            {
                start++;
            }

            bool quoted = start < text.Length && text[start] == '"';
            start += quoted ? 1 : 0;
            int end = text.IndexOf(quoted ? '"' : ';', start);
            if (end < 0)
            {
                if (quoted)
                {
                    return false;
                }

                end = text.Length;
            }

            if (codecs is null && name.Equals("codecs", StringComparison.OrdinalIgnoreCase))
            {
                codecs = text[start..end].Split(',', StringSplitOptions.TrimEntries);
            }

            int next = text.IndexOf(';', quoted ? end + 1 : end);
            at = next < 0 ? text.Length : next + 1;
        }

        return true;
    }

    private bool AllSupported(string container, string[] codecs)
    {
        foreach (string codec in codecs)
        {
            if (Parse(container, codec) is not { } kind || (!kind.IsAudio && !_decoders.IsSupported(kind.Video)))
            {
                return false;
            }
        }

        return true;
    }

    // What a codec string names, or null when it is not one the container carries and we know.
    private static CodecKind? Parse(string container, string codec)
    {
        bool webm = container.EndsWith("/webm", StringComparison.Ordinal);
        bool videoContainer = container.StartsWith("video/", StringComparison.Ordinal);
        switch (container)
        {
            case "audio/mpeg" or "audio/mp3":
                return codec == "mp3" ? Audio : null;
            case "audio/aac":
                return null; // the byte stream takes no codecs parameter
            case "audio/ogg" or "application/ogg":
                return codec is "opus" or "vorbis" or "flac" ? Audio : null;
            case "audio/flac" or "audio/x-flac":
                return codec == "flac" ? Audio : null;
            case "audio/wav" or "audio/wave" or "audio/x-wav":
                return codec == "1" ? Audio : null; // integer PCM, by its WAVE format tag
        }

        switch (codec)
        {
            case "opus":
                return Audio;
            case "Opus" or "flac" or "fLaC":
                return webm ? null : Audio;
            case "vorbis":
                return webm ? Audio : null;
            case "mp4a.40.2" or "mp4a.40.02" or "mp4a.40.5" or "mp4a.40.05" or "mp4a.40.29" or "mp4a.67":
                return webm ? null : Audio;
        }

        if (!videoContainer)
        {
            return null;
        }

        string[] parts = codec.Split('.');
        CodecKind? video = parts[0] switch
        {
            "avc1" or "avc3" when !webm => Avc(parts),
            "hev1" or "hvc1" when !webm => Hevc(parts),
            "vp8" when webm && parts.Length == 1 => new(false, new VideoFormatQuery(VideoCodec.Vp8)),
            "vp9" when parts.Length == 1 => new(false, new VideoFormatQuery(VideoCodec.Vp9)),
            "vp09" => Vp9(parts),
            "av01" => Av1(parts),
            _ => null,
        };
        return video;
    }

    private static CodecKind? Avc(string[] parts)
    {
        var query = new VideoFormatQuery(VideoCodec.H264);
        if (parts.Length == 1)
        {
            return new(false, query);
        }

        // profile_idc, the constraint flags and level_idc, two hexadecimal digits each.
        if (parts.Length != 2 || parts[1].Length != 6
            || !int.TryParse(parts[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int value))
        {
            return null;
        }

        int profile = value >> 16;
        return new(false, query with
        {
            Profile = profile,
            Level = value & 0xFF,
            BitDepth = profile is 110 or 122 or 244 ? 10 : 8,
            Subsampling = profile switch { 122 => ChromaSubsampling.Yuv422, 244 => ChromaSubsampling.Yuv444, _ => ChromaSubsampling.Yuv420 },
        });
    }

    private static CodecKind? Hevc(string[] parts)
    {
        var query = new VideoFormatQuery(VideoCodec.Hevc);
        if (parts.Length == 1)
        {
            return new(false, query);
        }

        if (parts.Length < 4 || !Number(parts[1].TrimStart('A', 'B', 'C'), out int profile)
            || parts[3].Length < 2 || parts[3][0] is not ('L' or 'H') || !Number(parts[3][1..], out int level))
        {
            return null;
        }

        return new(false, query with { Profile = profile, Level = level });
    }

    private static CodecKind? Vp9(string[] parts)
    {
        // vp09.profile.level.bitDepth, then all or none of the chroma and colour fields.
        if (parts.Length is not (4 or 9) || !TwoDigits(parts, 1, out int profile) || profile > 3
            || !TwoDigits(parts, 2, out int level) || level is not (10 or 11 or 20 or 21 or 30 or 31 or 40 or 41 or 50 or 51 or 52 or 60 or 61 or 62)
            || !TwoDigits(parts, 3, out int depth) || depth is not (8 or 10 or 12))
        {
            return null;
        }

        int chroma = 1;
        if (parts.Length == 9)
        {
            for (int i = 4; i < parts.Length; i++)
            {
                if (!TwoDigits(parts, i, out _))
                {
                    return null;
                }
            }

            TwoDigits(parts, 4, out chroma);
        }

        if (chroma > 3)
        {
            return null;
        }

        return new(false, new VideoFormatQuery(VideoCodec.Vp9)
        {
            Profile = profile,
            Level = level,
            BitDepth = depth,
            Subsampling = chroma switch { 2 => ChromaSubsampling.Yuv422, 3 => ChromaSubsampling.Yuv444, _ => ChromaSubsampling.Yuv420 },
        });
    }

    private static CodecKind? Av1(string[] parts)
    {
        // av01.profile.levelTier.bitDepth, then all or none of monochrome, chroma and colour fields.
        if (parts.Length is not (4 or 10) || parts[1] is not ("0" or "1" or "2") || parts[2].Length != 3 || parts[2][2] is not ('M' or 'H')
            || !Number(parts[2][..2], out int level) || level is > 23 and not 31 || !TwoDigits(parts, 3, out int depth) || depth is not (8 or 10 or 12))
        {
            return null;
        }

        int profile = parts[1][0] - '0';
        // Left out, the chroma is the one the profile implies; the Professional one is taken for 4:2:2, its only colour
        // format at 8 and 10 bits.
        ChromaSubsampling subsampling = profile switch
        {
            1 => ChromaSubsampling.Yuv444,
            2 => ChromaSubsampling.Yuv422,
            _ => ChromaSubsampling.Yuv420,
        };
        if (parts.Length == 10)
        {
            if (parts[4] is not ("0" or "1") || parts[5].Length != 3 || !Number(parts[5], out _)
                || !TwoDigits(parts, 6, out _) || !TwoDigits(parts, 7, out _) || !TwoDigits(parts, 8, out _) || parts[9] is not ("0" or "1"))
            {
                return null;
            }

            subsampling = parts[4] == "1" ? ChromaSubsampling.Monochrome
                : parts[5].StartsWith("11", StringComparison.Ordinal) ? ChromaSubsampling.Yuv420
                : parts[5].StartsWith("10", StringComparison.Ordinal) ? ChromaSubsampling.Yuv422
                : ChromaSubsampling.Yuv444;
        }

        return new(false, new VideoFormatQuery(VideoCodec.Av1) { Profile = profile, Level = level, BitDepth = depth, Subsampling = subsampling });
    }

    private static bool Number(string text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private static bool TwoDigits(string[] parts, int index, out int value)
    {
        value = 0;
        return parts[index].Length == 2 && Number(parts[index], out value);
    }

    private readonly record struct CodecKind(bool IsAudio, VideoFormatQuery Video);
}
