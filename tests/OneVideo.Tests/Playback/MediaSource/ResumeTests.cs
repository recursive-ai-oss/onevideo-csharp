using OneAudio;
using RecursiveAI.OneMedia;
using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback.Media;

/// <summary>Sound that runs out and then arrives carries on in the decoder it was in, as if it had never stopped.</summary>
public sealed class ResumeTests
{
    [Theory]
    [InlineData(Session.Opus, "opus-hi")]
    [InlineData(Session.Aac, "aac-hi")]
    [InlineData("audio/mpeg", "chirp")]
    public void ADecoderThatRanDryCarriesOn(string type, string stream)
    {
        byte[] first;
        byte[] rest;
        if (stream == "chirp")
        {
            byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Playback", "Data", "chirp.mp3"));
            (first, rest) = (file[..(file.Length / 2)], file[(file.Length / 2)..]);
        }
        else
        {
            (first, rest) = ([.. Session.Data($"{stream}-init"), .. Session.Data($"{stream}-1")], Session.Data($"{stream}-2"));
        }

        (float[] whole, int once) = Decode(type, [[.. first, .. rest]]);
        (float[] pieces, int decoders) = Decode(type, [first, rest]);
        Assert.Equal(1, once);
        Assert.Equal(1, decoders);
        Assert.True(whole.Length > 48_000, $"{whole.Length} samples");
        Assert.Equal(whole, pieces);
    }

    // Appends each part and reads all there is then; the last is followed by the end of the stream.
    private static (float[] Sound, int Decoders) Decode(string type, byte[][] parts)
    {
        int decoders = 0;
        var registry = new VideoDecoderRegistry();
        using var source = new MediaSource(new MediaSourceOptions
        {
            Types = new MediaTypeSupport(registry),
            AudioDecoder = (demuxer, track) =>
            {
                decoders++;
                return SourceAudioFeed.OpenDecoder(demuxer, track);
            },
        });
        source.Attach();
        source.RunTasks();
        SourceBuffer buffer = source.AddSourceBuffer(type);
        SourceAudioFeed? feed = null;
        var sound = new List<float>();
        var block = new float[4096];
        for (int part = 0; part < parts.Length; part++)
        {
            buffer.AppendBuffer(parts[part]);
            for (int i = 0; buffer.Updating && i < 100; i++)
            {
                source.RunTasks();
            }

            if (part == parts.Length - 1)
            {
                source.EndOfStream();
            }

            feed ??= new SourceAudioFeed(source, buffer.Tracks[0]);
            FeedStatus status;
            while ((status = feed.Read(block, out int frames)) == FeedStatus.Data)
            {
                sound.AddRange(block.AsSpan(0, frames * 2));
            }

            Assert.Equal(part == parts.Length - 1 ? FeedStatus.Ended : FeedStatus.Waiting, status);
        }

        feed!.Dispose();
        return ([.. sound], decoders);
    }
}
