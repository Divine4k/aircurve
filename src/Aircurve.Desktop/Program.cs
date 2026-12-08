using System.Drawing.Drawing2D;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Web.WebView2.WinForms;

namespace Aircurve.Desktop;

/// <summary>
/// The tray icon and dashboard window. Fan control itself runs in the Aircurve Windows service,
/// so closing this app never stops your fans being controlled.
/// </summary>
internal static class Program
{
    public const string ServiceUrl = "http://127.0.0.1:47600/";

    [STAThread]
    private static void Main(string[] args)
    {
        using var single = new Mutex(true, "Aircurve.Desktop", out var first);
        if (!first) return;
        ApplicationConfiguration.Initialize();
        // Never show the raw .NET crash dialog; a problem in the window must not look like a broken app.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, _) => { };
        Application.Run(new TrayContext(openWindow: !args.Contains("--tray")));
    }
}

internal sealed class TrayContext : ApplicationContext
{
    private readonly HttpClient _http = new() { BaseAddress = new Uri(Program.ServiceUrl), Timeout = TimeSpan.FromSeconds(3) };
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _profiles = new("Profile");
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };
    private DashboardForm? _window;

    public TrayContext(bool openWindow)
    {
        _http.DefaultRequestHeaders.Add("X-Aircurve", "1");
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Aircurve", null, (_, _) => ShowWindow());
        menu.Items.Add(_profiles);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit (fans stay controlled)", null, (_, _) => Quit());
        menu.Opening += async (_, _) => await LoadProfilesAsync();

        _tray = new NotifyIcon { Icon = Icons.Make(Color.FromArgb(0, 208, 200)), Text = "Aircurve", Visible = true, ContextMenuStrip = menu };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        if (openWindow) ShowWindow();
    }

    private void ShowWindow()
    {
        if (_window == null || _window.IsDisposed) _window = new DashboardForm();
        _window.Show();
        if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
        _window.Activate();
    }

    private async Task RefreshAsync()
    {
        try
        {
            using var doc = JsonDocument.Parse(await _http.GetStringAsync("api/state"));
            var root = doc.RootElement;
            var mixes = root.GetProperty("mixes").EnumerateObject()
                .Where(p => p.Value.ValueKind == JsonValueKind.Number)
                .Select(p => (p.Name, Value: p.Value.GetSingle())).ToList();
            var profile = root.GetProperty("activeProfile").GetString();
            var emergency = root.GetProperty("emergency").GetBoolean();
            var parts = mixes.Where(m => m.Name is "CPU" or "GPU" or "Liquid").Select(m => $"{m.Name} {m.Value:0}°");
            var tip = $"{string.Join("  ", parts)}\n{(emergency ? "EMERGENCY" : profile)}";
            _tray.Text = tip.Length > 63 ? tip[..63] : tip;
            var hottest = mixes.Count > 0 ? mixes.Max(m => m.Value) : 40;
            SetIcon(emergency ? Color.FromArgb(255, 42, 26) : Icons.Heat(hottest));
        }
        catch
        {
            _tray.Text = "Aircurve: service not running";
            SetIcon(Color.Gray);
        }
        await StepAsideForUpdateAsync();
    }

    /// <summary>
    /// When the service starts installing an update, setup has to replace this program's files.
    /// Close, and leave a hidden helper that opens Aircurve again once setup has finished.
    /// </summary>
    private async Task StepAsideForUpdateAsync()
    {
        try
        {
            using var doc = JsonDocument.Parse(await _http.GetStringAsync("api/update"));
            if (doc.RootElement.GetProperty("state").GetString() != "installing") return;
        }
        catch { return; }

        var exe = Environment.ProcessPath;
        if (exe != null)
        {
            var args = _window is { IsDisposed: false, Visible: true } ? "" : " -ArgumentList '--tray'";
            var script = "Start-Sleep 10; $n = 0; while ((Get-Process -Name 'AircurveSetup*' -ErrorAction SilentlyContinue) -and $n -lt 300) { Start-Sleep 1; $n++ }; " +
                         $"Start-Sleep 3; Start-Process -FilePath '{exe.Replace("'", "''")}'{args}";
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe",
                    $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command \"{script}\"")
                { UseShellExecute = false, CreateNoWindow = true });
            }
            catch { /* the Start menu shortcut still works */ }
        }
        Quit();
    }

    private Color _iconColor;
    private void SetIcon(Color c)
    {
        if (c == _iconColor) return;
        _iconColor = c;
        var old = _tray.Icon;
        _tray.Icon = Icons.Make(c);
        old?.Dispose();
    }

    private async Task LoadProfilesAsync()
    {
        _profiles.DropDownItems.Clear();
        try
        {
            using var cfg = JsonDocument.Parse(await _http.GetStringAsync("api/config"));
            using var st = JsonDocument.Parse(await _http.GetStringAsync("api/state"));
            var manual = st.RootElement.GetProperty("manualProfile").GetString();
            AddProfileItem("Auto", null, manual == null);
            foreach (var p in cfg.RootElement.GetProperty("profiles").EnumerateObject())
                AddProfileItem(p.Name, p.Name, manual == p.Name);
        }
        catch { _profiles.DropDownItems.Add(new ToolStripMenuItem("Service not running") { Enabled = false }); }
    }

    private void AddProfileItem(string label, string? name, bool on)
    {
        var item = new ToolStripMenuItem(label) { Checked = on };
        item.Click += async (_, _) => await _http.PostAsJsonAsync("api/profile", new { name });
        _profiles.DropDownItems.Add(item);
    }

    private void Quit()
    {
        _tray.Visible = false;
        _window?.Close();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tray.Dispose(); _timer.Dispose(); _http.Dispose(); }
        base.Dispose(disposing);
    }
}

