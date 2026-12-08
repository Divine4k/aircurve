namespace Aircurve.Core;

public enum SensorKind { Temperature, FanRpm, Control, Load, Other }

/// <summary>One reading the hardware layer exposes. Ids are stable across restarts.</summary>
public sealed record SensorInfo(string Id, string Name, string Hardware, string HardwareType, SensorKind Kind, float? Value);

/// <summary>Something whose speed can be set, such as a fan header or a pump.</summary>
public sealed record ControlInfo(string Id, string Name, string Hardware, string HardwareType, string? RpmSensorId);

public sealed record LightDeviceInfo(int Index, string Name, string Type, int LedCount);

/// <summary>Sensors and fan controls. On Windows this is LibreHardwareMonitor.</summary>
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

/// <summary>RGB devices. On Windows this is the OpenRGB SDK server.</summary>
public interface ILighting : IDisposable
{
    bool Connected { get; }
    /// <summary>Connects if not connected. Must not throw.</summary>
    void TryConnect();
    IReadOnlyList<LightDeviceInfo> Devices { get; }
    void SetColor(int deviceIndex, Rgb color);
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
