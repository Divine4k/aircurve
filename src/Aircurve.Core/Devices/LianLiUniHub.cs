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

    /// <summary>One hub generation: its fan-mode command, how it counts speed, and where RPM sits in its report.</summary>
    public sealed record Model(string Name, byte ModeCommand, float MinRpm, float MaxRpm, float RpmPerStep, int RpmOffset, LightKind Lights, int MaxFans = 4);
    public enum LightKind { None, Sl, V2 }

    private static readonly Model Sl = new("UNI HUB SL", 0x31, 800, 1900, 19, 1, LightKind.Sl);
    private static readonly Model Al = new("UNI HUB AL", 0x42, 800, 1900, 19, 1, LightKind.None);
    private static readonly Model SlInfinity = new("UNI HUB SL-Infinity", 0x62, 200, 2100, 21, 1, LightKind.None);
    private static readonly Model V2 = new("UNI HUB SL/AL V2", 0x62, 250, 2000, 20, 2, LightKind.V2, MaxFans: 6);

    /// <summary>Every UNI HUB by USB product id. 0x7750 is the first SL hub, 0xA100 the same after a firmware update.</summary>
    public static readonly IReadOnlyDictionary<int, Model> Models = new Dictionary<int, Model>
    {
        [0x7750] = Sl, [0xA100] = Sl, [0xA101] = Al, [0xA102] = SlInfinity, [0xA103] = V2, [0xA104] = V2, [0xA105] = V2,
    };
    public static readonly int[] ProductIds = Models.Keys.ToArray();
    public const int Ports = 4;
    public const string HardwareName = "Lian Li UNI HUB";
    public const string HardwareType = "FanHub";
    private const byte ReportId = 0xE0;
    private const int LedsPerFan = 16;
    /// <summary>Speed used when Aircurve lets go of a port, so fans never stay stuck on a slow speed.</summary>
    public const float ReleasePercent = 70;
    private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FanCountEvery = TimeSpan.FromSeconds(2);
    /// <summary>How often fan speeds are read. Tests set this to zero.</summary>
    public TimeSpan RpmEvery { get; set; } = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SlowRpmEvery = TimeSpan.FromSeconds(10);
    /// <summary>How long the last fan speed read took.</summary>
    public int RpmReadMs { get; private set; }

    private readonly Action<TimeSpan> _sleep = sleep ?? PreciseSleep;

    /// <summary>
    /// Windows rounds a short Thread.Sleep up to its timer tick, which can be 15 ms. Two of those per
    /// port and frame made lighting crawl, so short pauses are waited out exactly instead.
    /// </summary>
    private static void PreciseSleep(TimeSpan time)
    {
        if (time <= TimeSpan.Zero) return;
        if (time > TimeSpan.FromMilliseconds(3)) { Thread.Sleep(time); return; }
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (System.Diagnostics.Stopwatch.GetElapsedTime(started) < time) Thread.SpinWait(50);
    }

    /// <summary>How long the last color packet and the last "show it" packet took to send, for the status line.</summary>
    public double ColorWriteMs { get; private set; }
    public double CommitWriteMs { get; private set; }
    public string LightTiming => _dev == null || ColorWriteMs == 0 ? "" :
        $" Lighting: colors take {ColorWriteMs:0.#} ms and showing them {CommitWriteMs:0.#} ms per port.";
    // Fan speeds and lighting frames come from different threads and share one USB device.
    private readonly object _sync = new();
    private readonly DateTimeOffset[] _fanCountSent = new DateTimeOffset[Ports];
    private IHidDevice? _dev;
    private DateTimeOffset _lastAttempt = DateTimeOffset.MinValue;
    private readonly float?[] _rpm = new float?[Ports];
    private readonly float?[] _duty = new float?[Ports];
    private readonly bool[] _manual = new bool[Ports];
    private bool _lightsReady;
    private bool _copiesMotherboard;
    private string _layout = "";
    private Model _model = Sl;
    private int _rpmFailures;
    private DateTimeOffset _rpmRetryAt = DateTimeOffset.MinValue;

    /// <summary>What the driver is doing, in words, for the Settings page.</summary>
    public string Status { get; private set; } = "Not looked for yet.";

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

    public void Open() { lock (_sync) OpenCore(); }

    private void OpenCore() => TryOpen();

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
            if (pick == null)
            {
                Status = "No UNI HUB found on USB. Check that L-Connect is closed and the hub's USB cable is plugged into the motherboard.";
                return;
            }
            _model = Models[pick.ProductId];
            _dev = bus.Open(pick);
            _rpmFailures = 0;
            _rpmRetryAt = DateTimeOffset.MinValue;
            Status = $"Connected: {_model.Name} ({pick.Product}).";
            _lightsReady = false;
            _copiesMotherboard = false;
            Array.Clear(_duty);
            Array.Clear(_manual);
            log?.Invoke($"Lian Li UNI HUB found ({pick.Product}, product id {pick.ProductId:X4}).");
            ApplyLayout(cfg);
        }
        catch (Exception e)
        {
            log?.Invoke($"Lian Li UNI HUB could not be opened: {e.Message}");
            Drop();
            Status = $"Found the hub but could not open it: {e.Message}";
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
        Send([ReportId, 0x10, _model.ModeCommand, b], pauseMs: 200);
    }

    public void Update() { lock (_sync) UpdateCore(); }

    private void UpdateCore()
    {
        var cfg = settings();
        if (_dev == null)
        {
            if (cfg.Enabled && DateTimeOffset.UtcNow - _lastAttempt >= RetryEvery) TryOpen();
            if (_dev == null) { RebuildLists(cfg); return; }
        }
        if (!cfg.Enabled) { Drop(); Status = "Turned off in Settings."; RebuildLists(cfg); return; }
        try
        {
            if (LayoutKey(cfg) != _layout) { ApplyLayout(cfg); _lightsReady = false; }
            if (_model.Lights == LightKind.V2 && cfg.LightsThroughMotherboard != _copiesMotherboard)
            {
                // 1: the fans show whatever arrives on the hub's cable from a motherboard RGB header.
                // 0 (sent again by PrepareLights) puts the hub back in charge.
                if (cfg.LightsThroughMotherboard) Send([ReportId, 0x10, 0x61, 0x01, 0x00, 0x00, 0x00], pauseMs: 20);
                _copiesMotherboard = cfg.LightsThroughMotherboard;
                _lightsReady = false;
            }
        }
        catch (Exception e)
        {
            log?.Invoke($"Lian Li UNI HUB stopped answering: {e.Message}");
            Drop();
            Status = $"The hub stopped answering: {e.Message}";
            RebuildLists(cfg);
            return;
        }
        ReadRpm();
        RebuildLists(cfg);
    }

    /// <summary>
    /// Reads the four speeds. A hub that won't report speed can still be controlled, so a
    /// failure here only blanks the RPM numbers; it doesn't disconnect the hub.
    /// </summary>
    private void ReadRpm()
    {
        if (DateTimeOffset.UtcNow < _rpmRetryAt) return;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            // One input report holds all four speeds: two bytes each, high byte first.
            var report = _dev!.GetInputReport(ReportId);
            for (var port = 0; port < Ports; port++)
            {
                var i = _model.RpmOffset + port * 2;
                _rpm[port] = report.Length >= i + 2 ? (report[i] << 8) | report[i + 1] : null;
            }
            if (_rpmFailures > 0) Status = $"Connected: {_model.Name}.";
            _rpmFailures = 0;
            // Asking for the speeds keeps the hub busy, and lighting has to wait meanwhile. Fan speed
            // changes slowly, so it is asked for every couple of seconds, and rarely on a hub that is slow to answer.
            RpmReadMs = (int)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            _rpmRetryAt = DateTimeOffset.UtcNow + (RpmReadMs > 40 ? SlowRpmEvery : RpmEvery);
        }
        catch (Exception e)
        {
            Array.Clear(_rpm);
            if (++_rpmFailures == 3)
            {
                log?.Invoke($"Lian Li UNI HUB won't report fan speeds: {e.Message}");
                Status = $"Connected: {_model.Name}. Speed control works, but the hub won't report RPM ({e.Message}).";
            }
            // Don't hammer a hub that keeps refusing.
            if (_rpmFailures >= 3) _rpmRetryAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        }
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

    /// <summary>The byte the hub wants for a speed: the target RPM in the model's own steps.</summary>
    public static byte SpeedByte(Model model, float percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        return (byte)((model.MinRpm + (model.MaxRpm - model.MinRpm) * percent / 100f) / model.RpmPerStep);
    }

    public static byte SpeedByte(float percent) => SpeedByte(Sl, percent);

    public void SetControl(string controlId, float percent) { lock (_sync) SetControlCore(controlId, percent); }

    private void SetControlCore(string controlId, float percent)
    {
        if (!TryPort(controlId, "control", out var port)) throw new InvalidOperationException($"control '{controlId}' not found");
        if (_dev == null) throw new InvalidOperationException("the Lian Li hub is not connected");
        percent = Math.Clamp(percent, 0, 100);
        // The hub remembers the speed, so only talk to it when the speed really changes.
        if (_manual[port] && _duty[port] is { } last && Math.Abs(last - percent) < 1f) return;
        try
        {
            if (!_manual[port]) { SetPortMode(port, manual: true); _manual[port] = true; }
            // Exactly 0 asks for 0 RPM. Whether the fans really stop is up to the hub; if not they stay at their slowest.
            Send([ReportId, (byte)(0x20 + port), 0x00, percent <= 0 ? (byte)0 : SpeedByte(_model, percent)], pauseMs: 50);
            _duty[port] = percent;
        }
        catch (Exception e)
        {
            Drop();
            Status = $"The hub stopped answering: {e.Message}";
            throw;
        }
    }

    public void ReleaseControl(string controlId) { lock (_sync) ReleaseControlCore(controlId); }

    private void ReleaseControlCore(string controlId)
    {
        if (_dev == null || !TryPort(controlId, "control", out var port)) return;
        try
        {
            Send([ReportId, (byte)(0x20 + port), 0x00, SpeedByte(_model, ReleasePercent)], pauseMs: 50);
            _duty[port] = ReleasePercent;
        }
        catch { Drop(); }
    }

    // ----- lighting -----

    public IEnumerable<ILightDevice> Discover() { lock (_sync) return DiscoverCore().ToList(); }

    private IEnumerable<ILightDevice> DiscoverCore()
    {
        // Lighting commands are known for the SL and the V2 hubs.
        if (_dev == null || _model.Lights == LightKind.None) yield break;
        var cfg = settings();
        // The motherboard lights the fans in this mode, so the hub offers nothing to light.
        if (cfg.LightsThroughMotherboard && _model.Lights == LightKind.V2) yield break;
        for (var port = 0; port < Ports; port++)
            if (cfg.FansPerPort[port] > 0) yield return new PortLight(this, port, Math.Min(cfg.FansPerPort[port], _model.MaxFans));
    }

    private void PrepareLights()
    {
        var cfg = settings();
        if (_model.Lights == LightKind.V2)
        {
            // Hub controls the LEDs itself instead of copying the motherboard's ARGB header.
            Send([ReportId, 0x10, 0x61, 0x00, 0x00, 0x00, 0x00], pauseMs: 20);
        }
        else
        {
            Send([ReportId, 0x10, 0x30, 0x00, 0x00, 0x00, 0x00], pauseMs: 20);
            for (var port = 0; port < Ports; port++)
                if (cfg.FansPerPort[port] > 0)
                    Send([ReportId, 0x10, 0x32, (byte)(0x10 * port + Math.Min(cfg.FansPerPort[port], _model.MaxFans))], pauseMs: 5);
            // Each port shows its own color (no merged effect across ports).
            Send([ReportId, 0x10, 0x34], pauseMs: 5);
        }
        _lightsReady = true;
    }

    private void SetPortColor(int port, int fans, Rgb color)
    {
        Span<Rgb> leds = stackalloc Rgb[fans * LedsPerFan];
        leds.Fill(color);
        SetPortLeds(port, leds);
    }

    /// <summary>The color packet for one port: report id, port, then red, blue, green per LED.</summary>
    public static byte[] ColorPacket(Model model, int port, ReadOnlySpan<Rgb> leds)
    {
        var max = model.MaxFans * LedsPerFan;
        var packet = new byte[2 + max * 3];
        packet[0] = ReportId;
        packet[1] = (byte)(0x30 + port);
        for (var led = 0; led < Math.Min(leds.Length, max); led++)
        {
            var c = leds[led];
            // Lian Li's own limit for the V2 fans: near-white at full power overheats the LEDs.
            var sum = c.R + c.G + c.B;
            var k = model.Lights == LightKind.V2 && sum > 460 ? 460f / sum : 1f;
            packet[2 + led * 3] = (byte)(c.R * k);
            packet[3 + led * 3] = (byte)(c.B * k);
            packet[4 + led * 3] = (byte)(c.G * k);
        }
        return packet;
    }

    private void SetPortLeds(int port, ReadOnlySpan<Rgb> leds) { lock (_sync) SetPortLedsCore(port, leds); }

    private void SetPortLedsCore(int port, ReadOnlySpan<Rgb> leds)
    {
        if (_dev == null) throw new InvalidOperationException("the Lian Li hub is not connected");
        try
        {
            if (!_lightsReady) PrepareLights();
            if (_model.Lights == LightKind.V2)
            {
                // The V2 hub only takes a new set of colors after this "new frame" packet, which also says
                // how many fans they are for. Sending it just now and then left the fans frozen on one
                // frame in between (seen on a real hub), so it goes out before every frame.
                var fans = Math.Clamp((leds.Length + LedsPerFan - 1) / LedsPerFan, 1, _model.MaxFans);
                Send([ReportId, 0x10, 0x60, (byte)((port << 4) + fans)], pauseMs: 1);
                _fanCountSent[port] = DateTimeOffset.UtcNow;
            }
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            // On a real hub the frames looked best with the waiting time here, between the colors and
            // the "show" packet, and laggy with it after "show".
            Send(ColorPacket(_model, port, leds), pauseMs: FramePauseMs);
            var t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            // Static color, full brightness.
            Send([ReportId, (byte)(0x10 + port), 0x01, 0x02, 0x00, 0x00], pauseMs: 1);
            ColorWriteMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
            CommitWriteMs = System.Diagnostics.Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
        }
        catch
        {
            Drop();
            throw;
        }
    }

    /// <summary>The hub's own effect number for one of Aircurve's moving effects, or 0 when it has none.</summary>
    public static byte V2EffectCode(LightMode mode) => mode switch
    {
        LightMode.Breathing => 0x02,
        LightMode.Spectrum => 0x04,   // every LED the same color, cycling
        LightMode.Gradient => 0x23,   // the hub's "color cycle" with up to three colors
        // The hub's own rainbow and meteor did not behave on a real SL V2 hub (no movement, mismatched
        // fans), so those two are drawn by Aircurve and sent as colors instead.
        _ => 0,
    };

    /// <summary>The hub takes five speed steps and five brightness steps, in its own odd numbering.</summary>
    public static byte V2SpeedCode(int speed) => speed switch { < 13 => 0x02, < 38 => 0x01, < 63 => 0x00, < 88 => 0xFF, _ => 0xFE };
    public static byte V2BrightnessCode(int brightness) => brightness switch { >= 88 => 0x00, >= 63 => 0x01, >= 38 => 0x02, >= 13 => 0x03, _ => 0x08 };

    private bool SetPortEffect(int port, int fans, LightRule rule)
    {
        lock (_sync)
        {
            if (_dev == null) throw new InvalidOperationException("the Lian Li hub is not connected");
            var code = _model.Lights == LightKind.V2 ? V2EffectCode(rule.Mode) : (byte)0;
            if (code == 0) return false;
            try
            {
                if (!_lightsReady) PrepareLights();
                // The hub can drop a command that arrives right behind a burst of color packets, so it
                // gets a short quiet moment first and unhurried packets after.
                _sleep(TimeSpan.FromMilliseconds(30));
                Send([ReportId, 0x10, 0x60, (byte)((port << 4) + fans)], pauseMs: 8);
                _fanCountSent[port] = DateTimeOffset.UtcNow;

                var baseColor = Rgb.TryParse(rule.Color, out var c) ? c : Rgb.Black;
                Span<Rgb> leds = stackalloc Rgb[fans * LedsPerFan];
                if (rule.Mode == LightMode.Gradient)
                {
                    // Effects with several colors read them as groups of four from the start of the data.
                    var palette = rule.Colors.Select(x => Rgb.TryParse(x, out var p) ? p : Rgb.Black).Take(3).ToList();
                    if (palette.Count == 0) palette.Add(baseColor);
                    for (var i = 0; i < Math.Min(leds.Length, 24); i++)
                        leds[i] = i % 4 < 3 ? palette[i % 4 % palette.Count] : Rgb.Black;
                }
                else leds.Fill(baseColor);
                Send(ColorPacket(_model, port, leds), pauseMs: 8);
                Send([ReportId, (byte)(0x10 + port), code, V2SpeedCode(rule.Speed), (byte)(rule.Reverse ? 1 : 0), V2BrightnessCode(rule.Brightness)], pauseMs: 8);
                return true;
            }
            catch
            {
                Drop();
                throw;
            }
        }
    }

    /// <summary>Pause after a frame's color packet, before it is shown.</summary>
    private const int FramePauseMs = 12;

    public sealed record LightTestResult(bool Ok, string Message, double UpdatesPerSecond);

    /// <summary>
    /// Plays a rainbow across the fans for a few seconds and reports how many full updates per second
    /// got out. Every frame is the hub's full sequence (new frame, colors, show); the four tests differ
    /// in which packet is followed by a long pause. The hub cannot say whether it showed
    /// them, so the person watching the fans is the judge of which looks smooth.
    /// </summary>
    public LightTestResult RunLightTest(int variant, double seconds = 6)
    {
        lock (_sync)
        {
            if (_dev == null) return new(false, "The fan hub is not connected.", 0);
            if (_model.Lights != LightKind.V2) return new(false, "This test is only for the SL V2 hub.", 0);
            // A real hub was smoother when a fan group's own three packets had time between them, and
            // laggy when the time came after the last one. So: give each group that time for free by
            // sending the other groups in between (1, 2), or wait less (3), or drop the third packet (2, 4).
            var interleave = variant is 1 or 2;
            var showOnce = variant is 2 or 4;
            var cfg = settings();
            var ports = Enumerable.Range(0, Ports).Where(p => cfg.FansPerPort[p] > 0).ToList();
            if (ports.Count == 0) return new(false, "No fan groups are set up on the hub.", 0);
            try
            {
                PrepareLights();
                _sleep(TimeSpan.FromMilliseconds(30));
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                var frames = 0;
                while (System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds < seconds)
                {
                    var t = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
                    var colors = ports.Select(port =>
                    {
                        var fans = Math.Min(cfg.FansPerPort[port], _model.MaxFans);
                        var leds = new Rgb[fans * LedsPerFan];
                        for (var i = 0; i < leds.Length; i++) leds[i] = LightEffects.Hue((double)i / leds.Length + t * 0.4);
                        return (port, fans, packet: ColorPacket(_model, port, leds));
                    }).ToList();
                    var show = !showOnce || frames == 0;
                    if (interleave)
                    {
                        foreach (var c in colors) Send([ReportId, 0x10, 0x60, (byte)((c.port << 4) + c.fans)], 1);
                        foreach (var c in colors) Send(c.packet, 1);
                        if (show) foreach (var c in colors) Send([ReportId, (byte)(0x10 + c.port), 0x01, 0x02, 0x00, 0x00], 1);
                    }
                    else
                    {
                        foreach (var c in colors)
                        {
                            Send([ReportId, 0x10, 0x60, (byte)((c.port << 4) + c.fans)], 5);
                            Send(c.packet, show ? 5 : 1);
                            if (show) Send([ReportId, (byte)(0x10 + c.port), 0x01, 0x02, 0x00, 0x00], 1);
                        }
                    }
                    frames++;
                }
                var fps = frames / System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
                return new(true, $"{fps:0} updates per second were sent.", fps);
            }
            catch (Exception e)
            {
                return new(false, $"The hub refused this ({e.Message}).", 0);
            }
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
        Array.Clear(_fanCountSent);
        Array.Clear(_rpm);
        Array.Clear(_duty);
        Array.Clear(_manual);
    }

    public void Dispose() { lock (_sync) Drop(); }

    private sealed class PortLight(LianLiUniHub hub, int port, int fans) : ILightDevice
    {
        public string Name => $"Lian Li UNI HUB port {port + 1}";
        public string Type => "Fans";
        public int LedCount => fans * LedsPerFan;
        public int FrameLeds => fans * LedsPerFan;
        public int MaxFps => 30;
        public void SetColor(Rgb color) => hub.SetPortColor(port, fans, color);
        public void SetLeds(ReadOnlySpan<Rgb> leds) => hub.SetPortLeds(port, leds);
        public bool TrySetEffect(LightRule rule) => hub.SetPortEffect(port, fans, rule);
    }
}
