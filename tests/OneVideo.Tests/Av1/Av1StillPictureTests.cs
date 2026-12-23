using System.Security.Cryptography;
using RecursiveAI.OneVideo.Av1;
using RecursiveAI.OneVideo.Tests.Conformance;

namespace RecursiveAI.OneVideo.Tests.Av1;

/// <summary>One still picture through the public API, as an AVIF reader decodes it.</summary>
public sealed class Av1StillPictureTests
{
    // A 98x66 generated pattern encoded by libaom as a still picture, and the MD5 of the planes another decoder gives.
    private static readonly string Still8 =
        "EgAKBhgZsMFsAjKYBESgAGGRMFEEQEDbccD+kNZS1jCxdrymzBO7joTv5IK2Nc5ryy/AarbpvT+QWRNrH+IHrtt8EsYum4sHADkL3TbErRoT" +
        "FtG1aDeSo6Wxkuxx3ro6zEv2vNWarSQEahwQl+tdkY0xzhU5lDmRbMLgWx3f+X4/YJYp+ozfA8w/IMFSbpvRq8OjCu/etepNXVRnUy+EyR91" +
        "J7ylr3q5sKxmsWVQYAPArc08ue15NZuno0pg8u7we67ZPYWIUcEivTleMoj1rOcvidiU+BCd3TfwT4cChmAGdOiYn3/ncW7exdbLXgs55yw0" +
        "UuIIfLyQ4zk8j2Z1TDMaaoy/8ImePxwtrMPkRu2Lo3D08atFXdTo0JzVWIckc1IjT1dboiDpFiTGSZOHonUos2dPC5GVOmtwsqfFach6aWDn" +
        "Aw/6ZUdywi4yYFqSD8V28HIlO34lIIlWvH0HQVuYQiDS2MWY5Y/qq75U6LRmrg5H9DhE93qtvAfj35v9NG+QyEaYrxroM9zxsyo+jH4+Lyrc" +
        "iaYJEXcG4c/88gWAXZA9SngjtuzAZgphhFajMs/8lMW9vsIFyrxczAp6JNQw1bETF+JP09MdveI/wtk6HibnJxagXbEou9toIVM72vbS4T10" +
        "6wEAhJjDcrc0eAMGOwbi5MLNntKgMfbw3D0yzHT08GPu8efsyDTOBgj3cSvNJa48chtodgPREohhAu78cao4";

    private static readonly string Still10 =
        "EgAKBhgZsMFuAjKVBESgAHHOSFEUQEDdqCqi6Ed9ksWH68ojfAOVBWJitPHyUAO6QoiBZuq0ysB5g3OAwhyvWmUcR1SIvtwApfKAVtnNzuxT" +
        "p0z0WikDDUCdjDmsFmf5LjrAz61iCKreZpD1wk2diRRBxSSaiqp7aFtgUoXnSxMJWxBgZB6UQtBW1UbPjzpadOlwX1BHbbfXrfQxof/bbeyu" +
        "hL9mB2ufKmc50GqybljhBFBiXYFuuHfTb6rZKAPk61IUS/6bV4ulyhSvxLDri0sJudGdqUs9FtEaiNmIQJ4XqxFcBX/zuLdvYum/Xy9ujVsK" +
        "6P6tlIEYV1TENf70r4ZYqXvoxQjqFWH05jeBGvtH0Ec6ul1Wy8ksKNedtOxJUP4VL+w86E9W5qno2Ttutelb19PDWi/YJo7dTeFCceucre49" +
        "rcNfCsbQz4El9dtG2yG+hRVahPtoAZl3U+u+rOp8Jwkjq0Di1alyi99rHSAEwTw8q+ErTybe12wz9fySv9pn+75JPU0WLWFPAFmKb+71nZAQ" +
        "KaCT+sF1B7Kr4NO7+3w0Fs0qotP+ItF8ikFiyLsz6C2WhGX4oB27D76SBc/OvTLUsIuzbvtM5yPEa3XeUY9dbdNp7E148oDZP0HWrN/DI9sw" +
        "/ntWGjhaH3U6Qj63Od4Y9ZltYIG0VGvX7FWepYfi6S3droD195mYJmCUoDRSJXswUV3msXb43XJ6oMes";

    [Theory]
    [InlineData(8, "a1a021b4b00b220dc76a3a17b7b99fe9")]
    [InlineData(10, "3c9de3fd31bc88835dcbbda81f0362d4")]
    public void DecodesToItsPlanes(int bitDepth, string checksum)
    {
        byte[] data = Convert.FromBase64String(bitDepth == 8 ? Still8 : Still10);
        AssertReducedStillPictureHeader(data);

        using VideoFrame frame = Decode(data, VideoDecoderOptions.Default with { ThreadCount = 1 });

        Assert.Equal(bitDepth, frame.Format.BitDepth);
        Assert.Equal((98, 66), (frame.Visible.Width, frame.Visible.Height));
        Assert.Equal(checksum, Checksum(frame));
    }

    [Fact]
    public void APictureOverTheLimitsIsRefused()
    {
        byte[] data = Convert.FromBase64String(Still8);

        Assert.Throws<VideoLimitExceededException>(() => Decode(data, new() { ThreadCount = 1, MaxWidth = 97 }));
        Assert.Throws<VideoLimitExceededException>(() => Decode(data, new() { ThreadCount = 1, MaxPixels = 98 * 66 - 1 }));
    }

    [Fact]
    public void DecodesAnArgonStillPicture()
    {
        // Argon streams are Annex B; the decoder takes the low-overhead form that containers store.
        byte[] data = Av1ConformanceTests.Packets(Corpus.Require("argon/profile0_core/streams/test5274.obu")).Single().Data;
        string expected = File.ReadAllText(Corpus.Require("argon/profile0_core/md5_ref/test5274.md5"));
        AssertReducedStillPictureHeader(data);

        using VideoFrame frame = Decode(data, VideoDecoderOptions.Default with { ThreadCount = 1 });

        Assert.StartsWith(Checksum(frame), expected, StringComparison.OrdinalIgnoreCase);
    }

    private static VideoFrame Decode(byte[] data, VideoDecoderOptions options)
    {
        using IVideoDecoder decoder = new Av1DecoderFactory().Create(new VideoCodecConfiguration(VideoCodec.Av1), options);
        Assert.True(decoder.TrySend(new VideoPacket(data, TimeSpan.Zero, isKeyframe: true)));
        decoder.Drain();
        Assert.True(decoder.TryReceive(out VideoFrame? frame));
        return frame;
    }

    private static string Checksum(VideoFrame frame)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        foreach (VideoPlane plane in (ReadOnlySpan<VideoPlane>)[VideoPlane.Y, VideoPlane.U, VideoPlane.V])
        {
            if (frame.Format.HasPlane(plane))
            {
                for (int y = 0; y < frame.GetVisible(plane).Height; y++)
                {
                    hash.AppendData(frame.GetVisibleRow(plane, y));
                }
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    // still_picture and reduced_still_picture_header are bits 4 and 3 of the sequence header OBU's first byte. It comes
    // first, or after a temporal delimiter.
    private static void AssertReducedStillPictureHeader(byte[] data)
    {
        int at = 0;
        while (true)
        {
            int type = data[at++] >> 3;
            int size = 0;
            int shift = 0;
            byte next;
            do
            {
                next = data[at++];
                size |= (next & 0x7f) << shift;
                shift += 7;
            }
            while (next >= 0x80);

            if (type == 1)
            {
                break;
            }

            at += size;
        }

        Assert.Equal(0x18, data[at] & 0x18);
    }
}
