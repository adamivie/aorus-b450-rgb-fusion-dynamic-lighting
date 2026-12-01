using AorusLampBridge.Core;
using Xunit;

namespace AorusLampBridge.Tests;

public class RgbFusionIdsTests
{
    [Fact]
    public void DecodesFields()
    {
        // chip 0b00011, model 0b101, func 0x9, io 0x5
        var ids = new LedIds(0x3000_0000, (3u << 27) | (5u << 24) | (9u << 20) | (5u << 16) | 0x1234);
        Assert.Equal(3u, ids.SivPid);
        Assert.Equal(3u, ids.ChipId);
        Assert.Equal(5u, ids.ModelType);
        Assert.Equal(9u, ids.LedFuncType);
        Assert.Equal(5u, ids.IoPinConfigType);
    }

    [Theory]
    [InlineData(0x30000000u, 0x00700000u, ControlPath.It8295Smbus)]  // siv 3, func 7
    [InlineData(0x30000000u, 0x00A00000u, ControlPath.It8295Smbus)]  // siv 3, func 10
    [InlineData(0x30000000u, 0x00600000u, ControlPath.MonoGpio)]     // siv 3, func 6
    [InlineData(0x30000000u, 0x00100000u, ControlPath.MonoGpio)]     // siv 3, func 1
    [InlineData(0x20000000u, 0x00100000u, ControlPath.It8295Smbus)]  // siv 2
    [InlineData(0x40000000u, 0x00100000u, ControlPath.It8297Usb)]    // siv 4
    [InlineData(0x10000000u, 0x00500000u, ControlPath.LegacyMcu)]    // siv 1
    [InlineData(0x30000000u, 0x00000000u, ControlPath.Unknown)]      // v4 == 0
    [InlineData(0x00000000u, 0x00700000u, ControlPath.Unknown)]      // siv 0
    public void PredictsB450Path(uint v3, uint v4, ControlPath expected) =>
        Assert.Equal(expected, RgbFusionPath.PredictForB450(new LedIds(v3, v4)).Path);

    [Fact]
    public void ParsesLogLines()
    {
        Assert.Equal(0x300000AAu, RgbFusionLogParser.FindV3("LED ID v3 is 0x300000AA"));
        Assert.Equal(0x0970005Fu, RgbFusionLogParser.FindV4("LedLib2 - LED ID v4 is 0x0970005F"));
        Assert.Null(RgbFusionLogParser.FindV4("LED ID v3 is 0x300000AA"));
        Assert.Equal("B450 AORUS M", RgbFusionLogParser.FindModel("[msg_001_2]: Model Name = B450 AORUS M  "));
    }

    [Fact]
    public void LatestPairUsesNewestValues()
    {
        string[] newestFirst =
        [
            "unrelated",
            "LED ID v4 is 0x0970005F",
            "LED ID v3 is 0x30000001",
            "LED ID v4 is 0x01100000",
            "LED ID v3 is 0x20000000",
        ];
        Assert.Equal(new LedIds(0x30000001, 0x0970005F), RgbFusionLogParser.LatestPair(newestFirst));
        Assert.Null(RgbFusionLogParser.LatestPair(["LED ID v4 is 0x0970005F"]));
    }
}
