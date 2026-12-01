using System.Buffers.Binary;
using AorusLampBridge.Core;
using Xunit;

namespace AorusLampBridge.Tests;

public class BiosVersionTests
{
    [Theory]
    [InlineData("F1", ProtocolVariant.PreF60)]
    [InlineData("F5", ProtocolVariant.PreF60)]
    [InlineData("F52", ProtocolVariant.PreF60)]
    [InlineData("F59z", ProtocolVariant.PreF60)]
    [InlineData("F60", ProtocolVariant.F60Plus)]
    [InlineData("F62d", ProtocolVariant.F60Plus)]
    [InlineData("F67", ProtocolVariant.F60Plus)]
    [InlineData("F100", ProtocolVariant.F60Plus)]
    [InlineData(null, ProtocolVariant.Unknown)]
    [InlineData("", ProtocolVariant.Unknown)]
    [InlineData("F0", ProtocolVariant.Unknown)]
    [InlineData("f52", ProtocolVariant.Unknown)]
    [InlineData("F52 ", ProtocolVariant.Unknown)]
    [InlineData(" F52", ProtocolVariant.Unknown)]
    [InlineData("F52D", ProtocolVariant.Unknown)]
    [InlineData("F52ab", ProtocolVariant.Unknown)]
    [InlineData("F1234", ProtocolVariant.Unknown)]
    [InlineData("1.0.3", ProtocolVariant.Unknown)]
    [InlineData("ALASKA - 1072009", ProtocolVariant.Unknown)]
    public void Classifies(string? raw, ProtocolVariant expected) => Assert.Equal(expected, BiosVersion.Classify(raw));

    [Fact]
    public void BetaSuffixIsParsed()
    {
        Assert.True(BiosVersion.TryParse("F62d", out var v));
        Assert.Equal(62, v!.Number);
        Assert.True(v.IsBeta);
    }

    [Fact]
    public void UnknownVariantIsNeverImplemented()
    {
        Assert.True(ProtocolSupport.IsImplemented(ProtocolVariant.PreF60));
        Assert.True(ProtocolSupport.IsImplemented(ProtocolVariant.F60Plus));
        Assert.False(ProtocolSupport.IsImplemented(ProtocolVariant.Unknown));
    }
}

public class BoardGuardTests
{
    private static SystemIdentity Id(string? product = "B450 AORUS M", string? mfr = "Gigabyte Technology Co., Ltd.", string? bios = "F52") =>
        new(mfr, product, "x.x", "American Megatrends Inc.", bios, "20200101000000.000000+000");

    [Fact] public void AcceptsExactBoardWithPreF60Bios() => Assert.True(BoardGuard.Evaluate(Id()).Allowed);

    [Theory]
    [InlineData("B450 AORUS M ")]
    [InlineData("b450 aorus m")]
    [InlineData("B450 AORUS ELITE")]
    [InlineData("B450M AORUS M")]
    [InlineData("B450 AORUS M-CF")]
    [InlineData("")]
    [InlineData(null)]
    public void RejectsAnyOtherProduct(string? product) => Assert.False(BoardGuard.Evaluate(Id(product)).Allowed);

    [Fact] public void RejectsOtherManufacturer() => Assert.False(BoardGuard.Evaluate(Id(mfr: "ASUSTeK COMPUTER INC.")).Allowed);
    [Fact] public void F60PlusPassesBoardGateLeavingEvidenceToVariantGate() => Assert.True(BoardGuard.Evaluate(Id(bios: "F68c")).Allowed);
    [Fact] public void BoardOnlyCheckIgnoresBios() => Assert.True(BoardGuard.IsRequiredBoard(Id(bios: "F64a")));
    [Fact] public void BoardOnlyCheckIsExact() => Assert.False(BoardGuard.IsRequiredBoard(Id("B450 AORUS M ")));
    [Fact] public void RejectsUnknownBios() => Assert.False(BoardGuard.Evaluate(Id(bios: "Default string")).Allowed);
}

