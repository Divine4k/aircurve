using System.Collections.Concurrent;
using Aircurve.Core;

namespace Aircurve.Service;

/// <summary>Runs the control loop and makes sure fans are handed back on any exit.</summary>
public sealed class EngineHost(IHardware hardware, ControlEngine engine, ConfigStore store, ILogger<EngineHost> log) : BackgroundService
{
    public override Task StartAsync(CancellationToken ct)
    {
        // A part that will not open must not take the whole service down with it: the dashboard has to
        // come up so the problem can be seen, and the parts that do work are still controlled.
        try { lock (engine.HardwareLock) hardware.Open(); }
        catch (Exception e) { log.LogError(e, "Opening the hardware failed"); }
        if (store.Exists)
        {
            store.Load();
            var errors = ConfigValidator.Validate(store.Current);
            foreach (var e in errors) log.LogWarning("Config problem: {Error}", e);
            lock (engine.HardwareLock)
            {
                try { hardware.Update(); } catch (Exception e) { log.LogWarning("First hardware read failed: {Message}", e.Message); }
                Change(c => StarterConfig.Upgrade(c, hardware.Sensors, hardware.Controls), "Tidied the config from an older version");
            }
        }
        else
        {
            lock (engine.HardwareLock) store.Save(StarterConfig.Create(hardware.Sensors, hardware.Controls));
            log.LogInformation("Wrote a starter config to {Path}", store.Path);
        }

        // Last line of defence: if the process dies, give the fans back to the BIOS.
        AppDomain.CurrentDomain.UnhandledException += (_, _) => engine.ReleaseAll();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => engine.ReleaseAll();
        return base.StartAsync(ct);
    }

    /// <summary>
    /// Extra lighting frames between control ticks, only while an effect is moving. It runs on
    /// its own thread with a steady beat, because uneven gaps between frames are what the eye
    /// reads as a jumpy animation.
    /// </summary>
    private void LightLoop(CancellationToken ct)
    {
        const double frameMs = 1000.0 / 30;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var next = 0.0;
        while (!ct.IsCancellationRequested)
        {
            if (!engine.LightsAnimated)
            {
                if (ct.WaitHandle.WaitOne(300)) return;
                next = clock.Elapsed.TotalMilliseconds;
                continue;
            }
            try { engine.TickLights(DateTimeOffset.UtcNow); }
            catch (Exception e) { log.LogDebug("Lighting frame failed: {Message}", e.Message); }
            next += frameMs;
            var wait = next - clock.Elapsed.TotalMilliseconds;
            // Running behind (slow USB): don't try to catch up with a burst of frames.
            if (wait < 1) { next = clock.Elapsed.TotalMilliseconds; wait = 1; }
            if (ct.WaitHandle.WaitOne((int)wait)) return;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        new Thread(() => LightLoop(ct)) { IsBackground = true, Name = "Aircurve lighting" }.Start();
        new Thread(() => Watchdog(ct)) { IsBackground = true, Name = "Aircurve watchdog" }.Start();
        var interval = store.Current.PollIntervalMs;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(interval));
        do
        {
            try { engine.Tick(DateTimeOffset.UtcNow); }
            catch (Exception e) { log.LogError(e, "Control tick failed"); }

            try { AdoptHub(); }
            catch (Exception e) { log.LogWarning("Could not add the Lian Li fans: {Message}", e.Message); }

            // Fast readings are for someone looking at the dashboard. With the window closed, fans are just
            // as well served by a look every two seconds, at a fraction of the work.
            var wanted = Viewers.Watching ? store.Current.PollIntervalMs : Math.Max(store.Current.PollIntervalMs, Viewers.IdleIntervalMs);
            if (wanted != interval)
            {
                interval = wanted;
                timer.Period = TimeSpan.FromMilliseconds(interval);
            }
        } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    /// <summary>
    /// If a control tick gets stuck (a USB or bus call that never returns), nothing else can recover it.
    /// Ending the process is the fix: Windows starts the service again five seconds later.
    /// </summary>
    private void Watchdog(CancellationToken ct)
    {
        while (!ct.WaitHandle.WaitOne(5000))
        {
            var done = engine.LastTickDoneAt;
            if (done == 0 || Environment.TickCount64 - done < 45_000) continue;
            log.LogCritical("The control loop has not finished a round for 45 seconds. Restarting the service.");
            Thread.Sleep(300);
            Environment.FailFast("Aircurve control loop stuck");
        }
    }

    private int _hubControls = -1;

    /// <summary>The hub can show up after the first start (L-Connect was open, cable replugged).</summary>
    private void AdoptHub()
    {
        IReadOnlyList<ControlInfo> controls;
        lock (engine.HardwareLock) controls = hardware.Controls.Where(c => c.HardwareType == "FanHub").ToList();
        if (controls.Count == _hubControls) return;
        _hubControls = controls.Count;
        Change(c => StarterConfig.AdoptHubFans(c, controls), "Added the Lian Li hub's fans");
    }

    private void Change(Func<AircurveConfig, bool> edit, string what)
    {
        var copy = ConfigJson.Deserialize(ConfigJson.Serialize(store.Current));
        if (!edit(copy)) return;
        store.Save(copy);
        log.LogInformation("{What}", what);
    }

    public override async Task StopAsync(CancellationToken ct)
    {
        await base.StopAsync(ct);
        engine.ReleaseAll();
        lock (engine.HardwareLock) hardware.Dispose();
        log.LogInformation("Fans handed back to the BIOS");
    }
}

/// <summary>Writes warnings and errors to one small text file, starting over when it grows past half a megabyte.</summary>
public sealed class FileLogProvider(string path) : ILoggerProvider
{
    private static readonly object Gate = new();

