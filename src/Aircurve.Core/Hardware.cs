namespace Aircurve.Core;

public enum SensorKind { Temperature, FanRpm, Control, Load, Voltage, Clock, Power, Current, Data, Other }

/// <summary>One reading the hardware layer exposes. Ids are stable across restarts.</summary>
public sealed record SensorInfo(
    string Id, string Name, string Hardware, string HardwareType, SensorKind Kind, float? Value,
    string Unit = "", float? Min = null, float? Max = null);

/// <summary>Something whose speed can be set, such as a fan header or a pump.</summary>
public sealed record ControlInfo(string Id, string Name, string Hardware, string HardwareType, string? RpmSensorId);

/// <summary>FrameLeds is how many LEDs can each show their own color; MaxFps is how often the device takes a new frame.</summary>
public sealed record LightDeviceInfo(int Index, string Name, string Type, int LedCount, int FrameLeds = 1, int MaxFps = 10);

/// <summary>Sensors and fan controls. On Windows: LibreHardwareMonitor plus Aircurve's own USB drivers.</summary>
public interface IHardware : IDisposable
{
    void Open();
    /// <summary>Refreshes every reading. Called once per control tick.</summary>
    void Update();
    IReadOnlyList<SensorInfo> Sensors { get; }
    IReadOnlyList<ControlInfo> Controls { get; }
    float? Read(string sensorId);
    void SetControl(string controlId, float percent);
    /// <summary>Hands the control back to the BIOS or device default.</summary>
    void ReleaseControl(string controlId);
}

/// <summary>All RGB devices Aircurve can drive, as one list.</summary>
public interface ILighting : IDisposable
{
    bool Connected { get; }
    /// <summary>Finds devices if none are found yet. Must not throw.</summary>
    void TryConnect();
    IReadOnlyList<LightDeviceInfo> Devices { get; }
    void SetColor(int deviceIndex, Rgb color);
    /// <summary>One color per LED. Devices that show a single color use the first.</summary>
    void SetLeds(int deviceIndex, ReadOnlySpan<Rgb> leds) => SetColor(deviceIndex, leds.Length > 0 ? leds[0] : Rgb.Black);
    /// <summary>Asks the device to run the effect by itself. False means it can't, so frames are sent instead.</summary>
    bool TrySetEffect(int deviceIndex, LightRule rule) => false;
}

/// <summary>One thing that shows one color, such as a Lian Li hub port or the Kraken pump head.</summary>
public interface ILightDevice
{
    string Name { get; }
    string Type { get; }
    int LedCount { get; }
    void SetColor(Rgb color);
    /// <summary>LEDs that can each show their own color. 1 means the whole device is one color.</summary>
    int FrameLeds => 1;
    int MaxFps => 10;
    void SetLeds(ReadOnlySpan<Rgb> leds) => SetColor(leds.Length > 0 ? leds[0] : Rgb.Black);
    /// <summary>
    /// Starts a moving effect that the device then animates on its own chip. That is as smooth as
    /// the maker's own software, where frames sent over USB can be too slow on some devices.
    /// </summary>
    bool TrySetEffect(LightRule rule) => false;
}

/// <summary>A driver that finds light devices of one kind.</summary>
public interface ILightProvider : IDisposable
{
    IEnumerable<ILightDevice> Discover();
}

public interface IProcessSource
{
    /// <summary>Running process names, lower case, without ".exe".</summary>
    IReadOnlySet<string> RunningProcessNames();
}

public sealed class SystemProcessSource : IProcessSource
{
    public IReadOnlySet<string> RunningProcessNames()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in System.Diagnostics.Process.GetProcesses())
        {
            try { set.Add(p.ProcessName); } catch { /* process exited */ }
            finally { p.Dispose(); }
        }
        return set;
    }
}

/// <summary>Several hardware sources shown as one. Each id belongs to the source that reported it.</summary>
public sealed class CompositeHardware(IEnumerable<IHardware> parts) : IHardware
{
    private readonly List<IHardware> _parts = parts.ToList();
    private Dictionary<string, IHardware> _owner = new();

