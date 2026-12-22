using System.Diagnostics;
using RecursiveAI.OneMedia;
using RecursiveAI.OneMedia.IsoBmff;
using RecursiveAI.OneVideo.H264;
using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests.H264;

/// <summary>Streams made by an installed ffmpeg (with libx264) in MP4, checked against its frame checksums.</summary>
public sealed class Mp4Tests
{
    [Theory]
    [InlineData("322x242", "-profile:v baseline -slices 3 -g 12 -crf 23")]
    [InlineData("640x360", "-profile:v main -bf 4 -refs 5 -crf 26 -x264-params b-adapt=2:b-pyramid=normal:direct=temporal:weightp=2:weightb=1:partitions=all")]
    [InlineData("638x358", "-profile:v high -bf 3 -refs 4 -crf 22 -x264-params cqm=jvt:direct=spatial:8x8dct=1:partitions=all:me=umh:subme=9")]
    [InlineData("416x240", "-profile:v high -crf 30 -bf 2 -x264-params cabac=0:constrained-intra=1:open-gop=1:keyint=10:8x8dct=1:direct=auto:slices=2")]
    [InlineData("416x240", "-profile:v main -qp 4 -bf 3 -x264-params weightp=2:direct=temporal:b-pyramid=strict:keyint=15")]
    [InlineData("176x144", "-profile:v high -crf 45 -bf 3 -x264-params intra-refresh=1:keyint=20")]
    [InlineData("320x180", "-profile:v high -crf 24 -bf 2 -tag:v avc3 -x264-params repeat-headers=1:slice-max-mbs=17")]
    public void MatchesFfmpeg(string size, string options)
    {
        using Scratch scratch = new();
        string file = scratch.Path("stream.mp4");
        Ffmpeg.Run($"-f lavfi -i testsrc2=size={size}:rate=30 -frames:v 45 -vf noise=alls=12:allf=t+u,format=yuv420p -c:v libx264 {options} {file}");
        string[] expected = Ffmpeg.FrameChecksums(file);
        Assert.Equal(45, expected.Length);

        foreach (int threads in (int[])[1, 8])
        {
            using IsoBmffDemuxer demuxer = IsoBmffDemuxer.Open(FileMediaSource.Open(file));
            MediaTrack track = demuxer.Tracks[0];
            VideoCodecConfiguration configuration = new(VideoCodec.H264) { Data = track.Configuration.Data.ToArray() };
            using IVideoDecoder decoder = new H264DecoderFactory().Create(configuration, new VideoDecoderOptions { ThreadCount = threads });
            Mismatch? mismatch = ConformanceHarness.CompareFrameMd5(Packets(demuxer), decoder, expected);
            Assert.True(mismatch is null, $"{options}: {mismatch}");
        }
    }

    internal static IEnumerable<TestPacket> Packets(IsoBmffDemuxer demuxer)
    {
        while (demuxer.TryReadPacket(out PacketView packet))
        {
            yield return new TestPacket(packet.Data.ToArray(), packet.Info.Pts.ToTimeSpan(), packet.Info.IsKeyframe);
        }
    }

    /// <summary>A directory under TMPDIR that goes away with the test.</summary>
    internal sealed class Scratch : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("onevideo-h264-");

        public string Path(string name) => System.IO.Path.Combine(_directory.FullName, name);

        public void Dispose() => _directory.Delete(recursive: true);
    }

    /// <summary>ffmpeg run as a black box; tests that need it are skipped where it is not installed.</summary>
    internal static class Ffmpeg
    {
        public static string Run(string arguments)
        {
            ProcessStartInfo start = new("ffmpeg", "-hide_banner -loglevel error -nostdin " + arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            Process? process = null;
            try
            {
                process = Process.Start(start);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Assert.Skip("ffmpeg is not installed.");
            }

            using (process)
            {
                Task<string> errors = process!.StandardError.ReadToEndAsync();
                string output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                Assert.SkipWhen(errors.Result.Contains("Unknown encoder", StringComparison.Ordinal), "ffmpeg has no libx264.");
                Assert.True(process.ExitCode == 0, errors.Result);
                return output;
            }
        }

        public static string[] FrameChecksums(string file) =>
            [.. Run($"-i {file} -map 0:v -fps_mode passthrough -f framemd5 -")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(line => !line.StartsWith('#'))
                .Select(line => line[(line.LastIndexOf(',') + 1)..].Trim())];
    }
}
