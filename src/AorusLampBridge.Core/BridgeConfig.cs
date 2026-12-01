using System.Text.Json;
using System.Text.Json.Serialization;

namespace AorusLampBridge.Core;

/// <summary>
/// User configuration (%ProgramData%\AorusLampBridge\config.json). Only divisions verified on this board should
/// be listed; the default exposes D_LED1 (division 7), the one zone confirmed on hardware.
/// Positions are millimetres in the chassis frame Windows uses: X left to right, Y top to bottom, Z front to back.
/// </summary>
public sealed class BridgeConfig
{
    public sealed class LampEntry
    {
        public int Division { get; set; }
        public string Name { get; set; } = "";
        public double[] PositionMm { get; set; } = [];
        public string[] Purposes { get; set; } = ["Accent"];
    }

    public double[] BoundingBoxMm { get; set; } = [210, 470, 450];
    public List<LampEntry> Lamps { get; set; } = [new() { Division = 7, Name = "D_LED1", PositionMm = [105, 235, 225] }];
    /// <summary>Upper bound on controller writes per second (1-60).</summary>
    public int MaxUpdatesPerSecond { get; set; } = 30;
    /// <summary>What the lamps show when Windows releases control or the bridge stops: "hold", "off" or a colour "RRGGBB".</summary>
    public string ReleaseBehavior { get; set; } = "hold";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static BridgeConfig Parse(string json) =>
        JsonSerializer.Deserialize<BridgeConfig>(json, Json) ?? throw new InvalidDataException("Empty configuration.");

    public string Serialize() => JsonSerializer.Serialize(this, Json);

    /// <summary>Null = hold the last frame; otherwise the release colour.</summary>
    public Rgb? ReleaseColor() => ParseRelease(ReleaseBehavior);

    /// <summary>Null = hold the last frame; otherwise the colour to show. Throws FormatException for anything else.</summary>
    public static Rgb? ParseRelease(string value) =>
        value.Equals("hold", StringComparison.OrdinalIgnoreCase) ? null
        : value.Equals("off", StringComparison.OrdinalIgnoreCase) ? Rgb.Black
        : Rgb.Parse(value);

    public LampArrayLayout ToLayout()
    {
        if (BoundingBoxMm.Length != 3) throw new InvalidDataException("boundingBoxMm needs three values.");
        if (MaxUpdatesPerSecond is < 1 or > 60) throw new InvalidDataException("maxUpdatesPerSecond must be 1-60.");
        _ = ReleaseColor();   // validates the value
        var lamps = new List<Lamp>();
        foreach (LampEntry e in Lamps)
        {
            if (e.PositionMm.Length != 3) throw new InvalidDataException($"Lamp \"{e.Name}\": positionMm needs three values.");
            if (string.IsNullOrWhiteSpace(e.Name)) throw new InvalidDataException($"Lamp for division {e.Division} needs a name.");
            LampPurposes p = 0;
            foreach (string s in e.Purposes)
                p |= Enum.TryParse(s, ignoreCase: true, out LampPurposes v) && Enum.IsDefined(v)
                    ? v : throw new InvalidDataException($"Lamp \"{e.Name}\": unknown purpose \"{s}\".");
            lamps.Add(new Lamp(e.Division, e.Name, Um(e.PositionMm[0]), Um(e.PositionMm[1]), Um(e.PositionMm[2]), p));
        }
        int interval = 1_000_000 / MaxUpdatesPerSecond;
        // Latency: one 32-byte block write plus the apply word at 100 kHz is about 4 ms; report 10 ms with margin.
        var layout = new LampArrayLayout(Um(BoundingBoxMm[0]), Um(BoundingBoxMm[1]), Um(BoundingBoxMm[2]), lamps, interval, 10_000);
        try { layout.Validate(); }
        catch (ArgumentException ex) { throw new InvalidDataException(ex.Message, ex); }
        return layout;
    }

    private static int Um(double mm) =>
        mm is >= 0 and <= 10_000 ? (int)Math.Round(mm * 1000) : throw new InvalidDataException($"Dimension {mm} mm is out of range.");
}

/// <summary>
/// Evidence captured by the elevated `verify` command and reused by the SYSTEM service, so the service does not
/// depend on RGB Fusion's event-log entries surviving. Valid only while the BIOS version is unchanged, and the
/// IT8295 firmware read at every service start must match it.
/// </summary>
public sealed record VariantEvidence(string BiosVersion, uint LedIdV3, uint LedIdV4, uint Firmware, DateTimeOffset VerifiedAt)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public LedIds Ids => new(LedIdV3, LedIdV4);
    public string Serialize() => JsonSerializer.Serialize(this, Json);
    public static VariantEvidence Parse(string json) =>
        JsonSerializer.Deserialize<VariantEvidence>(json, Json) ?? throw new InvalidDataException("Empty evidence file.");
}
