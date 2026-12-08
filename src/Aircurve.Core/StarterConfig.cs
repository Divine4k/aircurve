namespace Aircurve.Core;

/// <summary>Builds a sensible first config from whatever hardware was found.</summary>
public static class StarterConfig
{
    public static AircurveConfig Create(IReadOnlyList<SensorInfo> sensors, IReadOnlyList<ControlInfo> controls)
    {
        var temps = sensors.Where(s => s.Kind == SensorKind.Temperature).ToList();
        var cpu = Pick(temps, t => t.HardwareType == "Cpu", "Core (Tctl/Tdie)", "CPU Package", "Core Max", "Core Average");
        var gpu = Pick(temps, t => t.HardwareType.StartsWith("Gpu"), "GPU Core", "GPU Hot Spot");
        var liquid = Pick(temps, t => t.HardwareType == "Cooler", "Liquid", "Coolant");

        var c = new AircurveConfig { Version = CurrentVersion };
        if (cpu != null) c.Mixes["CPU"] = new() { Sources = { cpu.Id } };
        if (gpu != null) c.Mixes["GPU"] = new() { Sources = { gpu.Id } };
        var hot = new SensorMix { Mode = MixMode.Max };
        if (cpu != null) hot.Sources.Add(cpu.Id);
        if (gpu != null) hot.Sources.Add(gpu.Id);
        if (hot.Sources.Count > 0) c.Mixes["CPU or GPU"] = hot;
        if (liquid != null) c.Mixes["Liquid"] = new() { Sources = { liquid.Id } };
        c.EmergencySensors = c.Mixes.Keys.Where(k => k is "CPU" or "GPU").ToList();

        if (c.Mixes.Count == 0 && temps.FirstOrDefault() is { } any) c.Mixes["Temperature"] = new() { Sources = { any.Id } };

        foreach (var ctl in controls)
        {
            c.Fans.Add(new FanConfig
            {
                Name = UniqueName(c, ctl.HardwareType == "FanHub" ? $"Lian Li {ctl.Name.ToLowerInvariant()}" : ctl.Name, ctl.Hardware),
                Control = ctl.Id,
                RpmSensor = ctl.RpmSensorId,
                // The Lian Li hub never lets its fans stop, so 0% is already a safe minimum there.
                MinPercent = IsPump(ctl) ? 50 : ctl.HardwareType == "FanHub" ? 0 : 20,
                Enabled = !LeaveAlone(ctl, sensors),
            });
        }
        ApplyTuned(c, controls, sensors);
        c.DefaultProfile = "Balanced";

        if (c.Mixes.ContainsKey("CPU or GPU"))
        {
            c.Lighting.Add(new LightRule
            {
                Device = "*",
                Mode = LightMode.Temperature,
                Sensor = "CPU or GPU",
                Gradient = { new(35, "#2f6bff"), new(50, "#00d0c8"), new(65, "#ffb000"), new(80, "#ff2a1a") },
            });
        }
        else c.Lighting.Add(new LightRule { Device = "*", Mode = LightMode.Static, Color = "#2f6bff" });
        return c;
    }

    public const int CurrentVersion = 5;

    /// <summary>The hub port whose fans sit on the radiator. Divine confirmed port 3 on the PC this was built for.</summary>
    public const int RadiatorPort = 3;

    public static readonly string[] Modes = ["Silent", "Balanced", "Gaming"];

