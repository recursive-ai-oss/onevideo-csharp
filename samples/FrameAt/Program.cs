// Writes the frame a video shows at a given time: a PNG (RGBA, rotation applied) when the output
// name ends in .png, otherwise the decoded samples as a one-frame YUV4MPEG2 file.
//
//   FrameAt <video> <seconds> <out.png|out.y4m>
using System.Globalization;
using System.Text;
using RecursiveAI.OneVideo;
using RecursiveAI.OneVideo.Av1;
using RecursiveAI.OneVideo.H264;
using RecursiveAI.OneVideo.Playback;
using RecursiveAI.OneVideo.Vp9;

if (args.Length != 3 || !double.TryParse(args[1], CultureInfo.InvariantCulture, out double seconds) || !double.IsFinite(seconds))
{
    Console.Error.WriteLine("usage: FrameAt <video> <seconds> <out.png|out.y4m>");
    return 2;
}

var decoders = new VideoDecoderRegistry();
decoders.Register(new Vp8DecoderFactory());
decoders.Register(new Vp9DecoderFactory());
decoders.Register(new H264DecoderFactory());
decoders.Register(new Av1DecoderFactory());
using var player = new MediaPlayer(new MediaPlayerOptions
{
    Decoders = decoders,
    Audio = false,
    Clock = new ManualClock(),
    DecodeOnCallerThread = true,
});

player.Open(args[0]);
player.Seek(TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 1e9)));
player.Update();
if (player.Error is { } error)
{
    Console.Error.WriteLine($"{error.Code}: {error.Message}");
    return 1;
}

if (!player.TryGetFrame(out VideoFrame? frame))
{
    Console.Error.WriteLine("There is no picture at that time.");
    return 1;
}

using (frame)
{
    using FileStream output = File.Create(args[2]);
    if (args[2].EndsWith(".png", StringComparison.OrdinalIgnoreCase))
    {
        Png.Write(output, frame, player.RotationDegrees);
    }
    else
    {
        Write(output, frame);
    }

    Console.WriteLine($"{frame.Visible.Width}x{frame.Visible.Height} frame at {frame.Timestamp.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)} s written to {args[2]}");
}

return 0;

static void Write(Stream output, VideoFrame frame)
{
    string layout = frame.Format.Subsampling switch
    {
        ChromaSubsampling.Monochrome => "mono",
        ChromaSubsampling.Yuv420 => "420",
        ChromaSubsampling.Yuv422 => "422",
        _ => "444",
    };
    int depth = frame.Format.BitDepth;
    if (depth > 8)
    {
        layout += (frame.Format.Subsampling == ChromaSubsampling.Monochrome ? "" : "p") + depth.ToString(CultureInfo.InvariantCulture);
    }

    output.Write(Encoding.ASCII.GetBytes($"YUV4MPEG2 W{frame.Visible.Width} H{frame.Visible.Height} F30:1 Ip C{layout}\nFRAME\n"));
    int planes = frame.Format.Subsampling == ChromaSubsampling.Monochrome ? 1 : 3;
    for (int plane = 0; plane < planes; plane++)
    {
        int rows = frame.GetVisible((VideoPlane)plane).Height;
        for (int row = 0; row < rows; row++)
        {
            output.Write(frame.GetVisibleRow((VideoPlane)plane, row));
        }
    }
}
