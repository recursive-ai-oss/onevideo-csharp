using RecursiveAI.OneVideo.H264;
using RecursiveAI.OneVideo.Tests.Conformance;
using static RecursiveAI.OneVideo.Tests.H264.Mp4Tests;

namespace RecursiveAI.OneVideo.Tests.H264;

/// <summary>Counts allocations on every thread, so nothing else may run beside it.</summary>
[CollectionDefinition(nameof(AllocationTests), DisableParallelization = true)]
[Collection(nameof(AllocationTests))]
public sealed class AllocationTests
{
    [Theory]
    [InlineData("-pix_fmt yuv420p -bf 3 -x264-params keyint=12:ref=4:weightp=2:direct=temporal:repeat-headers=1")]
    [InlineData("-pix_fmt yuv420p -bf 3 -x264-params keyint=12:ref=4:tff=1:slices=2:repeat-headers=1")]
    [InlineData("-bf 3 -pix_fmt yuv420p10le -x264-params keyint=12:ref=4:weightp=2:tff=1:repeat-headers=1")]
    public void SteadyStateDecodingOnEightThreadsAllocatesNothing(string options)
    {
        using Scratch scratch = new();
        string file = scratch.Path("a.h264");
        Ffmpeg.Run($"-f lavfi -i testsrc2=size=320x240:rate=30 -frames:v 48 -c:v libx264 {options} -f h264 {file}");
        TestPacket[] packets = [.. PacketReaders.AnnexB(File.ReadAllBytes(file))];
        using IVideoDecoder decoder = new H264DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.H264), new VideoDecoderOptions { ThreadCount = 8 });

        // Pools grow to the most that is ever in flight at once, which timing decides: one pass without growth is the proof.
        long fewest = long.MaxValue;
        for (int pass = 0; pass < 40 && fewest != 0; pass++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            foreach (TestPacket packet in packets)
            {
                while (!decoder.TrySend(new VideoPacket(packet.Data, packet.Timestamp)))
                {
                    Discard(decoder);
                }

                Discard(decoder);
            }

            long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
            fewest = pass < 3 ? fewest : Math.Min(fewest, allocated);
        }

        Assert.Equal(0, fewest);
    }

    private static void Discard(IVideoDecoder decoder)
    {
        while (decoder.TryReceive(out VideoFrame? frame))
        {
            frame.Dispose();
        }
    }
}
