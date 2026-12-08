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

        var c = new AircurveConfig();
        if (cpu != null) c.Mixes["CPU"] = new() { Sources = { cpu.Id } };
        if (gpu != null) c.Mixes["GPU"] = new() { Sources = { gpu.Id } };
        var hot = new SensorMix { Mode = MixMode.Max };
        if (cpu != null) hot.Sources.Add(cpu.Id);
        if (gpu != null) hot.Sources.Add(gpu.Id);
        if (hot.Sources.Count > 0) c.Mixes["CPU or GPU"] = hot;
        if (liquid != null) c.Mixes["Liquid"] = new() { Sources = { liquid.Id } };
        c.EmergencySensors = c.Mixes.Keys.Where(k => k is "CPU" or "GPU").ToList();

        var caseSensor = c.Mixes.ContainsKey("CPU or GPU") ? "CPU or GPU" : temps.FirstOrDefault()?.Id ?? "";
        var pumpSensor = liquid != null ? "Liquid" : caseSensor;

        c.Curves["Quiet"] = Curve(caseSensor, (40, 20), (60, 30), (75, 55), (85, 100));
        c.Curves["Balanced"] = Curve(caseSensor, (35, 25), (55, 40), (70, 70), (82, 100));
        c.Curves["Performance"] = Curve(caseSensor, (35, 40), (55, 60), (68, 85), (78, 100));
        c.Curves["Pump"] = liquid != null
            ? Curve(pumpSensor, (28, 60), (34, 75), (38, 100))
            : Curve(pumpSensor, (40, 60), (70, 80), (80, 100));
        c.Curves["Pump quiet"] = liquid != null
            ? Curve(pumpSensor, (30, 50), (36, 70), (40, 100))
            : Curve(pumpSensor, (45, 50), (75, 75), (85, 100));
        foreach (var cv in c.Curves.Values.Where(v => v.Sensor == pumpSensor && liquid != null))
        {
            // Coolant changes slowly; a small band stops the pump hunting.
            cv.Hysteresis = 1;
        }

        foreach (var ctl in controls)
        {
            // Only a cooler's own pump counts. A motherboard "Pump Fan" header often runs radiator fans.
            var isPump = ctl.HardwareType == "Cooler" && ctl.Name.Contains("Pump", StringComparison.OrdinalIgnoreCase);
            c.Fans.Add(new FanConfig
            {
                Name = UniqueName(c, ctl.HardwareType == "FanHub" ? $"Lian Li {ctl.Name.ToLowerInvariant()}" : ctl.Name, ctl.Hardware),
                Control = ctl.Id,
                RpmSensor = ctl.RpmSensorId,
                Curve = isPump ? "Pump" : "Balanced",
                // The Lian Li hub never lets its fans stop, so 0% is already a safe minimum there.
                MinPercent = isPump ? 50 : ctl.HardwareType == "FanHub" ? 0 : 20,
            });
        }

        Profile Make(string fans, string pumps, int priority = 0) => new()
        {
            Priority = priority,
            FanCurves = c.Fans.ToDictionary(f => f.Name, f => f.Curve == "Pump" ? pumps : fans),
        };
        c.Profiles["Silent"] = Make("Quiet", "Pump quiet");
        c.Profiles["Balanced"] = Make("Balanced", "Pump");
        c.Profiles["Gaming"] = Make("Performance", "Pump", priority: 10);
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