    // Only a cooler's own pump counts. A motherboard "Pump Fan" header often runs radiator fans.
    private static bool IsPump(ControlInfo ctl) =>
        ctl.HardwareType == "Cooler" && ctl.Name.Contains("Pump", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The recommended curves and the Silent, Balanced and Gaming profiles. Tuned on a liquid cooled
    /// i5-13600K with an RTX 4070 Ti whose liquid sits in the low 40s when the PC is doing little:
    /// - Cooler curves follow the liquid, which changes slowly, so the radiator fans never rev on a short spike.
    /// - GPU curves follow the graphics card.
    /// - Case curves are mix curves: whichever of the two asks for more wins.
    /// - Pump curves keep the pump quiet until the liquid really warms up.
    /// Curves with these names are replaced; anything else in the config is kept.
    /// </summary>
    public static void ApplyTuned(AircurveConfig c, IReadOnlyList<ControlInfo> controls, IReadOnlyList<SensorInfo> sensors)
    {
        var liquid = c.Mixes.ContainsKey("Liquid");
        var cpu = c.Mixes.ContainsKey("CPU") ? "CPU" : c.Mixes.Keys.FirstOrDefault() ?? "";
        var gpu = c.Mixes.ContainsKey("GPU");

        (float, float)[][] cooler = liquid
            ? [[(38, 20), (43, 30), (47, 50), (51, 100)], [(36, 30), (42, 42), (46, 65), (50, 100)], [(35, 45), (41, 60), (45, 85), (48, 100)]]
            : [[(50, 20), (65, 35), (78, 60), (88, 100)], [(45, 30), (60, 45), (72, 70), (85, 100)], [(40, 45), (55, 60), (68, 85), (80, 100)]];
        (float, float)[][] card = [[(50, 20), (62, 35), (72, 60), (82, 100)], [(45, 30), (58, 45), (68, 70), (78, 100)], [(40, 45), (55, 60), (65, 85), (73, 100)]];
        (float, float)[][] pump = liquid
            ? [[(40, 60), (46, 75), (50, 100)], [(38, 70), (44, 85), (48, 100)], [(38, 80), (46, 100)]]
            : [[(50, 60), (75, 80), (85, 100)], [(45, 70), (70, 85), (80, 100)], [(40, 85), (65, 100)]];

        for (var m = 0; m < Modes.Length; m++)
        {
            var mode = Modes[m];
            var coolerCurve = Curve(liquid ? "Liquid" : cpu, cooler[m]);
            // Liquid moves slowly, so gentle ramps cost nothing. A CPU reading jumps about, so there the
            // ramp up is slow on purpose: a two second spike should not be heard.
            (coolerCurve.Hysteresis, coolerCurve.RampUpPerSecond, coolerCurve.RampDownPerSecond, coolerCurve.SmoothSeconds) = liquid ? (1, 5, 2, 0) : (3, m == 2 ? 12 : 6, 2, m == 2 ? 6 : 12);
            c.Curves[$"Cooler {mode}"] = coolerCurve;
            if (gpu)
            {
                var cardCurve = Curve("GPU", card[m]);
                (cardCurve.Hysteresis, cardCurve.RampUpPerSecond, cardCurve.RampDownPerSecond, cardCurve.SmoothSeconds) = (3, m == 2 ? 12 : 6, 3, 4);
                c.Curves[$"GPU {mode}"] = cardCurve;
                c.Curves[$"Case {mode}"] = new FanCurve { Mix = true, Combine = { $"GPU {mode}", $"Cooler {mode}" }, Function = MixMode.Max, RampUpPerSecond = m == 2 ? 12 : 6, RampDownPerSecond = 3 };
            }
            else
            {
                c.Curves.Remove($"GPU {mode}");
                c.Curves[$"Case {mode}"] = new FanCurve { Mix = true, Combine = { $"Cooler {mode}" }, Function = MixMode.Max, RampUpPerSecond = 6, RampDownPerSecond = 3 };
            }
            var pumpCurve = Curve(liquid ? "Liquid" : cpu, pump[m]);
            (pumpCurve.Hysteresis, pumpCurve.RampUpPerSecond, pumpCurve.RampDownPerSecond) = (1, 10, 2);
            c.Curves[$"Pump {mode}"] = pumpCurve;
        }

        // Which kind of curve each fan gets. Hub port 3 (the two fans on this PC's radiator) and the CPU fan
        // header are the radiator; every other fan answers to both the cooler and the graphics card.
        string Kind(FanConfig fan)
        {
            var ctl = controls.FirstOrDefault(x => x.Id == fan.Control);
            if (ctl != null && IsPump(ctl)) return "Pump";
            // The card's own fans only care about the card.
            if (ctl != null && gpu && ctl.HardwareType.StartsWith("Gpu", StringComparison.OrdinalIgnoreCase)) return "GPU";
            if (ctl is { HardwareType: "FanHub" } && ctl.Name.EndsWith($" {RadiatorPort}")) return "Cooler";
            if (ctl != null && ctl.Name.Equals("CPU Fan", StringComparison.OrdinalIgnoreCase)) return "Cooler";
            return "Case";
        }
        foreach (var fan in c.Fans) fan.Curve = $"{Kind(fan)} Balanced";
        foreach (var mode in Modes)
        {
            if (!c.Profiles.TryGetValue(mode, out var profile)) c.Profiles[mode] = profile = new Profile { Priority = mode == "Gaming" ? 10 : 0 };
            foreach (var fan in c.Fans) profile.FanCurves[fan.Name] = $"{Kind(fan)} {mode}";
        }
        // Gaming switches itself on while the graphics card is busy, and off again a while after it calms down.
        var gpuLoad = sensors.FirstOrDefault(x => x.Kind == SensorKind.Load && x.HardwareType.StartsWith("Gpu", StringComparison.OrdinalIgnoreCase) && x.Name == "GPU Core");
        if (gpuLoad != null && c.Profiles.TryGetValue("Gaming", out var gaming) && string.IsNullOrEmpty(gaming.AutoSensor))
            (gaming.AutoSensor, gaming.AutoAbove) = (gpuLoad.Id, 70);

        // The curves of earlier versions go once nothing uses them any more.
        foreach (var old in new[] { "Quiet", "Balanced", "Performance", "Pump", "Pump quiet" })
            if (c.Fans.All(f => f.Curve != old) && c.Profiles.Values.All(p => !p.FanCurves.ContainsValue(old))
                && c.Curves.Values.All(v => !v.Combine.Contains(old))) c.Curves.Remove(old);
        if (!c.Profiles.ContainsKey(c.DefaultProfile)) c.DefaultProfile = "Balanced";
    }

    /// <summary>
    /// Fans Aircurve should list but not drive unless asked: the graphics card's own fans
    /// (it runs them better itself, including stopping them when idle) and empty headers.
    /// </summary>
    public static bool LeaveAlone(ControlInfo ctl, IReadOnlyList<SensorInfo> sensors)
    {
        if (ctl.HardwareType.StartsWith("Gpu", StringComparison.OrdinalIgnoreCase)) return true;
        if (ctl.HardwareType is "FanHub" or "Cooler") return false;
        var rpm = sensors.FirstOrDefault(s => s.Id == ctl.RpmSensorId);
        return rpm is { Value: <= 0 };
    }

    /// <summary>One-time tidy of a config written by an older version. Returns true when it changed.</summary>
    public static bool Upgrade(AircurveConfig c, IReadOnlyList<SensorInfo> sensors, IReadOnlyList<ControlInfo> controls)
    {
        if (c.Version >= CurrentVersion) return false;
        if (c.Version < 2)
            foreach (var fan in c.Fans)
            {
                var ctl = controls.FirstOrDefault(x => x.Id == fan.Control);
                if (ctl != null && LeaveAlone(ctl, sensors)) fan.Enabled = false;
            }
        // Version 3 brought the tuned curves and profiles, version 4 smoothing and the load trigger.
        if (c.Version < 4) ApplyTuned(c, controls, sensors);
        else
        {
            // Version 5: the radiator turned out to be on hub port 3, not port 1. Only the choices the tuned
            // setup made are swapped; anything the user picked themselves stays.
            foreach (var fan in c.Fans)
            {
                var ctl = controls.FirstOrDefault(x => x.Id == fan.Control);
                if (ctl is not { HardwareType: "FanHub" }) continue;
                var (from, to) = ctl.Name.EndsWith($" {RadiatorPort}") ? ("Case", "Cooler") : ctl.Name.EndsWith(" 1") ? ("Cooler", "Case") : ("", "");
                if (from == "") continue;
                string Swap(string curve) =>
                    curve.StartsWith(from + " ") && Modes.Contains(curve[(from.Length + 1)..]) && c.Curves.ContainsKey(to + curve[from.Length..]) ? to + curve[from.Length..] : curve;
                fan.Curve = Swap(fan.Curve);
                foreach (var p in c.Profiles.Values)
                    if (p.FanCurves.TryGetValue(fan.Name, out var curve)) p.FanCurves[fan.Name] = Swap(curve);
            }
        }
        c.Version = CurrentVersion;
        return true;
    }

    /// <summary>Adds a fan for every hub port that showed up after the config was written.</summary>
    public static bool AdoptHubFans(AircurveConfig c, IReadOnlyList<ControlInfo> controls)
    {
        var added = false;
        foreach (var ctl in controls.Where(x => x.HardwareType == "FanHub"))
        {
            if (c.Fans.Any(f => f.Control == ctl.Id)) continue;
            var curve = c.Curves.ContainsKey("Case Balanced") ? "Case Balanced" : c.Curves.ContainsKey("Balanced") ? "Balanced" : c.Curves.Keys.FirstOrDefault();
            if (curve == null) break;
            c.Fans.Add(new FanConfig
            {
                Name = UniqueName(c, $"Lian Li {ctl.Name.ToLowerInvariant()}", ctl.Hardware),
                Control = ctl.Id,
                RpmSensor = ctl.RpmSensorId,
                Curve = curve,
                MinPercent = 0,
            });
            added = true;
        }
        return added;
    }

    private static SensorInfo? Pick(List<SensorInfo> temps, Func<SensorInfo, bool> onHardware, params string[] preferredNames)
    {
        var candidates = temps.Where(onHardware).ToList();
        foreach (var n in preferredNames)
        {
            var hit = candidates.FirstOrDefault(t => t.Name.Contains(n, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
        }
        return candidates.FirstOrDefault();
    }

    private static FanCurve Curve(string sensor, params (float t, float p)[] pts) =>
        new() { Sensor = sensor, Points = pts.Select(x => new CurvePoint(x.t, x.p)).ToList() };

    private static string UniqueName(AircurveConfig c, string name, string hardware)
    {
        if (c.Fans.All(f => f.Name != name)) return name;
        var n = $"{name} ({hardware})";
        for (var i = 2; c.Fans.Any(f => f.Name == n); i++) n = $"{name} ({hardware}) {i}";
        return n;
    }
}
