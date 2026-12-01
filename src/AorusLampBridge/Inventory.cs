using System.Diagnostics.Eventing.Reader;
using System.Management;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using AorusLampBridge.Core;
using Microsoft.Win32;

namespace AorusLampBridge;

/// <summary>
/// Step 3a: read-only inventory of how GIGABYTE RGB Fusion drives this board. Reads WMI, the Application event
/// log, the registry and files. It never loads PawnIO, never touches the SMBus and never writes outside its own
/// log/report folder.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Inventory
{
    // Event sources used by RGB Fusion's lighting libraries (LedLib2 is the one that logs the LED IDs).
    private static readonly string[] Providers = ["LedLib2", "SMBCtrl", "RGBFusion", "GvLedService", "ULightingEffects", "Gigabyte.ULightingEffects"];

    // SHA-256 of key files in RGB Fusion 26.09.23.1 (UpdPack_B26.0923.1), the build the protocol notes are based on.
    private static readonly Dictionary<string, string> Reference2609 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["RGBFusion.exe"] = "5C3FA0478FBFC6E7261C23A83BA3D72A47FC3E8B3850AC034D5AF1744FE59EB9",
        ["LedLib2.dll"] = "1F0D4EB2492CA707730573549C80AE525EA38156B9280F07FC4BD95703006037",
        ["SMBCtrl.dll"] = "31223FD996EEF5D2727E27BB14E9C5E4551B1D7D0508EA6B0FF9C66562ED7F32",
        ["Gigabyte.ULightingEffects.dll"] = "9FBB4666FCC74CA56255D02EB050A3B2AB2DFBFF669F67F7E6120C28CDE71201",
        ["monocled.dll"] = "691C954402F39BD02E493BE2AE73116DABBA73F1B0BEF638CF18ADE89D6E7B48",
        ["GvLedLib.dll"] = "0ECF2CAB82F24076ED3B52901640D5A95CE9381B1B6C04D169CBFD263D888F98",
    };

    private static readonly string[] InterestingLogText =
        ["LED ID", "Model Name", "8295", "8297", "SMBus", "SMBUS", "pid =", "LedId", "err_", "Err_", "[ex", "FwVer", "MCU"];

    public static int Run(Log log)
    {
        var report = new Dictionary<string, object?>();
        report["tool"] = $"AorusLampBridge {typeof(Inventory).Assembly.GetName().Version}";
        report["generatedLocal"] = DateTime.Now.ToString("O");

        // 1. Identity gate (same exact rule as every other command).
        SystemIdentity id = SystemInfo.ReadIdentity();
        report["identity"] = id;
        log.Info($"Baseboard: {BoardGuard.Quote(id.BoardManufacturer)} {BoardGuard.Quote(id.BoardProduct)}; BIOS {BoardGuard.Quote(id.BiosVersion)} ({BiosVersion.Classify(id.BiosVersion)})");
        bool board = BoardGuard.IsRequiredBoard(id);
        log.Check(board, "Board identity", board ? $"exactly \"{BoardGuard.RequiredProduct}\"" : "not the required board; refusing");
        if (!board) return 2;

        // 2. RGB Fusion's own record of the firmware LED IDs.
        List<EventRecordInfo> events = ReadEvents(log);
        report["eventLog"] = events;
        LedIds? ids = RgbFusionLogParser.LatestPair(events.Select(e => e.Message));
        string? model = events.Select(e => RgbFusionLogParser.FindModel(e.Message)).FirstOrDefault(m => m is not null);

        // 3. Optional RGB Fusion text logs (only exist if someone created them).
        string installDir = FindInstallDir(out Dictionary<string, object?> registry);
        report["registry"] = registry;
        report["installDir"] = installDir;
        var textLogs = new Dictionary<string, object?>();
        foreach (string name in new[] { "eventlog.txt", "SMBCtrl_Log.txt" })
        {
            string p = Path.Combine(installDir, name);
            if (!File.Exists(p)) { textLogs[name] = null; continue; }
            string[] lines = ReadSharedLines(p);
            var hits = lines.Where(l => InterestingLogText.Any(l.Contains)).TakeLast(400).ToList();
            textLogs[name] = new { path = p, totalLines = lines.Length, matchingTail = hits };
            ids ??= RgbFusionLogParser.LatestPair(Enumerable.Reverse(lines));
        }
        report["textLogs"] = textLogs;

        if (ids is null)
        {
            log.Check(false, "RGB Fusion LED IDs", "not found in the Application event log or RGB Fusion text logs");
            report["ledIds"] = null;
        }
        else
        {
            PathPrediction p = RgbFusionPath.PredictForB450(ids);
            log.Check(true, "RGB Fusion LED IDs", ids.ToString());
            log.Info($"Predicted RGB Fusion control path: {p.Path} - {p.Reason}");
            report["ledIds"] = new { v3 = $"0x{ids.V3:X8}", v4 = $"0x{ids.V4:X8}", ids.SivPid, ids.ChipId, ids.ModelType, ids.LedFuncType, ids.IoPinConfigType };
            report["prediction"] = new { path = p.Path.ToString(), p.Reason };
        }
        if (model is not null) log.Info($"RGB Fusion model name: \"{model}\"");
        report["rgbFusionModelName"] = model;

        // 4. Installed RGB Fusion build versus the analysed 26.09.23.1 build.
        var files = new List<object>();
        int matches = 0, present = 0;
        foreach ((string name, string refHash) in Reference2609)
        {
            string p = Path.Combine(installDir, name);
            if (!File.Exists(p)) { files.Add(new { name, present = false }); continue; }
            present++;
            string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)));
            bool same = hash == refHash;
            if (same) matches++;
            files.Add(new { name, present = true, version = System.Diagnostics.FileVersionInfo.GetVersionInfo(p).FileVersion, sha256 = hash, matches2609 = same });
        }
        report["rgbFusionFiles"] = files;
        log.Info($"RGB Fusion install: {installDir}; {present}/{Reference2609.Count} key files present, {matches} identical to the analysed 26.09.23.1 build");

        // 5. ITE USB lighting controllers (would indicate the IT8297 path instead of SMBus).
        List<object> ite = ReadIteUsbDevices();
        report["iteUsbDevices"] = ite;
        log.Info(ite.Count == 0 ? "ITE USB lighting controllers (VID 048D): none" : $"ITE USB lighting controllers (VID 048D): {ite.Count} found (see report)");

        // 6. Running RGB software (information only here; inventory does not touch hardware).
        try
        {
            var competitors = CompetitorDetector.Find(SystemInfo.ReadProcesses(), SystemInfo.ReadRunningServices(), Environment.ProcessId);
            report["runningRgbSoftware"] = competitors;
        }
        catch (Exception ex) { report["runningRgbSoftware"] = "enumeration failed: " + ex.Message; }

        string reportPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "AorusLampBridge", $"inventory-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        log.Info($"Report written: {reportPath}");
        if (ids is null)
            log.Info("To let RGB Fusion record the IDs: restart RGB Fusion once (it logs them at start), then re-run inventory.");
        log.Info("RESULT: inventory complete. No hardware was accessed.");
        return 0;
    }

    /// <summary>The LED IDs RGB Fusion most recently logged, or null. Read-only (event log + optional text logs).</summary>
    public static LedIds? ReadLoggedIds(Log log)
    {
        LedIds? ids = RgbFusionLogParser.LatestPair(ReadEvents(log).Select(e => e.Message));
        if (ids is null)
        {
            string dir = FindInstallDir(out _);
            foreach (string name in new[] { "eventlog.txt", "SMBCtrl_Log.txt" })
            {
                string p = Path.Combine(dir, name);
                if (ids is null && File.Exists(p)) ids = RgbFusionLogParser.LatestPair(Enumerable.Reverse(ReadSharedLines(p)));
            }
        }
        return ids;
    }

    public sealed record EventRecordInfo(string Provider, string? Time, int EventId, string Message);

    private static List<EventRecordInfo> ReadEvents(Log log)
    {
        var list = new List<EventRecordInfo>();
        string xpath = "*[System[Provider[" + string.Join(" or ", Providers.Select(p => $"@Name='{p}'")) + "]]]";
        try
        {
            var query = new EventLogQuery("Application", PathType.LogName, xpath) { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            for (EventRecord? r = reader.ReadEvent(); r is not null && list.Count < 5000; r = reader.ReadEvent())
                using (r) list.Add(Describe(r));
            log.Check(true, "Application event log", $"{list.Count} entries from RGB Fusion sources ({string.Join(", ", list.Select(e => e.Provider).Distinct())})");
        }
        catch (Exception ex)
        {
            log.Check(false, "Application event log", $"query failed: {ex.Message}");
        }
        return list;
    }

    private static EventRecordInfo Describe(EventRecord r)
    {
        string? msg = null;
        try { msg = r.FormatDescription(); } catch (EventLogException) { }
        // Sources without a registered message file still carry the text as insertion strings.
        if (string.IsNullOrWhiteSpace(msg))
            msg = string.Join(" ", r.Properties.Select(p => p.Value?.ToString()).Where(s => !string.IsNullOrEmpty(s)));
        return new EventRecordInfo(r.ProviderName, r.TimeCreated?.ToString("O"), r.Id, msg ?? "");
    }

    private static string FindInstallDir(out Dictionary<string, object?> registry)
    {
        registry = new Dictionary<string, object?>();
        string? fromRegistry = null;
        foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using RegistryKey? k = baseKey.OpenSubKey(@"SOFTWARE\GIGABYTE\AppCenter\ApInfo\RGBFusion");
            if (k is null) { registry[view.ToString()] = null; continue; }
            var values = DumpKey(k, 0);
            registry[view.ToString()] = values;
            foreach (string name in k.GetValueNames())
                if (k.GetValue(name) is string s && Directory.Exists(s.Trim().Trim('"')) && File.Exists(Path.Combine(s.Trim().Trim('"'), "RGBFusion.exe")))
                    fromRegistry ??= s.Trim().Trim('"');
        }
        return fromRegistry ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "GIGABYTE", "RGBFusion");
    }

    private static Dictionary<string, object?> DumpKey(RegistryKey k, int depth)
    {
        var d = new Dictionary<string, object?>();
        foreach (string name in k.GetValueNames())
        {
            object? v = k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            d[name.Length == 0 ? "(default)" : name] = v is byte[] b ? Convert.ToHexString(b) : v is string[] a ? string.Join("|", a) : v?.ToString();
        }
        if (depth < 3)
            foreach (string sub in k.GetSubKeyNames())
                using (RegistryKey? s = k.OpenSubKey(sub))
                    if (s is not null) d["[" + sub + "]"] = DumpKey(s, depth + 1);
        return d;
    }

    private static string[] ReadSharedLines(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs);
        var lines = new List<string>();
        for (string? l = sr.ReadLine(); l is not null; l = sr.ReadLine()) lines.Add(l);
        return lines.ToArray();
    }

    private static List<object> ReadIteUsbDevices()
    {
        var list = new List<object>();
        try
        {
            using var s = new ManagementObjectSearcher(
                "SELECT Name, DeviceID, Status FROM Win32_PnPEntity WHERE DeviceID LIKE 'USB\\\\VID_048D%' OR DeviceID LIKE 'HID\\\\VID_048D%'");
            foreach (ManagementBaseObject o in s.Get())
                using (o) list.Add(new { name = o["Name"] as string, deviceId = o["DeviceID"] as string, status = o["Status"] as string });
        }
        catch (Exception ex) { list.Add(new { error = ex.Message }); }
        return list;
    }
}
