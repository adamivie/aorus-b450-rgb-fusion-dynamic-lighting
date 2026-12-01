using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace AorusLampBridge;

/// <summary>
/// The cross-vendor SMBus lock used by HWiNFO, OpenRGB, SIV, AIDA64, FanControl/LibreHardwareMonitor and others.
/// If we are first to create it (as SYSTEM or an administrator), grant ordinary users SYNCHRONIZE|MODIFY so
/// unelevated monitoring tools can still share it instead of being locked out.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class SmbusMutex
{
    public const string Name = @"Global\Access_SMBUS.HTP.Method";

    public static Mutex OpenOrCreate()
    {
        var security = new MutexSecurity();
        security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            MutexRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            MutexRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            MutexRights.Synchronize | MutexRights.Modify, AccessControlType.Allow));
        try
        {
            return MutexAcl.Create(false, Name, out _, security);
        }
        catch (UnauthorizedAccessException)
        {
            // Created by another tool with a stricter DACL: open with just the rights needed to wait/release.
            return MutexAcl.OpenExisting(Name, MutexRights.Synchronize | MutexRights.Modify);
        }
    }

    /// <returns>true if acquired. An abandoned mutex is treated as acquired (the previous owner died).</returns>
    public static bool TryWait(Mutex m, TimeSpan timeout, out bool wasAbandoned)
    {
        wasAbandoned = false;
        try { return m.WaitOne(timeout); }
        catch (AbandonedMutexException) { wasAbandoned = true; return true; }
    }
}