public class Fusion2ProtocolTests
{
    [Theory]
    [InlineData(0, 0x20)] [InlineData(1, 0x20)] [InlineData(2, 0x22)] [InlineData(3, 0x22)]
    [InlineData(4, 0x24)] [InlineData(7, 0x26)] [InlineData(8, 0x28)] [InlineData(9, 0x28)]
    public void PairCommand(int division, byte expected) => Assert.Equal(expected, Fusion2Protocol.PairCommand(division));

    [Theory] [InlineData(-1)] [InlineData(10)]
    public void RejectsOutOfRangeDivision(int d) => Assert.Throws<ArgumentOutOfRangeException>(() => Fusion2Protocol.PairCommand(d));

    [Fact]
    public void PairCommandWhitelistIsExact()
    {
        var allowed = Enumerable.Range(0, 256).Where(c => Fusion2Protocol.IsPairCommand((byte)c)).ToArray();
        Assert.Equal(new[] { 0x20, 0x22, 0x24, 0x26, 0x28 }, allowed);
    }

    [Fact]
    public void EvenDivisionLayout()
    {
        var (cmd, p) = Fusion2Protocol.BuildStaticPair(4, new Rgb(0x11, 0x22, 0x33), Rgb.Black);
        Assert.Equal(0x24, cmd);
        Assert.Equal(32, p.Length);
        // division 4 in first slot: [0]=0, mode 04, bright 64, min 0, B, G, R, W, rest zero
        Assert.Equal(new byte[] { 0, 0x04, 0x64, 0, 0x33, 0x22, 0x11, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, p[..16]);
        // partner (5) static black
        Assert.Equal(new byte[] { 0, 0x04, 0x64, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, p[16..]);
    }

    [Fact]
    public void OddDivisionGoesInSecondSlot()
    {
        var (cmd, p) = Fusion2Protocol.BuildStaticPair(7, new Rgb(0xFF, 0, 0), Rgb.Black);
        Assert.Equal(0x26, cmd);
        Assert.Equal(0, p[6]);       // even partner (6) red = 0
        Assert.Equal(0xFF, p[16 + 6]); // division 7 red
        Assert.Equal(0x04, p[1]);
        Assert.Equal(0x04, p[17]);
    }

    [Fact]
    public void ParsesColor()
    {
        Assert.Equal(new Rgb(0xFF, 0x80, 0x01), Rgb.Parse("#ff8001"));
        Assert.Throws<FormatException>(() => Rgb.Parse("12345"));
        Assert.Throws<FormatException>(() => Rgb.Parse("GG0000"));
    }

    private sealed class RecordingBus : IFusion2Bus
    {
        public readonly List<string> Calls = new();
        public int Depth;
        public IDisposable Acquire() { Depth++; Calls.Add("acquire"); return new Release(this); }
        public void WritePair(byte command, ReadOnlySpan<byte> payload32)
        {
            Assert.Equal(1, Depth);
            Calls.Add($"pair {command:X2} {payload32.Length}");
        }
        public void Apply() { Assert.Equal(1, Depth); Calls.Add("apply"); }
        public uint ReadFirmwareVersion() { Assert.Equal(1, Depth); Calls.Add("fw"); return 0x00020500; }
        private sealed class Release(RecordingBus b) : IDisposable { public void Dispose() { b.Depth--; b.Calls.Add("release"); } }
    }

    [Fact]
    public void WriterIssuesOnePairWriteThenApplyUnderOneLock()
    {
        var bus = new RecordingBus();
        Fusion2Writer.WriteStatic(bus, 3, new Rgb(1, 2, 3), Rgb.Black);
        Assert.Equal(new[] { "acquire", "pair 22 32", "apply", "release" }, bus.Calls);
    }
}

public class PawnIoPackingTests
{
    [Fact]
    public void WordWrite() => Assert.Equal(new ulong[] { 0x68, 0, 0x17, 3, 0x01FF }, PawnIoPacking.WordWrite(0x68, 0x17, 0x01FF));

    [Fact]
    public void BlockWritePacksLengthThenDataLittleEndian()
    {
        byte[] data = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        ulong[] cells = PawnIoPacking.BlockWrite(0x68, 0x20, data);
        Assert.Equal(9, cells.Length);
        Assert.Equal(new ulong[] { 0x68, 0, 0x20, 5 }, cells[..4]);
        byte[] bytes = new byte[40];
        for (int i = 0; i < 5; i++) BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(i * 8), cells[4 + i]);
        Assert.Equal(32, bytes[0]);
        Assert.Equal(data, bytes[1..33]);
        Assert.All(bytes[33..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void BlockReadRequest() => Assert.Equal(new ulong[] { 0x68, 1, 0x30, 5 }, PawnIoPacking.BlockRead(0x68, 0x30));

    [Fact]
    public void UnpacksBlockRead()
    {
        // length 4, data 00 02 05 00
        ulong[] cells = [0x0000_0005_0200_04UL, 0, 0, 0, 0];
        Assert.Equal(new byte[] { 0x00, 0x02, 0x05, 0x00 }, PawnIoPacking.UnpackBlock(cells));
        Assert.Throws<InvalidDataException>(() => PawnIoPacking.UnpackBlock([0UL, 0, 0, 0, 0]));
        Assert.Throws<InvalidDataException>(() => PawnIoPacking.UnpackBlock([33UL, 0, 0, 0, 0]));
    }

    [Theory] [InlineData(0)] [InlineData(33)]
    public void BlockWriteRejectsBadLength(int n) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => PawnIoPacking.BlockWrite(0x68, 0x20, new byte[n]));
}

public class CompetitorDetectorTests
{
    private static RunningProcess P(string name, string? path = null, int pid = 100) => new(pid, name, path);
    private static readonly RunningService[] NoServices = [];

    [Theory]
    [InlineData("OpenRGB.exe", null)]
    [InlineData("openrgb.exe", null)]
    [InlineData("SignalRgb.exe", null)]
    [InlineData("RGBFusion.exe", null)]
    [InlineData("GigabyteControlCenter.exe", null)]
    [InlineData("helper.exe", @"C:\Program Files (x86)\GIGABYTE\RGBFusion\helper.exe")]
    [InlineData("svc.exe", @"C:\Program Files\GIGABYTE\Control Center\Lib\svc.exe")]
    [InlineData("x.exe", @"C:\Users\a\AppData\Local\VortxEngine\..\WhirlwindFX\x.exe")]
    [InlineData("anything.exe", @"D:\Tools\OpenRGB\anything.exe")]
    public void DetectsProcesses(string name, string? path) =>
        Assert.Single(CompetitorDetector.Find([P(name, path)], NoServices, ownPid: 1));

    [Theory]
    [InlineData("explorer.exe", @"C:\Windows\explorer.exe")]
    [InlineData("gcc.exe", @"C:\msys64\ucrt64\bin\gcc.exe")]
    [InlineData("AorusLampBridge.exe", @"C:\Program Files\AorusLampBridge\AorusLampBridge.exe")]
    public void IgnoresUnrelated(string name, string path) =>
        Assert.Empty(CompetitorDetector.Find([P(name, path)], NoServices, ownPid: 1));

    [Fact]
    public void IgnoresOwnProcess() =>
        Assert.Empty(CompetitorDetector.Find([P("OpenRGB.exe", pid: 42)], NoServices, ownPid: 42));

    [Fact]
    public void DetectsServiceByQuotedImagePath()
    {
        var s = new RunningService("SomeSvc", "Some service", "\"C:\\Program Files\\GIGABYTE\\RGBFusion\\svc.exe\" -k run");
        Assert.Single(CompetitorDetector.Find([], [s], 1));
    }

    [Theory]
    [InlineData("\"C:\\a b\\c.exe\" -x", "C:\\a b\\c.exe")]
    [InlineData("C:\\a\\c.exe -x", "C:\\a\\c.exe")]
    [InlineData(null, null)]
    public void ExtractsImagePath(string? raw, string? expected) => Assert.Equal(expected, CompetitorDetector.ExtractImagePath(raw));
}
