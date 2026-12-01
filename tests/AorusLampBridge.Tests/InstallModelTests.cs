using System.Xml.Linq;
using AorusLampBridge.Core;
using Xunit;

namespace AorusLampBridge.Tests;

public class InstallModelTests
{
    [Fact]
    public void ReadsReceiptWrittenByPowerShellScript()
    {
        // ConvertTo-Json output of scripts\Install-Driver.ps1 (PascalCase-insensitive, no catalogSha256).
        const string ps = """
            {
                "thumbprint":  "0123456789ABCDEF0123456789ABCDEF01234567",
                "trustAdded":  [ "Root", "TrustedPublisher" ],
                "publishedInf":  "oem42.inf",
                "packageAdded":  true,
                "instanceId":  "ROOT\\SYSTEM\\0001",
                "rebootRequired":  false
            }
            """;
        var r = DriverReceipt.Parse(ps);
        Assert.Equal("oem42.inf", r.PublishedInf);
        Assert.Equal(new[] { "Root", "TrustedPublisher" }, r.TrustAdded);
        Assert.Equal(@"ROOT\SYSTEM\0001", r.InstanceId);
        Assert.Null(r.CatalogSha256);
        Assert.Equal(r.InstanceId, DriverReceipt.Parse(r.Serialize()).InstanceId);
    }

    [Fact]
    public void ParsesDeviceSetupOutput()
    {
        var r = new DriverReceipt();
        r.ApplySetupOutput(["PublishedInf=oem7.inf", "PackageAdded=1", @"CreatedInstanceId=ROOT\SYSTEM\0002",
            @"InstalledInstanceId=ROOT\SYSTEM\0002", "RebootRequired=0", "noise", "=x"]);
        Assert.Equal("oem7.inf", r.PublishedInf);
        Assert.True(r.PackageAdded);
        Assert.Equal(@"ROOT\SYSTEM\0002", r.InstanceId);
        Assert.False(r.RebootRequired);
        r.ApplySetupOutput(["RebootRequired=1"]);
        Assert.True(r.RebootRequired);
    }

    [Fact]
    public void ValidatesSigningManifest()
    {
        var m = new SigningManifest { Thumbprint = new string('A', 40) };
        foreach (string f in SigningManifest.RequiredFiles) m.Files[f] = new string('b', 64);
        m.Validate();
        m.Files.Remove("WinUHid.dll");
        Assert.Throws<InvalidDataException>(m.Validate);
        Assert.Throws<InvalidDataException>(() => new SigningManifest { Thumbprint = "xyz" }.Validate());
    }

    [Fact]
    public void ParsesManifestWrittenBySignScript()
    {
        const string json = """
            { "thumbprint": "0123456789ABCDEF0123456789ABCDEF01234567", "subject": "CN=x", "notAfter": "2031-01-01",
              "files": { "driver\\WinUHidDriver.dll": "AA", "WinUHid.dll": "BB" } }
            """;
        var m = SigningManifest.Parse(json);
        Assert.Equal("AA", m.Files[@"DRIVER\winuhiddriver.dll"]);   // case-insensitive keys
    }

    [Fact]
    public void TaskXmlIsWellFormedAndEscaped()
    {
        string xml = StartupTask.BuildXml(@"C:\Program Files\A&B\AorusLampBridge.exe", @"C:\Program Files\A&B");
        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal("S-1-5-18", doc.Descendants(ns + "UserId").Single().Value);
        Assert.Equal("PT20S", doc.Descendants(ns + "Delay").Single().Value);
        Assert.Equal("\"C:\\Program Files\\A&B\\AorusLampBridge.exe\"", doc.Descendants(ns + "Command").Single().Value);
        Assert.Equal("run", doc.Descendants(ns + "Arguments").Single().Value);
        Assert.Equal("PT0S", doc.Descendants(ns + "ExecutionTimeLimit").Single().Value);
        Assert.Equal("3", doc.Descendants(ns + "Count").Single().Value);
    }
}
