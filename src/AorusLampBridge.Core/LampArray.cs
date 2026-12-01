using System.Buffers.Binary;

namespace AorusLampBridge.Core;

/// <summary>HID Lighting and Illumination (usage page 0x59) LampPurposes flags.</summary>
[Flags]
public enum LampPurposes : uint
{
    Control = 0x01,
    Accent = 0x02,
    Branding = 0x04,
    Status = 0x08,
    Illumination = 0x10,
    Presentation = 0x20,
}

/// <summary>One LampArray lamp: one Fusion 2 division (zone). Positions are in micrometres.</summary>
public sealed record Lamp(int Division, string Name, int XUm, int YUm, int ZUm, LampPurposes Purposes);

/// <summary>Colour Windows requested for a lamp (red, green, blue, intensity).</summary>
public readonly record struct LampColor(byte R, byte G, byte B, byte I)
{
    /// <summary>Lamps declare IntensityLevelCount = 1, so intensity is on/off; Windows scales RGB itself.</summary>
    public Rgb ToRgb() => I == 0 ? Rgb.Black : new Rgb(R, G, B);
}

public sealed record LampArrayLayout(int WidthUm, int HeightUm, int DepthUm, IReadOnlyList<Lamp> Lamps,
    int MinUpdateIntervalUs, int UpdateLatencyUs)
{
    public void Validate()
    {
        if (Lamps.Count is < 1 or > Fusion2Protocol.DivisionCount)
            throw new ArgumentException($"Lamp count must be 1-{Fusion2Protocol.DivisionCount}.");
        if (WidthUm <= 0 || HeightUm <= 0 || DepthUm <= 0) throw new ArgumentException("Bounding box must be positive.");
        if (MinUpdateIntervalUs is < 1000 or > 1_000_000) throw new ArgumentException("Minimum update interval must be 1-1000 ms.");
        if (UpdateLatencyUs is < 0 or > 1_000_000) throw new ArgumentException("Update latency must be 0-1000 ms.");
        var seen = new HashSet<int>();
        foreach (Lamp l in Lamps)
        {
            Fusion2Protocol.ValidateDivision(l.Division);
            if (!seen.Add(l.Division)) throw new ArgumentException($"Division {l.Division} is used by more than one lamp.");
            if (l.XUm < 0 || l.XUm > WidthUm || l.YUm < 0 || l.YUm > HeightUm || l.ZUm < 0 || l.ZUm > DepthUm)
                throw new ArgumentException($"Lamp \"{l.Name}\" lies outside the bounding box.");
            if (l.Purposes == 0) throw new ArgumentException($"Lamp \"{l.Name}\" needs at least one purpose.");
        }
    }
}

/// <summary>
/// Clean-room HID LampArray implementation (USB HID Usage Tables, Lighting and Illumination page, HUTRR84).
/// Feature reports: 1 LampArrayAttributes (get), 2 LampAttributesRequest (set), 3 LampAttributesResponse (get),
/// 4 LampMultiUpdate (set), 5 LampRangeUpdate (set), 6 LampArrayControl/AutonomousMode (set).
/// Thread-safe: HID callbacks may arrive on any thread.
/// </summary>
public sealed class LampArrayDevice
{
    public const byte IdAttributes = 1, IdAttributesRequest = 2, IdAttributesResponse = 3,
        IdMultiUpdate = 4, IdRangeUpdate = 5, IdControl = 6;
    public const int MultiUpdateSlots = 8;
    public const uint LampArrayKindChassis = 7;
    public const byte UpdateComplete = 0x01;

    // Sizes include the report ID byte.
    public const int AttributesSize = 1 + 2 + 5 * 4;
    public const int AttributesRequestSize = 1 + 2;
    public const int AttributesResponseSize = 1 + 2 + 5 * 4 + 6;
    public const int MultiUpdateSize = 1 + 1 + 1 + MultiUpdateSlots * 2 + MultiUpdateSlots * 4;
    public const int RangeUpdateSize = 1 + 1 + 2 + 2 + 4;
    public const int ControlSize = 1 + 1;

    private readonly object gate = new();
    private readonly LampArrayLayout layout;
    private readonly LampColor[] pending;
    private ushort nextAttributesLamp;
    private bool autonomous = true;

    /// <summary>Raised (under no lock) with a complete frame when the host sets the LampUpdateComplete flag.</summary>
    public event Action<LampColor[]>? FrameCommitted;
    /// <summary>Raised when AutonomousMode changes. true = device owns its lighting (host released control).</summary>
    public event Action<bool>? AutonomousModeChanged;

    public LampArrayDevice(LampArrayLayout layout)
    {
        layout.Validate();
        this.layout = layout;
        pending = new LampColor[layout.Lamps.Count];
    }

