using System.Text.RegularExpressions;

namespace AorusLampBridge.Core;

/// <summary>
/// RGB Fusion 2 SMBus protocol generations, keyed by BIOS release.
/// See OpenRGB issue #1243: Gigabyte changed the controller's SMBus behaviour starting with BIOS F60
/// on several 400-series AORUS boards.
/// </summary>
public enum ProtocolVariant
{
    /// <summary>The version string did not parse as a Gigabyte release. Hardware access is refused.</summary>
    Unknown = 0,
    /// <summary>BIOS F1 through F5x: the IT8295 slot protocol documented by OpenRGB's controller.</summary>
    PreF60 = 1,
    /// <summary>BIOS F60 and later: protocol changed; see <see cref="ProtocolSupport"/>.</summary>
    F60Plus = 2,
}

/// <summary>A parsed Gigabyte BIOS version such as "F52", "F62d" or "F64a".</summary>
public sealed record BiosVersion(string Raw, int Number, string BetaSuffix)
{
    // Gigabyte releases are "F" + 1-3 digits, optionally followed by a lowercase beta letter (F62d, F64a).
    // Anything else (e.g. a modded BIOS string, a different vendor format) is deliberately unparseable.
    private static readonly Regex Pattern = new(@"^F(?<n>[0-9]{1,3})(?<b>[a-z]?)$", RegexOptions.CultureInvariant);

    public bool IsBeta => BetaSuffix.Length != 0;

    public static bool TryParse(string? raw, out BiosVersion? version)
    {
        version = null;
        if (raw is null) return false;
        Match m = Pattern.Match(raw);
        if (!m.Success) return false;
        int n = int.Parse(m.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture);
        if (n < 1) return false;
        version = new BiosVersion(raw, n, m.Groups["b"].Value);
        return true;
    }

    public ProtocolVariant Variant => Number >= 60 ? ProtocolVariant.F60Plus : ProtocolVariant.PreF60;

    public static ProtocolVariant Classify(string? raw) =>
        TryParse(raw, out BiosVersion? v) ? v!.Variant : ProtocolVariant.Unknown;
}

/// <summary>
/// Which protocol variants this build can drive. Adding F60+ support means implementing its encoder and
/// flipping it here only after it is characterised on real hardware.
/// </summary>
public static class ProtocolSupport
{
    public static bool IsImplemented(ProtocolVariant variant) => variant == ProtocolVariant.PreF60;

    public static string Explain(ProtocolVariant variant) => variant switch
    {
        ProtocolVariant.PreF60 =>
            "Pre-F60 IT8295 slot protocol (implemented).",
        ProtocolVariant.F60Plus =>
            "F60+ protocol. Gigabyte changed the controller protocol in BIOS F60 (OpenRGB issue #1243). " +
            "No public description of the new protocol exists, so it is not implemented and writes are refused. " +
            "It must be characterised (for example from an RGB Fusion 2 SMBus trace on this board) before support is added.",
        _ =>
            "Unrecognised BIOS version format; protocol variant cannot be determined, so writes are refused.",
    };
}
