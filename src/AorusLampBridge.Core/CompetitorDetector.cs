namespace AorusLampBridge.Core;

public sealed record RunningProcess(int Pid, string Name, string? ExecutablePath);
public sealed record RunningService(string Name, string? DisplayName, string? PathName);
public sealed record Competitor(string Product, string Evidence);

/// <summary>
/// Detects other RGB / SMBus software that would fight over the controller. Matching is by executable name
/// and by install path, so renamed helper processes inside a known install folder are still caught.
/// The caller must fail closed if it cannot enumerate processes or services.
/// </summary>
public static class CompetitorDetector
{
    private sealed record Rule(string Product, string[] Names, string[] PathFragments);

    // Names are compared case-insensitively without ".exe". Path fragments are lower-case substrings.
    private static readonly Rule[] Rules =
    [
        new("GIGABYTE RGB Fusion",
            ["RGBFusion", "RGBFusion2", "RGBFusionService", "RgbFusion2Service"],
            [@"\gigabyte\rgbfusion", @"\gigabyte\rgb fusion", @"\gigabyte\rgbfusion2"]),
        new("GIGABYTE Control Center",
            ["GigabyteControlCenter", "GCC.Service", "GCCService", "GigabyteControlCenterService"],
            [@"\gigabyte\control center", @"\gigabyte\gigabytecontrolcenter", @"\gigabyte\gcc"]),
        new("OpenRGB",
            ["OpenRGB"],
            [@"\openrgb\", @"\openrgb.exe"]),
        new("SignalRGB",
            ["SignalRgb", "SignalRgbLauncher", "SignalRgbService"],
            [@"\signalrgb", @"\whirlwindfx\"]),
    ];

    public static IReadOnlyList<Competitor> Find(IEnumerable<RunningProcess> processes,
        IEnumerable<RunningService> runningServices, int ownPid)
    {
        var found = new List<Competitor>();
        foreach (RunningProcess p in processes)
        {
            if (p.Pid == ownPid) continue;
            Rule? r = Match(p.Name, p.ExecutablePath);
            if (r is not null)
                found.Add(new(r.Product, $"process {p.Name} (PID {p.Pid}){(p.ExecutablePath is null ? "" : " " + p.ExecutablePath)}"));
        }
        foreach (RunningService s in runningServices)
        {
            Rule? r = Match(s.Name, ExtractImagePath(s.PathName)) ?? Match(s.DisplayName ?? "", null);
            if (r is not null)
                found.Add(new(r.Product, $"service {s.Name}{(s.PathName is null ? "" : " " + s.PathName)}"));
        }
        return found;
    }

    /// <summary>True when an executable name or path belongs to one of the competing RGB applications.</summary>
    public static bool Matches(string name, string? path) => Match(name, path) is not null;

    private static Rule? Match(string name, string? path)
    {
        string stem = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        string? lowerPath = path?.Replace('/', '\\').ToLowerInvariant();
        foreach (Rule r in Rules)
        {
            if (r.Names.Any(n => string.Equals(n, stem, StringComparison.OrdinalIgnoreCase))) return r;
            if (lowerPath is not null && r.PathFragments.Any(lowerPath.Contains)) return r;
        }
        return null;
    }

    /// <summary>Win32_Service.PathName may be quoted and carry arguments.</summary>
    internal static string? ExtractImagePath(string? pathName)
    {
        if (string.IsNullOrWhiteSpace(pathName)) return null;
        string s = pathName.Trim();
        if (s.StartsWith('"'))
        {
            int end = s.IndexOf('"', 1);
            return end > 1 ? s[1..end] : s.Trim('"');
        }
        int exe = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe >= 0 ? s[..(exe + 4)] : s;
    }
}
