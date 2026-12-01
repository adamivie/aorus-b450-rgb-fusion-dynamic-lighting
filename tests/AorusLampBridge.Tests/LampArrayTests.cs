using System.Buffers.Binary;
using AorusLampBridge.Core;
using Xunit;

namespace AorusLampBridge.Tests;

public class LampArrayTests
{
    private static LampArrayLayout OneLamp() =>
        new(210_000, 470_000, 450_000, [new Lamp(7, "D_LED1", 105_000, 235_000, 225_000, LampPurposes.Accent)], 33_333, 10_000);

    private static LampArrayLayout ThreeLamps() =>
        new(210_000, 470_000, 450_000,
            [new Lamp(7, "D_LED1", 1, 2, 3, LampPurposes.Accent), new Lamp(0, "A", 0, 0, 0, LampPurposes.Branding),
             new Lamp(4, "B", 10, 10, 10, LampPurposes.Accent | LampPurposes.Illumination)], 33_333, 10_000);

    /// <summary>Minimal HID descriptor walker: feature report sizes in bytes (including the report ID) per report ID.</summary>
    private static Dictionary<int, int> FeatureReportSizes(byte[] desc)
    {
        var bits = new Dictionary<int, int>();
        int reportId = 0, size = 0, count = 0, depth = 0;
        for (int i = 0; i < desc.Length;)
        {
            byte prefix = desc[i];
            int len = (prefix & 3) == 3 ? 4 : prefix & 3;
            uint data = 0;
            for (int k = 0; k < len; k++) data |= (uint)desc[i + 1 + k] << (8 * k);
            int tag = prefix & 0xFC;
            switch (tag)
            {
                case 0x84: reportId = (int)data; break;          // Report ID
                case 0x74: size = (int)data; break;              // Report Size
                case 0x94: count = (int)data; break;             // Report Count
                case 0xB0: bits[reportId] = bits.GetValueOrDefault(reportId) + size * count; break; // Feature
                case 0x80: case 0x90: throw new Exception("Unexpected input/output item.");
                case 0xA0: depth++; break;
                case 0xC0: depth--; break;
            }
            i += 1 + len;
        }
        Assert.Equal(0, depth);
        return bits.ToDictionary(kv => kv.Key, kv => 1 + kv.Value / 8);
    }

    [Fact]
    public void DescriptorReportSizesMatchImplementation()
    {
        var sizes = FeatureReportSizes(LampArrayDevice.ReportDescriptor);
        Assert.Equal(LampArrayDevice.AttributesSize, sizes[1]);
        Assert.Equal(LampArrayDevice.AttributesRequestSize, sizes[2]);
        Assert.Equal(LampArrayDevice.AttributesResponseSize, sizes[3]);
        Assert.Equal(LampArrayDevice.MultiUpdateSize, sizes[4]);
        Assert.Equal(LampArrayDevice.RangeUpdateSize, sizes[5]);
        Assert.Equal(LampArrayDevice.ControlSize, sizes[6]);
        Assert.Equal(6, sizes.Count);
    }

    [Fact]
    public void DescriptorStartsWithLampArrayApplicationCollection() =>
        Assert.Equal(new byte[] { 0x05, 0x59, 0x09, 0x01, 0xA1, 0x01 }, LampArrayDevice.ReportDescriptor[..6]);

