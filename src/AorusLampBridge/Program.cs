using System.Runtime.Versioning;
using System.Security.Principal;
using AorusLampBridge;
using AorusLampBridge.Core;

[assembly: SupportedOSPlatform("windows")]

return Cli.Run(args);

internal static class Cli
{
    private const int ExitOk = 0, ExitRefused = 2, ExitUsage = 64, ExitError = 70;

    public static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help") { Usage(); return args.Length == 0 ? ExitUsage : ExitOk; }
        // Control commands are polled by scripts and the tray: no log file, no banner (keeps --json output clean).
        using var log = args[0] is "status" or "pause" or "resume" or "set-release" ? Log.ConsoleOnly() : Log.Open(args[0]);
        try
        {
            return args[0] switch
            {
                "doctor" => Doctor(log, args[1..]),
                "test-zone" => TestZone(log, args[1..]),
                "fwversion" => FwVersion(log, args[1..]),
                "verify" => Verify(log, args[1..]),
                "run" => args.Length == 1 ? Bridge.Run(log) : UsageError(log, "run takes no options."),
                "stop" => args.Length == 1 ? Bridge.SignalStop(log)
                        : args is [_, "--wait"] ? StopAndWait(log) : UsageError(log, "stop takes only --wait."),
                "status" => ControlCommand(log, "status", null, json: args.Contains("--json")),
                "pause" => ControlCommand(log, "pause", null, json: args.Contains("--json")),
                "resume" => ControlCommand(log, "resume", null, json: args.Contains("--json")),
                "set-release" => args.Length >= 2 ? ControlCommand(log, "set-release", args[1], json: args.Contains("--json"))
                                                  : UsageError(log, "set-release needs a value: hold, off or RRGGBB."),
                "preflight" => Installer.Preflight(log),
                "installer-install" => Installer.InstallAll(log, PackageArg(args), args.Contains("--disable-competitor-startup")),
                "startup-scan" => StartupControl.Scan(log),
                "startup-disable" => StartupControl.Disable(log),
                "startup-restore" => StartupControl.Restore(log),
                "installer-uninstall" => Installer.UninstallAll(log, purge: args.Contains("--purge")),
                "install-driver" => Installer.EnsureDriver(log, PackageArg(args)),
                "uninstall-driver" => Installer.RemoveDriver(log),
                "install-task" => Installer.InstallTask(log),
                "uninstall-task" => DeleteTaskCommand(log),
                "close-competitors" => Installer.CloseCompetitors(log),
                "selftest-hid" => Installer.SelfTestHid(log),
                "inventory" => args.Length == 1 ? Inventory.Run(log) : UsageError(log, "inventory takes no options."),
                _ => UsageError(log, $"Unknown command \"{args[0]}\"."),
            };
        }
        catch (Exception ex)
        {
            log.Error($"{ex.GetType().Name}: {ex.Message}");
            log.Detail(ex.ToString());
            return ExitError;
        }
    }

    private static void Usage() => Console.WriteLine("""
        AorusLampBridge - Step 1 tool for the Gigabyte B450 AORUS M (RGB Fusion 2, SMBus 0x68)

          AorusLampBridge doctor [--module PATH] [--pawnio PATH]
              Read-only. Checks board, BIOS/protocol variant, competing RGB software, PawnIO,
              the SMBus controller identity and the shared SMBus mutex. Sends NO SMBus transactions.

          AorusLampBridge inventory
              Read-only. Records how GIGABYTE RGB Fusion drives this board: the firmware LED IDs it logged
              (Application event log), its registry keys and build, optional RGB Fusion text logs, and any
              ITE USB lighting controller. Never loads PawnIO or touches the SMBus.

          AorusLampBridge fwversion [--module PATH] [--pawnio PATH]
              Runs every doctor check, then sends ONE SMBus transaction: a 4-byte Block Read of
              command 0x30 at 0x68 (the IT8295 firmware version RGB Fusion reads at every start).
              Reports whether the variant gate would allow writes. Writes nothing.

          AorusLampBridge verify
              Runs every check and the firmware read, then records the evidence the bridge service needs
              (%ProgramData%\AorusLampBridge\evidence.json) and a default config.json (D_LED1 only).
              Re-run after any BIOS or RGB Fusion change. Writes nothing to the controller.

          AorusLampBridge run
              The Dynamic Lighting bridge (normally started by the SYSTEM scheduled task). Presents a virtual
              HID LampArray through WinUHid and writes Windows' frames to the IT8295. Same gates as above.

          AorusLampBridge status | pause | resume | set-release <hold|off|RRGGBB>  [--json]
              Control the running bridge (no elevation needed; --json for scripts and agents).
              pause: lamps keep their colour and Dynamic Lighting changes are ignored until resume.
              set-release: what the lamps show when Windows releases control (Dynamic Lighting off).

          AorusLampBridge stop [--wait]
              Asks a running bridge to stop (--wait: until it has exited).

        Installer back end (used by AorusLampBridge-Setup.exe; elevated):
          preflight                       Windows 11 x64, exact board, PawnIO present. No hardware access.
          installer-install --package D [--disable-competitor-startup]
                                          Driver (from the signed package in D), verify, startup task;
                                          optionally disable competing RGB software's autostart.
          installer-uninstall [--purge]   Restore autostart changes, stop, remove task and driver
                                          (--purge: also settings/evidence).
          startup-scan | startup-disable | startup-restore
                                          Competing RGB software in Run keys, Startup folders, scheduled tasks
                                          and services: list / disable reversibly (Task Manager's flags,
                                          task disable, service Manual) / undo recorded changes.
          install-driver --package D | uninstall-driver | install-task | uninstall-task
          close-competitors               Closes RGB Fusion / GCC / OpenRGB / SignalRGB processes.
          selftest-hid                    Presents the virtual LampArray briefly; no SMBus access.

          AorusLampBridge test-zone --division N --color RRGGBB [--yes] [--module PATH] [--pawnio PATH]
              Re-runs every doctor check and reads the firmware version (variant gate), then writes ONE
              static colour to division N (0-9).
              Because the controller stores divisions in pairs and cannot be read back, the pair
              partner (N xor 1) is written as static black (off). Requires typing WRITE unless --yes.

        Run from an elevated (Administrator) prompt. Logs: %ProgramData%\AorusLampBridge\logs
        """);

    private static int UsageError(Log log, string message)
    {
        log.Error(message);
        Usage();
        return ExitUsage;
    }

    private sealed record Options(int? Division, Rgb? Color, bool Yes, string ModulePath, string? PawnIoPath);

    private static Options ParseOptions(string[] args)
    {
        int? division = null; Rgb? color = null; bool yes = false; string? module = null, pawnio = null;
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--division":
                    string d = Next();
                    if (!int.TryParse(d, out int n) || n is < 0 or > 9) throw new ArgumentException($"--division must be 0-9, got \"{d}\".");
                    division = n; break;
                case "--color": color = Rgb.Parse(Next()); break;
                case "--yes": yes = true; break;
                case "--module": module = Next(); break;
                case "--pawnio": pawnio = Next(); break;
                default: throw new ArgumentException($"Unknown option \"{args[i]}\".");
            }
        }
        module ??= Path.Combine(AppContext.BaseDirectory, "modules", "SmbusPIIX4.bin");
        return new Options(division, color, yes, Path.GetFullPath(module), pawnio);
    }

    private static int Doctor(Log log, string[] args)
    {
        Options o = ParseOptions(args);
        (bool ok, PawnIoBus? bus, _) = RunChecks(log, o, keepBus: false);
        bus?.Dispose();
        log.Info(ok ? "RESULT: all checks passed (IT8295 firmware version not read; fwversion/test-zone read it). No SMBus transactions were sent."
                    : "RESULT: refused. See the failed checks above. No SMBus transactions were sent.");
        return ok ? ExitOk : ExitRefused;
    }

    private static int TestZone(Log log, string[] args)
    {
        Options o = ParseOptions(args);
        if (o.Division is null || o.Color is null) return UsageError(log, "test-zone requires --division and --color.");
        int division = o.Division.Value;
        Rgb color = o.Color.Value;

        (bool ok, PawnIoBus? bus, CheckContext ctx) = RunChecks(log, o, keepBus: true);
        if (!ok || bus is null)
        {
            bus?.Dispose();
            log.Info("RESULT: refused before any SMBus write.");
            return ExitRefused;
        }
        using (bus)
        {
            if (ReadFirmwareAndGate(log, bus, ctx) is null) { log.Info("RESULT: refused before any SMBus write."); return ExitRefused; }
            int partner = Fusion2Protocol.PartnerOf(division);
            (byte command, byte[] payload) = Fusion2Protocol.BuildStaticPair(division, color, Rgb.Black);
            log.Info($"Planned write: division {division} static #{color}, partner division {partner} static #000000 (off).");
            log.Info($"  SMBus Block Write  addr 0x{Fusion2Protocol.SmbusAddress:X2} cmd 0x{command:X2} len 32: {Convert.ToHexString(payload)}");
            log.Info($"  SMBus Write Word   addr 0x{Fusion2Protocol.SmbusAddress:X2} cmd 0x{Fusion2Protocol.ApplyCommand:X2} value 0x{Fusion2Protocol.ApplyValue:X4}");

            if (!o.Yes)
            {
                Console.Write("Type WRITE to send these two transactions, anything else to abort: ");
                string? answer = Console.ReadLine();
                if (answer != "WRITE")
                {
                    log.Info("RESULT: aborted by user. Nothing was written.");
                    return ExitRefused;
                }
            }

            // Re-check competitors immediately before touching the bus: one may have started while waiting.
            if (!CheckCompetitors(log)) { log.Info("RESULT: refused before any SMBus write."); return ExitRefused; }

            Fusion2Writer.WriteStatic(bus, division, color, Rgb.Black);
            log.Info($"RESULT: write and apply completed (controller ACKed both transactions). " +
                     $"Report which physical LEDs changed and to what colour; then stop.");
            return ExitOk;
        }
    }

    private sealed record CheckContext(ProtocolVariant Variant, LedIds? Ids, SystemIdentity Identity);

    /// <summary>Talks to the running bridge over its control pipe. Works unelevated; never touches the SMBus itself.</summary>
    private static int ControlCommand(Log log, string command, string? value, bool json)
    {
        ControlResponse response;
        try
        {
            response = ControlProtocol.SendAsync(new ControlRequest { Command = command, Value = value }, TimeSpan.FromSeconds(5))
                .GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            if (json) Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new ControlResponse { Ok = false, Error = "The bridge is not running." }, ControlProtocol.Json));
            else log.Error($"The bridge is not running ({ex.GetType().Name}).");
            return 3;
        }
        if (json)
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(response, ControlProtocol.Json));
            return response.Ok ? ExitOk : ExitRefused;
        }
        if (!response.Ok) { log.Error(response.Error ?? "Refused."); return ExitRefused; }
        BridgeStatus s = response.Status!;
        Console.WriteLine($"State:      {ControlProtocol.Describe(s)}");
        Console.WriteLine($"Detail:     {s.Detail}");
        Console.WriteLine($"Lamps:      {string.Join(", ", s.Lamps.Select(l => $"{l.Name} (division {l.Division}) #{l.Color}"))}");
        Console.WriteLine($"Release:    {s.ReleaseBehavior}   (when Windows releases control)");
        Console.WriteLine($"BIOS / FW:  {s.Bios ?? "?"} / {s.Firmware ?? "?"}");
        Console.WriteLine($"Writes:     {s.Writes}   errors in a row: {s.ConsecutiveErrors}   since {s.StartedAt:g}   v{s.Version}");
        return ExitOk;
    }

    private static string PackageArg(string[] args)
    {
        int i = Array.IndexOf(args, "--package");
        if (i < 0 || i + 1 >= args.Length) throw new ArgumentException("--package <directory> is required.");
        return args[i + 1];
    }

    private static int StopAndWait(Log log) { Installer.StopBridge(log, TimeSpan.FromSeconds(30)); return ExitOk; }

    private static int DeleteTaskCommand(Log log) { Installer.DeleteTask(log); return ExitOk; }

    /// <summary>`verify` with default options, for the installer.</summary>
    public static int VerifyForInstaller(Log log) => Verify(log, []);

    private static int Verify(Log log, string[] args)
    {
        Options o = ParseOptions(args);
        (bool ok, PawnIoBus? bus, CheckContext ctx) = RunChecks(log, o, keepBus: true);
        if (!ok || bus is null) { bus?.Dispose(); log.Info("RESULT: refused; no evidence written."); return ExitRefused; }
        using (bus)
        {
            uint? fw = ReadFirmwareAndGate(log, bus, ctx);
            if (fw is null) { log.Info("RESULT: refused; no evidence written."); return ExitRefused; }
            if (ctx.Ids is null) { log.Info("RESULT: refused; RGB Fusion's logged LED IDs are required to record evidence."); return ExitRefused; }
            Bridge.EnsureProtectedDataDir();
            var evidence = new VariantEvidence(ctx.Identity.BiosVersion!, ctx.Ids.V3, ctx.Ids.V4, fw.Value, DateTimeOffset.Now);
            Bridge.WriteProtected(Bridge.EvidencePath, evidence.Serialize());
            log.Info($"Evidence written: {Bridge.EvidencePath}");
            if (!File.Exists(Bridge.ConfigPath))
            {
                Bridge.WriteProtected(Bridge.ConfigPath, new BridgeConfig().Serialize());
                log.Info($"Default configuration written: {Bridge.ConfigPath} (D_LED1 = division 7)");
            }
            LampArrayLayout layout = Bridge.LoadConfig().ToLayout();
            log.Info($"Configuration valid: {string.Join(", ", layout.Lamps.Select(l => $"{l.Name} (division {l.Division})"))}");
            log.Info("RESULT: verified. The bridge may run on this BIOS and IT8295 firmware.");
            return ExitOk;
        }
    }

    private static int FwVersion(Log log, string[] args)
    {
        Options o = ParseOptions(args);
        (bool ok, PawnIoBus? bus, CheckContext ctx) = RunChecks(log, o, keepBus: true);
        if (!ok || bus is null)
        {
            bus?.Dispose();
            log.Info("RESULT: refused before any SMBus transaction.");
            return ExitRefused;
        }
        using (bus)
        {
            bool allowed = ReadFirmwareAndGate(log, bus, ctx) is not null;
            log.Info(allowed ? "RESULT: firmware read; the variant gate would allow test-zone. Nothing was written."
                             : "RESULT: firmware read attempted; the variant gate refuses writes. Nothing was written.");
            return allowed ? ExitOk : ExitRefused;
        }
    }

    /// <summary>One Block Read of 0x30 under the shared mutex, then the full variant gate with the firmware required.</summary>
    private static uint? ReadFirmwareAndGate(Log log, PawnIoBus bus, CheckContext ctx)
    {
        uint? fw = null;
        if (!CheckCompetitors(log)) return null;
        try
        {
            using (bus.Acquire()) fw = bus.ReadFirmwareVersion();
            log.Check(true, "IT8295 firmware", $"0x{fw:X8} ({Fusion2Protocol.DescribeFirmware(fw.Value)}) via Block Read cmd 0x30 at 0x68");
        }
        catch (Exception ex)
        {
            log.Check(false, "IT8295 firmware", $"Block Read cmd 0x30 at 0x68 failed: {ex.Message}");
        }
        GuardResult gate = VariantGate.Evaluate(ctx.Variant, ctx.Ids, fw, firmwareRequired: true);
        log.Check(gate.Allowed, "Variant gate", gate.Allowed ? $"{ctx.Variant}, IT8295 path confirmed, firmware recognised" : string.Join(" ", gate.Reasons));
        return gate.Allowed ? fw : null;
    }

    /// <summary>Every gate, in order. Fails closed: any exception during a check is a refusal.</summary>
    private static (bool Ok, PawnIoBus? Bus, CheckContext Ctx) RunChecks(Log log, Options o, bool keepBus)
    {
        bool ok = true;
        log.Info($"AorusLampBridge {typeof(Cli).Assembly.GetName().Version} on {Environment.OSVersion.VersionString}, {Environment.MachineName}");

        // 1. Elevation (PawnIO requires it).
        bool admin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        log.Check(admin, "Elevation", admin ? $"running as {WindowsIdentity.GetCurrent().Name} (elevated)" : "not elevated; run from an Administrator prompt");
        ok &= admin;

        // 2. Board and BIOS identity.
        SystemIdentity id = SystemInfo.ReadIdentity();
        log.Info($"Baseboard: manufacturer {BoardGuard.Quote(id.BoardManufacturer)}, product {BoardGuard.Quote(id.BoardProduct)}, version {BoardGuard.Quote(id.BoardVersion)}");
        log.Info($"BIOS: vendor {BoardGuard.Quote(id.BiosVendor)}, version {BoardGuard.Quote(id.BiosVersion)}, release date {BoardGuard.Quote(id.BiosReleaseDate)}");
        ProtocolVariant variant = BiosVersion.Classify(id.BiosVersion);
        BiosVersion.TryParse(id.BiosVersion, out BiosVersion? bv);
        log.Info($"Protocol variant: {variant}{(bv?.IsBeta == true ? " (beta BIOS)" : "")} - {ProtocolSupport.Explain(variant)}");
        GuardResult guard = BoardGuard.Evaluate(id);
        log.Check(guard.Allowed, "Board/BIOS gate", guard.Allowed ? $"exactly \"{BoardGuard.RequiredProduct}\", supported BIOS" : string.Join(" ", guard.Reasons));
        ok &= guard.Allowed;

        // 2b. Controller evidence RGB Fusion already recorded (read-only).
        LedIds? ids = null;
        try { ids = Inventory.ReadLoggedIds(log); } catch (Exception ex) { log.Info($"Could not read RGB Fusion's logged LED IDs: {ex.Message}"); }
        if (ids is not null) log.Info($"RGB Fusion LED IDs: {ids} -> {RgbFusionPath.PredictForB450(ids).Path}");
        var ctx = new CheckContext(variant, ids, id);
        GuardResult pre = VariantGate.Evaluate(variant, ids, firmware: null, firmwareRequired: false);
        log.Check(pre.Allowed, "Variant evidence", pre.Allowed ? "BIOS and logged LED IDs consistent with the IT8295 path (firmware checked before any write)" : string.Join(" ", pre.Reasons));
        ok &= pre.Allowed;

        // 3. Competing RGB software.
        ok &= CheckCompetitors(log);

        // Never load the hardware driver on any board other than the exact required one. An unsupported BIOS
        // variant still allows loading PawnIO for diagnostics (PCI config reads only) but blocks all writes.
        if (!BoardGuard.IsRequiredBoard(id) || !admin)
        {
            log.Check(false, "PawnIO", "skipped because the elevation or board identity gate failed");
            return (false, null, ctx);
        }

        // 4. PawnIO: verify module hash, open, load, identify the SMBus controller (PCI config reads only).
        PawnIoBus? bus = null;
        try
        {
            bus = new PawnIoBus(o.ModulePath, o.PawnIoPath);
            log.Check(true, "PawnIO", $"PawnIOLib {bus.LibraryVersion} at {bus.LibraryPath}; signed SmbusPIIX4 module loaded (SHA-256 {PawnIoBus.ModuleSha256[..16]}...)");
            log.Check(true, "SMBus controller", bus.Identity.ToString());
        }
        catch (Exception ex)
        {
            log.Check(false, "PawnIO", ex.Message);
            bus?.Dispose();
            return (false, null, ctx);
        }

        // 5. Shared SMBus mutex: acquire and release once, without any bus transaction.
        try
        {
            using Mutex m = SmbusMutex.OpenOrCreate();
            bool got = SmbusMutex.TryWait(m, TimeSpan.FromSeconds(2), out bool abandoned);
            if (got) m.ReleaseMutex();
            log.Check(got, "SMBus mutex", got ? $"{SmbusMutex.Name} acquired and released{(abandoned ? " (was abandoned by a previous owner)" : "")}"
                                              : $"{SmbusMutex.Name} is held by another application");
            ok &= got;
        }
        catch (Exception ex)
        {
            log.Check(false, "SMBus mutex", ex.Message);
            ok = false;
        }

        if (!ok || !keepBus) { bus.Dispose(); bus = null; }
        return (ok, bus, ctx);
    }

    private static bool CheckCompetitors(Log log)
    {
        try
        {
            IReadOnlyList<Competitor> found = CompetitorDetector.Find(SystemInfo.ReadProcesses(), SystemInfo.ReadRunningServices(), Environment.ProcessId);
            log.Check(found.Count == 0, "Competing RGB software",
                found.Count == 0 ? "none of RGB Fusion, GIGABYTE Control Center, OpenRGB, SignalRGB running"
                                 : string.Join("; ", found.Select(c => $"{c.Product}: {c.Evidence}")) + ". Close them (and stop their services) first.");
            return found.Count == 0;
        }
        catch (Exception ex)
        {
            log.Check(false, "Competing RGB software", $"could not enumerate processes/services ({ex.Message}); refusing");
            return false;
        }
    }
}

