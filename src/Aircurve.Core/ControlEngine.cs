namespace Aircurve.Core;

public sealed record FanState(string Name, string Control, string Curve, float? Temperature, float Target, float Applied, float? Rpm, bool Calibrating, string? Problem, bool Manual = false);
public sealed record LightState(int Index, string Device, string Color, string Mode);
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
    IReadOnlyList<string> Warnings);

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
    private readonly Dictionary<int, Rgb> _lastColors = new();
    private readonly Dictionary<string, (float Min, float Max)> _minMax = new();
    private bool _lightingFailed;
    private readonly HashSet<string> _held = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _touchedControls = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlySet<string> _running = new HashSet<string>();
    private DateTimeOffset _lastProcessScan = DateTimeOffset.MinValue;
    private DateTimeOffset _lastLightConnect = DateTimeOffset.MinValue;
    private DateTimeOffset? _lastTick;
    private bool _emergency;
    private string? _manualProfile;
    private EngineState? _state;

    public object HardwareLock => _gate;

    /// <summary>Forgets the lowest and highest values seen (the monitor's "reset min/max").</summary>
    public void ResetMinMax() { lock (_gate) _minMax.Clear(); }
    public EngineState? State { get { lock (_gate) return _state; } }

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

            try { hardware.Update(); }
            catch (Exception e) { warnings.Add($"Reading sensors failed: {e.Message}"); }

            var mixes = cfg.Mixes.ToDictionary(kv => kv.Key, kv => ResolveMix(kv.Value));

            if (now - _lastProcessScan >= ProcessScanEvery)
            {
                try { _running = processes.RunningProcessNames(); } catch { /* keep last list */ }
                _lastProcessScan = now;
            }
            var (profileName, profile) = PickProfile(cfg);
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

            _state = new EngineState(now, profileName, _manualProfile, _emergency, WithMinMax(hardware.Sensors), mixes,
                fanStates, lighting?.Connected ?? false, lights, warnings);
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

    private (string, Profile?) PickProfile(AircurveConfig cfg)
    {
        if (_manualProfile != null && cfg.Profiles.TryGetValue(_manualProfile, out var manual)) return (_manualProfile, manual);
        var auto = cfg.Profiles
            .Where(kv => kv.Value.Processes.Any(p => _running.Contains(Normalize(p))))
            .OrderByDescending(kv => kv.Value.Priority)
            .FirstOrDefault();
        if (auto.Value != null) return (auto.Key, auto.Value);
        return cfg.Profiles.TryGetValue(cfg.DefaultProfile, out var def) ? (cfg.DefaultProfile, def) : ("", null);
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
            if (curve != null) temp = Resolve(cfg, curve.Sensor);
            rt.HeldTemp = null;
        }
        else if (curve == null)
        {
            problem = $"Curve '{curveName}' is missing";
            target = 100;
        }
        else
        {
            temp = Resolve(cfg, curve.Sensor);
            if (temp is null)
            {
                problem = $"Sensor '{curve.Sensor}' has no reading";
                target = 100;
            }
            else
            {
                // Hysteresis: speed up at once, slow down only after a real drop.
                var t = temp.Value;
                if (rt.HeldTemp is not { } held || t > held || t <= held - curve.Hysteresis) rt.HeldTemp = held = t;
                target = curve.Evaluate(held);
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
        var result = new List<LightState>();
        if (lighting == null || !cfg.LightingEnabled) return result;
        // Look for devices again after a failure, and every so often in case one was plugged in
        // or another program changed the colors.
        var wait = !lighting.Connected || _lightingFailed ? LightReconnectEvery : LightRefreshEvery;
        if (now - _lastLightConnect >= wait)
        {
            _lastLightConnect = now;
            _lightingFailed = false;
            lighting.TryConnect();
            _lastColors.Clear();
        }
        if (!lighting.Connected) return result;

        var rules = profile?.Lighting ?? cfg.Lighting;
        foreach (var dev in lighting.Devices)
        {
            var rule = rules.FirstOrDefault(r => r.Matches(dev.Name));
            if (rule == null) continue;
            var color = rule.Mode switch
            {
                LightMode.Off => Rgb.Black,
                LightMode.Static => Rgb.TryParse(rule.Color, out var c) ? c : Rgb.Black,
                _ => GradientColor(rule, Resolve(cfg, rule.Sensor ?? "")),
            };
            // Skip changes the eye can't see, to keep USB traffic low.
            if (!_lastColors.TryGetValue(dev.Index, out var prev) || Distance(prev, color) >= 4 || (color == Rgb.Black && prev != color))
            {
                try
                {
                    lighting.SetColor(dev.Index, color);
                    _lastColors[dev.Index] = color;
                }
                catch (Exception e)
                {
                    warnings.Add($"Lighting {dev.Name}: {e.Message}");
                    _lightingFailed = true;
                }
            }
            else color = prev;
            result.Add(new LightState(dev.Index, dev.Name, color.ToString(), rule.Mode.ToString().ToLowerInvariant()));
        }
        return result;
    }

    private static int Distance(Rgb a, Rgb b) => Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));

    public static Rgb GradientColor(LightRule rule, float? temperature)
    {
        var stops = rule.Gradient.OrderBy(s => s.Temperature).ToList();
        if (stops.Count == 0) return Rgb.Black;
        // No reading: show the hottest color so a broken sensor is visible.
        var t = temperature ?? float.MaxValue;
        if (t <= stops[0].Temperature) return Rgb.Parse(stops[0].Color);
        for (var i = 1; i < stops.Count; i++)
            if (t <= stops[i].Temperature)
            {
                var (a, b) = (stops[i - 1], stops[i]);
                var span = b.Temperature - a.Temperature;
                return Rgb.Lerp(Rgb.Parse(a.Color), Rgb.Parse(b.Color), span <= 0 ? 1 : (t - a.Temperature) / span);
            }
        return Rgb.Parse(stops[^1].Color);
    }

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

    private sealed class FanRuntime
    {
        public float Applied;
        public bool Initialized;
        public float? HeldTemp;
        public DateTimeOffset SpinUpUntil;
        public float StallSeconds;
    }
}