    [Fact]
    public void AttributesReport()
    {
        var dev = new LampArrayDevice(OneLamp());
        byte[] r = dev.GetFeature(1)!;
        Assert.Equal(1, r[0]);
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(r.AsSpan(1)));
        Assert.Equal(210_000u, BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(3)));
        Assert.Equal(470_000u, BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(7)));
        Assert.Equal(450_000u, BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(11)));
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(15)));     // Chassis
        Assert.Equal(33_333u, BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(19)));
    }

    [Fact]
    public void AttributesResponseAutoIncrementsAndWraps()
    {
        var dev = new LampArrayDevice(ThreeLamps());
        Assert.True(dev.SetFeature(new byte[] { 2, 1, 0 }));
        byte[] a = dev.GetFeature(3)!;
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(a.AsSpan(1)));
        Assert.Equal((uint)LampPurposes.Branding, BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(19)));
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0xFF, 0x01, 0x01, 0x00 }, a[23..29]);
        Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(dev.GetFeature(3)!.AsSpan(1)));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(dev.GetFeature(3)!.AsSpan(1)));
    }

    [Fact]
    public void AttributesRequestRejectsUnknownLamp() =>
        Assert.False(new LampArrayDevice(OneLamp()).SetFeature(new byte[] { 2, 1, 0 }));

    [Fact]
    public void UnknownReportsAreRejected()
    {
        var dev = new LampArrayDevice(OneLamp());
        Assert.Null(dev.GetFeature(4));
        Assert.Null(dev.GetFeature(9));
        Assert.False(dev.SetFeature(new byte[] { 9, 0 }));
        Assert.False(dev.SetFeature(ReadOnlySpan<byte>.Empty));
    }

    private static byte[] Multi(byte flags, params (ushort id, byte r, byte g, byte b, byte i)[] lamps)
    {
        byte[] r = new byte[LampArrayDevice.MultiUpdateSize];
        r[0] = 4; r[1] = (byte)lamps.Length; r[2] = flags;
        for (int k = 0; k < lamps.Length; k++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(3 + k * 2), lamps[k].id);
            int c = 3 + 16 + k * 4;
            r[c] = lamps[k].r; r[c + 1] = lamps[k].g; r[c + 2] = lamps[k].b; r[c + 3] = lamps[k].i;
        }
        return r;
    }

    [Fact]
    public void UpdatesIgnoredWhileAutonomous()
    {
        var dev = new LampArrayDevice(OneLamp());
        int frames = 0;
        dev.FrameCommitted += _ => frames++;
        Assert.True(dev.Autonomous);
        Assert.True(dev.SetFeature(Multi(1, (0, 255, 0, 0, 1))));
        Assert.Equal(0, frames);
    }

    [Fact]
    public void MultiUpdateCommitsOnCompleteFlagOnly()
    {
        var dev = new LampArrayDevice(ThreeLamps());
        LampColor[]? last = null;
        bool? mode = null;
        dev.FrameCommitted += f => last = f;
        dev.AutonomousModeChanged += m => mode = m;
        Assert.True(dev.SetFeature(new byte[] { 6, 0 }));
        Assert.False(mode);
        Assert.True(dev.SetFeature(Multi(0, (0, 1, 2, 3, 1))));
        Assert.Null(last);
        Assert.True(dev.SetFeature(Multi(1, (2, 9, 8, 7, 1))));
        Assert.NotNull(last);
        Assert.Equal(new LampColor(1, 2, 3, 1), last![0]);
        Assert.Equal(default, last[1]);
        Assert.Equal(new LampColor(9, 8, 7, 1), last[2]);
    }

    [Fact]
    public void MultiUpdateWithBadLampIdChangesNothing()
    {
        var dev = new LampArrayDevice(OneLamp());
        LampColor[]? last = null;
        dev.FrameCommitted += f => last = f;
        dev.SetFeature(new byte[] { 6, 0 });
        Assert.False(dev.SetFeature(Multi(1, (0, 1, 1, 1, 1), (5, 2, 2, 2, 1))));
        Assert.Null(last);
        byte[] tooMany = Multi(1, (0, 1, 1, 1, 1));
        tooMany[1] = 9;   // more slots than the report carries
        Assert.False(dev.SetFeature(tooMany));
        Assert.False(dev.SetFeature(Multi(1, (0, 1, 1, 1, 1))[..10]));   // truncated report
    }

    [Fact]
    public void RangeUpdate()
    {
        var dev = new LampArrayDevice(ThreeLamps());
        LampColor[]? last = null;
        dev.FrameCommitted += f => last = f;
        dev.SetFeature(new byte[] { 6, 0 });
        Assert.True(dev.SetFeature(new byte[] { 5, 1, 0, 0, 2, 0, 10, 20, 30, 1 }));
        Assert.All(last!, c => Assert.Equal(new LampColor(10, 20, 30, 1), c));
        Assert.False(dev.SetFeature(new byte[] { 5, 1, 2, 0, 1, 0, 1, 1, 1, 1 }));   // start > end
        Assert.False(dev.SetFeature(new byte[] { 5, 1, 0, 0, 3, 0, 1, 1, 1, 1 }));   // end out of range
    }

    [Fact]
    public void ControlReportValidatesAndSignalsChangesOnce()
    {
        var dev = new LampArrayDevice(OneLamp());
        var modes = new List<bool>();
        dev.AutonomousModeChanged += modes.Add;
        Assert.True(dev.SetFeature(new byte[] { 6, 0 }));
        Assert.True(dev.SetFeature(new byte[] { 6, 0 }));
        Assert.True(dev.SetFeature(new byte[] { 6, 1 }));
        Assert.False(dev.SetFeature(new byte[] { 6, 2 }));
        Assert.Equal(new[] { false, true }, modes);
    }

    [Fact]
    public void IntensityZeroIsOff()
    {
        Assert.Equal(Rgb.Black, new LampColor(255, 255, 255, 0).ToRgb());
        Assert.Equal(new Rgb(1, 2, 3), new LampColor(1, 2, 3, 1).ToRgb());
    }

    [Fact]
    public void LayoutValidation()
    {
        Assert.Throws<ArgumentException>(() => new LampArrayDevice(new LampArrayLayout(1, 1, 1, [], 33_333, 0)));
        Assert.Throws<ArgumentException>(() => new LampArrayDevice(new LampArrayLayout(10, 10, 10,
            [new Lamp(7, "a", 0, 0, 0, LampPurposes.Accent), new Lamp(7, "b", 0, 0, 0, LampPurposes.Accent)], 33_333, 0)));
        Assert.Throws<ArgumentException>(() => new LampArrayDevice(new LampArrayLayout(10, 10, 10,
            [new Lamp(7, "a", 11, 0, 0, LampPurposes.Accent)], 33_333, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LampArrayDevice(new LampArrayLayout(10, 10, 10,
            [new Lamp(10, "a", 0, 0, 0, LampPurposes.Accent)], 33_333, 0)));
    }
}

public class FrameComposerTests
{
    private sealed class Bus : IFusion2Bus
    {
        public readonly List<string> Calls = new();
        public bool FailApply;
        public IDisposable Acquire() { Calls.Add("acquire"); return new R(this); }
        public uint ReadFirmwareVersion() => 0x00020001;
        public void WritePair(byte command, ReadOnlySpan<byte> payload32) => Calls.Add($"pair {command:X2} {Convert.ToHexString(payload32)}");
        public void Apply() { if (FailApply) throw new IOException("nack"); Calls.Add("apply"); }
        private sealed class R(Bus b) : IDisposable { public void Dispose() => b.Calls.Add("release"); }
    }

    private static readonly LampArrayLayout Layout =
        new(210_000, 470_000, 450_000, [new Lamp(7, "D_LED1", 0, 0, 0, LampPurposes.Accent)], 33_333, 10_000);

    [Fact]
    public void WritesOnlyTheLampPairAndMatchesVerifiedBytes()
    {
        var c = new FrameComposer(Layout);
        var bus = new Bus();
        c.SetLampColors([new LampColor(0xFF, 0, 0, 1)]);
        Assert.Equal(1, c.Flush(bus));
        // Partner 6 off, division 7 red: the exact bytes that turned D_LED1 red on the target board.
        Assert.Equal(new[] { "acquire",
            "pair 26 00046400000000000000000000000000000464000000FF000000000000000000", "apply", "release" }, bus.Calls);
    }

    [Fact]
    public void UnchangedFramesAreNotRewritten()
    {
        var c = new FrameComposer(Layout);
        var bus = new Bus();
        c.SetLampColors([new LampColor(1, 2, 3, 1)]);
        c.Flush(bus);
        bus.Calls.Clear();
        c.SetLampColors([new LampColor(1, 2, 3, 1)]);
        Assert.Equal(0, c.Flush(bus));
        Assert.Empty(bus.Calls);
        c.Invalidate();
        Assert.Equal(1, c.Flush(bus));
    }

    [Fact]
    public void FailedApplyLeavesStateDirty()
    {
        var c = new FrameComposer(Layout);
        var bus = new Bus { FailApply = true };
        c.SetLampColors([new LampColor(1, 2, 3, 1)]);
        Assert.Throws<IOException>(() => c.Flush(bus));
        bus.FailApply = false;
        Assert.Equal(1, c.Flush(bus));
    }

    [Fact]
    public void SetAllUsesReleaseColor()
    {
        var c = new FrameComposer(Layout);
        c.SetAll(new Rgb(0, 0, 0xFF));
        var w = Assert.Single(c.PendingWrites());
        Assert.Equal(0xFF, w.Payload[16 + 4]);   // division 7 blue
    }
}

public class BridgeConfigTests
{
    [Fact]
    public void DefaultExposesVerifiedDLed1()
    {
        var layout = new BridgeConfig().ToLayout();
        var lamp = Assert.Single(layout.Lamps);
        Assert.Equal(7, lamp.Division);
        Assert.Equal(33_333, layout.MinUpdateIntervalUs);
    }

    [Fact]
    public void RoundTrips()
    {
        var c = BridgeConfig.Parse(new BridgeConfig { ReleaseBehavior = "00FF00" }.Serialize());
        Assert.Equal(new Rgb(0, 0xFF, 0), c.ReleaseColor());
        Assert.Null(new BridgeConfig().ReleaseColor());
    }

    [Theory]
    [InlineData("""{ "maxUpdatesPerSecond": 0 }""")]
    [InlineData("""{ "releaseBehavior": "purple" }""")]
    [InlineData("""{ "lamps": [ { "division": 11, "name": "x", "positionMm": [1,1,1] } ] }""")]
    [InlineData("""{ "lamps": [ { "division": 7, "name": "x", "positionMm": [1,1] } ] }""")]
    [InlineData("""{ "lamps": [ { "division": 7, "name": "x", "positionMm": [1,1,1], "purposes": ["Glow"] } ] }""")]
    [InlineData("""{ "lamps": [ { "division": 7, "name": "x", "positionMm": [999,1,1] } ] }""")]
    [InlineData("""{ "unknownSetting": 1 }""")]
    public void RejectsInvalid(string json) =>
        Assert.ThrowsAny<Exception>(() => BridgeConfig.Parse(json).ToLayout());

    [Fact]
    public void EvidenceRoundTrips()
    {
        var e = new VariantEvidence("F68c", 0x31030507, 0x08A0005F, 0x00020001, DateTimeOffset.UnixEpoch);
        Assert.Equal(e, VariantEvidence.Parse(e.Serialize()));
    }
}
