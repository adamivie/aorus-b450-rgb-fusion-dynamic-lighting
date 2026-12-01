namespace AorusLampBridge.Core;

/// <summary>SMBIOS identity read from WMI (Win32_BaseBoard / Win32_BIOS).</summary>
public sealed record SystemIdentity(
    string? BoardManufacturer,
    string? BoardProduct,
    string? BoardVersion,
    string? BiosVendor,
    string? BiosVersion,
    string? BiosReleaseDate);

public sealed record GuardResult(bool Allowed, IReadOnlyList<string> Reasons)
{
    public static GuardResult Ok() => new(true, Array.Empty<string>());
}

/// <summary>Hard gate: the adapter only ever talks to one exact board model.</summary>
public static class BoardGuard
{
    public const string RequiredProduct = "B450 AORUS M";
    public const string RequiredManufacturer = "Gigabyte Technology Co., Ltd.";

    /// <summary>
    /// Exact, ordinal, untrimmed comparison. A string with stray whitespace or different casing is refused and
    /// reported verbatim so the mismatch can be diagnosed rather than silently tolerated.
    /// </summary>
    public static GuardResult Evaluate(SystemIdentity id)
    {
        var reasons = new List<string>();
        if (!string.Equals(id.BoardProduct, RequiredProduct, StringComparison.Ordinal))
            reasons.Add($"Baseboard product is {Quote(id.BoardProduct)}; required exactly \"{RequiredProduct}\".");
        if (!string.Equals(id.BoardManufacturer, RequiredManufacturer, StringComparison.Ordinal))
            reasons.Add($"Baseboard manufacturer is {Quote(id.BoardManufacturer)}; required exactly \"{RequiredManufacturer}\".");

        ProtocolVariant variant = Core.BiosVersion.Classify(id.BiosVersion);
        if (variant == ProtocolVariant.Unknown)
            reasons.Add($"BIOS version {Quote(id.BiosVersion)} is not a recognised Gigabyte release string.");
        else if (!ProtocolSupport.IsImplemented(variant))
            reasons.Add($"BIOS {id.BiosVersion}: {ProtocolSupport.Explain(variant)}");

        return reasons.Count == 0 ? GuardResult.Ok() : new GuardResult(false, reasons);
    }

    /// <summary>Board identity only (product + manufacturer), without the BIOS/protocol check.</summary>
    public static bool IsRequiredBoard(SystemIdentity id) =>
        string.Equals(id.BoardProduct, RequiredProduct, StringComparison.Ordinal) &&
        string.Equals(id.BoardManufacturer, RequiredManufacturer, StringComparison.Ordinal);

    public static string Quote(string? s) => s is null ? "<missing>" : "\"" + s + "\"";
}