    public LampArrayLayout Layout => layout;
    public bool Autonomous { get { lock (gate) return autonomous; } }

    public static byte[] ReportDescriptor { get; } = BuildDescriptor();

    private static byte[] BuildDescriptor()
    {
        var d = new List<byte>();
        void Add(params byte[] b) => d.AddRange(b);
        void Usage(byte u) => Add(0x09, u);
        void LogMax16() => Add(0x27, 0xFF, 0xFF, 0x00, 0x00);        // 65535
        void LogMax32() => Add(0x27, 0xFF, 0xFF, 0xFF, 0x7F);        // 2147483647
        void LogMax8(byte m) => Add(0x26, m, 0x00);
        void Size(byte bits, byte count) => Add(0x75, bits, 0x95, count);
        void FeatureConst() => Add(0xB1, 0x03);
        void FeatureData() => Add(0xB1, 0x02);

        Add(0x05, 0x59);            // Usage Page (Lighting and Illumination)
        Usage(0x01);                // LampArray
        Add(0xA1, 0x01);            // Collection (Application)
        Add(0x15, 0x00);            //   Logical Minimum (0)

        Add(0x85, IdAttributes);    //   Report ID 1
        Usage(0x02);                //   LampArrayAttributesReport
        Add(0xA1, 0x02);            //   Collection (Logical)
        Usage(0x03); LogMax16(); Size(16, 1); FeatureConst();                       // LampCount
        Usage(0x04); Usage(0x05); Usage(0x06); Usage(0x07); Usage(0x08);          // BBox W/H/D, Kind, MinUpdateInterval
        LogMax32(); Size(32, 5); FeatureConst();
        Add(0xC0);

        Add(0x85, IdAttributesRequest);
        Usage(0x20);                // LampAttributesRequestReport
        Add(0xA1, 0x02);
        Usage(0x21); LogMax16(); Size(16, 1); FeatureData();                        // LampId
        Add(0xC0);

        Add(0x85, IdAttributesResponse);
        Usage(0x22);                // LampAttributesResponseReport
        Add(0xA1, 0x02);
        Usage(0x21); LogMax16(); Size(16, 1); FeatureData();                        // LampId
        Usage(0x23); Usage(0x24); Usage(0x25); Usage(0x27); Usage(0x26);          // PosX/Y/Z, UpdateLatency, LampPurposes
        LogMax32(); Size(32, 5); FeatureData();
        Usage(0x28); Usage(0x29); Usage(0x2A); Usage(0x2B); Usage(0x2C); Usage(0x2D); // R/G/B/I level counts, IsProgrammable, InputBinding
        LogMax8(0xFF); Size(8, 6); FeatureData();
        Add(0xC0);

        Add(0x85, IdMultiUpdate);
        Usage(0x50);                // LampMultiUpdateReport
        Add(0xA1, 0x02);
        Usage(0x03); Usage(0x55); LogMax8(MultiUpdateSlots); Size(8, 2); FeatureData();   // LampCount, LampUpdateFlags
        for (int i = 0; i < MultiUpdateSlots; i++) Usage(0x21);                            // LampId x8
        LogMax16(); Size(16, MultiUpdateSlots); FeatureData();
        for (int i = 0; i < MultiUpdateSlots; i++) { Usage(0x51); Usage(0x52); Usage(0x53); Usage(0x54); }
        LogMax8(0xFF); Size(8, MultiUpdateSlots * 4); FeatureData();
        Add(0xC0);

        Add(0x85, IdRangeUpdate);
        Usage(0x60);                // LampRangeUpdateReport
        Add(0xA1, 0x02);
        Usage(0x55); LogMax8(MultiUpdateSlots); Size(8, 1); FeatureData();         // LampUpdateFlags
        Usage(0x61); Usage(0x62); LogMax16(); Size(16, 2); FeatureData();           // LampIdStart, LampIdEnd
        Usage(0x51); Usage(0x52); Usage(0x53); Usage(0x54); LogMax8(0xFF); Size(8, 4); FeatureData();
        Add(0xC0);

        Add(0x85, IdControl);
        Usage(0x70);                // LampArrayControlReport
        Add(0xA1, 0x02);
        Usage(0x71); Add(0x25, 0x01); Size(8, 1); FeatureData();                    // AutonomousMode (0..1)
        Add(0xC0);

        Add(0xC0);                  // End Collection (Application)
        return d.ToArray();
    }

