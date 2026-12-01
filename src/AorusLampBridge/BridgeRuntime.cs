using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using AorusLampBridge.Core;

namespace AorusLampBridge;

/// <summary>
/// Live bridge state shared between the service loop and the control pipe. The pipe can only read status, pause,
/// resume and change the release behaviour; every hardware write still happens on the service loop, behind the gates.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class BridgeRuntime : IBridgeController
{
    private readonly object gate = new();
    private readonly Log log;
    private readonly DateTimeOffset startedAt = DateTimeOffset.Now;
    private BridgeState state = BridgeState.Starting;
    private string detail = "Starting";
    private string? bios, firmware;
    private string release;
    private List<LampStatus> lamps = [];
    private long writes;
    private int errors;
    private bool userPaused;
    private int releaseChanged;

    /// <summary>Signalled when the loop should re-evaluate (pause/resume, release change).</summary>
    public AutoResetEvent Wake { get; } = new(false);

    public BridgeRuntime(Log log, string release)
    {
        this.log = log;
        this.release = release;
    }

    public void InitRelease(string value) { lock (gate) release = value; }

    public bool UserPaused { get { lock (gate) return userPaused; } }
    public string Release { get { lock (gate) return release; } }
    public bool TakeReleaseChanged() => Interlocked.Exchange(ref releaseChanged, 0) == 1;

    public void Set(BridgeState s, string text)
    {
        lock (gate) { state = s; detail = text; }
    }

    public void SetIdentity(string? biosVersion, uint? fw)
    {
        lock (gate) { bios = biosVersion; firmware = fw is uint f ? $"0x{f:X8}" : null; }
    }

    public void SetLamps(LampArrayLayout layout, IReadOnlyList<LampColor>? colors)
    {
        lock (gate)
            lamps = layout.Lamps.Select((l, i) => new LampStatus(l.Name, l.Division,
                colors is null || i >= colors.Count ? "000000" : colors[i].ToRgb().ToString())).ToList();
    }

    public void SetAllLamps(LampArrayLayout layout, Rgb color)
    {
        lock (gate) lamps = layout.Lamps.Select(l => new LampStatus(l.Name, l.Division, color.ToString())).ToList();
    }

    public void CountWrite() => Interlocked.Increment(ref writes);
    public void SetErrors(int n) { lock (gate) errors = n; }

    public BridgeStatus GetStatus()
    {
        lock (gate)
            return new BridgeStatus(userPaused && state is BridgeState.WindowsInControl or BridgeState.Released ? BridgeState.PausedByUser : state,
                detail, typeof(BridgeRuntime).Assembly.GetName().Version?.ToString() ?? "?", bios, firmware, release,
                lamps.ToList(), Interlocked.Read(ref writes), errors, startedAt);
    }

    public void Pause()
    {
        lock (gate) userPaused = true;
        log.Info("Paused by the user (control pipe).");
        Wake.Set();
    }

    public void Resume()
    {
        lock (gate) userPaused = false;
        log.Info("Resumed by the user (control pipe).");
        Wake.Set();
    }

    public void SetReleaseBehavior(string value)
    {
        value = value.Trim();
        BridgeConfig.ParseRelease(value);   // validates: hold, off or RRGGBB
        string normalized = value.ToLowerInvariant() is "hold" or "off" ? value.ToLowerInvariant() : value.ToUpperInvariant();
        BridgeConfig config = Bridge.LoadConfig();
        config.ReleaseBehavior = normalized;
        config.ToLayout();                   // the whole file must stay valid
        Bridge.EnsureProtectedDataDir();
        Bridge.WriteProtected(Bridge.ConfigPath, config.Serialize());
        lock (gate) release = normalized;
        Interlocked.Exchange(ref releaseChanged, 1);
        log.Info($"Release behaviour set to \"{normalized}\" (control pipe).");
        Wake.Set();
    }

    // ------------------------------------------------------------------ control pipe server

    /// <summary>
    /// Serves the control pipe until <paramref name="ct"/> is cancelled. Local clients only: network logons are denied,
    /// SYSTEM/Administrators have full control, authenticated users may connect (read/write data, not create instances).
    /// </summary>
    public async Task ServeControlPipeAsync(CancellationToken ct)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));

        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(ControlProtocol.PipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 0, 0, security);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                log.Error($"Control pipe: {ex.Message}");
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }
            _ = Task.Run(async () =>
            {
                await using (pipe)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    try { await ControlProtocol.ServeConnectionAsync(pipe, this, timeout.Token).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
                }
            }, CancellationToken.None);
        }
    }
}
