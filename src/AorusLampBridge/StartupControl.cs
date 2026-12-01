using System.Diagnostics;
using System.Management;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using AorusLampBridge.Core;
using Microsoft.Win32;

namespace AorusLampBridge;

/// <summary>
/// Finds and disables competing RGB software in every autostart location, reversibly:
/// Run keys and Startup folders through Task Manager's StartupApproved flags, scheduled tasks by disabling them,
/// services by setting them to Manual start. Every change is recorded in a protected receipt and undone by Restore.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class StartupControl
{
    private const string RunSub = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedSub = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    private static string ReceiptPath => Path.Combine(Bridge.DataDir, "startup-changes.json");
    private static readonly Regex UserSid = new(@"^S-1-(5-21|12-1)-[0-9-]+$", RegexOptions.CultureInvariant);

    // ------------------------------------------------------------------ commands

    public static int Scan(Log log)
    {
        var all = Enumerate(log).ToList();
        var competitors = all.Where(e => Autostart.IsCompetitor(e.Entry)).ToList();
        log.Info($"Autostart entries examined: {all.Count}; competing RGB software: {competitors.Count}");
        foreach (var (e, enabled) in competitors)
            log.Info($"  [{(enabled ? "enabled " : "disabled")}] {e.Kind}: {e.Location} :: {e.Name} -> {e.Command}");
        return 0;
    }

    public static int Disable(Log log)
    {
        if (!Installer.IsElevated()) { log.Check(false, "Elevation", "administrator rights required"); return InstallerExit.NotElevated; }
        Bridge.EnsureProtectedDataDir();
        AutostartReceipt receipt = LoadReceipt();
        int disabled = 0, failed = 0;
        foreach (var (e, enabled) in Enumerate(log).Where(x => Autostart.IsCompetitor(x.Entry)))
        {
            if (!enabled) { log.Info($"  already disabled: {e.Kind} {e.Name}"); continue; }
            if (receipt.Contains(e)) continue;
            try
            {
                AutostartChange change = DisableEntry(e);
                receipt.Changes.Add(change);
                Bridge.WriteProtected(ReceiptPath, receipt.Serialize());
                disabled++;
                log.Info($"  disabled {e.Kind}: {e.Name} ({e.Command})");
            }
            catch (Exception ex)
            {
                failed++;
                log.Error($"  could not disable {e.Kind} {e.Name}: {ex.Message}");
            }
        }
        log.Check(failed == 0, "Competitor autostart", $"{disabled} entr{(disabled == 1 ? "y" : "ies")} disabled{(failed > 0 ? $", {failed} failed" : "")}; undo with startup-restore or by uninstalling");
        return failed == 0 ? 0 : 1;
    }

    public static int Restore(Log log)
    {
        if (!Installer.IsElevated()) { log.Check(false, "Elevation", "administrator rights required"); return InstallerExit.NotElevated; }
        if (!File.Exists(ReceiptPath)) { log.Info("No autostart changes are recorded."); return 0; }
        AutostartReceipt receipt = LoadReceipt();
        var remaining = new List<AutostartChange>();
        foreach (AutostartChange c in receipt.Changes)
        {
            try { log.Info($"  {RestoreEntry(c)}"); }
            catch (Exception ex) { remaining.Add(c); log.Error($"  could not restore {c.Kind} {c.Name}: {ex.Message}"); }
        }
        if (remaining.Count == 0) File.Delete(ReceiptPath);
        else Bridge.WriteProtected(ReceiptPath, new AutostartReceipt { Changes = remaining }.Serialize());
        log.Check(remaining.Count == 0, "Competitor autostart", remaining.Count == 0 ? "all recorded entries restored" : $"{remaining.Count} entries could not be restored (kept for retry)");
        return remaining.Count == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ enumeration

    private static IEnumerable<(AutostartEntry Entry, bool Enabled)> Enumerate(Log log)
    {
        var results = new List<(AutostartEntry, bool)>();
        void Safe(string what, Action a) { try { a(); } catch (Exception ex) { log.Info($"  ({what} not scanned: {ex.Message})"); } }

        // Run keys: machine (64- and 32-bit views) and every loaded user hive.
        Safe("HKLM Run", () => AddRun(results, "HKLM", RunSub, $@"HKLM\{ApprovedSub}\Run"));
        Safe("HKLM 32-bit Run", () => AddRun(results, "HKLM32", RunSub, $@"HKLM\{ApprovedSub}\Run32"));
        foreach (string sid in LoadedUserSids())
            Safe($"Run for {sid}", () => AddRun(results, $@"HKU\{sid}", RunSub, $@"HKU\{sid}\{ApprovedSub}\Run"));

        // Startup folders.
        Safe("common Startup folder", () => AddStartupFolder(results, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), $@"HKLM\{ApprovedSub}\StartupFolder"));
        foreach (string sid in LoadedUserSids())
            Safe($"Startup folder for {sid}", () =>
            {
                string? folder = UserStartupFolder(sid);
                if (folder is not null) AddStartupFolder(results, folder, $@"HKU\{sid}\{ApprovedSub}\StartupFolder");
            });

        Safe("scheduled tasks", () =>
        {
            (int code, string xml) = Run("schtasks.exe", "/Query", "/XML", "ONE");
            if (code != 0) throw new InvalidOperationException($"schtasks exited {code}");
            foreach (var t in Autostart.ParseScheduledTasks(xml))
                results.Add((new AutostartEntry(AutostartKind.ScheduledTask, t.Path, t.Path, (t.Command + " " + t.Arguments).Trim(), null), t.Enabled));
        });

        Safe("services", () =>
        {
            using var s = new ManagementObjectSearcher("SELECT Name, PathName, StartMode FROM Win32_Service");
            foreach (ManagementBaseObject o in s.Get())
                using (o)
                {
                    string name = o["Name"] as string ?? "", mode = o["StartMode"] as string ?? "";
                    results.Add((new AutostartEntry(AutostartKind.Service, name, name, o["PathName"] as string ?? "", null),
                        mode.Equals("Auto", StringComparison.OrdinalIgnoreCase)));
                }
        });
        return results;
    }

    private static void AddRun(List<(AutostartEntry, bool)> results, string root, string sub, string approvedKey)
    {
        using RegistryKey? key = OpenKey($@"{root}\{sub}", writable: false);
        if (key is null) return;
        using RegistryKey? approved = OpenKey(approvedKey, writable: false);
        foreach (string name in key.GetValueNames())
        {
            if (name.Length == 0 || key.GetValue(name) is not string command) continue;
            byte[]? state = approved?.GetValue(name) as byte[];
            results.Add((new AutostartEntry(AutostartKind.RunKey, $@"{root}\{sub}", name, command, approvedKey), Autostart.IsApprovedEnabled(state)));
        }
    }

    private static void AddStartupFolder(List<(AutostartEntry, bool)> results, string folder, string approvedKey)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
        using RegistryKey? approved = OpenKey(approvedKey, writable: false);
        foreach (string file in Directory.EnumerateFiles(folder))
        {
            string name = Path.GetFileName(file);
            if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
            string command = Path.GetExtension(file).Equals(".lnk", StringComparison.OrdinalIgnoreCase) ? ShortcutCommand(file) ?? file : file;
            byte[]? state = approved?.GetValue(name) as byte[];
            results.Add((new AutostartEntry(AutostartKind.StartupFolder, folder, name, command, approvedKey), Autostart.IsApprovedEnabled(state)));
        }
    }

    private static string? ShortcutCommand(string lnk)
    {
        try
        {
            Type? t = Type.GetTypeFromProgID("WScript.Shell");
            if (t is null) return null;
            dynamic shell = Activator.CreateInstance(t)!;
            dynamic link = shell.CreateShortcut(lnk);
            string target = link.TargetPath, args = link.Arguments;
            return string.IsNullOrEmpty(target) ? null : $"\"{target}\" {args}".Trim();
        }
        catch { return null; }
    }

    private static IEnumerable<string> LoadedUserSids() => Registry.Users.GetSubKeyNames().Where(n => UserSid.IsMatch(n));

    private static string? UserStartupFolder(string sid)
    {
        using RegistryKey? profile = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}");
        string? home = profile?.GetValue("ProfileImagePath") as string;
        if (home is null) return null;
        home = Environment.ExpandEnvironmentVariables(home);
        using RegistryKey? shell = Registry.Users.OpenSubKey($@"{sid}\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
        string? raw = shell?.GetValue("Startup", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        string folder = raw is null
            ? Path.Combine(home, @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup")
            : Environment.ExpandEnvironmentVariables(Regex.Replace(raw, "%USERPROFILE%", home.Replace("$", "$$"), RegexOptions.IgnoreCase));
        return folder;
    }

    // ------------------------------------------------------------------ disable / restore

    private static AutostartChange DisableEntry(AutostartEntry e)
    {
        var change = new AutostartChange { Kind = e.Kind, Location = e.Location, Name = e.Name, Command = e.Command, ApprovedKey = e.ApprovedKey, ChangedAt = DateTimeOffset.Now };
        switch (e.Kind)
        {
            case AutostartKind.RunKey:
            case AutostartKind.StartupFolder:
            {
                using RegistryKey key = CreateKey(e.ApprovedKey!);
                change.PreviousApproved = key.GetValue(e.Name) is byte[] prev ? Convert.ToHexString(prev) : null;
                key.SetValue(e.Name, Autostart.DisabledApprovedValue(change.ChangedAt), RegistryValueKind.Binary);
                break;
            }
            case AutostartKind.ScheduledTask:
            {
                (int code, string output) = Run("schtasks.exe", "/Change", "/TN", e.Location, "/DISABLE");
                if (code != 0) throw new InvalidOperationException($"schtasks /Change /DISABLE failed ({code}): {output.Trim()}");
                break;
            }
            case AutostartKind.Service:
            {
                change.PreviousStartMode = IsDelayedAuto(e.Name) ? "AutoDelayed" : "Auto";
                (int code, string output) = Run("sc.exe", "config", e.Name, "start=", "demand");
                if (code != 0) throw new InvalidOperationException($"sc config failed ({code}): {output.Trim()}");
                break;
            }
        }
        return change;
    }

    /// <summary>Undoes one change, unless the user has changed that entry again since (then their choice is kept).</summary>
    private static string RestoreEntry(AutostartChange c)
    {
        switch (c.Kind)
        {
            case AutostartKind.RunKey:
            case AutostartKind.StartupFolder:
            {
                using RegistryKey? key = OpenKey(c.ApprovedKey!, writable: true);
                if (key?.GetValue(c.Name) is not byte[] current || Autostart.IsApprovedEnabled(current))
                    return $"{c.Kind} {c.Name}: already re-enabled; left as is";
                if (c.PreviousApproved is null) key.DeleteValue(c.Name, throwOnMissingValue: false);
                else key.SetValue(c.Name, Convert.FromHexString(c.PreviousApproved), RegistryValueKind.Binary);
                return $"{c.Kind} {c.Name}: re-enabled";
            }
            case AutostartKind.ScheduledTask:
            {
                (int q, string xml) = Run("schtasks.exe", "/Query", "/TN", c.Location, "/XML");
                if (q != 0) return $"task {c.Location}: no longer exists";
                if (!Regex.IsMatch(xml, @"<Enabled>\s*false\s*</Enabled>", RegexOptions.IgnoreCase)) return $"task {c.Location}: already enabled";
                (int code, string output) = Run("schtasks.exe", "/Change", "/TN", c.Location, "/ENABLE");
                if (code != 0) throw new InvalidOperationException($"schtasks /Change /ENABLE failed ({code}): {output.Trim()}");
                return $"task {c.Location}: re-enabled";
            }
            case AutostartKind.Service:
            {
                string? mode = ServiceStartMode(c.Name);
                if (mode is null) return $"service {c.Name}: no longer exists";
                if (!mode.Equals("Manual", StringComparison.OrdinalIgnoreCase)) return $"service {c.Name}: start mode is now {mode}; left as is";
                (int code, string output) = Run("sc.exe", "config", c.Name, "start=", c.PreviousStartMode == "AutoDelayed" ? "delayed-auto" : "auto");
                if (code != 0) throw new InvalidOperationException($"sc config failed ({code}): {output.Trim()}");
                return $"service {c.Name}: start mode restored to {c.PreviousStartMode}";
            }
            default:
                return $"unknown entry kind {c.Kind}";
        }
    }

    private static bool IsDelayedAuto(string service)
    {
        using RegistryKey? k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}");
        return k?.GetValue("DelayedAutostart") is int d && d != 0;
    }

    private static string? ServiceStartMode(string service)
    {
        using var s = new ManagementObjectSearcher($"SELECT StartMode FROM Win32_Service WHERE Name = '{service.Replace("'", "\\'")}'");
        foreach (ManagementBaseObject o in s.Get()) using (o) return o["StartMode"] as string;
        return null;
    }

    // ------------------------------------------------------------------ registry / process helpers

    private static AutostartReceipt LoadReceipt() =>
        File.Exists(ReceiptPath) ? AutostartReceipt.Parse(File.ReadAllText(ReceiptPath)) : new AutostartReceipt();

    /// <summary>Opens "HKLM\...", "HKLM32\..." (32-bit view) or "HKU\SID\...".</summary>
    private static RegistryKey? OpenKey(string path, bool writable)
    {
        (RegistryKey root, string sub) = Split(path);
        using (root) return root.OpenSubKey(sub, writable);
    }

    private static RegistryKey CreateKey(string path)
    {
        (RegistryKey root, string sub) = Split(path);
        using (root) return root.CreateSubKey(sub, writable: true);
    }

    private static (RegistryKey Root, string Sub) Split(string path)
    {
        int slash = path.IndexOf('\\');
        string hive = path[..slash], sub = path[(slash + 1)..];
        return hive switch
        {
            "HKLM" => (RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64), sub),
            "HKLM32" => (RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32), sub),
            "HKU" => (RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64), sub),
            _ => throw new ArgumentException($"Unsupported registry root in {path}."),
        };
    }

    private static (int Code, string Output) Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {file}.");
        Task<string> stdout = p.StandardOutput.ReadToEndAsync(), stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(TimeSpan.FromMinutes(2))) { p.Kill(); throw new TimeoutException($"{file} timed out."); }
        return (p.ExitCode, stdout.Result + stderr.Result);
    }
}
