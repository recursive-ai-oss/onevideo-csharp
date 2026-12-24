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

    // The same pattern in 4:4:4.
    private static readonly string Full8 =
        "EgAKBjgZsMFsEDKtBkSgAGGTYFEURXB+6H0Jr4tip0kJFMMoe7b9Q2XS6OhC859iFYOr7QXuAv/Lv7V9q0RNB2ZruhoR32a1RmCw59+/noJS" +
        "hu0ydKLmtmWgygSb77FQHBQkzVu+FYXgj8JfbM0bw3E4e4ZYgwrvFB4baIo+czN+NFK05xtJmGjZ79fwA+tOlT3AbGFoXLuWikeQhBqLIuos" +
        "cBCd7DR8rw1nhEJHzR8Pv9suoSuAaX3eZkQjmNe1FqO+5vPFaHbsE/R96Hfooj65aNScGq/o81zcq8Jrvv7Ub9NKbj/p4pHFqs/9knf8XLNT" +
        "2WudsC6vxL+YdKMy/C9l/6Di7+BDr3X2TJWEJ6yArJzfEDayOTNtVSGduSpZTHGEg7ttTBPSfW4P73XHkjXn/OgFt6qS28trMOU3P99xOjo4" +
        "2B/RHjOf9y0AiOHSOf9GQAjRjft2RmUN/muElMlrOGMKCMCCmkowXw6BdOIxPskvnpQUdXO8/XsIdfhznbPJY0MWHtcWKSkbMogpS7mBmJBj" +
        "uvsVVEhdk6DPDy0nHMEgelS2BnvFK6XHGX0PX/Ktvwb4ONy2QJnVPMcHofdM5a6h/gzZFH+29d3SfQhYcD3Dj//wVaCdRaQKQP1RpRV3CbCX" +
        "IPB490bSHyUn/0/dvXzll37X5RgVNUCj35YnF40Rm7LfbT8wYyHGywVeJiSWMBGAekYTwWvIUmV+G3A4r3QHhodBf36+7Rykqv2/6Gx0ojii" +
        "BHgdg7OL90H0/mqo3OEPEcOJ8UURuU1qlL+y8oVwHT+vSIKI4Vy2j0Ua+Px515rDbqPRtg7UbLZow2zRiaoMJhW3WdNFAPJbCF5v8Bo+V9gc" +
        "Ui+tuF7RADkOsEEcs9CCpDOzqALgrpy7nxqtENR6sMxx1z13qjOM/T21JSLjoJme1zlezMXr2moERmhaRUulPzVRdZ4tN9Ubi3Bo6jW0SuN+" +
        "nruB+h012xk0gNW8bhB7pdDAPlJnZFfLpamcXVvgKPFSwlRqPUcn7aT2MYtIbsIxhIBVydC3t2eiO7KQgDWLTTHWQhKYDHz8x3MOyw5HqBLr" +
        "X1dG3fY/qVb6Nqv65KUSYg==";

    private static readonly string Full10 =
        "EgAKBjgZsMFuEDKdBkSgAGGQUFEURXDVKv/LwQgjzdMdeEV5DzCVABli8BasfuQEIj/G0faz0P/4/0evJxkYTMN3ef5Qj4hZPI5W8rTg2ZrD" +
        "hXJo3gmKVur0oFtpw74drAcgQqjYlPb8lXAIm623TJBY/zD83owyj0MFtn03O670OmgIXNN4IwncGbr/NtLlBRb3H5j4Pt9Q5fiw8hlRlbj6" +
        "IW4xF5D6AS41xnZdPAlOs2CJHlTAUb1E7pKIrtPbkgJfOI9Q3h2ulrXTXYI/6+x+QpXmiHhqBb1toWk92oG2Nd27a+0gfCywDc+1oXkef/dl" +
        "QTL5t4kN8gHzbxVKOXv+0lx1gdzgRKL1/DMRBNzhPHym9sxk8Kt/TUZkgzuWQE2KgJ+Do0fKOBUJvq7CZ6a7A2mPw/ipTVLXmlIKGc/mhbSQ" +
        "3GJB7gaWwe4cPqdR8OZ5MMpA2Ki+jJuE6mRfDptgcjhYLV2FzFjRYtqRJa2WIuiLAEM5u4bl2UbFzaKGutCz+fYat8pr1ex4JGfE0C44lHph" +
        "PN5bqClyV1bXkxk3Tj9YpmkFuYpKHuAFpUXuCNDhfrBXOjFdhJK/y21kILuyl3q5uQE1P5wJOnRpc0kE07hQj+KHucTrGRoPDyjYu2MHqpYv" +
        "vNUs7nKx/eY2bw+4rXU1yM7cwYqXZ1/iShD8U3TRdIWU8Gp7qOKux0gPPrmu6Hk+jVz31gKJM0bDckYxfk2fW0JNv1XMbhVqnnrnbVaipofL" +
        "Hx+LKWW6ETHEXuUVCvUgU+qU4tOloro4WYvqHLxc4QdSzoEapcpH9nS4dDdNGLJPnmlJstdhoDKQbOu1xffBjkpnfVHHxZSPEFbkwuzEARmf" +
        "iWbEQZaobkNutcl8X3LVrlc4QI1e4FO9wliJ4TQf36dxEj38BC/q8+usG/vsHuWie5JWRm7L3un3Bhb2GA7w4dl2FPfx8w6iXbbQDW+68Tjh" +
        "rbE1gnvgvlot8Fsev1E3IYso/HpJT5Ey7D/wHUdnySjdMEq9Xyehg53LG7aZAKSggNep44Hg1nHxDF/XjW+MuMYq9pU9fN8AxSWqJAvFS8KA";

    // A 34x18 pattern coded losslessly as sRGB with the identity matrix, and the MD5 of its pixels as RGBA.
    private static readonly string Srgb =
        "EgAKCDgVIYtoCGgBMoMIEAAA8d/MIq5s6tET/2Rd7xc3E0iU9KObR+Rjog94zaTSo6ujoYFtFnj+UFscYvEGnBM04lsmRaJ1cMw34f//v8EW" +
        "YxYgN/3R9PlQXr23BKdrvN2jub57n2MZY3xSufRZ+6+koHSmVCDTxPUcASHcJznM4XUOHukkeMp3FPX65me7rn9rAvhVRwRVRwRVS6EZTuJj" +
        "b9aY5ONxkBKz76M7ibT8Ct9pZZOnSJRacN2Fzg64AYzRKsUMoThNDJ4gIQImA2AgIkLGgqNU7cTG7CNacBqT8nnH20Bc9PEd3yl7Q4Hb6zno" +
        "V6/xzyP8EVmoGTLRSIxGfAtdxQycyXoXCP97x55vfIW2p+lmjTGxyUfd5L594fJyDFzyV0YOj4Ye/yrrvmTFIDdCVXrYboE0mJ/////yGUCf" +
        "VImRzG4ioTinmR4pHlMIZCn1WfFCKc2xJvpPT56J3XR2rmMGMKzjfb/j+aIZyi+qPl+dUlF7+4SIJDkxVL5Ej0MSGb2riK8GBQ/qocM6daPg" +
        "WsXREU/4jW1pDsuFTVL9LUTy04bbj120iLhlhnrnhnrrkL0UUbkLhScMfzMI0ReyPv5bcbFCAm7mpDad5iexWOc2j4D2jmj4EXid7rBXAhF0" +
        "grb5ZQQqmt7VmbsPLxHl77c0Rx8kBtkht1uwHClIaufVJS5fAmuLOIqGLOayASLAVMZGF3RuZZfIvvu4TToUjF8KRhWJpZE1eUkxJbma2L5r" +
        "baVxePMcB5iNRqKs6UOP1yKKoBvnfUj04doebl3YEhAeTS1YdOdzYj1gyayCBN4WEG86uikwo64zxoApOEKMCNGHpkOeceLUQEpNA3ErnnIX" +
        "2kQSgbPNzeBIrvUigWfzhIIwCbKMGQTa8MQqlkdPWPKRKSBWiWM1Zr5jphSGhMZp5XmH0RHEpb3wfMS7TlULXlULIxMLIxQUeQOlUOIcTtn9" +
        "jtu5SWGGzEflyGY5t23oEEGEEHw1elS3kxiaBj8FM3hlk9H13/+zYhEXIZnSoS7hTGQ/r79eEMgHoKVfHDbR7CXOzfXUMXznsC+qa6auSyau" +
        "SyauS2KE71alcwWbzUn6u/5WdiWol5aWi2cRcQBSuwDnF0DpCP7wpiCZkak6k6lDEBgiS5m/lVlTNkosMk72LkBxmtzAH6mA3mUdIh1U3W2P" +
        "gxSkzXSlkRoMQpZuXZSyNcqHsgW/9Ux94cdSIQAElhiSFtcpUSTbEQsZlg4FW+6lXUHHdqVqzEnKcaJ6HK1zseDFOmo37/eQS9ToiVBIvGuj" +
        "cXWpi0A+IU5HtdSTWpUPRAkySnVlEezja9+EhWTq83llxwKms9Tl0ZU/xEyMbkCbqb9ZqRMkRxWMGX1N5SzPBdv1IUsCwA==";

    [Theory]
    [InlineData(8, "fa92fb43cbf6ef933710ae9ca3139bb7")]
    [InlineData(10, "840ce4e4870aa5059045ab805cfecf8f")]
    public void DecodesFullChromaToItsPlanes(int bitDepth, string checksum)
    {
        byte[] data = Convert.FromBase64String(bitDepth == 8 ? Full8 : Full10);
        AssertReducedStillPictureHeader(data);

        using VideoFrame frame = Decode(data, VideoDecoderOptions.Default with { ThreadCount = 1 });

        Assert.Equal((bitDepth, ChromaSubsampling.Yuv444), (frame.Format.BitDepth, frame.Format.Subsampling));
        Assert.Equal(checksum, Checksum(frame));
    }

    // The same pattern in 4:2:2.
    private static readonly string Half8 =
        "EgAKBlgZsMFsCDKLBUSgACJPUFC55XDmD59es2T6jAgTmuOTN2ywIgwGDb21/Mtm546v56MNeHNQQW+VXmsHKLO+I50HzRE7ef7bJyOTdI8l" +
        "23hSBkoZsHyLuCKzn/aGshVGVKa6mcA1gmWIafGgLrMfV/fWu1xyTyIyv+79uGxEgXz6d2dtHwYJe6zSJI9nHGNEWuQwH2RsdJ7eoRVuzcjV" +
        "0fmxrzfvZm3nKXdicgIGFh/D5luZPYCFjBXjcuY166xBUUCd26F3BInbESx7z/laXOzkZagTpz6+n+tyYP6n//sHVlfZlHWBzhfEcZI6pbMw" +
        "zIQGuPW2TjS4dJcDsBAslmIfzhavwrR4wR6gRqcaNvRHU5Xf9L+TTRZNsFCauAVbWzbvs2keKv0aIdKy+f7RimvUQ6TOwiPrI9zpOIbLuZfO" +
        "eJR/tDLxS3fQTd9gekNCCP4JE7FqQ9zOUJVviCnioVBwjxInu1Y5AEQvgBOuTwNglR1OXE+rsx4C1fpkwh5tPlK1NTr1MQUgtA1iIkancpZw" +
        "sRTlLCRdOgk+4lGjExgddeSOuwi/AruscyBt9EPJClcZoRuncK18kycXxpH0iYox4RV5F8BSq3ZVdQQ8stiWU8EmbealqUIzcaWGJ+kC7AFG" +
        "FJkV3zegdYmAE4dBnvA8vfbcZjyl7P2fcqEAfeLs2P+nzIcRH888qNzGWG5b44LJYZ5LD0K147YXTrh5sNRsh0/gfuC5/9uwZxU5EEIXQGFd" +
        "BdklCk6NKNcPnZoq72SrqiFohTJCP8GyjoaX0QiHZfYKansBk8kdS2WYIvBLQFSegfJYH7klA6WtPj6mwwd51+FeJjrLE3xSKPRhx0ClyyAW" +
        "JFDY72J0Mwq5/aBUAMjNtA==";

    private static readonly string Half10 =
        "EgAKBlgZsMFuBDLzBESgAANSXFFb5XDrMsvAJFOE/iBUIix0vEf5iITk7YLzxZLX72G3sGL80xwjqZNKVm4J/nzl4apFkDAStv4zP5vaYDK4" +
        "4YuFI1E0wO52yv9kGihO/x1OSJewpn79CqvQjA9E8rt2PQPmZ/99fTfWXlTAC+1zXFYxR/VcEkg2ViSmBP+g0LgYApVe5qMlcAeueNgJ9yx1" +
        "WUjcPaujsyGRSqayi9ZXtzEgPQB1TY26aGcakbNUp52H7n5nS+OuKDLJdSkgc4vlP6Eja1HRMDmcxPOrR9CN/p4OGkg67xD9ovxYjYpz2tKr" +
        "InjZQiHXY3ej3E68uCxVrnG9T+OYYemkdaWHR3yzAyEmkinczmqvKn5Lkbt6BIQgc13c88p7KMVpZ95lvYLRZp0weqOrJTaHSSVbtqdZcs6w" +
        "1ommS+hxyPI35khhyspB0dKnNHTYMSQh71/mU/f0YlWSavmrLFlz0FwZZdYRkeyjL2OwgaW6mDeHryDAPcuRdT72B7Mmx+Abyhl1EEkz+hGm" +
        "Nkf73/XfzqxZx9WWdICpUE6i/IavF+SsRVil8FpCNeAKgFWOnWFTg71wA62jw/qiBfm/24cD6UvCxxuvtQlrLR6LDtsahHJVa9vWM1aNvvtv" +
        "W7Qa4jLQPqKLd0rG078dnI3g3Pfg4d9FKa9kQU2CEgptKxqvlQ/xT1EVc4OJ0CBu70BvZD3MFJeimiZYsx/dcIPTChO4Cl3mHQbg/ZOrMwvP" +
        "MehQMyHp3pkuVnX4Vy9mfEoQ7uGwQSfausZtNEO0cOFTDA0hekl3M4kZyBV5hoTl04FNvs+HgHLSQxjAu4B4e7YSReCqYpntRg==";

    [Theory]
    [InlineData(8, "125c0ca6240ede6eef5c5afd8a903a6a")]
    [InlineData(10, "38b26a8b933514bf5d762320084037ec")]
    public void DecodesHalfWidthChromaToItsPlanes(int bitDepth, string checksum)
    {
        byte[] data = Convert.FromBase64String(bitDepth == 8 ? Half8 : Half10);
        AssertReducedStillPictureHeader(data);

        using VideoFrame frame = Decode(data, VideoDecoderOptions.Default with { ThreadCount = 1 });

        Assert.Equal((bitDepth, ChromaSubsampling.Yuv422), (frame.Format.BitDepth, frame.Format.Subsampling));
        Assert.Equal((49, 66), (frame.GetVisible(VideoPlane.U).Width, frame.GetVisible(VideoPlane.U).Height));
        Assert.Equal(checksum, Checksum(frame));
    }

    // high_bitdepth and twelve_bit of the av1C record, in the Professional profile.
    [Fact]
    public void TwelveBitsAreRefusedByName()
    {
        var configuration = new VideoCodecConfiguration(VideoCodec.Av1) { Data = new byte[] { 0x81, 0x40, 0x68, 0x00 } };
        UnsupportedVideoException refused = Assert.Throws<UnsupportedVideoException>(
            () => new Av1DecoderFactory().Create(configuration, VideoDecoderOptions.Default));
        Assert.Contains("12-bit", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnSrgbPictureConvertsBackToItsPixels()
    {
        using VideoFrame frame = Decode(Convert.FromBase64String(Srgb), VideoDecoderOptions.Default with { ThreadCount = 1 });
        Assert.Equal(MatrixCoefficients.Identity, frame.Color.Matrix);

        byte[] pixels = new byte[34 * 18 * 4];
        new VideoColorConverter().Convert(frame, pixels, 34 * 4);

        Assert.Equal("8acf6c8929361dfcb7d302dd41d9275a", Convert.ToHexStringLower(MD5.HashData(pixels)));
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