    /// <summary>Answers a GET_FEATURE. Returns null for unknown/unsupported report IDs.</summary>
    public byte[]? GetFeature(byte reportId)
    {
        lock (gate)
        {
            switch (reportId)
            {
                case IdAttributes:
                {
                    byte[] r = new byte[AttributesSize];
                    r[0] = IdAttributes;
                    BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(1), (ushort)layout.Lamps.Count);
                    WriteU32(r, 3, (uint)layout.WidthUm);
                    WriteU32(r, 7, (uint)layout.HeightUm);
                    WriteU32(r, 11, (uint)layout.DepthUm);
                    WriteU32(r, 15, LampArrayKindChassis);
                    WriteU32(r, 19, (uint)layout.MinUpdateIntervalUs);
                    return r;
                }
                case IdAttributesResponse:
                {
                    ushort id = nextAttributesLamp;
                    Lamp lamp = layout.Lamps[id];
                    byte[] r = new byte[AttributesResponseSize];
                    r[0] = IdAttributesResponse;
                    BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(1), id);
                    WriteU32(r, 3, (uint)lamp.XUm);
                    WriteU32(r, 7, (uint)lamp.YUm);
                    WriteU32(r, 11, (uint)lamp.ZUm);
                    WriteU32(r, 15, (uint)layout.UpdateLatencyUs);
                    WriteU32(r, 19, (uint)lamp.Purposes);
                    r[23] = 0xFF;   // RedLevelCount
                    r[24] = 0xFF;   // GreenLevelCount
                    r[25] = 0xFF;   // BlueLevelCount
                    r[26] = 0x01;   // IntensityLevelCount (no separate intensity)
                    r[27] = 0x01;   // IsProgrammable
                    r[28] = 0x00;   // InputBinding (none)
                    // Spec: the LampId auto-increments after each response so a host can read sequentially.
                    nextAttributesLamp = (ushort)((id + 1) % layout.Lamps.Count);
                    return r;
                }
                default:
                    return null;
            }
        }
    }

    /// <summary>Applies a SET_FEATURE (buffer starts with the report ID). Returns false to fail the request.</summary>
    public bool SetFeature(ReadOnlySpan<byte> report)
    {
        if (report.IsEmpty) return false;
        LampColor[]? committed = null;
        bool? modeChanged = null;
        lock (gate)
        {
            switch (report[0])
            {
                case IdAttributesRequest:
                {
                    if (report.Length < AttributesRequestSize) return false;
                    ushort id = BinaryPrimitives.ReadUInt16LittleEndian(report[1..]);
                    if (id >= layout.Lamps.Count) return false;
                    nextAttributesLamp = id;
                    return true;
                }
                case IdMultiUpdate:
                {
                    if (report.Length < MultiUpdateSize) return false;
                    int count = report[1];
                    byte flags = report[2];
                    if (count > MultiUpdateSlots) return false;
                    // Validate every lamp ID before changing any state.
                    for (int i = 0; i < count; i++)
                        if (BinaryPrimitives.ReadUInt16LittleEndian(report.Slice(3 + i * 2)) >= layout.Lamps.Count) return false;
                    if (autonomous) return true;   // Spec: updates are ignored while the device is autonomous.
                    int colors = 3 + MultiUpdateSlots * 2;
                    for (int i = 0; i < count; i++)
                    {
                        ushort id = BinaryPrimitives.ReadUInt16LittleEndian(report.Slice(3 + i * 2));
                        ReadOnlySpan<byte> c = report.Slice(colors + i * 4, 4);
                        pending[id] = new LampColor(c[0], c[1], c[2], c[3]);
                    }
                    if ((flags & UpdateComplete) != 0) committed = (LampColor[])pending.Clone();
                    break;
                }
                case IdRangeUpdate:
                {
                    if (report.Length < RangeUpdateSize) return false;
                    byte flags = report[1];
                    ushort start = BinaryPrimitives.ReadUInt16LittleEndian(report[2..]);
                    ushort end = BinaryPrimitives.ReadUInt16LittleEndian(report[4..]);
                    if (start > end || end >= layout.Lamps.Count) return false;
                    if (autonomous) return true;
                    var color = new LampColor(report[6], report[7], report[8], report[9]);
                    for (int i = start; i <= end; i++) pending[i] = color;
                    if ((flags & UpdateComplete) != 0) committed = (LampColor[])pending.Clone();
                    break;
                }
                case IdControl:
                {
                    if (report.Length < ControlSize || report[1] > 1) return false;
                    bool value = report[1] == 1;
                    if (value != autonomous) { autonomous = value; modeChanged = value; }
                    break;
                }
                default:
                    return false;
            }
        }
        if (modeChanged is bool m) AutonomousModeChanged?.Invoke(m);
        if (committed is not null) FrameCommitted?.Invoke(committed);
        return true;
    }

    private static void WriteU32(byte[] buffer, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), value);
}
