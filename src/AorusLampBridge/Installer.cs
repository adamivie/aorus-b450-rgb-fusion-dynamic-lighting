using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using AorusLampBridge.Core;

namespace AorusLampBridge;

/// <summary>
/// Installer back end, called by the Inno Setup wizard (and usable from a console). Mirrors scripts\Install-Driver.ps1 /
/// Uninstall-Driver.ps1 / Install-App.ps1 and writes the same receipt, so either can undo the other.
/// None of these commands touch the SMBus except `installer-install`, which runs the normal `verify`.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Installer
{
    private static string DataDir => Bridge.DataDir;
    private static string ReceiptPath => Path.Combine(DataDir, "driver-install.json");
    private static string HelperCopy => Path.Combine(DataDir, "AorusDeviceSetup.exe");
    private static string ClientCopy => Path.Combine(DataDir, "WinUHid.dll");

    // ------------------------------------------------------------------ preflight

    /// <summary>No elevation, no hardware: OS, exact board, PawnIO present.</summary>
    public static int Preflight(Log log)
    {
        var os = Environment.OSVersion.Version;
        if (!Environment.Is64BitOperatingSystem || os.Major < 10 || os.Build < 22000)
        { log.Check(false, "Windows", $"{Environment.OSVersion.VersionString}: Windows 11 x64 is required"); return InstallerExit.UnsupportedOs; }
        log.Check(true, "Windows", Environment.OSVersion.VersionString);

        SystemIdentity id = SystemInfo.ReadIdentity();
        bool board = BoardGuard.IsRequiredBoard(id);
        log.Check(board, "Board", $"{BoardGuard.Quote(id.BoardManufacturer)} {BoardGuard.Quote(id.BoardProduct)}, BIOS {BoardGuard.Quote(id.BiosVersion)}");
        if (!board) return InstallerExit.WrongBoard;

        bool pawnio = File.Exists(PawnIoBus.DefaultLibraryPath());
        log.Check(pawnio, "PawnIO", pawnio ? PawnIoBus.DefaultLibraryPath() : "not installed (https://pawnio.eu)");
        return pawnio ? InstallerExit.Ok : InstallerExit.PawnIoMissing;
    }

    // ------------------------------------------------------------------ full install / uninstall

    public static int InstallAll(Log log, string packageDir, bool disableCompetitorStartup = false)
    {
        if (!IsElevated()) { log.Check(false, "Elevation", "administrator rights required"); return InstallerExit.NotElevated; }
        int pre = Preflight(log);
        if (pre != InstallerExit.Ok) return pre;

        StopBridge(log, TimeSpan.FromSeconds(30));
        int driver = EnsureDriver(log, packageDir);
        if (driver != InstallerExit.Ok && driver != InstallerExit.RebootRequired) return driver;

        if (disableCompetitorStartup && StartupControl.Disable(log) != 0)
            log.Info("Some competing autostart entries could not be disabled (see above); continuing.");
        if (CompetitorsRunning(log)) return InstallerExit.CompetitorRunning;
        int verify = Cli.VerifyForInstaller(log);
        if (verify != 0) return InstallerExit.VerifyRefused;

        int task = InstallTask(log);
        if (task != InstallerExit.Ok) return task;
        return driver;
    }

    public static int UninstallAll(Log log, bool purge)
    {
        if (!IsElevated()) { log.Check(false, "Elevation", "administrator rights required"); return InstallerExit.NotElevated; }
        if (StartupControl.Restore(log) != 0) log.Info("Some autostart changes could not be restored (see above).");
        StopBridge(log, TimeSpan.FromSeconds(30));   // graceful first; schtasks /End would terminate it
        DeleteTask(log);
        int driver = RemoveDriver(log);
        if (purge && driver == InstallerExit.Ok && Directory.Exists(DataDir))
        {
            foreach (string f in Directory.EnumerateFileSystemEntries(DataDir))
            {
                if (Path.GetFileName(f).Equals("logs", StringComparison.OrdinalIgnoreCase)) continue;   // the current log is open
                try { if (Directory.Exists(f)) Directory.Delete(f, true); else File.Delete(f); }
                catch (Exception ex) { log.Info($"Could not delete {f}: {ex.Message}"); }
            }
            log.Info("Settings and evidence removed (logs kept for this run).");
        }
        return driver;
    }

    // ------------------------------------------------------------------ driver

    public static int EnsureDriver(Log log, string packageDir)
    {
        if (!IsElevated()) { log.Check(false, "Elevation", "administrator rights required"); return InstallerExit.NotElevated; }
        try
        {
            packageDir = Path.GetFullPath(packageDir);
            SigningManifest manifest = SigningManifest.Parse(File.ReadAllText(Path.Combine(packageDir, "signing-manifest.json")));
            manifest.Validate();
            foreach (string f in SigningManifest.RequiredFiles)
            {
                string actual = Sha256(Path.Combine(packageDir, f));
                if (!actual.Equals(manifest.Files[f], StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"{f} does not match the signing manifest.");
            }
            using var cert = new X509Certificate2(Path.Combine(packageDir, "AorusLampBridge-DriverPublisher.cer"));
            if (!cert.Thumbprint.Equals(manifest.Thumbprint, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Certificate thumbprint does not match the manifest.");
            if (cert.HasPrivateKey) throw new InvalidDataException("The package certificate unexpectedly carries a private key.");
            string dll = Path.Combine(packageDir, @"driver\WinUHidDriver.dll"), cat = Path.Combine(packageDir, @"driver\WinUHidDriver.cat");
            foreach (string f in new[] { dll, cat })
                if (!SignerThumbprint(f).Equals(cert.Thumbprint, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"{Path.GetFileName(f)} is not signed by the package certificate.");
            string catalogHash = manifest.Files[@"driver\WinUHidDriver.cat"];

            if (File.Exists(ReceiptPath))
            {
                DriverReceipt existing = ReadReceipt();
                bool present = existing.InstanceId is not null && DeviceExists(existing.InstanceId);
                bool same = string.Equals(existing.CatalogSha256, catalogHash, StringComparison.OrdinalIgnoreCase);
                if (present && same)
                {
                    log.Check(true, "Driver", $"already installed ({existing.InstanceId}, {existing.PublishedInf})");
                    RefreshClientCopies(packageDir);
                    return InstallerExit.Ok;
                }
                log.Info(present ? "A different driver build is installed; replacing it." : "Recorded driver device is missing; reinstalling.");
                int removed = RemoveDriver(log);
                if (removed != InstallerExit.Ok) return removed;
            }

            Bridge.EnsureProtectedDataDir();
            var receipt = new DriverReceipt { Thumbprint = cert.Thumbprint, CatalogSha256 = catalogHash };
            try
            {
                foreach (StoreName store in new[] { StoreName.Root, StoreName.TrustedPublisher })
                {
                    using var s = new X509Store(store, StoreLocation.LocalMachine);
                    s.Open(OpenFlags.ReadWrite);
                    if (s.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, false).Count == 0)
                    {
                        s.Add(cert);
                        receipt.TrustAdded.Add(store == StoreName.Root ? "Root" : "TrustedPublisher");
                        WriteReceipt(receipt);
                    }
                }
                foreach (string f in new[] { dll, cat })
                {
                    uint trust = WinTrust.Verify(f);
                    if (trust != 0) throw new InvalidDataException($"{Path.GetFileName(f)} is not trusted after adding the certificate (0x{trust:X8}).");
                }
                RefreshClientCopies(packageDir);

                string inf = Path.Combine(packageDir, @"driver\WinUHidDriver.inf");
                (int code, List<string> output) = RunProcess(HelperCopy, ["install", inf]);
                output.ForEach(l => log.Info($"  {l}"));
                receipt.ApplySetupOutput(output);
                WriteReceipt(receipt);
                if (code != 0 && code != 3010) throw new InvalidOperationException($"AorusDeviceSetup install failed with exit code {code}.");
                log.Check(true, "Driver", $"installed {receipt.InstanceId} ({receipt.PublishedInf}){(receipt.RebootRequired ? "; restart required" : "")}");
                return receipt.RebootRequired ? InstallerExit.RebootRequired : InstallerExit.Ok;
            }
            catch when (receipt.InstanceId is null)
            {
                // Nothing was bound to a device: undo the staged package and trust so nothing is left behind.
                if (receipt.PackageAdded && receipt.PublishedInf is not null) RunProcess("pnputil.exe", ["/delete-driver", receipt.PublishedInf]);
                RemoveTrust(receipt);
                TryDelete(ReceiptPath);
                throw;
            }
        }
        catch (Exception ex)
        {
            log.Check(false, "Driver", ex.Message);
            return InstallerExit.DriverFailed;
        }
    }

    public static int RemoveDriver(Log log)
    {
        if (!IsElevated()) { log.Check(false, "Elevation", "administrator rights required"); return InstallerExit.NotElevated; }
        if (!File.Exists(ReceiptPath)) { log.Info("No driver installation is recorded."); return InstallerExit.Ok; }
        try
        {
            if (!HasTrustedOwner(ReceiptPath)) throw new InvalidDataException("The driver receipt is not owned by Administrators/SYSTEM.");
            DriverReceipt receipt = ReadReceipt();
            if (receipt.InstanceId is not null)
            {
                string helper = File.Exists(HelperCopy) && HasTrustedOwner(HelperCopy) ? HelperCopy
                    : Path.Combine(AppContext.BaseDirectory, "AorusDeviceSetup.exe");
                if (!File.Exists(helper)) throw new FileNotFoundException("AorusDeviceSetup.exe not found.");
                (int code, List<string> output) = RunProcess(helper, ["remove", receipt.InstanceId]);
                output.ForEach(l => log.Info($"  {l}"));
                if (code != 0 && code != 3010) throw new InvalidOperationException($"Device removal failed ({code}); receipt kept for retry.");
                receipt.InstanceId = null;
                WriteReceipt(receipt);
            }
            if (receipt.PackageAdded && receipt.PublishedInf is not null)
            {
                (int code, List<string> output) = RunProcess("pnputil.exe", ["/delete-driver", receipt.PublishedInf, "/uninstall"]);
                if (code != 0) { output.ForEach(l => log.Info($"  {l}")); throw new InvalidOperationException($"pnputil could not remove {receipt.PublishedInf} ({code}); receipt kept for retry."); }
                receipt.PackageAdded = false;
                WriteReceipt(receipt);
            }
            RemoveTrust(receipt);
            TryDelete(ReceiptPath);
            TryDelete(HelperCopy);
            TryDelete(ClientCopy);
            log.Check(true, "Driver", "device, package and certificate trust removed");
            return InstallerExit.Ok;
        }
        catch (Exception ex)
        {
            log.Check(false, "Driver removal", ex.Message);
            return InstallerExit.DriverFailed;
        }
    }

    private static void RefreshClientCopies(string packageDir)
    {
        Bridge.EnsureProtectedDataDir();
        File.Copy(Path.Combine(packageDir, "AorusDeviceSetup.exe"), HelperCopy, overwrite: true);
        File.Copy(Path.Combine(packageDir, "WinUHid.dll"), ClientCopy, overwrite: true);
    }

    private static void RemoveTrust(DriverReceipt receipt)
    {
        foreach (string name in receipt.TrustAdded)
        {
            using var s = new X509Store(name == "Root" ? StoreName.Root : StoreName.TrustedPublisher, StoreLocation.LocalMachine);
            s.Open(OpenFlags.ReadWrite);
            foreach (X509Certificate2 c in s.Certificates.Find(X509FindType.FindByThumbprint, receipt.Thumbprint, false)) s.Remove(c);
        }
    }

    private static DriverReceipt ReadReceipt() => DriverReceipt.Parse(File.ReadAllText(ReceiptPath));

    private static void WriteReceipt(DriverReceipt r) => Bridge.WriteProtected(ReceiptPath, r.Serialize());

    // ------------------------------------------------------------------ startup task

    public static int InstallTask(Log log)
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "AorusLampBridge.exe");
        string xmlPath = Path.Combine(Path.GetTempPath(), $"AorusLampBridge-task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(xmlPath, StartupTask.BuildXml(exe, AppContext.BaseDirectory.TrimEnd('\\')), Encoding.Unicode);
            (int code, List<string> output) = RunProcess("schtasks.exe", ["/Create", "/TN", StartupTask.Name, "/XML", xmlPath, "/F"]);
            if (code != 0) { output.ForEach(l => log.Info($"  {l}")); log.Check(false, "Startup task", $"schtasks /Create failed ({code})"); return InstallerExit.TaskFailed; }
            (code, output) = RunProcess("schtasks.exe", ["/Run", "/TN", StartupTask.Name]);
            if (code != 0) { output.ForEach(l => log.Info($"  {l}")); log.Check(false, "Startup task", $"schtasks /Run failed ({code})"); return InstallerExit.TaskFailed; }
            log.Check(true, "Startup task", $"\"{StartupTask.Name}\" registered (SYSTEM, at boot + 20 s) and started");
            return InstallerExit.Ok;
        }
        finally { TryDelete(xmlPath); }
    }

    public static void DeleteTask(Log log)
    {
        (int code, _) = RunProcess("schtasks.exe", ["/Query", "/TN", StartupTask.Name]);
        if (code != 0) return;
        RunProcess("schtasks.exe", ["/End", "/TN", StartupTask.Name]);
        (code, List<string> output) = RunProcess("schtasks.exe", ["/Delete", "/TN", StartupTask.Name, "/F"]);
        if (code != 0) output.ForEach(l => log.Info($"  {l}"));
        log.Info(code == 0 ? "Startup task removed." : $"schtasks /Delete returned {code}.");
    }

    /// <summary>Signals any running bridge to stop and waits for it to exit (killing it only after the timeout).</summary>
    public static void StopBridge(Log log, TimeSpan timeout)
    {
        Process[] others = Process.GetProcessesByName("AorusLampBridge").Where(p => p.Id != Environment.ProcessId).ToArray();
        if (others.Length == 0) return;
        Bridge.SignalStop(log);
        DateTime deadline = DateTime.UtcNow + timeout;
        foreach (Process p in others)
        {
            using (p)
            {
                TimeSpan left = deadline - DateTime.UtcNow;
                if (p.WaitForExit(left > TimeSpan.Zero ? left : TimeSpan.Zero)) continue;
                log.Info($"Bridge PID {p.Id} did not stop in time; terminating it.");
                try { p.Kill(); p.WaitForExit(5000); } catch (Exception ex) { log.Info($"Could not terminate PID {p.Id}: {ex.Message}"); }
            }
        }
        log.Info("Running bridge stopped.");
    }

    // ------------------------------------------------------------------ competitors

    public static bool CompetitorsRunning(Log log)
    {
        try
        {
            var found = CompetitorDetector.Find(SystemInfo.ReadProcesses(), SystemInfo.ReadRunningServices(), Environment.ProcessId);
            log.Check(found.Count == 0, "Competing RGB software", found.Count == 0 ? "none running" : string.Join("; ", found.Select(c => $"{c.Product}: {c.Evidence}")));
            return found.Count > 0;
        }
        catch (Exception ex)
        {
            log.Check(false, "Competing RGB software", $"could not enumerate ({ex.Message})");
            return true;
        }
    }

    /// <summary>Closes competing RGB applications (processes only; services are left to the user).</summary>
    public static int CloseCompetitors(Log log)
    {
        foreach (RunningProcess p in SystemInfo.ReadProcesses().Where(p => p.Pid != Environment.ProcessId &&
                     CompetitorDetector.Find([p], [], Environment.ProcessId).Count > 0))
        {
            try { using var proc = Process.GetProcessById(p.Pid); proc.Kill(entireProcessTree: true); proc.WaitForExit(5000); log.Info($"Closed {p.Name} (PID {p.Pid})."); }
            catch (Exception ex) { log.Info($"Could not close {p.Name} (PID {p.Pid}): {ex.Message}"); }
        }
        Thread.Sleep(1500);
        return CompetitorsRunning(log) ? InstallerExit.CompetitorRunning : InstallerExit.Ok;
    }

    // ------------------------------------------------------------------ HID self-test (no hardware)

    /// <summary>Presents the virtual LampArray for a few seconds and confirms Windows enumerates it. No SMBus access.</summary>
    public static int SelfTestHid(Log log)
    {
        if (!IsElevated()) { log.Check(false, "Elevation", "administrator rights required"); return InstallerExit.NotElevated; }
        var layout = new BridgeConfig().ToLayout();
        var device = new LampArrayDevice(layout);
        int gets = 0, sets = 0;
        try
        {
            using var transport = new WinUHidTransport(LampArrayDevice.ReportDescriptor, 0x0000, 0x8295, 0x0100,
                new Guid("6f1d6a52-5b0e-4f53-9a4c-2b1e8d7c8296"), "AorusLampBridgeSelfTest",
                id => { Interlocked.Increment(ref gets); return device.GetFeature(id); },
                r => { Interlocked.Increment(ref sets); return device.SetFeature(r); },
                ex => log.Error($"HID callback: {ex.Message}"));
            log.Check(true, "WinUHid", $"driver interface v{transport.DriverInterfaceVersion}; virtual LampArray created");
            string? instance = null;
            for (int i = 0; i < 40 && (instance is null || Volatile.Read(ref gets) == 0); i++)
            {
                Thread.Sleep(250);
                instance ??= FindPresentVirtualLampArray();
            }
            log.Check(instance is not null, "PnP enumeration", instance is not null ? $"{instance} present" : "virtual HID device not present within 10 s");
            if (instance is null)
                foreach (string id in PresentDeviceIds().Where(i => i.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase)))
                    log.Info($"  present HID device: {id} [{string.Join("; ", HardwareIds(id))}]");
            Thread.Sleep(1000);
            int g = Volatile.Read(ref gets), s = Volatile.Read(ref sets);
            // Windows only issues feature requests after the HID stack has enumerated the device and parsed the descriptor.
            log.Check(g > 0, "LampArray attributes", $"Windows sent {g} GET and {s} SET feature requests");
            return instance is not null && g > 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            log.Check(false, "WinUHid", ex.Message);
            return 1;
        }
    }

    /// <summary>
    /// The present virtual LampArray. VHF does not publish a VID/PID for its children; it names them
    /// HID\HID_DEVICE_SYSTEM_VHF\... and identifies them by top-level usage, so a LampArray carries the hardware ID
    /// HID_DEVICE_UP:0059_U:0001 (Lighting and Illumination page, LampArray usage). Observed on Windows Server 2022.
    /// </summary>
    internal const string VhfHardwareId = @"HID\HID_DEVICE_SYSTEM_VHF", LampArrayUsageId = "HID_DEVICE_UP:0059_U:0001";

    private static string? FindPresentVirtualLampArray() =>
        PresentDeviceIds().Where(i => i.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault(i =>
            {
                List<string> ids = HardwareIds(i);
                return ids.Any(h => h.Equals(VhfHardwareId, StringComparison.OrdinalIgnoreCase)) &&
                       ids.Any(h => h.Equals(LampArrayUsageId, StringComparison.OrdinalIgnoreCase));
            });

    private static List<string> HardwareIds(string instanceId)
    {
        const uint CM_DRP_HARDWAREID = 0x00000002;
        if (CfgMgr.CM_Locate_DevNodeW(out uint devInst, instanceId, 0) != 0) return [];
        uint length = 0;
        CfgMgr.CM_Get_DevNode_Registry_PropertyW(devInst, CM_DRP_HARDWAREID, out _, null, ref length, 0);
        if (length == 0 || length > 65536) return [];
        byte[] buffer = new byte[length];
        if (CfgMgr.CM_Get_DevNode_Registry_PropertyW(devInst, CM_DRP_HARDWAREID, out _, buffer, ref length, 0) != 0) return [];
        return Encoding.Unicode.GetString(buffer, 0, (int)length).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    /// <summary>Instance IDs of all present devices (CM_Get_Device_ID_List with CM_GETIDLIST_FILTER_PRESENT).</summary>
    private static List<string> PresentDeviceIds()
    {
        const uint FilterPresent = 0x00000100;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (CfgMgr.CM_Get_Device_ID_List_SizeW(out uint size, null, FilterPresent) != 0) return [];
            char[] buffer = new char[size];
            int cr = CfgMgr.CM_Get_Device_ID_ListW(null, buffer, size, FilterPresent);
            if (cr == 0x1A) continue;   // CR_BUFFER_SMALL: devices arrived meanwhile; retry
            if (cr != 0) return [];
            return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
        }
        return [];
    }

    // ------------------------------------------------------------------ helpers

    public static bool IsElevated() =>
        WindowsIdentity.GetCurrent().IsSystem || new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    private static (int Code, List<string> Output) RunProcess(string file, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {file}.");
        var lines = new List<string>();
        var gate = new object();
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (gate) lines.Add(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (gate) lines.Add(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (!p.WaitForExit(TimeSpan.FromMinutes(5))) { p.Kill(); throw new TimeoutException($"{file} timed out."); }
        p.WaitForExit();
        return (p.ExitCode, lines);
    }

    private static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static string SignerThumbprint(string path)
    {
#pragma warning disable SYSLIB0057
        using var c = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
        return c.Thumbprint;
    }

    private static bool HasTrustedOwner(string path)
    {
        var owner = new FileInfo(path).GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        return owner is not null && (owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || owner.IsWellKnown(WellKnownSidType.LocalSystemSid));
    }

    private static bool DeviceExists(string instanceId) =>
        CfgMgr.CM_Locate_DevNodeW(out _, instanceId, 0) == 0;

    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private static class CfgMgr
    {
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern int CM_Get_DevNode_Registry_PropertyW(uint devInst, uint property, out uint regType,
            [Out] byte[]? buffer, ref uint length, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern int CM_Get_Device_ID_List_SizeW(out uint length, string? filter, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        public static extern int CM_Get_Device_ID_ListW(string? filter, [Out] char[] buffer, uint length, uint flags);
    }

    /// <summary>WinVerifyTrust (Authenticode) with revocation checks off and no UI.</summary>
    private static class WinTrust
    {
        private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FileInfoData
        {
            public uint cbStruct;
            public string pcwszFilePath;
            public nint hFile;
            public nint pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TrustData
        {
            public uint cbStruct;
            public nint pPolicyCallbackData;
            public nint pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public nint pFile;
            public uint dwStateAction;
            public nint hWVTStateData;
            public nint pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public nint pSignatureSettings;
        }

        [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
        private static extern uint WinVerifyTrust(nint hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid action, ref TrustData data);

        public static uint Verify(string path)
        {
            var file = new FileInfoData { cbStruct = (uint)Marshal.SizeOf<FileInfoData>(), pcwszFilePath = path };
            nint pFile = Marshal.AllocHGlobal(Marshal.SizeOf<FileInfoData>());
            try
            {
                Marshal.StructureToPtr(file, pFile, false);
                var data = new TrustData
                {
                    cbStruct = (uint)Marshal.SizeOf<TrustData>(),
                    dwUIChoice = 2,              // WTD_UI_NONE
                    fdwRevocationChecks = 0,     // WTD_REVOKE_NONE
                    dwUnionChoice = 1,           // WTD_CHOICE_FILE
                    pFile = pFile,
                    dwStateAction = 1,           // WTD_STATEACTION_VERIFY
                    dwProvFlags = 0x1000,        // WTD_CACHE_ONLY_URL_RETRIEVAL (no network)
                };
                uint result = WinVerifyTrust(-1, GenericVerifyV2, ref data);
                data.dwStateAction = 2;          // WTD_STATEACTION_CLOSE
                WinVerifyTrust(-1, GenericVerifyV2, ref data);
                return result;
            }
            finally
            {
                Marshal.DestroyStructure<FileInfoData>(pFile);
                Marshal.FreeHGlobal(pFile);
            }
        }
    }
}
