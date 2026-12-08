namespace Aircurve.Core;

/// <summary>
/// Pretend hardware shaped like Divine's PC (MSI board, Kraken pump, Lian Li hub on a header).
/// Used with --simulate to work on the app without touching real fans.
/// </summary>
public sealed class SimulatedHardware : IHardware
{
    private readonly Dictionary<string, float> _duty = new();
    private readonly Dictionary<string, float?> _values = new();
    private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
    private float _liquid = 30;

    private static readonly (string id, string name, string hw, string type, float maxRpm, float stopBelow)[] Fans =
    {
        ("/lpc/nct6687d/0/control/0", "CPU Fan", "Nuvoton NCT6687D", "SuperIO", 1900, 15),
        ("/lpc/nct6687d/0/control/1", "Pump Fan", "Nuvoton NCT6687D", "SuperIO", 2000, 15),
        ("/lpc/nct6687d/0/control/2", "System Fan #1", "Nuvoton NCT6687D", "SuperIO", 1500, 25),
        ("/lpc/nct6687d/0/control/3", "System Fan #2", "Nuvoton NCT6687D", "SuperIO", 1500, 25),
        ("/nzxt/krakenx3/0/control/0", "Pump", "NZXT Kraken X73", "Cooler", 2800, 0),
    };

    public IReadOnlyList<SensorInfo> Sensors { get; private set; } = [];
    public IReadOnlyList<ControlInfo> Controls { get; } =
        Fans.Select(f => new ControlInfo(f.id, f.name, f.hw, f.type, f.id.Replace("/control/", "/fan/"))).ToList();

    public void Open() => Update();

    public void Update()
    {
        var t = (float)(DateTimeOffset.UtcNow - _start).TotalSeconds;
        var load = 0.5f + 0.5f * MathF.Sin(t / 25f);           // slow swings from idle to load
        var cpu = 38 + 42 * load + 2 * MathF.Sin(t * 1.7f);
        var gpu = 34 + 36 * MathF.Max(0, MathF.Sin(t / 40f)) + MathF.Sin(t * 1.1f);
        _liquid += ((27 + 9 * load) - _liquid) * 0.02f;

        _values["/intelcpu/0/temperature/0"] = cpu;
        _values["/gpu-nvidia/0/temperature/0"] = gpu;
        _values["/nzxt/krakenx3/0/temperature/0"] = _liquid;
        _values["/lpc/nct6687d/0/temperature/0"] = 33 + 4 * load;
        foreach (var f in Fans)
        {
            var d = _duty.GetValueOrDefault(f.id, 60);
            _values[f.id] = d;
            _values[f.id.Replace("/control/", "/fan/")] = d < f.stopBelow ? 0 : f.maxRpm * (0.2f + 0.8f * d / 100f) + Random.Shared.Next(-15, 15);
        }

        var list = new List<SensorInfo>
        {
            new("/intelcpu/0/temperature/0", "CPU Package", "Intel Core i7-12700K", "Cpu", SensorKind.Temperature, cpu),
            new("/gpu-nvidia/0/temperature/0", "GPU Core", "NVIDIA GeForce RTX 3080", "GpuNvidia", SensorKind.Temperature, gpu),
            new("/nzxt/krakenx3/0/temperature/0", "Liquid", "NZXT Kraken X73", "Cooler", SensorKind.Temperature, _liquid),
            new("/lpc/nct6687d/0/temperature/0", "System", "Nuvoton NCT6687D", "SuperIO", SensorKind.Temperature, _values["/lpc/nct6687d/0/temperature/0"]),
        };
        foreach (var f in Fans)
        {
            list.Add(new(f.id.Replace("/control/", "/fan/"), f.name, f.hw, f.type, SensorKind.FanRpm, _values[f.id.Replace("/control/", "/fan/")]));
            list.Add(new(f.id, f.name, f.hw, f.type, SensorKind.Control, _values[f.id]));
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
        new(0, "Lian Li Uni Hub", "Cooler", 64),
        new(1, "NZXT Kraken X73", "Cooler", 24),
        new(2, "MSI MAG Z690 TOMAHAWK WIFI (MS-7D32)", "Motherboard", 6),
    ];
    public void TryConnect() => Connected = true;
    public void SetColor(int deviceIndex, Rgb color) => Colors[deviceIndex] = color;
    public void Dispose() { }
}
