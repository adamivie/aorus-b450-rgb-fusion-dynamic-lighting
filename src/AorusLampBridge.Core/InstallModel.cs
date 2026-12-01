using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AorusLampBridge.Core;

/// <summary>
/// Record of what the driver installation changed (%ProgramData%\AorusLampBridge\driver-install.json).
/// Same format as scripts\Install-Driver.ps1 writes, so the installer and the scripts can remove each other's work.
/// </summary>
public sealed class DriverReceipt
{
    public string Thumbprint { get; set; } = "";
    public List<string> TrustAdded { get; set; } = [];
    public string? PublishedInf { get; set; }
    public bool PackageAdded { get; set; }
    public string? InstanceId { get; set; }
    public bool RebootRequired { get; set; }
    /// <summary>SHA-256 of the installed catalog; absent in receipts written by the scripts.</summary>
    public string? CatalogSha256 { get; set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNameCaseInsensitive = true,
    };

    public string Serialize() => JsonSerializer.Serialize(this, Json);
    public static DriverReceipt Parse(string json) =>
        JsonSerializer.Deserialize<DriverReceipt>(json, Json) ?? throw new InvalidDataException("Empty driver receipt.");

    /// <summary>Parses AorusDeviceSetup's key=value output into this receipt.</summary>
    public void ApplySetupOutput(IEnumerable<string> lines)
    {
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq], value = line[(eq + 1)..];
            switch (key)
            {
                case "PublishedInf": PublishedInf = value; break;
                case "PackageAdded": PackageAdded = value == "1"; break;
                case "CreatedInstanceId":
                case "InstalledInstanceId": InstanceId = value; break;
                case "RebootRequired": RebootRequired |= value == "1"; break;
            }
        }
    }
}

/// <summary>The signing manifest Sign-Driver.ps1 writes next to the native build.</summary>
public sealed class SigningManifest
{
    public string Thumbprint { get; set; } = "";
    public string Subject { get; set; } = "";
    public string NotAfter { get; set; } = "";
    public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static SigningManifest Parse(string json)
    {
        var m = JsonSerializer.Deserialize<SigningManifest>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Empty signing manifest.");
        // The deserializer replaces the dictionary, dropping its comparer: restore case-insensitive path keys.
        m.Files = new Dictionary<string, string>(m.Files, StringComparer.OrdinalIgnoreCase);
        return m;
    }

    public static readonly string[] RequiredFiles =
    [
        @"driver\WinUHidDriver.dll", @"driver\WinUHidDriver.inf", @"driver\WinUHidDriver.cat",
        "AorusLampBridge-DriverPublisher.cer", "AorusDeviceSetup.exe", "WinUHid.dll",
    ];

    public void Validate()
    {
        if (Thumbprint.Length != 40 || !Thumbprint.All(Uri.IsHexDigit)) throw new InvalidDataException("Manifest thumbprint is not a SHA-1 thumbprint.");
        foreach (string f in RequiredFiles)
            if (!Files.TryGetValue(f, out string? h) || h.Length != 64 || !h.All(Uri.IsHexDigit))
                throw new InvalidDataException($"Manifest has no valid SHA-256 for {f}.");
    }
}

/// <summary>Task Scheduler definition for the bridge: SYSTEM, at boot + 20 s, restart on failure, no time limit.</summary>
public static class StartupTask
{
    public const string Name = "AorusLampBridge";

    public static string BuildXml(string exePath, string workingDirectory)
    {
        string exe = SecurityElement.Escape(exePath);
        string dir = SecurityElement.Escape(workingDirectory);
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Windows Dynamic Lighting bridge for the B450 AORUS M RGB Fusion 2 controller (AorusLampBridge).</Description>
                <URI>\{Name}</URI>
              </RegistrationInfo>
              <Triggers>
                <BootTrigger>
                  <Enabled>true</Enabled>
                  <Delay>PT20S</Delay>
                </BootTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>S-1-5-18</UserId>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
                <RestartOnFailure>
                  <Interval>PT1M</Interval>
                  <Count>3</Count>
                </RestartOnFailure>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>"{exe}"</Command>
                  <Arguments>run</Arguments>
                  <WorkingDirectory>{dir}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }
}

/// <summary>Exit codes shared by the installer commands and the Inno Setup script.</summary>
public static class InstallerExit
{
    public const int Ok = 0;
    public const int WrongBoard = 10;
    public const int PawnIoMissing = 11;
    public const int UnsupportedOs = 12;
    public const int NotElevated = 13;
    public const int CompetitorRunning = 20;
    public const int VerifyRefused = 30;
    public const int DriverFailed = 40;
    public const int TaskFailed = 50;
    public const int RebootRequired = 3010;
}