/// <summary>Console + file log. The file is the record to send back after a run.</summary>
internal sealed class Log : IDisposable
{
    private readonly StreamWriter? file;
    public string? FilePath { get; }

    private Log(StreamWriter? file, string? path) { this.file = file; FilePath = path; }

    public static Log ConsoleOnly() => new(null, null);

    public static Log Open(string command)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AorusLampBridge", "logs");
            Directory.CreateDirectory(dir);
            // Keep the 60 most recent logs (the service writes one per start).
            foreach (var old in new DirectoryInfo(dir).GetFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc).Skip(59))
                try { old.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            string path = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{string.Concat(command.Where(char.IsLetterOrDigit))}.log");
            var log = new Log(new StreamWriter(path, append: false) { AutoFlush = true }, path);
            log.Info($"Log file: {path}");
            return log;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"warning: cannot create log file ({ex.Message}); logging to console only");
            return new Log(null, null);
        }
    }

    public void Info(string m) => Write("INFO ", m, ConsoleColor.Gray);
    public void Error(string m) => Write("ERROR", m, ConsoleColor.Red);
    public void Detail(string m) => file?.WriteLine($"{DateTime.Now:O} DETAIL {m}");
    public void Check(bool pass, string name, string detail) =>
        Write(pass ? "PASS " : "FAIL ", $"{name}: {detail}", pass ? ConsoleColor.Green : ConsoleColor.Red);

    private void Write(string level, string message, ConsoleColor color)
    {
        ConsoleColor old = Console.ForegroundColor;
        Console.ForegroundColor = color;
        Console.WriteLine($"[{level}] {message}");
        Console.ForegroundColor = old;
        file?.WriteLine($"{DateTime.Now:O} {level} {message}");
    }

    public void Dispose() => file?.Dispose();
}
