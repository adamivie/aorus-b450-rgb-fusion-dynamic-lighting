using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AorusLampBridge.Core;

public enum AutostartKind { RunKey, StartupFolder, ScheduledTask, Service }

/// <summary>One way a program is started automatically.</summary>
/// <param name="Location">Run key path, Startup folder path, task path, or service name.</param>
/// <param name="Name">Run value name, shortcut file name, task name, or service name.</param>
/// <param name="ApprovedKey">StartupApproved key (RunKey/StartupFolder) that Task Manager uses to enable/disable it.</param>
public sealed record AutostartEntry(AutostartKind Kind, string Location, string Name, string Command, string? ApprovedKey);

/// <summary>A change made to an autostart entry, with what is needed to undo it.</summary>
public sealed class AutostartChange
{
    public AutostartKind Kind { get; set; }
    public string Location { get; set; } = "";
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
    public string? ApprovedKey { get; set; }
    /// <summary>StartupApproved value before the change (hex), or null if there was none.</summary>
    public string? PreviousApproved { get; set; }
    /// <summary>Service start mode before the change ("Auto", "AutoDelayed"), for services.</summary>
    public string? PreviousStartMode { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
}

public sealed class AutostartReceipt
{
    public List<AutostartChange> Changes { get; set; } = [];

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public string Serialize() => JsonSerializer.Serialize(this, Json);
    public static AutostartReceipt Parse(string json) =>
        JsonSerializer.Deserialize<AutostartReceipt>(json, Json) ?? new AutostartReceipt();

    public bool Contains(AutostartEntry e) =>
        Changes.Any(c => c.Kind == e.Kind && string.Equals(c.Location, e.Location, StringComparison.OrdinalIgnoreCase)
                         && string.Equals(c.Name, e.Name, StringComparison.OrdinalIgnoreCase));
}

public static class Autostart
{
    /// <summary>
    /// The 12-byte StartupApproved value Task Manager writes: first byte 0x02/0x06 = enabled, 0x03 = disabled,
    /// followed by a padding DWORD and the FILETIME of the change (for disabled entries).
    /// </summary>
    public static byte[] DisabledApprovedValue(DateTimeOffset when)
    {
        byte[] v = new byte[12];
        v[0] = 0x03;
        BitConverter.GetBytes(when.UtcDateTime.ToFileTimeUtc()).CopyTo(v, 4);
        return v;
    }

    /// <summary>An entry with no StartupApproved value is enabled; otherwise the low bit of byte 0 clear (0x02, 0x06) means enabled.</summary>
    public static bool IsApprovedEnabled(byte[]? value) => value is null || value.Length == 0 || (value[0] & 0x01) == 0;

    /// <summary>The executable of a Run/Task/Service command line ("C:\x y\a.exe" -arg, C:\a.exe -arg, rundll32 ... ).</summary>
    public static string? ImageOf(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        string s = Environment.ExpandEnvironmentVariables(command.Trim());
        if (s.StartsWith('"'))
        {
            int end = s.IndexOf('"', 1);
            return end > 1 ? s[1..end] : s.Trim('"');
        }
        Match m = Regex.Match(s, @"^.*?\.(exe|com|bat|cmd|lnk)\b", RegexOptions.IgnoreCase);
        return m.Success ? m.Value : s.Split(' ')[0];
    }

    /// <summary>True when the entry starts RGB Fusion, GIGABYTE Control Center, OpenRGB or SignalRGB.</summary>
    public static bool IsCompetitor(AutostartEntry e)
    {
        string? image = ImageOf(e.Command);
        string name = image is null ? e.Name : Path.GetFileName(image);
        // Match on the executable and also on the whole command (e.g. rundll32 or a launcher with the real path as an argument).
        return CompetitorDetector.Matches(name, image) || CompetitorDetector.Matches("", e.Command);
    }

    /// <summary>Parses `schtasks /Query /XML ONE`: each task is preceded by a comment holding its full path.</summary>
    public static List<(string Path, string Command, string Arguments, bool Enabled)> ParseScheduledTasks(string xml)
    {
        var result = new List<(string, string, string, bool)>();
        XDocument doc = XDocument.Parse(xml);
        string? pendingPath = null;
        foreach (XNode node in doc.Root?.Nodes() ?? [])
        {
            if (node is XComment c) { pendingPath = c.Value.Trim(); continue; }
            if (node is not XElement task || pendingPath is null) continue;
            XNamespace ns = task.Name.Namespace;
            string enabled = task.Element(ns + "Settings")?.Element(ns + "Enabled")?.Value ?? "true";
            foreach (XElement exec in task.Descendants(ns + "Exec"))
                result.Add((pendingPath, exec.Element(ns + "Command")?.Value.Trim() ?? "",
                    exec.Element(ns + "Arguments")?.Value.Trim() ?? "", !enabled.Equals("false", StringComparison.OrdinalIgnoreCase)));
            pendingPath = null;
        }
        return result;
    }
}
