using System.Management;
using System.Runtime.Versioning;
using AorusLampBridge.Core;

namespace AorusLampBridge;

[SupportedOSPlatform("windows")]
internal static class SystemInfo
{
    public static SystemIdentity ReadIdentity()
    {
        (string? mfr, string? product, string? version) = Single("SELECT Manufacturer, Product, Version FROM Win32_BaseBoard",
            o => (Str(o, "Manufacturer"), Str(o, "Product"), Str(o, "Version")));
        (string? biosVendor, string? biosVersion, string? date) = Single("SELECT Manufacturer, SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS",
            o => (Str(o, "Manufacturer"), Str(o, "SMBIOSBIOSVersion"), Str(o, "ReleaseDate")));
        return new SystemIdentity(mfr, product, version, biosVendor, biosVersion, date);
    }

    /// <summary>Throws on failure: callers fail closed when software cannot be enumerated.</summary>
    public static List<RunningProcess> ReadProcesses()
    {
        var list = new List<RunningProcess>();
        using var searcher = new ManagementObjectSearcher("SELECT ProcessId, Name, ExecutablePath FROM Win32_Process");
        foreach (ManagementBaseObject o in searcher.Get())
            using (o)
                list.Add(new RunningProcess(Convert.ToInt32(o["ProcessId"]), Str(o, "Name") ?? "", Str(o, "ExecutablePath")));
        if (list.Count == 0) throw new InvalidOperationException("Process enumeration returned no processes.");
        return list;
    }

    public static List<RunningService> ReadRunningServices()
    {
        var list = new List<RunningService>();
        using var searcher = new ManagementObjectSearcher("SELECT Name, DisplayName, PathName FROM Win32_Service WHERE State = 'Running'");
        foreach (ManagementBaseObject o in searcher.Get())
            using (o)
                list.Add(new RunningService(Str(o, "Name") ?? "", Str(o, "DisplayName"), Str(o, "PathName")));
        if (list.Count == 0) throw new InvalidOperationException("Service enumeration returned no running services.");
        return list;
    }

    private static T Single<T>(string query, Func<ManagementBaseObject, T> map)
    {
        using var searcher = new ManagementObjectSearcher(query);
        using ManagementObjectCollection results = searcher.Get();
        var items = results.Cast<ManagementBaseObject>().ToList();
        try
        {
            if (items.Count != 1) throw new InvalidOperationException($"Expected exactly one result for \"{query}\", got {items.Count}.");
            return map(items[0]);
        }
        finally { foreach (var i in items) i.Dispose(); }
    }

    private static string? Str(ManagementBaseObject o, string property) => o[property] as string;
}
