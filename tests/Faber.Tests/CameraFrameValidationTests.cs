using Faber.Sdk;

namespace Faber.Tests;

public sealed class CameraFrameValidationTests
{
    private const string Time = "2026-12-13T10:01:00.0000000+08:00";
    private const string Parameters = "0000000167010000016802";
    private const string Key = Parameters + "0000016588";

    [Theory]
    [InlineData(0x88, 0x40)]
    [InlineData(0x40, 0x88)]
    public void PreservesMultiSliceIdr(byte firstSlice, byte secondSlice)
    {
        byte[] bytes =
        [
            0, 0, 0, 1, 0x09, 0x10,
            0, 0, 1, 0x67, 1, 0, 0, 3, 1,
            0, 0, 0, 1, 0x68, 2,
            0, 0, 1, 0x06, 0xff, 0x80,
            0, 0, 1, 0x65, firstSlice, 0xff,
            0, 0, 0, 1, 0x65, secondSlice, 0x80, 0, 0,
        ];
        var frame = Frame(bytes);
        Assert.Equal(bytes, CameraFrameValidation.Decode(frame, "cameras/4", true));
        Assert.Throws<IOException>(() => CameraFrameValidation.Decode(frame, "cameras/5", true));
    }

    [Theory]
    [InlineData(Parameters + "000001654080", true)]
    [InlineData(Parameters + "0000016540800000010A80", true)]
    [InlineData("0000016540800000010B80", false)]
    public void RejectsIdrMissingFirstMacroblock(string hex, bool first)
    {
        var frame = Frame(Convert.FromHexString(hex));
        Assert.Throws<IOException>(() => CameraFrameValidation.Decode(frame, "cameras/4", first));
    }

    [Theory]
    [InlineData("0000014102", false)]
    [InlineData("000000016588", true)]
    [InlineData("00000168020000014180", false)]
    [InlineData("000001428000000143800000014480", false)]
    [InlineData("00000165880000010A800000010B80", true)]
    public void LaterFramesCanReuseParameterSets(string hex, bool key)
    {
        var bytes = Convert.FromHexString(hex);
        var frame = Frame(bytes, key) with { CameraId = "cameras/default" };
        Assert.Equal(bytes, CameraFrameValidation.Decode(frame, "cameras/default", false));
        Assert.Throws<IOException>(() => CameraFrameValidation.Decode(frame, "cameras/4", false));
    }

    [Theory]
    [InlineData("")]
    [InlineData("FF00FF")]
    [InlineData("FF" + Key)]
    [InlineData("000001" + Key)]
    [InlineData("00000167" + Key)]
    [InlineData(Key + "000001")]
    [InlineData(Key + "0000000165")]
    [InlineData(Key + "000001E501")]
    [InlineData(Key + "0000016001")]
    [InlineData(Key + "0000017C01")]
    [InlineData(Parameters + "0000010588")]
    [InlineData(Parameters + "00000171800000016588")]
    [InlineData(Key + "0000010A800000016540")]
    [InlineData("0000016588")]
    [InlineData("00000167010000016588")]
    [InlineData("00000168020000016588")]
    [InlineData("000001680200000167010000016588")]
    [InlineData("0000016588" + Parameters)]
    [InlineData(Parameters)]
    [InlineData(Parameters + "0000014102")]
    [InlineData(Parameters + "0000014102", false)]
    [InlineData(Key, false)]
    [InlineData(Key + "0000014102")]
    [InlineData("00000109100000010910" + Key)]
    [InlineData("0000016910" + Key)]
    [InlineData(Key + "00000109100000016588")]
    [InlineData(Key + "0000016588")]
    [InlineData(Key + Key)]
    public void RejectsBadFrameBeforeOutput(string hex, bool key = true)
    {
        var frame = Frame(Convert.FromHexString(hex), key);
        Assert.Throws<IOException>(() => CameraFrameValidation.Decode(frame, null, true));
    }

    [Theory]
    [InlineData("0000014102", true)]
    [InlineData("0000016588", false)]
    [InlineData("0000016802", false)]
    [InlineData("0000014102000001", false)]
    [InlineData("0000014380", false)]
    public void ValidatesLaterSlicesAndKeyFlag(string hex, bool key)
    {
        var frame = Frame(Convert.FromHexString(hex), key);
        Assert.Throws<IOException>(() => CameraFrameValidation.Decode(frame, "cameras/4", false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("4")]
    [InlineData("cameras/")]
    [InlineData("cameras/  ")]
    [InlineData("cameras/4/5")]
    [InlineData("cameras/4\n")]
    [InlineData("Cameras/4")]
    public void ChecksResolvedCameraIdEvenWithoutExplicitSelection(string? id)
    {
        var frame = Frame(Convert.FromHexString(Key)) with { CameraId = id! };
        Assert.Throws<IOException>(() => CameraFrameValidation.Decode(frame, null, true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid")]
    [InlineData("2026-12-13T10:01:00.0000000")]
    [InlineData("2026-12-13T10:01:00+08:00")]
    public void RequiresRoundTripTimeWithOffset(string? time)
    {
        var frame = Frame(Convert.FromHexString(Key)) with { ObservedAt = time! };
        Assert.Throws<IOException>(() => CameraFrameValidation.Decode(frame, null, true));
    }

    [Fact]
    public void RejectsNullResultsAndRedactsUntrustedValues()
    {
        var frame = Frame(Convert.FromHexString(Key));
        Assert.Throws<IOException>(() => CameraFrameValidation.Decode(null!, null, true));
        Assert.Throws<IOException>(() => CameraFrameValidation.Decode(frame with { DataBase64 = null! }, null, true));
        Assert.Throws<IOException>(() => CameraFrameValidation.Decode(frame with { Format = null! }, null, true));
        var format = Assert.Throws<IOException>(() => CameraFrameValidation.Decode(frame with { Format = "fake-code" }, null, true));
        Assert.Contains("编码", format.Message);
        Assert.DoesNotContain("fake-code", format.ToString());
        var data = Assert.Throws<IOException>(() => CameraFrameValidation.Decode(frame with { DataBase64 = "fake-code" }, null, true));
        Assert.DoesNotContain("fake-code", data.ToString());
    }

    [Fact]
    public void LimitsBothEncodedLengthAndDecodedBytes()
    {
        var bytes = new byte[8 * 1024 * 1024];
        Convert.FromHexString(Key).CopyTo(bytes, 0);
        var frame = Frame(bytes);
        Assert.Equal(bytes, CameraFrameValidation.Decode(frame, null, true));

        var oversized = Frame([.. bytes, 0xff]);
        Assert.Equal(frame.DataBase64.Length, oversized.DataBase64.Length);
        Assert.Throws<IOException>(() => CameraFrameValidation.Decode(oversized, null, true));
        var padded = frame with { DataBase64 = frame.DataBase64 + "    " };
        Assert.Throws<IOException>(() => CameraFrameValidation.Decode(padded, null, true));
    }

    private static CameraStreamFrame Frame(byte[] bytes, bool key = true) =>
        new("cameras/4", Time, "h264-annex-b", key, Convert.ToBase64String(bytes));
}
