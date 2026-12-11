namespace Aircurve.Core;

public sealed record FanState(string Name, string Control, string Curve, float? Temperature, float Target, float Applied, float? Rpm, bool Calibrating, string? Problem, bool Manual = false);
public sealed record LightState(int Index, string Device, string Color, string Mode, IReadOnlyList<string>? Leds = null, bool OnDevice = false, int SendMs = 0);
public sealed record EngineState(
    DateTimeOffset Time,
    string ActiveProfile,
    string? ManualProfile,
    bool Emergency,
    IReadOnlyList<SensorInfo> Sensors,
    IReadOnlyDictionary<string, float?> Mixes,
    IReadOnlyList<FanState> Fans,
    bool LightingConnected,
    IReadOnlyList<LightState> Lights,
    IReadOnlyList<string> Warnings,
    /// <summary>Why this profile is active: "manual", "default", or "app:name" for the app that switched it on.</summary>
    string ProfileReason = "default");

/// <summary>
/// The control loop. One Tick reads every sensor, picks the profile, works out each fan's speed
/// and each light's color, and writes them. All hardware access goes through this class's lock.
/// </summary>
public sealed class ControlEngine(IHardware hardware, ILighting? lighting, IProcessSource processes, Func<AircurveConfig> config)
{
    private const float EmergencyRelease = 5;       // degrees below the limit before emergency ends
    private static readonly TimeSpan SpinUpTime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ProcessScanEvery = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan LightReconnectEvery = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LightRefreshEvery = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly Dictionary<string, FanRuntime> _fans = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, (Rgb[]? Leds, DateTimeOffset At)> _lastFrames = new();
    private readonly List<string> _lightWarnings = new();
    private List<LightState> _lights = new();
    private Profile? _lightProfile;
    // Lighting frames have their own lock so a slow sensor read never makes an animation stutter.
    private readonly object _lightGate = new();
    private Dictionary<string, float?> _lightTemps = new();
    // Effects a device is running by itself, by device index, with the settings they were started with.
    private readonly Dictionary<int, (string Key, bool OnDevice, DateTimeOffset? RepeatAt)> _effects = new();
    private readonly Dictionary<int, int> _sendMs = new();
    private static readonly TimeSpan RepeatEffectAfter = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan RepeatStillFrameEvery = TimeSpan.FromSeconds(5);
    private DateTimeOffset _effectsSentAt = DateTimeOffset.MinValue;
    private readonly Dictionary<string, (float Min, float Max)> _minMax = new();
    private bool _lightingFailed;
    private readonly HashSet<string> _held = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _touchedControls = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlySet<string> _running = new HashSet<string>();
    private DateTimeOffset _lastProcessScan = DateTimeOffset.MinValue;
    private DateTimeOffset _lastLightConnect = DateTimeOffset.MinValue;
    private DateTimeOffset? _lastTick;
    private bool _emergency;
    private float _dt = 1;
    // Profiles that switch on by load: since when the load has been high or low, and whether they are on.
    private readonly Dictionary<string, (DateTimeOffset? BusySince, DateTimeOffset? CalmSince, bool On)> _auto = new();
    private static readonly TimeSpan AutoOnAfter = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan AutoOffAfter = TimeSpan.FromSeconds(90);
    private string? _manualProfile;
    private EngineState? _state;

    public object HardwareLock => _gate;

    /// <summary>Forgets the lowest and highest values seen (the monitor's "reset min/max").</summary>
    public void ResetMinMax() { lock (_gate) _minMax.Clear(); }
    // Read without the lock: the dashboard must still get an answer while a slow piece of hardware holds a tick up.
    public EngineState? State => Volatile.Read(ref _state);

    /// <summary>When the last control tick finished. A watchdog uses it to notice a tick that never returns.</summary>
    public long LastTickDoneAt => Interlocked.Read(ref _lastTickDoneAt);
    private long _lastTickDoneAt;

    public string? ManualProfile
    {
        get { lock (_gate) return _manualProfile; }
        set { lock (_gate) _manualProfile = string.IsNullOrWhiteSpace(value) ? null : value; }
    }

    /// <summary>Stops the engine from driving this fan (used by calibration).</summary>
    public void Hold(string fanName) { lock (_gate) _held.Add(fanName); }
    public void Unhold(string fanName) { lock (_gate) _held.Remove(fanName); }

