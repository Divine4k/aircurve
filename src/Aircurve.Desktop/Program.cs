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
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 3000 };
    private DashboardForm? _window;

    public TrayContext(bool openWindow)
    {
        _http.DefaultRequestHeaders.Add("X-Aircurve", "1");
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Aircurve", null, (_, _) => ShowWindow());
        menu.Items.Add(_profiles);
        menu.Items.Add("Restart the fan service", null, async (_, _) => await ServiceControl.EnsureRunningAsync(_http, mayAsk: true, restart: true));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit (fans stay controlled)", null, (_, _) => Quit());
        menu.Opening += async (_, _) => await LoadProfilesAsync();

        _tray = new NotifyIcon { Icon = Icons.Make(Color.FromArgb(0, 208, 200)), Text = "Aircurve", Visible = true, ContextMenuStrip = menu };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        if (openWindow) ShowWindow();
    }

    private int _missed;

    private void ShowWindow()
    {
        if (_window == null || _window.IsDisposed) _window = new DashboardForm();
        _window.Show();
        if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
        _window.Activate();
    }

    private async Task RefreshAsync()
    {
        var installing = false;
        try
        {
            // One small answer made for the tray, not the whole list of sensors.
            using var doc = JsonDocument.Parse(await _http.GetStringAsync("api/tray"));
            var root = doc.RootElement;
            installing = root.TryGetProperty("update", out var update) && update.GetString() == "installing";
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
            // Gone for a while (about ten seconds, then once a minute): start it again, quietly. Asking for
            // administrator rights is left to moments when the person is at the window.
            if (++_missed % 20 == 3) _ = ServiceControl.EnsureRunningAsync(_http, mayAsk: false, restart: false);
            return;
        }
        _missed = 0;
        if (installing) StepAsideForUpdate();
    }

    /// <summary>
    /// When the service starts installing an update, setup has to replace this program's files.
    /// Close, and leave a hidden helper that opens Aircurve again once setup has finished.
    /// </summary>
    private void StepAsideForUpdate()
    {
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
        // The page comes from the fan service. If that is not running, start it first, so opening Aircurve
        // is all it ever takes to get going again.
        using (var http = new HttpClient { BaseAddress = new Uri(Program.ServiceUrl), Timeout = TimeSpan.FromSeconds(3) })
        {
            if (!await ServiceControl.AnswersAsync(http))
            {
                _status.Text = "Starting Aircurve's fan service…";
                if (!await ServiceControl.EnsureRunningAsync(http, mayAsk: true, restart: false))
                {
                    _status.Text = "Aircurve's fan service did not start.\n\nThis window opens by itself as soon as the service answers. " +
                                   "You can also right-click the Aircurve icon next to the clock and choose \"Restart the fan service\".\n\n" +
                                   "What went wrong is written to:\n" + ServiceControl.LogPath;
                    while (!IsDisposed && !await ServiceControl.AnswersAsync(http)) await Task.Delay(2000);
                    if (IsDisposed) return;
                }
            }
        }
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

/// <summary>Starting the Aircurve Windows service from the tray program.</summary>
internal static class ServiceControl
{
    private const string Name = "Aircurve";
    private static int _busy;

    public static string LogPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Aircurve", "service.log");

    /// <summary>Any answer counts, also "not ready yet": the question is whether the service is there.</summary>
    public static async Task<bool> AnswersAsync(HttpClient http)
    {
        try { using var r = await http.GetAsync("api/tray"); return true; }
        catch { return false; }
    }

    /// <summary>
    /// Makes sure the service runs. First the quiet way, which setup allows for the person at the PC. If Windows
    /// refuses and <paramref name="mayAsk"/> is set, once more with an administrator prompt, which also ends a
    /// service that is stuck. Returns whether the service answers afterwards.
    /// </summary>
    public static async Task<bool> EnsureRunningAsync(HttpClient http, bool mayAsk, bool restart)
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return false;
        try
        {
            if (!restart && await AnswersAsync(http)) return true;
            if (restart) await RunAsync("sc.exe", $"stop {Name}", elevated: false);
            var code = await RunAsync("sc.exe", $"start {Name}", elevated: false);
            // 0 = starting, 1056 = already running. Anything else (5 = not allowed, 1053 = did not respond…)
            // gets the thorough way when asking is fine.
            if (await WaitAsync(http, code is 0 or 1056 ? 20 : 2)) return true;
            if (!mayAsk) return false;
            var sc = Path.Combine(Environment.SystemDirectory, "sc.exe");
            var kill = Path.Combine(Environment.SystemDirectory, "taskkill.exe");
            await RunAsync("cmd.exe", $"/c \"\"{sc}\" stop {Name} & \"{kill}\" /F /IM Aircurve.Service.exe & \"{sc}\" start {Name}\"", elevated: true);
            return await WaitAsync(http, 25);
        }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    private static async Task<bool> WaitAsync(HttpClient http, int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            if (await AnswersAsync(http)) return true;
            await Task.Delay(1000);
        }
        return false;
    }

    private static async Task<int> RunAsync(string file, string arguments, bool elevated)
    {
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo(file, arguments) { CreateNoWindow = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden };
            if (elevated) { info.UseShellExecute = true; info.Verb = "runas"; }
            else info.UseShellExecute = false;
            using var p = System.Diagnostics.Process.Start(info);
            if (p == null) return -1;
            await p.WaitForExitAsync();
            return p.ExitCode;
        }
        catch { return -1; }   // the person said no to the prompt, or the tool is missing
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
