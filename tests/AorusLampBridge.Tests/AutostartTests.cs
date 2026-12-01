using AorusLampBridge.Core;
using Xunit;

namespace AorusLampBridge.Tests;

public class AutostartTests
{
    private static AutostartEntry Run(string command, string name = "x") =>
        new(AutostartKind.RunKey, @"HKLM\Software\Microsoft\Windows\CurrentVersion\Run", name, command, null);

    [Theory]
    [InlineData(@"""C:\Program Files (x86)\GIGABYTE\RGBFusion\RGBFusion.exe"" /startup")]
    [InlineData(@"C:\Program Files (x86)\GIGABYTE\RGBFusion\RunLed.exe -min")]
    [InlineData(@"""C:\Program Files (x86)\GIGABYTE\RGBFusion\GvLedServices.exe""")]
    [InlineData(@"""C:\Program Files\GIGABYTE\Control Center\GigabyteControlCenter.exe"" -s")]
    [InlineData(@"C:\Tools\OpenRGB\OpenRGB.exe --startminimized")]
    [InlineData(@"""C:\Users\a\AppData\Local\VortxEngine\SignalRgbLauncher.exe"" --silent")]
    [InlineData(@"rundll32.exe ""C:\Program Files (x86)\GIGABYTE\RGBFusion\x.dll"",Run")]
    public void DetectsCompetitorAutostart(string command) => Assert.True(Autostart.IsCompetitor(Run(command)));

    [Theory]
    [InlineData(@"""C:\Program Files\AorusLampBridge\AorusLampBridge.exe"" run")]
    [InlineData(@"C:\Windows\System32\SecurityHealthSystray.exe")]
    [InlineData(@"""C:\Program Files (x86)\GIGABYTE\AppCenter\ApCenter.exe""")]
    [InlineData(@"C:\msys64\ucrt64\bin\gcc.exe -v")]
    [InlineData("")]
    public void IgnoresOtherAutostart(string command) => Assert.False(Autostart.IsCompetitor(Run(command)));

    [Theory]
    [InlineData(@"""C:\a b\c.exe"" -x", @"C:\a b\c.exe")]
    [InlineData(@"C:\a b\c.exe -x", @"C:\a b\c.exe")]
    [InlineData(@"C:\tools\run.cmd arg", @"C:\tools\run.cmd")]
    [InlineData(null, null)]
    public void ExtractsImage(string? command, string? image) => Assert.Equal(image, Autostart.ImageOf(command));

    [Fact]
    public void StartupApprovedEncoding()
    {
        byte[] v = Autostart.DisabledApprovedValue(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(12, v.Length);
        Assert.Equal(0x03, v[0]);
        Assert.False(Autostart.IsApprovedEnabled(v));
        Assert.True(Autostart.IsApprovedEnabled(null));
        Assert.True(Autostart.IsApprovedEnabled(new byte[] { 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }));
        Assert.True(Autostart.IsApprovedEnabled(new byte[] { 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }));
        Assert.Equal(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), DateTime.FromFileTimeUtc(BitConverter.ToInt64(v, 4)));
    }

    [Fact]
    public void ParsesSchtasksXmlOne()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-16"?>
            <Tasks>
              <!-- \Microsoft\Windows\Defrag\ScheduledDefrag -->
              <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
                <Settings><Enabled>true</Enabled></Settings>
                <Actions Context="Author"><Exec><Command>%windir%\system32\defrag.exe</Command><Arguments>-c</Arguments></Exec></Actions>
              </Task>
              <!-- \GIGABYTE\RGBFusion Startup -->
              <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
                <Settings><Enabled>false</Enabled></Settings>
                <Actions Context="Author"><Exec><Command>"C:\Program Files (x86)\GIGABYTE\RGBFusion\RGBFusion.exe"</Command></Exec></Actions>
              </Task>
              <!-- \NoExec -->
              <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
                <Actions Context="Author"><ComHandler><ClassId>{x}</ClassId></ComHandler></Actions>
              </Task>
            </Tasks>
            """;
        var tasks = Autostart.ParseScheduledTasks(xml);
        Assert.Equal(2, tasks.Count);
        Assert.Equal(@"\GIGABYTE\RGBFusion Startup", tasks[1].Path);
        Assert.False(tasks[1].Enabled);
        Assert.True(tasks[0].Enabled);
        Assert.Equal("-c", tasks[0].Arguments);
        Assert.True(Autostart.IsCompetitor(new AutostartEntry(AutostartKind.ScheduledTask, tasks[1].Path, tasks[1].Path, tasks[1].Command, null)));
    }

    [Fact]
    public void ReceiptRoundTripsAndFindsEntries()
    {
        var e = new AutostartEntry(AutostartKind.ScheduledTask, @"\RGB", @"\RGB", "x.exe", null);
        var r = new AutostartReceipt();
        r.Changes.Add(new AutostartChange { Kind = e.Kind, Location = e.Location, Name = e.Name, Command = e.Command });
        var back = AutostartReceipt.Parse(r.Serialize());
        Assert.True(back.Contains(e));
        Assert.Contains("\"ScheduledTask\"", r.Serialize());
    }
}
