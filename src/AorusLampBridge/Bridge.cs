using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using AorusLampBridge.Core;

namespace AorusLampBridge;

/// <summary>
/// The Dynamic Lighting bridge: a virtual HID LampArray (WinUHid) whose frames are written to the IT8295.
/// Every safety gate from the step-1 tool runs before PawnIO is loaded, and the firmware is re-read at start.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Bridge
{
    public const string StopEventName = @"Global\AorusLampBridge.Stop";
    private const ushort VendorId = 0x0000, ProductId = 0x8295, DeviceVersion = 0x0100;
    private static readonly Guid ContainerId = new("6f1d6a52-5b0e-4f53-9a4c-2b1e8d7c8295");
    private const string InstanceId = "AorusLampBridge";
    private const int MaxConsecutiveBusErrors = 5;

    public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AorusLampBridge");
    public static string ConfigPath => Path.Combine(DataDir, "config.json");
    public static string EvidencePath => Path.Combine(DataDir, "evidence.json");

    // ---------------------------------------------------------------- run

    public static int Run(Log log)
    {
        using var stop = CreateStopEvent();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
        log.Info($"Bridge starting as {WindowsIdentity.GetCurrent().Name}");
        var runtime = new BridgeRuntime(log, "hold");
        using var pipeCts = new CancellationTokenSource();
        Task pipeServer = Task.Run(() => runtime.ServeControlPipeAsync(pipeCts.Token));
        try { return RunGated(log, stop, runtime); }
        finally
        {
            runtime.Set(BridgeState.Stopping, "Stopping");
            pipeCts.Cancel();
            try { pipeServer.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        }
    }

    private static int RunGated(Log log, EventWaitHandle stop, BridgeRuntime runtime)
    {

        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator) &&
            !WindowsIdentity.GetCurrent().IsSystem)
        { log.Check(false, "Elevation", "must run as SYSTEM or elevated"); return 2; }

        // Identity and variant evidence (no hardware access).
        SystemIdentity id = SystemInfo.ReadIdentity();
        log.Info($"Board {BoardGuard.Quote(id.BoardProduct)}, BIOS {BoardGuard.Quote(id.BiosVersion)}");
        GuardResult board = BoardGuard.Evaluate(id);
        if (!board.Allowed) { log.Check(false, "Board/BIOS gate", string.Join(" ", board.Reasons)); return 2; }
        ProtocolVariant variant = BiosVersion.Classify(id.BiosVersion);

        VariantEvidence? evidence = LoadEvidence(log, id.BiosVersion!);
        LedIds? logged = null;
        try { logged = Inventory.ReadLoggedIds(log); } catch (Exception ex) { log.Info($"Event log unavailable: {ex.Message}"); }
        if (logged is not null && evidence is not null && logged != evidence.Ids)
        {
            log.Check(false, "Variant evidence", $"RGB Fusion's logged LED IDs ({logged}) differ from the verified evidence ({evidence.Ids}); run verify again.");
            return 2;
        }
        LedIds? ids = logged ?? evidence?.Ids;
        GuardResult pre = VariantGate.Evaluate(variant, ids, null, firmwareRequired: false);
        if (!pre.Allowed) { log.Check(false, "Variant evidence", string.Join(" ", pre.Reasons)); return 2; }

        BridgeConfig config;
        LampArrayLayout layout;
        try { config = LoadConfig(); layout = config.ToLayout(); }
        catch (Exception ex) { log.Check(false, "Configuration", ex.Message); return 2; }
        log.Info($"Lamps: {string.Join(", ", layout.Lamps.Select(l => $"{l.Name} (division {l.Division})"))}; max {config.MaxUpdatesPerSecond} updates/s; release: {config.ReleaseBehavior}");
        runtime.InitRelease(config.ReleaseBehavior);
        runtime.SetLamps(layout, null);

        // Wait (not fail) while competing RGB software runs; it is commonly started at logon.
        runtime.Set(BridgeState.WaitingForCompetitor, "Checking for competing RGB software");
        if (!WaitForNoCompetitors(log, stop)) return 0;

        PawnIoBus bus;
        try { bus = new PawnIoBus(Path.Combine(AppContext.BaseDirectory, "modules", "SmbusPIIX4.bin")); }
        catch (Exception ex) { log.Check(false, "PawnIO", ex.Message); return 2; }
        using (bus)
        {
            log.Check(true, "SMBus controller", bus.Identity.ToString());
            uint fw;
            try { using (bus.Acquire()) fw = bus.ReadFirmwareVersion(); }
            catch (Exception ex) { log.Check(false, "IT8295 firmware", ex.Message); return 2; }
            GuardResult gate = VariantGate.Evaluate(variant, ids, fw, firmwareRequired: true);
            if (evidence is not null && evidence.Firmware != fw)
                gate = new GuardResult(false, [$"Firmware 0x{fw:X8} differs from verified 0x{evidence.Firmware:X8}; run verify again."]);
            log.Check(gate.Allowed, "Variant gate", gate.Allowed ? $"{variant}, firmware 0x{fw:X8}" : string.Join(" ", gate.Reasons));
            if (!gate.Allowed) return 2;
            runtime.SetIdentity(id.BiosVersion, fw);

            return Serve(log, stop, bus, layout, config, runtime);
        }
    }

    private static int Serve(Log log, EventWaitHandle stop, PawnIoBus bus, LampArrayLayout layout, BridgeConfig config, BridgeRuntime runtime)
    {
        var lampArray = new LampArrayDevice(layout);
        var composer = new FrameComposer(layout);
        AutoResetEvent wake = runtime.Wake;
        LampColor[]? latestFrame = null, lastApplied = null;
        int autonomousChanged = 0;
        lampArray.FrameCommitted += f => { Volatile.Write(ref latestFrame, f); wake.Set(); };
        lampArray.AutonomousModeChanged += _ => { Interlocked.Exchange(ref autonomousChanged, 1); wake.Set(); };

        WinUHidTransport? transport = null;
        for (int attempt = 1; transport is null; attempt++)
        {
            try
            {
                transport = new WinUHidTransport(LampArrayDevice.ReportDescriptor, VendorId, ProductId, DeviceVersion, ContainerId,
                    InstanceId, lampArray.GetFeature, lampArray.SetFeature, ex => log.Error($"HID callback: {ex.Message}"));
                log.Check(true, "Virtual LampArray", $"WinUHid driver interface v{transport.DriverInterfaceVersion}; {layout.Lamps.Count} lamp(s) presented");
            }
            catch (Exception ex) when (attempt < 12)
            {
                // The WinUHid device can still be starting early in boot.
                log.Info($"Virtual LampArray not ready ({ex.Message}); retry {attempt}/12 in 5 s");
                if (stop.WaitOne(TimeSpan.FromSeconds(5))) return 0;
            }
            catch (Exception ex)
            {
                log.Check(false, "Virtual LampArray", ex.Message);
                return 2;
            }
        }

        using (transport)
        {
            var minInterval = TimeSpan.FromSeconds(1.0 / config.MaxUpdatesPerSecond);
            DateTime lastWrite = DateTime.MinValue, lastWatchdog = DateTime.UtcNow;
            bool paused = false, userPaused = false;
            int errors = 0;
            var handles = new WaitHandle[] { stop, wake };
            log.Info("Bridge running. Windows owns the lamps once Dynamic Lighting takes control.");
            runtime.Set(BridgeState.Released, "Waiting for Windows Dynamic Lighting to take control");

            while (true)
            {
                int signalled = WaitHandle.WaitAny(handles, TimeSpan.FromSeconds(1));
                if (signalled == 0) break;

                if (DateTime.UtcNow - lastWatchdog > TimeSpan.FromSeconds(5))
                {
                    lastWatchdog = DateTime.UtcNow;
                    bool competitor = CompetitorPresent(log, out string evidence);
                    if (competitor != paused)
                    {
                        paused = competitor;
                        composer.Invalidate();   // the other tool may have changed the controller
                        log.Info(paused ? $"Paused: competing RGB software detected ({evidence})" : "Resumed: no competing RGB software");
                        if (paused) runtime.Set(BridgeState.PausedForCompetitor, evidence);
                        else
                        {
                            runtime.Set(lampArray.Autonomous ? BridgeState.Released : BridgeState.WindowsInControl, "Competing RGB software has exited");
                            if (!lampArray.Autonomous && lastApplied is not null) Volatile.Write(ref latestFrame, lastApplied);
                            wake.Set();
                        }
                    }
                }
                if (paused) continue;

                bool nowUserPaused = runtime.UserPaused;
                if (nowUserPaused != userPaused)
                {
                    userPaused = nowUserPaused;
                    if (!userPaused)
                    {
                        composer.Invalidate();
                        if (!lampArray.Autonomous && lastApplied is not null) Volatile.Write(ref latestFrame, lastApplied);
                    }
                }
                if (userPaused) continue;

                if (Interlocked.Exchange(ref autonomousChanged, 0) == 1)
                {
                    bool auto = lampArray.Autonomous;
                    log.Info(auto ? "Windows released lighting control" : "Windows acquired lighting control");
                    runtime.Set(auto ? BridgeState.Released : BridgeState.WindowsInControl,
                        auto ? "Windows released control (Dynamic Lighting off, or another app in control)" : "Windows Dynamic Lighting is in control");
                    if (auto) runtime.TakeReleaseChanged();
                    if (auto && BridgeConfig.ParseRelease(runtime.Release) is Rgb release)
                    {
                        composer.SetAll(release);
                        if (!TryFlush(log, bus, composer, runtime, ref errors)) return 3;
                        runtime.SetAllLamps(layout, release);
                    }
                }
                else if (runtime.TakeReleaseChanged() && lampArray.Autonomous && BridgeConfig.ParseRelease(runtime.Release) is Rgb changed)
                {
                    composer.SetAll(changed);
                    if (!TryFlush(log, bus, composer, runtime, ref errors)) return 3;
                    runtime.SetAllLamps(layout, changed);
                }

                LampColor[]? frame = Volatile.Read(ref latestFrame);
                if (frame is null || lampArray.Autonomous) continue;
                TimeSpan sinceLast = DateTime.UtcNow - lastWrite;
                if (sinceLast < minInterval)
                {
                    // Coalesce: come back when the interval has elapsed (the newest frame wins).
                    Thread.Sleep(minInterval - sinceLast);
                    frame = Volatile.Read(ref latestFrame)!;
                }
                Interlocked.CompareExchange(ref latestFrame, null, frame);
                composer.SetLampColors(frame);
                if (!TryFlush(log, bus, composer, runtime, ref errors)) return 3;
                lastApplied = frame;
                runtime.SetLamps(layout, frame);
                lastWrite = DateTime.UtcNow;
            }

            log.Info("Stop requested");
            if (!paused && BridgeConfig.ParseRelease(runtime.Release) is Rgb onStop)
            {
                composer.SetAll(onStop);
                TryFlush(log, bus, composer, runtime, ref errors);
            }
        }
        log.Info("Bridge stopped");
        return 0;
    }

    private static bool TryFlush(Log log, PawnIoBus bus, FrameComposer composer, BridgeRuntime runtime, ref int errors)
    {
        try
        {
            if (composer.Flush(bus) > 0) runtime.CountWrite();
            if (errors > 0) log.Info($"SMBus writes recovered after {errors} error(s)");
            errors = 0;
            runtime.SetErrors(0);
            return true;
        }
        catch (Exception ex)
        {
            errors++;
            runtime.SetErrors(errors);
            composer.Invalidate();
            log.Error($"SMBus write failed ({errors}/{MaxConsecutiveBusErrors}): {ex.Message}");
            if (errors < MaxConsecutiveBusErrors) return true;
            log.Error("Too many consecutive SMBus errors; stopping (fail closed).");
            return false;
        }
    }

    private static bool WaitForNoCompetitors(Log log, EventWaitHandle stop)
    {
        bool logged = false;
        while (CompetitorPresent(log, out string evidence))
        {
            if (!logged) { log.Info($"Waiting: competing RGB software is running ({evidence})"); logged = true; }
            if (stop.WaitOne(TimeSpan.FromSeconds(15))) return false;
        }
        if (logged) log.Info("Competing RGB software has exited");
        return true;
    }

    /// <summary>Fail closed: if enumeration fails, behave as if a competitor were present.</summary>
    private static bool CompetitorPresent(Log log, out string evidence)
    {
        try
        {
            var found = CompetitorDetector.Find(SystemInfo.ReadProcesses(), SystemInfo.ReadRunningServices(), Environment.ProcessId);
            evidence = string.Join("; ", found.Select(c => $"{c.Product}: {c.Evidence}"));
            return found.Count > 0;
        }
        catch (Exception ex)
        {
            evidence = $"process/service enumeration failed: {ex.Message}";
            return true;
        }
    }

    // ---------------------------------------------------------------- stop

    public static int SignalStop(Log log)
    {
        try
        {
            using var e = EventWaitHandle.OpenExisting(StopEventName);
            e.Set();
            log.Info("Stop signalled.");
            return 0;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            log.Info("The bridge is not running.");
            return 0;
        }
    }

    private static EventWaitHandle CreateStopEvent()
    {
        var security = new EventWaitHandleSecurity();
        security.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            EventWaitHandleRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            EventWaitHandleRights.Synchronize | EventWaitHandleRights.Modify, AccessControlType.Allow));
        var handle = EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, StopEventName, out bool created, security);
        if (!created)
        {
            handle.Dispose();
            throw new InvalidOperationException("Another bridge instance is already running.");
        }
        return handle;
    }

    // ---------------------------------------------------------------- files

    public static BridgeConfig LoadConfig() =>
        File.Exists(ConfigPath) ? BridgeConfig.Parse(File.ReadAllText(ConfigPath)) : new BridgeConfig();

    private static VariantEvidence? LoadEvidence(Log log, string biosVersion)
    {
        if (!File.Exists(EvidencePath)) { log.Info("No recorded evidence (run verify)"); return null; }
        try
        {
            VariantEvidence e = VariantEvidence.Parse(File.ReadAllText(EvidencePath));
            if (e.BiosVersion != biosVersion)
            {
                log.Info($"Recorded evidence is for BIOS {e.BiosVersion}, not {biosVersion}; ignoring it (run verify again)");
                return null;
            }
            log.Info($"Recorded evidence: {e.Ids}, firmware 0x{e.Firmware:X8}, verified {e.VerifiedAt:O}");
            return e;
        }
        catch (Exception ex)
        {
            log.Info($"Recorded evidence unreadable ({ex.Message}); ignoring it");
            return null;
        }
    }

    /// <summary>%ProgramData%\AorusLampBridge: SYSTEM and Administrators full control, Users read; inheritance off.</summary>
    public static void EnsureProtectedDataDir()
    {
        var dir = new DirectoryInfo(DataDir);
        if (!dir.Exists) dir.Create();
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException($"{DataDir} is a reparse point; refusing.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        dir.SetAccessControl(security);
    }

    public static void WriteProtected(string path, string content)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }
}
