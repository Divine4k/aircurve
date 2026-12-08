using Aircurve.Core;
using LibreHardwareMonitor.Hardware;
using IHardware = Aircurve.Core.IHardware;
using LhmDevice = LibreHardwareMonitor.Hardware.IHardware;

namespace Aircurve.Service.Hardware;

/// <summary>
/// Sensors and fan controls through LibreHardwareMonitor. Covers the motherboard's Super I/O chip
/// (Nuvoton NCT6687D on MSI Z690 boards), CPU, GPU and USB coolers such as the NZXT Kraken.
/// Needs administrator rights and the PawnIO driver.
/// </summary>
public sealed class LhmHardware(ILogger<LhmHardware> log) : IHardware
{
    private readonly Computer _computer = new()
    {
        IsCpuEnabled = true,
        IsGpuEnabled = true,
        IsMotherboardEnabled = true,
        IsControllerEnabled = true,   // NZXT Kraken and other USB coolers
        IsStorageEnabled = true,
        IsMemoryEnabled = true,
        IsPsuEnabled = true,
    };
    private const long SlowEveryMs = 15_000;
    private long _slowReadAt = -SlowEveryMs;
    private readonly Dictionary<string, ISensor> _byId = new();
    private IReadOnlyList<SensorInfo> _sensors = [];
    private IReadOnlyList<ControlInfo> _controls = [];

    public IReadOnlyList<SensorInfo> Sensors => _sensors;
    public IReadOnlyList<ControlInfo> Controls => _controls;

    public void Open()
    {
        _computer.Open();
        Update();
        foreach (var hw in AllHardware())
            log.LogInformation("Found {Type} '{Name}' with {Count} sensors", hw.HardwareType, hw.Name, hw.Sensors.Length);
        if (_controls.Count == 0)
            log.LogWarning("No fan controls found. Is the PawnIO driver installed and is the service running as administrator?");
    }

    public void Update()
    {
        var sensors = new List<SensorInfo>();
        var controls = new List<ControlInfo>();
        _byId.Clear();
        // Drives and memory sticks change slowly and are costly to ask (a SMART query, a bus read), and asking a
        // hard disk every second can keep it from spinning down. They are read every 15 seconds; everything
        // that fans depend on is read every time.
        var slowToo = Environment.TickCount64 - _slowReadAt >= SlowEveryMs;
        if (slowToo) _slowReadAt = Environment.TickCount64;
        foreach (var hw in AllHardware())
        {
            if (slowToo || hw.HardwareType is not (HardwareType.Storage or HardwareType.Memory)) hw.Update();
            foreach (var s in hw.Sensors)
            {
                var id = s.Identifier.ToString();
                _byId[id] = s;
                var (kind, unit) = s.SensorType switch
                {
                    SensorType.Temperature => (SensorKind.Temperature, "°C"),
                    SensorType.Fan => (SensorKind.FanRpm, "RPM"),
                    SensorType.Control => (SensorKind.Control, "%"),
                    SensorType.Load => (SensorKind.Load, "%"),
                    SensorType.Voltage => (SensorKind.Voltage, "V"),
                    SensorType.Clock => (SensorKind.Clock, "MHz"),
                    SensorType.Power => (SensorKind.Power, "W"),
                    SensorType.Current => (SensorKind.Current, "A"),
                    SensorType.Data => (SensorKind.Data, "GB"),
                    SensorType.SmallData => (SensorKind.Data, "MB"),
                    _ => (SensorKind.Other, ""),
                };
                if (kind == SensorKind.Other) continue;
                sensors.Add(new SensorInfo(id, s.Name, hw.Name, hw.HardwareType.ToString(), kind, s.Value, unit));
                if (kind == SensorKind.Control && s.Control != null)
                {
                    var rpm = hw.Sensors.FirstOrDefault(f => f.SensorType == SensorType.Fan && f.Index == s.Index);
                    controls.Add(new ControlInfo(id, s.Name, hw.Name, hw.HardwareType.ToString(), rpm?.Identifier.ToString()));
                }
            }
        }
        _sensors = sensors;
        _controls = controls;
    }

    // Sub-hardware (like the Super I/O chip under the motherboard) must be updated too.
    private IEnumerable<LhmDevice> AllHardware()
    {
        foreach (var hw in _computer.Hardware)
        {
            yield return hw;
            foreach (var sub in hw.SubHardware) yield return sub;
        }
    }

    public float? Read(string sensorId) => _byId.TryGetValue(sensorId, out var s) ? s.Value : null;

    public void SetControl(string controlId, float percent)
    {
        if (!_byId.TryGetValue(controlId, out var s) || s.Control == null)
            throw new InvalidOperationException($"control '{controlId}' not found");
        s.Control.SetSoftware(Math.Clamp(percent, 0, 100));
    }

    public void ReleaseControl(string controlId)
    {
        if (_byId.TryGetValue(controlId, out var s)) s.Control?.SetDefault();
    }

    public void Dispose() => _computer.Close();
}