    public void Tick(DateTimeOffset now)
    {
        lock (_gate)
        {
            var cfg = config();
            var warnings = new List<string>();
            var dt = _lastTick is { } last ? (float)Math.Clamp((now - last).TotalSeconds, 0.05, 5) : 1f;
            _lastTick = now;
            _dt = dt;

            try { hardware.Update(); }
            catch (Exception e) { warnings.Add($"Reading sensors failed: {e.Message}"); }

            var mixes = cfg.Mixes.ToDictionary(kv => kv.Key, kv => ResolveMix(kv.Value));

            // Listing every running program is the most expensive thing in a tick, so it only happens
            // when some profile actually waits for an app.
            if (cfg.Profiles.Values.All(p => p.Processes.Count == 0)) _running = new HashSet<string>();
            else if (now - _lastProcessScan >= ProcessScanEvery)
            {
                try { _running = processes.RunningProcessNames(); } catch { /* keep last list */ }
                _lastProcessScan = now;
            }
            var (profileName, profile, profileReason) = PickProfile(cfg, now);
            if (_manualProfile != null && !cfg.Profiles.ContainsKey(_manualProfile)) _manualProfile = null;

            // Emergency: any listed sensor at the limit sends every fan to full speed.
            var hottest = cfg.EmergencySensors.Select(s => Resolve(cfg, s)).Where(v => v.HasValue).Select(v => v!.Value).DefaultIfEmpty(float.MinValue).Max();
            if (hottest >= cfg.EmergencyTemperature) _emergency = true;
            else if (hottest < cfg.EmergencyTemperature - EmergencyRelease) _emergency = false;
            if (_emergency) warnings.Add($"Emergency: a sensor reached {hottest:0}°C, all fans at 100%.");

            var fanStates = new List<FanState>();
            foreach (var fan in cfg.Fans.Where(f => f.Enabled))
                fanStates.Add(DriveFan(cfg, fan, profile, now, dt, warnings));

            // Hand back fans that were removed from the config.
            var configured = cfg.Fans.Where(f => f.Enabled).Select(f => f.Control).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var orphan in _touchedControls.Where(c => !configured.Contains(c)).ToList())
            {
                TryRelease(orphan);
                _touchedControls.Remove(orphan);
            }
            foreach (var gone in _fans.Keys.Where(k => cfg.Fans.All(f => !f.Name.Equals(k, StringComparison.OrdinalIgnoreCase))).ToList())
                _fans.Remove(gone);

            var lights = DriveLights(cfg, profile, now, warnings);

            Interlocked.Exchange(ref _lastTickDoneAt, Environment.TickCount64);
            _state = new EngineState(now, profileName, _manualProfile, _emergency, WithMinMax(hardware.Sensors), mixes,
                fanStates, lighting?.Connected ?? false, lights, warnings, profileReason);
        }
    }

    /// <summary>Returns every fan we touched to its default. Call on shutdown.</summary>
    public void ReleaseAll()
    {
        lock (_gate)
        {
            foreach (var c in _touchedControls) TryRelease(c);
            _touchedControls.Clear();
        }
    }

    /// <summary>Sets a control directly, outside the curves (for calibration).</summary>
    public void SetRaw(string controlId, float percent)
    {
        lock (_gate)
        {
            hardware.SetControl(controlId, percent);
            _touchedControls.Add(controlId);
        }
    }

    public float? ReadRaw(string sensorId) { lock (_gate) return hardware.Read(sensorId); }

    private List<SensorInfo> WithMinMax(IReadOnlyList<SensorInfo> sensors)
    {
        var result = new List<SensorInfo>(sensors.Count);
        foreach (var s in sensors)
        {
            if (s.Value is { } v && float.IsFinite(v))
            {
                var mm = _minMax.TryGetValue(s.Id, out var old) ? (Math.Min(old.Min, v), Math.Max(old.Max, v)) : (v, v);
                _minMax[s.Id] = mm;
                result.Add(s with { Min = mm.Item1, Max = mm.Item2 });
            }
            else result.Add(_minMax.TryGetValue(s.Id, out var old) ? s with { Min = old.Min, Max = old.Max } : s);
        }
        return result;
    }

    private (string, Profile?, string) PickProfile(AircurveConfig cfg, DateTimeOffset now)
    {
        // Load triggers are tracked even while a profile is locked, so Automatic is right the moment it returns.
        foreach (var (name, p) in cfg.Profiles)
        {
            if (string.IsNullOrEmpty(p.AutoSensor) || hardware.Read(p.AutoSensor) is not { } load) { _auto.Remove(name); continue; }
            var a = _auto.GetValueOrDefault(name);
            // On after the load has stayed high for a while; off only after it has stayed clearly lower for longer,
            // so a loading screen or a menu does not flip the fans back and forth.
            if (load >= p.AutoAbove) { a.BusySince ??= now; a.CalmSince = null; }
            else if (load < p.AutoAbove * 0.5f) { a.CalmSince ??= now; a.BusySince = null; }
            else { a.BusySince = null; a.CalmSince = null; }
            if (!a.On && a.BusySince is { } busy && now - busy >= AutoOnAfter) a.On = true;
            if (a.On && a.CalmSince is { } calm && now - calm >= AutoOffAfter) a.On = false;
            _auto[name] = a;
        }
        if (_manualProfile != null && cfg.Profiles.TryGetValue(_manualProfile, out var manual)) return (_manualProfile, manual, "manual");
        var auto = cfg.Profiles
            .Where(kv => kv.Value.Processes.Any(p => _running.Contains(Normalize(p))) || (_auto.TryGetValue(kv.Key, out var a) && a.On))
            .OrderByDescending(kv => kv.Value.Priority)
            .FirstOrDefault();
        if (auto.Value != null)
        {
            var app = auto.Value.Processes.FirstOrDefault(p => _running.Contains(Normalize(p)));
            return (auto.Key, auto.Value, app != null ? "app:" + app : "load");
        }
        return cfg.Profiles.TryGetValue(cfg.DefaultProfile, out var def) ? (cfg.DefaultProfile, def, "default") : ("", null, "default");
    }

    private static string Normalize(string process) =>
        process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? process[..^4] : process;

    private FanState DriveFan(AircurveConfig cfg, FanConfig fan, Profile? profile, DateTimeOffset now, float dt, List<string> warnings)
    {
        if (!_fans.TryGetValue(fan.Name, out var rt)) _fans[fan.Name] = rt = new FanRuntime();
        var curveName = profile != null && profile.FanCurves.TryGetValue(fan.Name, out var pc) ? pc : fan.Curve;
        cfg.Curves.TryGetValue(curveName, out var curve);
        float? rpm = fan.RpmSensor is { } rs ? hardware.Read(rs) : null;

        if (_held.Contains(fan.Name))
            return new FanState(fan.Name, fan.Control, curveName, null, rt.Applied, rt.Applied, rpm, true, null, fan.Manual);

        string? problem = null;
        float? temp = null;
        float target;
        // A fixed speed the user picked. Only an emergency overrides it.
        var manual = fan.Manual && !_emergency;
        if (manual)
        {
            target = Math.Clamp(fan.ManualPercent, 0, 100);
            // A pump must never be stopped by a slip of the slider.
            if (IsPump(fan)) target = Math.Max(target, Math.Min(fan.MinPercent, 30));
            if (curve != null) temp = Ask(cfg, curve, curveName, rt, remember: false).Temperature;
            rt.Held.Clear();
        }
        else if (curve == null)
        {
            problem = $"Curve '{curveName}' is missing";
            target = 100;
        }
        else
        {
            var asked = Ask(cfg, curve, curveName, rt, remember: true);
            temp = asked.Temperature;
            if (asked.Percent is { } percent) target = percent;
            else
            {
                problem = $"Sensor '{asked.Missing}' has no reading";
                target = 100;
            }
        }
        if (_emergency) target = 100;
        var failSafe = problem != null || _emergency;

        if (!failSafe && !manual)
        {
            if (target < fan.MinPercent) target = fan.AllowStop && target < fan.MinPercent / 2 ? 0 : fan.MinPercent;
            target = Math.Min(target, fan.MaxPercent);
        }

        float applied;
        if (failSafe || manual) applied = target; // never ramp slowly into a fail-safe; a manual speed applies at once
        else
        {
            var delta = target - rt.Applied;
            var limit = (delta > 0 ? curve!.RampUpPerSecond : curve!.RampDownPerSecond) * dt;
            applied = rt.Initialized ? rt.Applied + Math.Clamp(delta, -limit, limit) : target;
            if (applied > 0 && applied < fan.MinPercent) applied = target == 0 ? 0 : fan.MinPercent;
        }

        // Spin-up kick when a stopped fan starts.
        var sent = applied;
        // Exactly 0 means "stop" to hardware that can. Only a fan that is allowed to stop, or one the user
        // set to 0 by hand, ever gets it.
        if (sent < 1 && !manual && !fan.AllowStop && !failSafe) sent = 1;
        if (rt.Applied == 0 && applied > 0 && rt.Initialized) rt.SpinUpUntil = now + SpinUpTime;
        if (rt.SpinUpUntil > now) sent = Math.Max(applied, fan.StartPercent ?? 50);

        try
        {
            hardware.SetControl(fan.Control, sent);
            _touchedControls.Add(fan.Control);
        }
        catch (Exception e)
        {
            problem = $"Could not set speed: {e.Message}";
        }
        rt.Applied = applied;
        rt.Initialized = true;

        if (fan.RpmSensor != null && rpm is 0 && applied >= 40 && (manual || !fan.AllowStop))
        {
            rt.StallSeconds += dt;
            if (rt.StallSeconds > 10) warnings.Add($"{fan.Name} reads 0 RPM at {applied:0}%. Is it connected?");
        }
        else rt.StallSeconds = 0;
        if (problem != null) warnings.Add($"{fan.Name}: {problem}, running at 100%.");

        return new FanState(fan.Name, fan.Control, curveName, temp, target, sent, rpm, false, problem, fan.Manual);
    }

    private List<LightState> DriveLights(AircurveConfig cfg, Profile? profile, DateTimeOffset now, List<string> warnings)
    {
        if (lighting == null || !cfg.LightingEnabled) { lock (_lightGate) return _lights = new(); }
        // Temperatures are read here, on the control thread, and only looked up while drawing frames.
        var temps = new Dictionary<string, float?>();
        foreach (var r in (profile?.Lighting ?? cfg.Lighting).Where(r => r.Mode == LightMode.Temperature && r.Sensor != null))
            temps[r.Sensor!] = Resolve(cfg, r.Sensor!);
        lock (_lightGate) return DriveLightsLocked(cfg, profile, temps, now, warnings);
    }

    private List<LightState> DriveLightsLocked(AircurveConfig cfg, Profile? profile, Dictionary<string, float?> temps, DateTimeOffset now, List<string> warnings)
    {
        _lightProfile = profile;
        _lightTemps = temps;
        // Look for devices again after a failure, and every so often in case one was plugged in
        // or another program changed the colors.
        var wait = !lighting.Connected || _lightingFailed ? LightReconnectEvery : LightRefreshEvery;
        if (now - _lastLightConnect >= wait)
        {
            _lastLightConnect = now;
            // Effects running on a device are left alone unless something went wrong, because
            // starting one again makes it jump back to its beginning.
            if (_lightingFailed || !lighting.Connected || now - _effectsSentAt > TimeSpan.FromMinutes(10))
            {
                _effects.Clear();
                _effectsSentAt = now;
            }
            _lightingFailed = false;
            lighting.TryConnect();
            _lastFrames.Clear();
        }
        _lightWarnings.Clear();
        RenderLights(cfg, now);
        warnings.AddRange(_lightWarnings);
        return _lights;
    }

    /// <summary>
    /// Draws the next lighting frame. The control tick calls this once; the service also calls it
    /// many times a second in between so moving effects look smooth.
    /// </summary>
    public void TickLights(DateTimeOffset now)
    {
        if (_state == null || lighting == null) return;
        lock (_lightGate)
        {
            var cfg = config();
            if (!cfg.LightingEnabled) return;
            RenderLights(cfg, now);
        }
    }

    /// <summary>Forgets what was sent, so the saved lighting is sent to every part again.</summary>
    public void ResendLights()
    {
        lock (_lightGate) { _effects.Clear(); _lastFrames.Clear(); }
    }

    /// <summary>True while any device runs a moving effect, so the caller knows fast frames are worth it.</summary>
    public bool LightsAnimated { get; private set; }
    public IReadOnlyList<LightState> Lights { get { lock (_lightGate) return _lights; } }

    private void RenderLights(AircurveConfig cfg, DateTimeOffset now)
    {
        var result = new List<LightState>();
        var animated = false;
        if (lighting!.Connected)
        {
            var rules = _lightProfile?.Lighting ?? cfg.Lighting;
            var seconds = now.ToUnixTimeMilliseconds() / 1000.0;
            foreach (var dev in lighting.Devices)
            {
                var rule = rules.FirstOrDefault(r => r.Matches(dev.Name));
                if (rule == null) continue;
                var moving = LightEffects.Animated(rule.Mode);
                var frame = new Rgb[Math.Max(1, dev.FrameLeds)];
                // Patterns and sweeps depend on where each LED sits in the case, which only Aircurve knows.
                var scene = rule.Mode == LightMode.Scene;
                var across = scene;
                if (scene) LightScenes.Render(rule, seconds, Placed(cfg, dev).Positions, frame);
                else LightEffects.Render(rule, seconds, rule.Mode == LightMode.Temperature && _lightTemps.TryGetValue(rule.Sensor ?? "", out var temp) ? temp : null, frame,
                    across ? AlongBuild(cfg, dev, rule.Direction) : default);

                // A part that has the effect built in plays it itself: real hardware showed that is the only
                // way the fan hub looks smooth. Every other part is drawn from here, frame by frame, on one clock.
                var onDevice = false;
                if (moving && !across)
                {
                    var key = $"{dev.Name}|{rule.Mode}|{rule.Color}|{string.Join(",", rule.Colors)}|{rule.Speed}|{rule.Brightness}|{rule.Reverse}";
                    var known = _effects.TryGetValue(dev.Index, out var running) && running.Key == key;
                    // The part never confirms what it received, so a new effect is sent a second time
                    // shortly after the first. That is what stops one fan group being left on the old effect.
                    if (!known || (running.OnDevice && running.RepeatAt <= now))
                    {
                        try
                        {
                            var ok = lighting.TrySetEffect(dev.Index, rule);
                            running = (key, ok, ok && !known ? now + RepeatEffectAfter : null);
                        }
                        catch (Exception e)
                        {
                            _lightWarnings.Add($"Lighting {dev.Name}: {e.Message}");
                            _lightingFailed = true;
                            running = (key, false, null);
                        }
                        _effects[dev.Index] = running;
                        // Whatever was last sent as a frame is no longer what the device shows.
                        if (running.OnDevice) _lastFrames.Remove(dev.Index);
                    }
                    onDevice = running.OnDevice;
                }
                else _effects.Remove(dev.Index);

                if (!onDevice)
                {
                    animated |= moving;
                    _lastFrames.TryGetValue(dev.Index, out var last);
                    // Each device has its own pace; sending faster than it can take frames makes it stutter.
                    var due = last.Leds == null || (now - last.At).TotalMilliseconds >= 1000.0 / Math.Max(1, dev.MaxFps) - 5;
                    // Skip changes the eye can't see, to keep USB traffic low.
                    // A still color is sent again now and then, in case the part missed it.
                    if (due && (last.Leds == null || Differs(last.Leds, frame, moving ? 1 : 4) || now - last.At >= RepeatStillFrameEvery))
                    {
                        try
                        {
                            var started = System.Diagnostics.Stopwatch.GetTimestamp();
                            lighting.SetLeds(dev.Index, frame);
                            var took = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                            _sendMs[dev.Index] = (int)Math.Round(took);
                            _lastFrames[dev.Index] = (frame, now);
                        }
                        catch (Exception e)
                        {
                            _lightWarnings.Add($"Lighting {dev.Name}: {e.Message}");
                            _lightingFailed = true;
                        }
                    }
                    else if (last.Leds != null) frame = last.Leds;
                }
                result.Add(new LightState(dev.Index, dev.Name, frame[0].ToString(), rule.Mode.ToString().ToLowerInvariant(),
                    frame.Select(c => c.ToString()).ToList(), onDevice, _sendMs.GetValueOrDefault(dev.Index)));
            }
        }
        LightsAnimated = animated;
        _lights = result;
    }

    private readonly Dictionary<int, (string Key, Vec3[] Positions)> _placed = new();
    private readonly Dictionary<int, (string Key, double[] Along)> _along = new();

    /// <summary>Where each LED of a device sits in the case, from where the part was placed in the layout.</summary>
    private (string Key, Vec3[] Positions) Placed(AircurveConfig cfg, LightDeviceInfo dev)
    {
        // The layout view is gone, so every part sits at the usual spot for its kind.
        var part = LightLayout.Default(dev.Name, dev.Type, lighting!.Devices.Count(d => d.Type == dev.Type && d.Index < dev.Index));
        var leds = Math.Max(1, dev.FrameLeds);
        var key = $"{dev.Name}|{leds}|{part.X:0.###}|{part.Y:0.###}|{part.Z:0.###}|{part.Facing}|{part.Along}|{part.Flip}|{part.Count}";
        if (_placed.TryGetValue(dev.Index, out var known) && known.Key == key) return known;
        return _placed[dev.Index] = (key, LightLayout.Positions(part, dev.Type, leds));
    }

    /// <summary>How far along a sweep each LED of a device sits.</summary>
    private double[] AlongBuild(AircurveConfig cfg, LightDeviceInfo dev, LightDirection direction)
    {
        var placed = Placed(cfg, dev);
        var key = $"{placed.Key}|{direction}";
        if (_along.TryGetValue(dev.Index, out var known) && known.Key == key) return known.Along;
        var along = LightLayout.Along(placed.Positions, direction);
        _along[dev.Index] = (key, along);
        return along;
    }

    private static bool Differs(Rgb[] a, Rgb[] b, int threshold)
    {
        if (a.Length != b.Length) return true;
        for (var i = 0; i < a.Length; i++)
            if (Distance(a[i], b[i]) >= threshold || (b[i] == Rgb.Black && a[i] != b[i])) return true;
        return false;
    }

    private static int Distance(Rgb a, Rgb b) => Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));

    public static Rgb GradientColor(LightRule rule, float? temperature) => LightEffects.TemperatureColor(rule, temperature);

    private float? Resolve(AircurveConfig cfg, string nameOrId) =>
        cfg.Mixes.TryGetValue(nameOrId, out var mix) ? ResolveMix(mix) : Valid(hardware.Read(nameOrId));

    private float? ResolveMix(SensorMix mix)
    {
        var values = mix.Sources.Select(s => Valid(hardware.Read(s))).Where(v => v.HasValue).Select(v => v!.Value).ToList();
        // A mix with any missing source counts as missing, so the fail-safe kicks in.
        if (values.Count == 0 || values.Count < mix.Sources.Count) return null;
        return mix.Mode switch { MixMode.Min => values.Min(), MixMode.Average => values.Average(), _ => values.Max() };
    }

    private static float? Valid(float? v) => v is { } x && float.IsFinite(x) ? x : null;

    private void TryRelease(string control)
    {
        try { hardware.ReleaseControl(control); } catch { /* best effort on shutdown */ }
    }

    /// <summary>
    /// The speed a curve asks for right now. A mix curve asks each of its curves and combines the answers;
    /// the temperature reported is that of the curve that decided the result.
    /// </summary>
    private (float? Percent, float? Temperature, string? Missing) Ask(AircurveConfig cfg, FanCurve curve, string name, FanRuntime rt, bool remember)
    {
        if (!curve.IsMix)
        {
            var temp = Resolve(cfg, curve.Sensor);
            if (temp is not { } actual) return (null, null, curve.Sensor);
            // Smoothing: the curve looks at a running average, so a two second spike moves nothing.
            var t = actual;
            if (curve.SmoothSeconds > 0 && rt.Smooth.TryGetValue(name, out var average))
                t = average + (actual - average) * (1 - MathF.Exp(-_dt / curve.SmoothSeconds));
            if (remember) rt.Smooth[name] = t;
            // Hysteresis: speed up at once, slow down only after a real drop.
            if (!rt.Held.TryGetValue(name, out var held) || t > held || t <= held - curve.Hysteresis) held = t;
            if (remember) rt.Held[name] = held;
            return (curve.Evaluate(held), actual, null);
        }
        var answers = new List<(float Percent, float? Temperature)>();
        foreach (var member in curve.Combine)
        {
            if (!cfg.Curves.TryGetValue(member, out var other) || other.IsMix) continue;
            var a = Ask(cfg, other, member, rt, remember);
            if (a.Percent is not { } p) return (null, null, a.Missing);
            answers.Add((p, a.Temperature));
        }
        if (answers.Count == 0) return (null, null, name);
        return curve.Function switch
        {
            MixMode.Min => answers.MinBy(a => a.Percent) is var low ? (low.Percent, low.Temperature, null) : default,
            MixMode.Average => (answers.Average(a => a.Percent), answers.MaxBy(a => a.Percent).Temperature, null),
            _ => answers.MaxBy(a => a.Percent) is var high ? (high.Percent, high.Temperature, null) : default,
        };
    }

    private static bool IsPump(FanConfig fan) =>
        fan.Control.Contains("pump", StringComparison.OrdinalIgnoreCase) || fan.Name.Contains("pump", StringComparison.OrdinalIgnoreCase);

    private sealed class FanRuntime
    {
        public readonly Dictionary<string, float> Held = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, float> Smooth = new(StringComparer.OrdinalIgnoreCase);
        public float Applied;
        public bool Initialized;
        public DateTimeOffset SpinUpUntil;
        public float StallSeconds;
    }
}
