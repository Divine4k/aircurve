namespace Aircurve.Core;

/// <summary>
/// Pretend hardware shaped like Divine's PC (MSI Z690 board, Kraken X73, Lian Li UNI HUB).
/// Used with --simulate to work on the app without touching real fans.
/// </summary>
public sealed class SimulatedHardware : IHardware
{
    private const string Board = "MSI MAG Z690 TOMAHAWK WIFI (MS-7D32)", Chip = "Nuvoton NCT6687D";
    private const string Cpu = "Intel Core i7-12700K", Gpu = "NVIDIA GeForce RTX 3080", Kraken = "NZXT Kraken X73";
    private const string Hub = "Lian Li UNI HUB", Ssd = "Samsung SSD 980 PRO 1TB", Ram = "Generic Memory";

    private readonly Dictionary<string, float> _duty = new();
    private readonly Dictionary<string, float?> _values = new();
    private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
    private float _liquid = 30;

    private static readonly (string id, string name, string hw, string type, float minRpm, float maxRpm, float stopBelow)[] Fans =
    {
        ("/lpc/nct6687d/0/control/0", "CPU Fan", Chip, "SuperIO", 380, 1900, 15),
        ("/lpc/nct6687d/0/control/1", "Pump Fan", Chip, "SuperIO", 400, 2000, 15),
        ("/lpc/nct6687d/0/control/2", "System Fan #1", Chip, "SuperIO", 300, 1500, 25),
        ("/nzxt/krakenx3/0/control/0", "Pump", Kraken, "Cooler", 560, 2800, 0),
        ("/lianli/unihub/0/control/0", "Port 1", Hub, "FanHub", 800, 1900, 0),
        ("/lianli/unihub/0/control/1", "Port 2", Hub, "FanHub", 800, 1900, 0),
        ("/lianli/unihub/0/control/2", "Port 3", Hub, "FanHub", 800, 1900, 0),
    };

    public IReadOnlyList<SensorInfo> Sensors { get; private set; } = [];
    public IReadOnlyList<ControlInfo> Controls { get; } =
        Fans.Select(f => new ControlInfo(f.id, f.name, f.hw, f.type, f.id.Replace("/control/", "/fan/"))).ToList();

    public void Open() => Update();

