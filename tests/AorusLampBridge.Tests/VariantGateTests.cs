using AorusLampBridge.Core;
using Xunit;

namespace AorusLampBridge.Tests;

public class VariantGateTests
{
    private static readonly LedIds It8295 = new(0x31030507, 0x08A0005F);   // values logged on the target board
    private static readonly LedIds Mono = new(0x30000000, 0x00600000);
    private static readonly LedIds Usb = new(0x40000000, 0x00100000);

    [Fact] public void TargetBoardIdsSelectIt8295() => Assert.Equal(ControlPath.It8295Smbus, RgbFusionPath.PredictForB450(It8295).Path);

    [Fact] public void F60PlusWithIdsAndKnownFirmwareIsAllowed() =>
        Assert.True(VariantGate.Evaluate(ProtocolVariant.F60Plus, It8295, 0x00020500, firmwareRequired: true).Allowed);

    [Fact] public void F60PlusPreCheckWithoutFirmwareIsAllowedWhenNotRequired() =>
        Assert.True(VariantGate.Evaluate(ProtocolVariant.F60Plus, It8295, null, firmwareRequired: false).Allowed);

    [Fact] public void F60PlusWithoutIdsIsRefused() =>
        Assert.False(VariantGate.Evaluate(ProtocolVariant.F60Plus, null, 0x00020500, firmwareRequired: true).Allowed);

    [Fact] public void FirmwareRequiredButMissingIsRefused() =>
        Assert.False(VariantGate.Evaluate(ProtocolVariant.F60Plus, It8295, null, firmwareRequired: true).Allowed);

    [Theory] [InlineData(0u)] [InlineData(0x0000FFFFu)] [InlineData(0x00040000u)] [InlineData(0xFFFFFFFFu)]
    public void UnknownFirmwareIsRefused(uint fw) =>
        Assert.False(VariantGate.Evaluate(ProtocolVariant.F60Plus, It8295, fw, firmwareRequired: true).Allowed);

    [Fact] public void MonoPathIsRefusedEvenPreF60() =>
        Assert.False(VariantGate.Evaluate(ProtocolVariant.PreF60, Mono, 0x00020500, firmwareRequired: true).Allowed);

    [Fact] public void UsbPathIsRefused() =>
        Assert.False(VariantGate.Evaluate(ProtocolVariant.F60Plus, Usb, 0x00020500, firmwareRequired: true).Allowed);

    [Fact] public void UnknownBiosIsRefused() =>
        Assert.False(VariantGate.Evaluate(ProtocolVariant.Unknown, It8295, 0x00020500, firmwareRequired: true).Allowed);

    [Fact] public void PreF60WithoutIdsButKnownFirmwareIsAllowed() =>
        Assert.True(VariantGate.Evaluate(ProtocolVariant.PreF60, null, 0x00010203, firmwareRequired: true).Allowed);

    [Theory]
    [InlineData(new byte[] { 0x00, 0x02, 0x05, 0x00 }, 0x00020500u)]
    [InlineData(new byte[] { 0x00, 0x03, 0x00, 0x01 }, 0x00030001u)]
    public void ParsesFirmwareBigEndian(byte[] block, uint expected) => Assert.Equal(expected, Fusion2Protocol.ParseFirmware(block));

    [Fact] public void FirmwareBlockMustBeFourBytes() =>
        Assert.Throws<InvalidDataException>(() => Fusion2Protocol.ParseFirmware(new byte[] { 1, 2, 3 }));

    [Theory]
    [InlineData(0x00010005u, "class v1")]
    [InlineData(0x00020201u, "class v2 (array control)")]
    [InlineData(0x00020500u, "class v2 (0x00020500)")]
    [InlineData(0x00030001u, "class v3 (all-wave)")]
    [InlineData(0x00050000u, "unrecognised")]
    public void DescribesFirmware(uint fw, string expected) => Assert.Equal(expected, Fusion2Protocol.DescribeFirmware(fw));
}
