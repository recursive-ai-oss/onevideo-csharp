using System.Security.Cryptography;
using RecursiveAI.OneVideo.Playback;
using RecursiveAI.OneVideo.Tests.Conformance;
using RecursiveAI.OneVideo.Tests.Vp9;

namespace RecursiveAI.OneVideo.Tests.Playback;

/// <summary>Seeking in VP9 conformance vectors, decoding on worker threads, against decoding them from the start.</summary>
public class Vp9SeekTests
{
    [Theory]
    [InlineData("vp90-2-sintel_426x182_tile_1x1_171kbps.webm")]
    [InlineData("vp90-2-10-show-existing-frame.webm")]
    [InlineData("vp90-2-10-show-existing-frame2.webm")]
    [InlineData("vp90-2-14-resize-fp-tiles-4-2.webm")]
    [InlineData("vp90-2-21-resize_inter_640x360_7_1-2.webm")]
    public void SeekingGivesWhatDecodingFromTheStartDoes(string vector)
    {
        string path = Corpus.Require($"vp9/{vector}");
        List<(TimeSpan Time, string Hash)> frames = DecodeAll(path);
        using var rig = new Rig(audio: false, realCodecs: true, threads: true);
        rig.Player.Open(path);
        Wait(rig, () => rig.Player.ReadyState >= MediaReadyState.HaveCurrentData);

        var random = new Random(11);
        for (int i = 0; i < 25; i++)
        {
            // The first and last frames, and any other, some of them twice in a row without waiting for the first seek.
            int n = i < 2 ? i * (frames.Count - 1) : random.Next(frames.Count);
            if (i % 5 == 4)
            {
                rig.Player.Seek(frames[random.Next(frames.Count)].Time);
                rig.Player.Update();
            }

            rig.Player.Seek(frames[n].Time);
            Wait(rig, () => !rig.Player.Seeking);
            Assert.True(rig.Player.TryGetFrame(out VideoFrame? frame));
            using (frame)
            {
                Assert.True(
                    frames[n].Time == frame.Timestamp && frames[n].Hash == Hash(frame),
                    $"seek {i}: wanted frame {n} ({frames[n].Time}), got {frame.Timestamp}");
            }
        }
    }

    private static void Wait(Rig rig, Func<bool> done)
    {
        long deadline = Environment.TickCount64 + 60_000;
        do
        {
            Assert.True(Environment.TickCount64 < deadline, "The player did not get there.");
            Thread.Sleep(1);
            rig.Player.Update();
            Assert.Null(rig.Player.Error);
        }
        while (!done());
    }

    private static List<(TimeSpan, string)> DecodeAll(string path)
    {
        using IVideoDecoder decoder = Vp9TestStreams.CreateDecoder(new VideoDecoderOptions { ThreadCount = 1 });
        List<(TimeSpan, string)> frames = [];
        void Take()
        {
            while (decoder.TryReceive(out VideoFrame? frame))
            {
                using (frame)
                {
                    frames.Add((frame.Timestamp, Hash(frame)));
                }
            }
        }

        // The long streams: their first seconds, which begin with a key frame and hold hidden frames in superframes.
        foreach (TestPacket packet in Vp9TestStreams.Packets(path).Take(240))
        {
            while (!decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp, isKeyframe: packet.IsKeyframe)))
            {
                Take();
            }

            Take();
        }

        decoder.Drain();
        Take();
        return frames;
    }

    private static string Hash(VideoFrame frame)
    {
        using var bytes = new MemoryStream();
        ConformanceHarness.Write(frame, bytes);
        return Convert.ToHexStringLower(MD5.HashData(bytes.ToArray()));
    }
}