    public void Update()
    {
        var t = (float)(DateTimeOffset.UtcNow - _start).TotalSeconds;
        var load = 0.5f + 0.5f * MathF.Sin(t / 25f);           // slow swings from idle to load
        var gload = MathF.Max(0, MathF.Sin(t / 40f));
        var cpu = 38 + 42 * load + 2 * MathF.Sin(t * 1.7f);
        var gpu = 34 + 36 * gload + MathF.Sin(t * 1.1f);
        _liquid += ((27 + 9 * load) - _liquid) * 0.02f;

        var list = new List<SensorInfo>();
        void Add(string id, string name, string hw, string type, SensorKind kind, float value, string unit)
        {
            _values[id] = value;
            list.Add(new SensorInfo(id, name, hw, type, kind, value, unit));
        }

        Add("/intelcpu/0/temperature/0", "CPU Package", Cpu, "Cpu", SensorKind.Temperature, cpu, "°C");
        for (var c = 1; c <= 8; c++)
            Add($"/intelcpu/0/temperature/{c}", $"P-Core #{c}", Cpu, "Cpu", SensorKind.Temperature, cpu - 3 - (c * 7 % 5) + MathF.Sin(t + c), "°C");
        Add("/intelcpu/0/load/0", "CPU Total", Cpu, "Cpu", SensorKind.Load, 4 + 90 * load, "%");
        Add("/intelcpu/0/power/0", "CPU Package", Cpu, "Cpu", SensorKind.Power, 18 + 150 * load, "W");
        Add("/intelcpu/0/clock/1", "P-Core #1", Cpu, "Cpu", SensorKind.Clock, 3600 + 1300 * load, "MHz");
        Add("/intelcpu/0/voltage/0", "CPU Core", Cpu, "Cpu", SensorKind.Voltage, 0.9f + 0.4f * load, "V");

        Add("/gpu-nvidia/0/temperature/0", "GPU Core", Gpu, "GpuNvidia", SensorKind.Temperature, gpu, "°C");
        Add("/gpu-nvidia/0/temperature/2", "GPU Hot Spot", Gpu, "GpuNvidia", SensorKind.Temperature, gpu + 11, "°C");
        Add("/gpu-nvidia/0/load/0", "GPU Core", Gpu, "GpuNvidia", SensorKind.Load, 2 + 96 * gload, "%");
        Add("/gpu-nvidia/0/power/0", "GPU Package", Gpu, "GpuNvidia", SensorKind.Power, 25 + 290 * gload, "W");
        Add("/gpu-nvidia/0/fan/1", "GPU Fan", Gpu, "GpuNvidia", SensorKind.FanRpm, gpu < 50 ? 0 : 900 + 1400 * gload, "RPM");
        Add("/gpu-nvidia/0/smalldata/1", "GPU Memory Used", Gpu, "GpuNvidia", SensorKind.Data, 1.1f + 7 * gload, "GB");

        Add("/lpc/nct6687d/0/temperature/0", "System", Chip, "SuperIO", SensorKind.Temperature, 33 + 4 * load, "°C");
        Add("/lpc/nct6687d/0/temperature/1", "VRM MOS", Chip, "SuperIO", SensorKind.Temperature, 38 + 22 * load, "°C");
        Add("/lpc/nct6687d/0/temperature/2", "PCH", Chip, "SuperIO", SensorKind.Temperature, 44 + 5 * load, "°C");
        Add("/lpc/nct6687d/0/voltage/0", "+12V", Chip, "SuperIO", SensorKind.Voltage, 12.1f - 0.08f * load, "V");
        Add("/lpc/nct6687d/0/voltage/1", "+5V", Chip, "SuperIO", SensorKind.Voltage, 5.04f - 0.03f * load, "V");
        Add("/lpc/nct6687d/0/voltage/3", "+3.3V", Chip, "SuperIO", SensorKind.Voltage, 3.34f, "V");

        Add("/nzxt/krakenx3/0/temperature/0", "Liquid", Kraken, "Cooler", SensorKind.Temperature, _liquid, "°C");
        Add("/nvme/0/temperature/0", "Temperature", Ssd, "Storage", SensorKind.Temperature, 41 + 9 * load, "°C");
        Add("/nvme/0/load/0", "Used Space", Ssd, "Storage", SensorKind.Load, 61.4f, "%");
        Add("/ram/load/0", "Memory", Ram, "Memory", SensorKind.Load, 31 + 30 * load, "%");
        Add("/ram/data/0", "Memory Used", Ram, "Memory", SensorKind.Data, 9.9f + 9.6f * load, "GB");

        foreach (var f in Fans)
        {
            var d = _duty.GetValueOrDefault(f.id, 60);
            var rpm = d < f.stopBelow ? 0 : f.minRpm + (f.maxRpm - f.minRpm) * d / 100f + Random.Shared.Next(-15, 15);
            Add(f.id.Replace("/control/", "/fan/"), f.name, f.hw, f.type, SensorKind.FanRpm, rpm, "RPM");
            Add(f.id, f.name, f.hw, f.type, SensorKind.Control, d, "%");
        }
        Sensors = list;
    }

    public float? Read(string sensorId) => _values.TryGetValue(sensorId, out var v) ? v : null;
    public void SetControl(string controlId, float percent) => _duty[controlId] = Math.Clamp(percent, 0, 100);
    public void ReleaseControl(string controlId) => _duty.Remove(controlId);
    public void Dispose() { }
}

public sealed class SimulatedLighting : ILighting
{
    public Dictionary<int, Rgb> Colors { get; } = new();
    public bool Connected { get; private set; }
    public IReadOnlyList<LightDeviceInfo> Devices { get; } =
    [
        new(0, "Lian Li UNI HUB port 1", "Fans", 48, 48, 30),
        new(1, "Lian Li UNI HUB port 2", "Fans", 48, 48, 30),
        new(2, "Lian Li UNI HUB port 3", "Fans", 16, 16, 30),
        new(3, "NZXT Kraken", "Cooler", 9),
    ];
    public void TryConnect() => Connected = true;
    public void SetColor(int deviceIndex, Rgb color) => Colors[deviceIndex] = color;
    public int Frames { get; private set; }
    /// <summary>Device indexes that pretend to run effects on their own chip.</summary>
    public HashSet<int> NativeDevices { get; } = new();
    public List<(int Device, LightMode Mode)> Effects { get; } = new();
    public bool TrySetEffect(int deviceIndex, LightRule rule)
    {
        if (!NativeDevices.Contains(deviceIndex)) return false;
        Effects.Add((deviceIndex, rule.Mode));
        return true;
    }
    /// <summary>Device indexes that pretend to take a long time per frame, like a slow USB hub.</summary>
    public HashSet<int> SlowDevices { get; } = new();
    public void SetLeds(int deviceIndex, ReadOnlySpan<Rgb> leds)
    {
        if (SlowDevices.Contains(deviceIndex)) Thread.Sleep(25);
        Colors[deviceIndex] = leds[0];
        Frames++;
    }
    public void Dispose() { }
}
