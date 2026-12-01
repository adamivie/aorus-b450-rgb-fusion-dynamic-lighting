using System.Globalization;
using System.Text.RegularExpressions;

namespace AorusLampBridge.Core;

/// <summary>
/// The two firmware IDs GIGABYTE RGB Fusion obtains from the BIOS (via a software SMI) and uses to choose the
/// lighting controller. We never issue that SMI ourselves; we only read the values RGB Fusion already logged
/// ("LED ID v3 is 0x........" / "LED ID v4 is 0x........" in the Application event log, source LedLib2).
///
/// Field layout (observed in RGB Fusion 26.09.23.1, LedLib2 24.01.12.01):
///   v3 bits 31..28  SIV product id ("siv_Pid")
///   v4 bits 31..27  chip id,  26..24 model type,  23..20 LED function type,  19..16 I/O pin config type
/// </summary>
public sealed record LedIds(uint V3, uint V4)
{
    public uint SivPid => V3 >> 28;
    public uint ChipId => V4 >> 27;
    public uint ModelType => (V4 >> 24) & 0x7;
    public uint LedFuncType => (V4 >> 20) & 0xF;
    public uint IoPinConfigType => (V4 >> 16) & 0xF;

    public override string ToString() =>
        $"v3=0x{V3:X8} v4=0x{V4:X8} (siv_pid={SivPid}, chip_id={ChipId}, model_type={ModelType}, led_func_type={LedFuncType}, io_pin_cfg={IoPinConfigType})";
}

public enum ControlPath
{
    Unknown = 0,
    /// <summary>ITE IT8295 MCU at SMBus 0x68: ten 16-byte division slots, apply = Write Word 0x01FF to 0x17.</summary>
    It8295Smbus,
    /// <summary>No RGB MCU: single-colour/"mono" LEDs driven by GPIO (RGB Fusion's monocled.dll path).</summary>
    MonoGpio,
    /// <summary>ITE IT8297-family USB HID controller.</summary>
    It8297Usb,
    /// <summary>Older discrete MCU family (siv_pid 1); not an IT8295.</summary>
    LegacyMcu,
}

public sealed record PathPrediction(ControlPath Path, string Reason);

public static class RgbFusionPath
{
    /// <summary>
    /// Mirrors RGB Fusion's controller selection for MB id A_B450 (the id its native library assigns to
    /// B450 boards). Facts only: it is a decision table, not RGB Fusion code.
    /// </summary>
    public static PathPrediction PredictForB450(LedIds ids)
    {
        if (ids.V4 == 0)
            return new(ControlPath.Unknown, "LED ID v4 is 0 (\"LED v3\" board); RGB Fusion uses a different, older table.");
        switch (ids.SivPid)
        {
            case 1:
                return new(ControlPath.LegacyMcu, "siv_pid 1: RGB Fusion drives an older discrete MCU, not an IT8295.");
            case 2:
                return ids.LedFuncType != 0
                    ? new(ControlPath.It8295Smbus, "siv_pid 2 with led_func_type != 0: IT8295 over SMBus.")
                    : new(ControlPath.Unknown, "siv_pid 2 with led_func_type 0: no controllable lighting.");
            case 3:
                return ids.LedFuncType > 6
                    ? new(ControlPath.It8295Smbus, $"siv_pid 3 with led_func_type {ids.LedFuncType} (> 6): IT8295 over SMBus, 10 division slots.")
                    : new(ControlPath.MonoGpio, $"siv_pid 3 with led_func_type {ids.LedFuncType} (<= 6): GPIO-driven LEDs, no IT8295.");
            case >= 4:
                return ids.LedFuncType != 0
                    ? new(ControlPath.It8297Usb, $"siv_pid {ids.SivPid} (>= 4): IT8297-family USB controller.")
                    : new(ControlPath.Unknown, $"siv_pid {ids.SivPid} with led_func_type 0: no controllable lighting.");
            default:
                return new(ControlPath.Unknown, "siv_pid 0: RGB Fusion treats this as no controllable lighting.");
        }
    }
}

/// <summary>Extracts the IDs RGB Fusion writes to the event log / its optional text logs.</summary>
public static class RgbFusionLogParser
{
    private static readonly Regex V3 = new(@"LED ID v3 is 0x(?<h>[0-9A-Fa-f]{8})", RegexOptions.CultureInvariant);
    private static readonly Regex V4 = new(@"LED ID v4 is 0x(?<h>[0-9A-Fa-f]{8})", RegexOptions.CultureInvariant);
    private static readonly Regex Model = new(@"Model Name = (?<m>.+?)\s*$", RegexOptions.CultureInvariant);

    public static uint? FindV3(string message) => Hex(V3.Match(message));
    public static uint? FindV4(string message) => Hex(V4.Match(message));

    public static string? FindModel(string message)
    {
        Match m = Model.Match(message);
        return m.Success ? m.Groups["m"].Value : null;
    }

    private static uint? Hex(Match m) =>
        m.Success ? uint.Parse(m.Groups["h"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : null;

    /// <summary>
    /// Pairs the most recent v3 and v4 values, scanning messages newest-first. A v3 and v4 logged by the same
    /// RGB Fusion start are adjacent, so the first complete pair found is from the latest start.
    /// </summary>
    public static LedIds? LatestPair(IEnumerable<string> messagesNewestFirst)
    {
        uint? v3 = null, v4 = null;
        foreach (string msg in messagesNewestFirst)
        {
            v4 ??= FindV4(msg);
            v3 ??= FindV3(msg);
            if (v3 is not null && v4 is not null) return new LedIds(v3.Value, v4.Value);
        }
        return null;
    }
}