    public IReadOnlyList<SensorInfo> Sensors { get; private set; } = [];
    public IReadOnlyList<ControlInfo> Controls { get; private set; } = [];
    public Action<IHardware, Exception>? OnError { get; set; }

    public void Open()
    {
        foreach (var p in _parts)
        {
            try { p.Open(); } catch (Exception e) { OnError?.Invoke(p, e); }
        }
        Rebuild();
    }

    public void Update()
    {
        foreach (var p in _parts)
        {
            try { p.Update(); } catch (Exception e) { OnError?.Invoke(p, e); }
        }
        Rebuild();
    }

    private void Rebuild()
    {
        var owner = new Dictionary<string, IHardware>();
        foreach (var p in _parts)
        {
            foreach (var s in p.Sensors) owner.TryAdd(s.Id, p);
            foreach (var c in p.Controls) owner.TryAdd(c.Id, p);
        }
        _owner = owner;
        Sensors = _parts.SelectMany(p => p.Sensors).ToList();
        Controls = _parts.SelectMany(p => p.Controls).ToList();
    }

    public float? Read(string sensorId) => _owner.TryGetValue(sensorId, out var p) ? p.Read(sensorId) : null;

    public void SetControl(string controlId, float percent)
    {
        if (!_owner.TryGetValue(controlId, out var p)) throw new InvalidOperationException($"control '{controlId}' not found");
        p.SetControl(controlId, percent);
    }

    public void ReleaseControl(string controlId)
    {
        if (_owner.TryGetValue(controlId, out var p)) p.ReleaseControl(controlId);
    }

    public void Dispose()
    {
        foreach (var p in _parts) p.Dispose();
    }
}

/// <summary>Lighting made of several drivers (Lian Li hub, Kraken, motherboard).</summary>
public sealed class ProviderLighting(IEnumerable<ILightProvider> providers) : ILighting
{
    private readonly List<ILightProvider> _providers = providers.ToList();
    private List<ILightDevice> _devices = new();

    private const int SlowBelowFps = 10;
    public Action<Exception>? OnError { get; set; }
    public bool Connected => _devices.Count > 0;
    public IReadOnlyList<LightDeviceInfo> Devices =>
        _devices.Select((d, i) => new LightDeviceInfo(i, d.Name, d.Type, d.LedCount, Math.Max(1, d.FrameLeds), d.MaxFps)).ToList();

    public void TryConnect()
    {
        var found = new List<ILightDevice>();
        foreach (var p in _providers)
        {
            try
            {
                // Slow parts get their own sender so they can't hold up the fast ones.
                foreach (var d in p.Discover()) found.Add(d.MaxFps <= SlowBelowFps ? new Devices.QueuedLight(d) : d);
            }
            catch (Exception e) { OnError?.Invoke(e); }
        }
        foreach (var old in _devices.OfType<IDisposable>()) old.Dispose();
        _devices = found;
    }

    public void SetColor(int deviceIndex, Rgb color)
    {
        if (deviceIndex >= 0 && deviceIndex < _devices.Count) _devices[deviceIndex].SetColor(color);
    }

    public void SetLeds(int deviceIndex, ReadOnlySpan<Rgb> leds)
    {
        if (deviceIndex >= 0 && deviceIndex < _devices.Count) _devices[deviceIndex].SetLeds(leds);
    }

    public bool TrySetEffect(int deviceIndex, LightRule rule) =>
        deviceIndex >= 0 && deviceIndex < _devices.Count && _devices[deviceIndex].TrySetEffect(rule);

    /// <summary>Forget every device so the next TryConnect finds them again (after a USB error).</summary>
    public void Reset() => _devices = new();

    public void Dispose()
    {
        foreach (var old in _devices.OfType<IDisposable>()) old.Dispose();
        foreach (var p in _providers) p.Dispose();
    }
}
