namespace Aircurve.Core.Devices;

/// <summary>
/// Lian Li UNI HUB (the controller box for UNI FAN SL) over USB, with no L-Connect needed.
/// Gives each of the hub's 4 ports its own speed, an RPM reading and a lighting color.
///
/// The hub's commands are not published by Lian Li. They were worked out by the uni-sync,
/// liquidctl and OpenRGB projects; this is a fresh implementation of what they documented.
/// All reports use report id 0xE0.
/// </summary>
public sealed class LianLiUniHub(IHidBus bus, Func<LianLiSettings> settings, Action<string>? log = null, Action<TimeSpan>? sleep = null)
    : IHardware, ILightProvider
{
    public const int VendorId = 0x0CF2;
    /// <summary>0x7750 is the original UNI HUB, 0xA100 the same hub after a firmware update.</summary>
    public static readonly int[] ProductIds = [0x7750, 0xA100];
    public const int Ports = 4;
    public const string HardwareName = "Lian Li UNI HUB";
    public const string HardwareType = "FanHub";
    private const byte ReportId = 0xE0;
    private const int LedsPerFan = 16;
    private const int MaxLedsPerPort = 64;
    /// <summary>The slowest and fastest the hub will run a UNI FAN SL, in RPM.</summary>
    private const float MinRpm = 800, MaxRpm = 1900;
    /// <summary>Speed used when Aircurve lets go of a port, so fans never stay stuck on a slow speed.</summary>
    public const float ReleasePercent = 70;
    private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(10);

    private readonly Action<TimeSpan> _sleep = sleep ?? Thread.Sleep;
    private IHidDevice? _dev;
    private DateTimeOffset _lastAttempt = DateTimeOffset.MinValue;
    private readonly float?[] _rpm = new float?[Ports];
    private readonly float?[] _duty = new float?[Ports];
    private readonly bool[] _manual = new bool[Ports];
    private bool _lightsReady;
    private string _layout = "";

    public bool IsOpen => _dev != null;
    public IReadOnlyList<SensorInfo> Sensors { get; private set; } = [];
    public IReadOnlyList<ControlInfo> Controls { get; private set; } = [];

    private static string FanId(int port) => $"/lianli/unihub/0/fan/{port}";
    private static string ControlId(int port) => $"/lianli/unihub/0/control/{port}";
    private static bool TryPort(string id, string kind, out int port)
    {
        port = -1;
        var prefix = $"/lianli/unihub/0/{kind}/";
        return id.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(id.AsSpan(prefix.Length), out port) && port is >= 0 and < Ports;
    }

    public void Open() => TryOpen();

    private void TryOpen()
    {
        _lastAttempt = DateTimeOffset.UtcNow;
        var cfg = settings();
        if (!cfg.Enabled) return;
        try
        {
            var candidates = bus.Find(VendorId, ProductIds);
            // The hub shows up as more than one HID device. The right one accepts report 0xE0.
            var pick = candidates.FirstOrDefault(c => c.ReportIds.Contains(ReportId))
                       ?? candidates.OrderByDescending(c => c.MaxOutputLength).FirstOrDefault();
            if (pick == null) return;
            _dev = bus.Open(pick);
            _lightsReady = false;
            Array.Clear(_duty);
            Array.Clear(_manual);
            log?.Invoke($"Lian Li UNI HUB found ({pick.Product}, product id {pick.ProductId:X4}).");
            ApplyLayout(cfg);
        }
        catch (Exception e)
        {
            log?.Invoke($"Lian Li UNI HUB could not be opened: {e.Message}");
            Drop();
        }
    }

    /// <summary>Tells the hub which ports Aircurve drives and which follow the motherboard header.</summary>
    private void ApplyLayout(LianLiSettings cfg)
    {
        for (var port = 0; port < Ports; port++)
        {
            var manual = cfg.FansPerPort[port] > 0 && !cfg.FollowMotherboard[port];
            SetPortMode(port, manual);
            _manual[port] = manual;
        }
        _layout = LayoutKey(cfg);
        RebuildLists(cfg);
    }

    private static string LayoutKey(LianLiSettings c) => $"{c.Enabled}|{string.Join(",", c.FansPerPort)}|{string.Join(",", c.FollowMotherboard)}";

    private void SetPortMode(int port, bool manual)
    {
        // High four bits pick the port, low four bits say "follow the motherboard PWM signal".
        var b = (byte)(0x10 << port);
        if (!manual) b |= (byte)(0x01 << port);
        Send([ReportId, 0x10, 0x31, b], pauseMs: 200);
    }

    public void Update()
    {
        var cfg = settings();
        if (_dev == null)
        {
            if (cfg.Enabled && DateTimeOffset.UtcNow - _lastAttempt >= RetryEvery) TryOpen();
            if (_dev == null) { RebuildLists(cfg); return; }
        }
        if (!cfg.Enabled) { Drop(); RebuildLists(cfg); return; }
        try
        {
            if (LayoutKey(cfg) != _layout) { ApplyLayout(cfg); _lightsReady = false; }
            // One input report holds all four speeds: two bytes each, high byte first, after the report id.
            var report = _dev!.GetInputReport(ReportId);
            for (var port = 0; port < Ports; port++)
            {
                var i = 1 + port * 2;
                _rpm[port] = report.Length >= i + 2 ? (report[i] << 8) | report[i + 1] : null;
            }
        }
        catch (Exception e)
        {
            log?.Invoke($"Lian Li UNI HUB stopped answering: {e.Message}");
            Drop();
        }
        RebuildLists(cfg);
    }

    private void RebuildLists(LianLiSettings cfg)
    {
        if (_dev == null) { Sensors = []; Controls = []; return; }
        var sensors = new List<SensorInfo>();
        var controls = new List<ControlInfo>();
        for (var port = 0; port < Ports; port++)
        {
            if (cfg.FansPerPort[port] <= 0) continue;
            var name = $"Port {port + 1}";
            sensors.Add(new SensorInfo(FanId(port), name, HardwareName, HardwareType, SensorKind.FanRpm, _rpm[port], "RPM"));
            if (cfg.FollowMotherboard[port]) continue;
            sensors.Add(new SensorInfo(ControlId(port), name, HardwareName, HardwareType, SensorKind.Control, _duty[port], "%"));
            controls.Add(new ControlInfo(ControlId(port), name, HardwareName, HardwareType, FanId(port)));
        }
        Sensors = sensors;
        Controls = controls;
    }

    public float? Read(string sensorId)
    {
        if (_dev == null) return null;
        if (TryPort(sensorId, "fan", out var p)) return _rpm[p];
        if (TryPort(sensorId, "control", out p)) return _duty[p];
        return null;
    }

    /// <summary>The byte the hub wants for a speed: target RPM divided by 19.</summary>
    public static byte SpeedByte(float percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        return (byte)((MinRpm + (MaxRpm - MinRpm) * percent / 100f) / 19f);
    }

    public void SetControl(string controlId, float percent)
    {
        if (!TryPort(controlId, "control", out var port)) throw new InvalidOperationException($"control '{controlId}' not found");
        if (_dev == null) throw new InvalidOperationException("the Lian Li hub is not connected");
        percent = Math.Clamp(percent, 0, 100);
        // The hub remembers the speed, so only talk to it when the speed really changes.
        if (_manual[port] && _duty[port] is { } last && Math.Abs(last - percent) < 1f) return;
        try
        {
            if (!_manual[port]) { SetPortMode(port, manual: true); _manual[port] = true; }
            Send([ReportId, (byte)(0x20 + port), 0x00, SpeedByte(percent)], pauseMs: 50);
            _duty[port] = percent;
        }
        catch
        {
            Drop();
            throw;
        }
    }

    public void ReleaseControl(string controlId)
    {
        if (_dev == null || !TryPort(controlId, "control", out var port)) return;
        try
        {
            Send([ReportId, (byte)(0x20 + port), 0x00, SpeedByte(ReleasePercent)], pauseMs: 50);
            _duty[port] = ReleasePercent;
        }
        catch { Drop(); }
    }

    // ----- lighting -----

    public IEnumerable<ILightDevice> Discover()
    {
        if (_dev == null) yield break;
        var cfg = settings();
        for (var port = 0; port < Ports; port++)
            if (cfg.FansPerPort[port] > 0) yield return new PortLight(this, port, cfg.FansPerPort[port]);
    }

    private void PrepareLights()
    {
        var cfg = settings();
        // Hub controls the LEDs itself instead of copying the motherboard's ARGB header.
        Send([ReportId, 0x10, 0x30, 0x00, 0x00, 0x00, 0x00], pauseMs: 20);
        for (var port = 0; port < Ports; port++)
            if (cfg.FansPerPort[port] > 0)
                Send([ReportId, 0x10, 0x32, (byte)(0x10 * port + cfg.FansPerPort[port])], pauseMs: 5);
        // Each port shows its own color (no merged effect across ports).
        Send([ReportId, 0x10, 0x34], pauseMs: 5);
        _lightsReady = true;
    }

    private void SetPortColor(int port, int fans, Rgb color)
    {
        if (_dev == null) throw new InvalidOperationException("the Lian Li hub is not connected");
        try
        {
            if (!_lightsReady) PrepareLights();
            var packet = new byte[2 + MaxLedsPerPort * 3];
            packet[0] = ReportId;
            packet[1] = (byte)(0x30 + port);
            for (var led = 0; led < Math.Min(fans, 4) * LedsPerFan; led++)
            {
                // The hub wants red, blue, green.
                packet[2 + led * 3] = color.R;
                packet[3 + led * 3] = color.B;
                packet[4 + led * 3] = color.G;
            }
            Send(packet, pauseMs: 5);
            // Static color, full brightness.
            Send([ReportId, (byte)(0x10 + port), 0x01, 0x02, 0x00, 0x00], pauseMs: 5);
        }
        catch
        {
            Drop();
            throw;
        }
    }

    private void Send(byte[] report, int pauseMs)
    {
        _dev!.Write(report);
        _sleep(TimeSpan.FromMilliseconds(pauseMs));
    }

    private void Drop()
    {
        try { _dev?.Dispose(); } catch { /* already gone */ }
        _dev = null;
        _lightsReady = false;
        Array.Clear(_rpm);
        Array.Clear(_duty);
        Array.Clear(_manual);
    }

    public void Dispose() => Drop();

    private sealed class PortLight(LianLiUniHub hub, int port, int fans) : ILightDevice
    {
        public string Name => $"Lian Li UNI HUB port {port + 1}";
        public string Type => "Fans";
        public int LedCount => fans * LedsPerFan;
        public void SetColor(Rgb color) => hub.SetPortColor(port, fans, color);
    }
}
