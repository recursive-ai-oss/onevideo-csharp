using RecursiveAI.OneMedia;
using RecursiveAI.OneVideo.Playback;

namespace RecursiveAI.OneVideo.Tests.Playback.Media;

/// <summary>
/// <c>audio/mpeg</c> and <c>audio/aac</c>: three seconds of a tone that is louder each second, as ffmpeg writes it, with its ID3
/// tag and variable bit rate header.
/// </summary>
public sealed class ByteStreamTests
{
    private static byte[] Bytes(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Playback", "Data", name));

    [Theory]
    [InlineData("audio/mpeg", "steps.mp3")]
    [InlineData("audio/aac", "steps.aac")]
    public void PlaysWithGeneratedTimestamps(string type, string name)
    {
        using var session = new Session();
        SourceBuffer audio = session.Source.AddSourceBuffer(type);
        Assert.Equal(AppendMode.Sequence, audio.Mode);
        Assert.Equal("TypeError", Assert.Throws<MediaSourceException>(() => audio.Mode = AppendMode.Segments).Name);
        session.Player.Play();
        session.Append(audio, Bytes(name));
        Assert.True(session.Player.ReadyState >= MediaReadyState.HaveFutureData, $"{session.Player.ReadyState}");
        MediaTimeRange range = Assert.Single(audio.Buffered);
        Assert.Equal(TimeSpan.Zero, range.Start);
        Assert.InRange(range.End.TotalSeconds, 2.99, 3.1);
        Assert.Equal(range.End.TotalSeconds, audio.TimestampOffset, 6);

        // A second append follows the first, however its own frames are labelled.
        session.Append(audio, Bytes(name));
        Assert.InRange(Assert.Single(audio.Buffered).End.TotalSeconds, 2 * range.End.TotalSeconds - 0.001, 2 * range.End.TotalSeconds + 0.001);
        session.Source.EndOfStream();
        session.Run(6400);
        Assert.True(session.Player.Ended);
        foreach (double at in (double[])[0.3, range.End.TotalSeconds + 0.3])
        {
            Assert.InRange(session.Peak(at, at + 0.4), 0.07, 0.13);
            Assert.InRange(session.Peak(at + 1, at + 1.4), 0.17, 0.23);
            Assert.InRange(session.Peak(at + 2, at + 2.4), 0.26, 0.34);
        }

        session.Seek(1.3);
        Assert.False(session.Player.Seeking);
    }

    [Theory]
    [InlineData("audio/mpeg", "steps.mp3")]
    [InlineData("audio/aac", "steps.aac")]
    public void TheOffsetPlacesAndAnAbortDropsHalfAFrame(string type, string name)
    {
        using var session = new Session();
        SourceBuffer audio = session.Source.AddSourceBuffer(type);
        byte[] file = Bytes(name);
        audio.TimestampOffset = 10;
        session.Append(audio, file[..(file.Length / 2)]);
        audio.Abort();
        double half = audio.Buffered[0].End.TotalSeconds;
        Assert.Equal(10, audio.Buffered[0].Start.TotalSeconds);
        Assert.InRange(half, 11, 12);
        audio.TimestampOffset = 20;
        session.Append(audio, file);
        Assert.Equal(2, audio.Buffered.Count);
        Assert.Equal(20, audio.Buffered[1].Start.TotalSeconds);
        Assert.InRange(audio.Buffered[1].End.TotalSeconds, 22.99, 23.1);

        // changeType to the same type wants to hear the stream's setup again.
        audio.ChangeType(type);
        audio.TimestampOffset = 30;
        session.Append(audio, file);
        Assert.Null(session.Player.Error);
        Assert.Equal(30, audio.Buffered[^1].Start.TotalSeconds);
    }

    [Theory]
    [InlineData("audio/mpeg")]
    [InlineData("audio/aac")]
    public void BytesThatAreNotFramesFailTheAppend(string type)
    {
        using var session = new Session();
        SourceBuffer audio = session.Source.AddSourceBuffer(type);
        var events = new List<SourceBufferEvent>();
        audio.Event += events.Add;
        audio.AppendBuffer("<html>not audio</html>"u8);
        session.Player.Update();
        session.Player.Update();
        Assert.Contains(SourceBufferEvent.Error, events);
        Assert.Equal(MediaErrorCode.SourceNotSupported, session.Player.Error!.Code);
    }
}
