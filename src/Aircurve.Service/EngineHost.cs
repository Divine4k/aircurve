using System.Collections.Concurrent;
using Aircurve.Core;

namespace Aircurve.Service;

/// <summary>Runs the control loop and makes sure fans are handed back on any exit.</summary>
public sealed class EngineHost(IHardware hardware, ControlEngine engine, ConfigStore store, ILogger<EngineHost> log) : BackgroundService
{
    public override Task StartAsync(CancellationToken ct)
    {
        lock (engine.HardwareLock) hardware.Open();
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
        var interval = store.Current.PollIntervalMs;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(interval));
        do
        {
            try { engine.Tick(DateTimeOffset.UtcNow); }
            catch (Exception e) { log.LogError(e, "Control tick failed"); }

            try { AdoptHub(); }
            catch (Exception e) { log.LogWarning("Could not add the Lian Li fans: {Message}", e.Message); }

            if (store.Current.PollIntervalMs != interval)
            {
                interval = store.Current.PollIntervalMs;
                timer.Period = TimeSpan.FromMilliseconds(interval);
            }
        } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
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