    public static void Write(string path, string level, string category, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024) File.Delete(path);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {category}: {message}{Environment.NewLine}");
            }
        }
        catch { /* logging must never be the thing that breaks */ }
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(path, categoryName);
    public void Dispose() { }

    private sealed class FileLogger(string path, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning || (level == LogLevel.Information && category.StartsWith("Aircurve") || category == "Microsoft.Hosting.Lifetime");
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level)) return;
            Write(path, level.ToString().ToUpperInvariant(), category, formatter(state, exception) + (exception != null ? " | " + exception : ""));
        }
    }
}

/// <summary>Whether a dashboard is open: it asks for the state every poll, the tray icon does not.</summary>
public static class Viewers
{
    public const int IdleIntervalMs = 2000;
    private static long _lastSeen = long.MinValue / 2;
    public static void Seen() => Volatile.Write(ref _lastSeen, Environment.TickCount64);
    public static bool Watching => Environment.TickCount64 - Volatile.Read(ref _lastSeen) < 10_000;
}

/// <summary>How much of the PC the service itself is using, measured between two questions.</summary>
public static class Usage
{
    private static readonly object Gate = new();
    private static TimeSpan _cpuAt;
    private static long _at;
    private static double _percent;

    /// <summary>CPU as a share of the whole processor (all cores together), and memory in MB.</summary>
    public static (double CpuPercent, double MemoryMb) Now()
    {
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        lock (Gate)
        {
            var (cpu, now) = (me.TotalProcessorTime, Environment.TickCount64);
            if (_at != 0 && now - _at >= 1000)
                _percent = (cpu - _cpuAt).TotalMilliseconds / (now - _at) / Environment.ProcessorCount * 100;
            if (_at == 0 || now - _at >= 1000) (_cpuAt, _at) = (cpu, now);
            return (Math.Round(_percent, 2), Math.Round(me.WorkingSet64 / 1048576.0, 0));
        }
    }
}

/// <summary>The "start with Windows" entry: the tray icon, started quietly at sign-in for every user.</summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "Aircurve";

    /// <summary>The tray program that setup put next to the service.</summary>
    public static string? DesktopExe()
    {
        var exe = System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "desktop", "Aircurve.exe"));
        return File.Exists(exe) ? exe : null;
    }

    public static bool Available => OperatingSystem.IsWindows() && DesktopExe() != null;

    public static bool Enabled
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RunKey);
            return key?.GetValue(Name) is string s && s.Length > 0;
        }
    }

    public static void Set(bool on)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("Starting with Windows only exists on Windows.");
        using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(RunKey);
        if (on) key.SetValue(Name, $"\"{DesktopExe() ?? throw new InvalidOperationException("The Aircurve window program was not found next to the service.")}\" --tray");
        else key.DeleteValue(Name, throwOnMissingValue: false);
    }
}

public sealed record CalibrationJob(string Fan, string Status, IReadOnlyList<string> Log, CalibrationResult? Result);

/// <summary>Background calibration runs, one per fan.</summary>
public sealed class CalibrationJobs(ControlEngine engine, ConfigStore store, ILogger<CalibrationJobs> log)
{
    private readonly ConcurrentDictionary<string, CalibrationJob> _jobs = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<CalibrationJob> All() => _jobs.Values;

    public IResult Start(string fanName)
    {
        var fan = store.Current.Fans.FirstOrDefault(f => f.Name.Equals(fanName, StringComparison.OrdinalIgnoreCase));
        if (fan == null) return Results.NotFound();
        if (fan.RpmSensor == null) return Results.BadRequest(new { errors = new[] { "This fan has no RPM sensor to measure." } });
        if (_jobs.TryGetValue(fan.Name, out var j) && j.Status == "running") return Results.Conflict();

        var lines = new List<string>();
        _jobs[fan.Name] = new(fan.Name, "running", lines, null);
        var progress = new Progress<string>(m => { lock (lines) lines.Add(m); });
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await new Calibrator(engine).RunAsync(fan, progress);
                // Re-read the config: it may have been edited while we measured.
                var cfg = ConfigJson.Deserialize(ConfigJson.Serialize(store.Current));
                var target = cfg.Fans.FirstOrDefault(f => f.Name == fan.Name);
                if (target != null)
                {
                    Calibrator.Apply(target, result);
                    store.Save(cfg);
                }
                _jobs[fan.Name] = new(fan.Name, "done", lines, result);
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Calibration of {Fan} failed", fan.Name);
                lock (lines) lines.Add(e.Message);
                _jobs[fan.Name] = new(fan.Name, "failed", lines, null);
            }
        });
        return Results.Accepted();
    }
}
