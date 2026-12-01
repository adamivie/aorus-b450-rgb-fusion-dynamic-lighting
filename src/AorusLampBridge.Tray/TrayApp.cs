using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;
using AorusLampBridge.Core;

namespace AorusLampBridge.Tray;

/// <summary>
/// Tray icon for the bridge. Runs in the user's session and talks to the SYSTEM bridge only through the control pipe
/// (status, pause/resume, release behaviour). It has no hardware access of its own.
/// </summary>
internal sealed class TrayApp : ApplicationContext
{
    private const string ProjectUrl = "https://github.com/adamivie/aorus-b450-rgb-fusion-dynamic-lighting";
    private readonly NotifyIcon icon = new() { Visible = true, Text = "AorusLampBridge" };
    private readonly ToolStripMenuItem stateItem = new("Connecting…") { Enabled = false };
    private readonly ToolStripMenuItem lampsItem = new("") { Enabled = false, Visible = false };
    private readonly ToolStripMenuItem pauseItem = new("Pause lighting");
    private readonly ToolStripMenuItem releaseHold = new("Keep the last colour");
    private readonly ToolStripMenuItem releaseOff = new("Turn the lamps off");
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 2000 };
    private BridgeStatus? last;
    private BridgeState? lastNotified;
    private IntPtr iconHandle;
    private bool polling;

    public TrayApp()
    {
        var release = new ToolStripMenuItem("When Dynamic Lighting is off");
        release.DropDownItems.AddRange([releaseHold, releaseOff]);
        releaseHold.Click += async (_, _) => await Send("set-release", "hold");
        releaseOff.Click += async (_, _) => await Send("set-release", "off");
        pauseItem.Click += async (_, _) => await Send(last?.State == BridgeState.PausedByUser ? "resume" : "pause");

        var menu = new ContextMenuStrip();
        menu.Items.AddRange([
            stateItem, lampsItem, new ToolStripSeparator(),
            pauseItem, release, new ToolStripSeparator(),
            new ToolStripMenuItem("Open Dynamic Lighting settings", null, (_, _) => Open("ms-settings:personalization-lighting")),
            new ToolStripMenuItem("Open log folder", null, (_, _) => Open(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AorusLampBridge", "logs"))),
            new ToolStripMenuItem("Copy status for a bug report", null, (_, _) => CopyStatus()),
            new ToolStripMenuItem("Project page and help", null, (_, _) => Open(ProjectUrl)),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Exit tray icon", null, (_, _) => ExitThread()),
        ]);
        icon.ContextMenuStrip = menu;
        icon.DoubleClick += (_, _) => Open("ms-settings:personalization-lighting");
        timer.Tick += async (_, _) => await Poll();
        timer.Start();
        SetIcon(null);
        _ = Poll();
    }

    private async Task Poll()
    {
        if (polling) return;
        polling = true;
        try { Show((await ControlProtocol.SendAsync(new ControlRequest { Command = "status" }, TimeSpan.FromSeconds(2))).Status); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or UnauthorizedAccessException) { Show(null); }
        finally { polling = false; }
    }

    private async Task Send(string command, string? value = null)
    {
        try
        {
            ControlResponse r = await ControlProtocol.SendAsync(new ControlRequest { Command = command, Value = value }, TimeSpan.FromSeconds(5));
            if (!r.Ok) icon.ShowBalloonTip(5000, "AorusLampBridge", r.Error ?? "Refused.", ToolTipIcon.Warning);
            Show(r.Status ?? last);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            icon.ShowBalloonTip(5000, "AorusLampBridge", "The bridge is not running.", ToolTipIcon.Warning);
            Show(null);
        }
    }

    private void Show(BridgeStatus? s)
    {
        last = s;
        bool running = s is not null;
        stateItem.Text = running ? ControlProtocol.Describe(s!) : "Bridge not running";
        lampsItem.Visible = running && s!.Lamps.Count > 0;
        if (lampsItem.Visible) lampsItem.Text = string.Join(", ", s!.Lamps.Select(l => $"{l.Name}: #{l.Color}"));
        pauseItem.Enabled = running && s!.State is BridgeState.WindowsInControl or BridgeState.Released or BridgeState.PausedByUser;
        pauseItem.Text = s?.State == BridgeState.PausedByUser ? "Resume lighting" : "Pause lighting";
        releaseHold.Enabled = releaseOff.Enabled = running;
        releaseHold.Checked = running && s!.ReleaseBehavior.Equals("hold", StringComparison.OrdinalIgnoreCase);
        releaseOff.Checked = running && s!.ReleaseBehavior.Equals("off", StringComparison.OrdinalIgnoreCase);

        string tip = running ? $"AorusLampBridge: {ControlProtocol.Describe(s!)}" : "AorusLampBridge: not running";
        icon.Text = tip.Length > 127 ? tip[..127] : tip;
        SetIcon(s);

        if (s is not null && s.State != lastNotified)
        {
            if (s.State is BridgeState.PausedForCompetitor or BridgeState.WaitingForCompetitor && lastNotified is not null)
                icon.ShowBalloonTip(8000, "Lighting paused", "RGB Fusion (or similar RGB software) is running. Close it to give control back to Dynamic Lighting.", ToolTipIcon.Info);
            lastNotified = s.State;
        }
    }

    /// <summary>A dot in the first lamp's colour, ringed green (running), amber (paused/waiting) or grey (not running).</summary>
    private void SetIcon(BridgeStatus? s)
    {
        Color fill = Color.FromArgb(70, 70, 70);
        if (s?.Lamps.FirstOrDefault() is LampStatus lamp && uint.TryParse(lamp.Color, System.Globalization.NumberStyles.HexNumber, null, out uint rgb))
            fill = Color.FromArgb((int)(rgb >> 16) & 0xFF, (int)(rgb >> 8) & 0xFF, (int)rgb & 0xFF);
        Color ring = s is null ? Color.Gray
            : s.State is BridgeState.WindowsInControl or BridgeState.Released ? Color.FromArgb(40, 200, 90)
            : Color.FromArgb(240, 170, 30);
        using var bmp = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var ringBrush = new SolidBrush(ring);
            using var fillBrush = new SolidBrush(fill);
            g.FillEllipse(ringBrush, 1, 1, 30, 30);
            g.FillEllipse(fillBrush, 6, 6, 20, 20);
        }
        IntPtr handle = bmp.GetHicon();
        Icon? old = icon.Icon;
        icon.Icon = Icon.FromHandle(handle);
        old?.Dispose();
        if (iconHandle != IntPtr.Zero) DestroyIcon(iconHandle);
        iconHandle = handle;
    }

    private void CopyStatus()
    {
        string text = last is null ? "AorusLampBridge: bridge not running" : JsonSerializer.Serialize(last, new JsonSerializerOptions(ControlProtocol.Json) { WriteIndented = true });
        Clipboard.SetText(text);
        icon.ShowBalloonTip(3000, "AorusLampBridge", "Status copied to the clipboard.", ToolTipIcon.Info);
    }

    private static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "AorusLampBridge", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    protected override void ExitThreadCore()
    {
        timer.Stop();
        icon.Visible = false;
        icon.Dispose();
        if (iconHandle != IntPtr.Zero) DestroyIcon(iconHandle);
        base.ExitThreadCore();
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var single = new Mutex(true, @"Local\AorusLampBridge.Tray", out bool first);
        if (!first) return;   // one tray icon per signed-in user
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp());
    }
}