internal sealed class DashboardForm : Form
{
    private readonly WebView2 _web;
    private readonly Label _status;
    private readonly Button _browser;

    public DashboardForm()
    {
        Text = "Aircurve";
        Width = 1320; Height = 900;
        MinimumSize = new Size(760, 520);
        BackColor = Color.FromArgb(13, 15, 17);
        ForeColor = Color.FromArgb(230, 232, 234);
        Font = new Font("Segoe UI", 10.5f);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = Icons.Make(Color.FromArgb(0, 208, 200));

        _web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = BackColor, Visible = false };
        _status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Text = "Opening Aircurve…", Padding = new Padding(40) };
        _browser = new Button
        {
            Text = "Open in my browser instead", AutoSize = true, Visible = false, FlatStyle = FlatStyle.Flat,
            Dock = DockStyle.Bottom, Height = 44, ForeColor = ForeColor, BackColor = Color.FromArgb(27, 31, 35),
        };
        _browser.Click += (_, _) => OpenInBrowser();
        Controls.Add(_web);
        Controls.Add(_status);
        Controls.Add(_browser);
        Load += async (_, _) => await StartAsync();
    }

    private async Task StartAsync()
    {
        try
        {
            await ShowDashboardAsync();
            return;
        }
        catch (Exception)
        {
            // Almost always: Microsoft's WebView2 runtime (the part Windows apps use to draw
            // web-based windows) is missing or broken on this PC. Install it and try again.
        }

        _status.Text = "Setting up Aircurve's window for the first time.\nThis takes about a minute and needs the internet…";
        var installed = await Task.Run(InstallWebView2Runtime);
        try
        {
            if (!installed) throw new InvalidOperationException("Microsoft's WebView2 runtime could not be installed.");
            await ShowDashboardAsync();
        }
        catch (Exception e)
        {
            _status.Text = "Aircurve's window couldn't start.\n\n" + e.Message +
                           "\n\nYour fans are still being controlled. Running AircurveSetup.exe again usually repairs this.";
            _browser.Visible = true;
        }
    }

    private async Task ShowDashboardAsync()
    {
        var env = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(
            null, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Aircurve", "WebView2"));
        await _web.EnsureCoreWebView2Async(env);
        var settings = _web.CoreWebView2.Settings;
        // It's an app window, not a browser: no right-click browser menu, zoom keys or status bar.
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsZoomControlEnabled = false;
        _web.CoreWebView2.Navigate(Program.ServiceUrl);
        _web.Visible = true;
        _status.Visible = false;
        _browser.Visible = false;
    }

    /// <summary>Runs Microsoft's own WebView2 installer, which setup places next to this program.</summary>
    private static bool InstallWebView2Runtime()
    {
        try
        {
            var setup = Path.Combine(AppContext.BaseDirectory, "MicrosoftEdgeWebview2Setup.exe");
            if (!File.Exists(setup)) return false;
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(setup, "/silent /install") { UseShellExecute = false, CreateNoWindow = true });
            if (p == null) return false;
            return p.WaitForExit(300_000);
        }
        catch { return false; }
    }

    private static void OpenInBrowser()
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Program.ServiceUrl) { UseShellExecute = true }); }
        catch { /* no browser registered */ }
    }
}

internal static class Icons
{
    private static readonly (float t, Color c)[] Stops =
    {
        (35, Color.FromArgb(47, 107, 255)), (50, Color.FromArgb(0, 208, 200)),
        (65, Color.FromArgb(255, 176, 0)), (80, Color.FromArgb(255, 42, 26)),
    };

    public static Color Heat(float t)
    {
        if (t <= Stops[0].t) return Stops[0].c;
        for (var i = 1; i < Stops.Length; i++)
            if (t <= Stops[i].t)
            {
                var (t0, a) = Stops[i - 1];
                var (t1, b) = Stops[i];
                var f = (t - t0) / (t1 - t0);
                return Color.FromArgb((int)(a.R + (b.R - a.R) * f), (int)(a.G + (b.G - a.G) * f), (int)(a.B + (b.B - a.B) * f));
            }
        return Stops[^1].c;
    }

    /// <summary>Draws the aircurve mark (one rising curve) in the given color.</summary>
    public static Icon Make(Color color)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var pen = new Pen(color, 5) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawBezier(pen, 4, 27, 13, 27, 14, 7, 28, 5);
        }
        var handle = bmp.GetHicon();
        using var tmp = Icon.FromHandle(handle);
        var icon = (Icon)tmp.Clone();
        DestroyIcon(handle);
        return icon;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
