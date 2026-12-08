using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aircurve.Core;

public enum MixMode { Max, Min, Average }
public enum LightMode
{
    Static, Temperature, Off, Breathing, Spectrum, Rainbow, Gradient, Comet, Scene,
    Pulse, Strobe, ColorShift, Wave, Chase, Bounce, Spinner, Wipe, Twinkle, Confetti, Fire, Aurora, Lightning, Police, Candle, MeteorRain, RainbowComet,
}
/// <summary>Whether a moving effect runs around each part by itself or sweeps across the whole case.</summary>
public enum LightSpread { Part, Build }
public enum LightDirection { LeftToRight, BottomToTop, BackToFront, FromCenter }
public enum LayoutAxis { X, Y, Z }

/// <summary>Where one lit part sits in the case, as placed in the layout view. Positions run 0 to 1.</summary>
public sealed class LayoutPart
{
    /// <summary>Part of the device name.</summary>
    public string Device { get; set; } = "";
    public double X { get; set; } = 0.5;
    public double Y { get; set; } = 0.5;
    public double Z { get; set; } = 0.5;
    /// <summary>The direction the part looks: for a fan, the way the air goes.</summary>
    public LayoutAxis Facing { get; set; } = LayoutAxis.Z;
    /// <summary>The direction a row of fans or LEDs runs.</summary>
    public LayoutAxis Along { get; set; } = LayoutAxis.X;
    /// <summary>The first fan or LED is at the other end.</summary>
    public bool Flip { get; set; }
    /// <summary>For a second group showing the same lights (fan groups mirror each other): how many fans it has. 0 means all.</summary>
    public int Count { get; set; }
}

public sealed class AircurveConfig
{
    /// <summary>Raised when a newer Aircurve needs to tidy an older config once.</summary>
    public int Version { get; set; }
    public int PollIntervalMs { get; set; } = 1000;
    /// <summary>Any emergency sensor at or above this sends every fan to 100%.</summary>
    public float EmergencyTemperature { get; set; } = 90;
    public List<string> EmergencySensors { get; set; } = new();
    /// <summary>Named virtual sensors built from one or more real sensors.</summary>
    public Dictionary<string, SensorMix> Mixes { get; set; } = new();
    public Dictionary<string, FanCurve> Curves { get; set; } = new();
    public List<FanConfig> Fans { get; set; } = new();
    public List<LightRule> Lighting { get; set; } = new();
    /// <summary>Where lit parts sit in the case. The first entry for a device decides its colors; more entries are groups that mirror it.</summary>
    public List<LayoutPart> Layout { get; set; } = new();
    public Dictionary<string, Profile> Profiles { get; set; } = new();
    public string DefaultProfile { get; set; } = "";
    public bool LightingEnabled { get; set; } = true;
    /// <summary>
    /// True: Aircurve draws every moving effect itself on one clock, so all parts stay in step.
    /// False: parts that can animate an effect on their own chip do so, which is smoother but not in step.
    /// </summary>
    /// <summary>No longer used: lighting has one mode now. Kept so older config files still load.</summary>
    public bool LightingInSync { get; set; }
    public DeviceSettings Devices { get; set; } = new();
    public UpdateSettings Updates { get; set; } = new();
}

public sealed class UpdateSettings
{
    /// <summary>GitHub repository whose releases hold new versions, as owner/name.</summary>
    public string Repository { get; set; } = "Divine4k/aircurve";
    /// <summary>Only needed while the repository is private: a read-only GitHub token.</summary>
    public string Token { get; set; } = "";
    public bool CheckAutomatically { get; set; } = true;
}

/// <summary>Settings for Aircurve's own USB drivers.</summary>
public sealed class DeviceSettings
{
    public LianLiSettings LianLi { get; set; } = new();
    public bool KrakenLighting { get; set; } = true;
    /// <summary>MSI Mystic Light writes to the board's lighting chip. Off until turned on.</summary>
    public bool MsiLighting { get; set; }
    /// <summary>Which JRAINBOW header the fan hub's lighting cable is on: 1, 2 or 3. 0 sends to all three.</summary>
    public int MsiHeader { get; set; }
    /// <summary>Lighting on an MSI GeForce card, through the NVIDIA driver. Nothing is saved to the card.</summary>
    public bool GpuLighting { get; set; } = true;
    /// <summary>Lighting on Corsair RGB memory, over the motherboard's memory bus.</summary>
    public bool RamLighting { get; set; } = true;
}

public sealed class LianLiSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>How many fans are chained on each of the hub's 4 ports (0-4).</summary>
    public int[] FansPerPort { get; set; } = [4, 4, 4, 4];
    /// <summary>Ports that follow the motherboard's fan header instead of Aircurve.</summary>
    public bool[] FollowMotherboard { get; set; } = [false, false, false, false];
    /// <summary>
    /// The hub copies the lighting signal from its cable to a motherboard RGB header, and Aircurve
    /// sends the fans' colors through the motherboard. For hubs that are too slow to animate over USB.
    /// </summary>
    public bool LightsThroughMotherboard { get; set; }
}

public sealed class SensorMix
{
    public List<string> Sources { get; set; } = new();
    public MixMode Mode { get; set; } = MixMode.Max;
}

public sealed class FanCurve
{
    /// <summary>A mix name or a raw sensor id.</summary>
    public string Sensor { get; set; } = "";
    public List<CurvePoint> Points { get; set; } = new();
    /// <summary>Degrees the temperature must fall before the fan slows down.</summary>
    public float Hysteresis { get; set; } = 2;
    public float RampUpPerSecond { get; set; } = 25;
    public float RampDownPerSecond { get; set; } = 6;
    /// <summary>Seconds over which the temperature is averaged before the curve looks at it. 0 follows it directly.</summary>
    public float SmoothSeconds { get; set; }
    /// <summary>A mix curve has no points of its own: it combines the speeds these other curves ask for.</summary>
    public List<string> Combine { get; set; } = new();
    public MixMode Function { get; set; } = MixMode.Max;

    /// <summary>Set for a mix curve, also while it has no curves in it yet.</summary>
    public bool Mix { get; set; }

    [JsonIgnore] public bool IsMix => Mix || Combine.Count > 0;

    public float Evaluate(float temperature)
    {
        if (Points.Count == 0) return 100;
        var pts = Points.OrderBy(p => p.Temperature).ToList();
        if (temperature <= pts[0].Temperature) return pts[0].Percent;
        for (var i = 1; i < pts.Count; i++)
        {
            var (a, b) = (pts[i - 1], pts[i]);
            if (temperature <= b.Temperature)
            {
                var span = b.Temperature - a.Temperature;
                if (span <= 0) return b.Percent;
                return a.Percent + (b.Percent - a.Percent) * (temperature - a.Temperature) / span;
            }
        }
        return pts[^1].Percent;
    }
}

public sealed record CurvePoint(float Temperature, float Percent);

public sealed class FanConfig
{
    public string Name { get; set; } = "";
    public string Control { get; set; } = "";
    public string? RpmSensor { get; set; }
    /// <summary>Curve used when the active profile names none for this fan.</summary>
    public string Curve { get; set; } = "";
    public float MinPercent { get; set; } = 20;
    public float MaxPercent { get; set; } = 100;
    /// <summary>Lets the fan stop fully when the curve asks for less than MinPercent.</summary>
    public bool AllowStop { get; set; }
    /// <summary>Kick used for two seconds when a stopped fan starts again.</summary>
    public float? StartPercent { get; set; }
    public float? MaxRpm { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>Hold a fixed speed instead of following the curve. An emergency still wins.</summary>
    public bool Manual { get; set; }
    public float ManualPercent { get; set; } = 50;
}

public sealed class Profile
{
    /// <summary>Fan name to curve name.</summary>
    public Dictionary<string, string> FanCurves { get; set; } = new();
    /// <summary>Process names (no .exe) that switch this profile on automatically.</summary>
    public List<string> Processes { get; set; } = new();
    public int Priority { get; set; }
    /// <summary>A load sensor (0 to 100 %) that switches this profile on by itself while it stays busy.</summary>
    public string? AutoSensor { get; set; }
    public float AutoAbove { get; set; } = 60;
    /// <summary>Replaces the global lighting rules while this profile is active.</summary>
    public List<LightRule>? Lighting { get; set; }
}

public sealed class LightRule
{
    /// <summary>Part of the device name, or "*" for every device.</summary>
    public string Device { get; set; } = "*";
    public LightMode Mode { get; set; } = LightMode.Static;
    public string Color { get; set; } = "#3aa7ff";
    public string? Sensor { get; set; }
    public List<ColorStop> Gradient { get; set; } = new();
    /// <summary>Palette for the flowing gradient effect.</summary>
    public List<string> Colors { get; set; } = new();
    /// <summary>0 is slow, 100 is fast.</summary>
    public int Speed { get; set; } = 50;
    public int Brightness { get; set; } = 100;
    public bool Reverse { get; set; }
    /// <summary>Build: the effect sweeps across the case using each LED's place in the layout.</summary>
    public LightSpread Across { get; set; }
    public LightDirection Direction { get; set; }
    /// <summary>For the Scene mode: which animated pattern (see LightScenes.All).</summary>
    public string Scene { get; set; } = "plasma";

    public bool Matches(string deviceName) =>
        Device == "*" || deviceName.Contains(Device, StringComparison.OrdinalIgnoreCase);
}

public sealed record ColorStop(float Temperature, string Color);

public static class ConfigJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string Serialize(AircurveConfig c) => JsonSerializer.Serialize(c, Options);
    public static AircurveConfig Deserialize(string json) =>
        JsonSerializer.Deserialize<AircurveConfig>(json, Options) ?? new AircurveConfig();
}

public static class ConfigValidator
{
    public static List<string> Validate(AircurveConfig c)
    {
        var errors = new List<string>();
        if (c.PollIntervalMs is < 250 or > 10_000) errors.Add("pollIntervalMs must be between 250 and 10000.");
        foreach (var (name, curve) in c.Curves)
        {
            if (curve.IsMix)
            {
                if (curve.Combine.Count == 0) errors.Add($"Mix curve '{name}' needs at least one curve to combine.");
                foreach (var member in curve.Combine)
                {
                    if (!c.Curves.TryGetValue(member, out var other)) errors.Add($"Mix curve '{name}' uses missing curve '{member}'.");
                    else if (other.IsMix) errors.Add($"Mix curve '{name}' can only combine ordinary curves, and '{member}' is a mix curve.");
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(curve.Sensor)) errors.Add($"Curve '{name}' has no sensor.");
                if (curve.Points.Count == 0) errors.Add($"Curve '{name}' has no points.");
            }
            if (curve.Points.Any(p => p.Percent is < 0 or > 100)) errors.Add($"Curve '{name}' has a point outside 0-100%.");
            if (curve.SmoothSeconds is < 0 or > 120 || float.IsNaN(curve.SmoothSeconds)) errors.Add($"Curve '{name}': smoothing must be between 0 and 120 seconds.");
            if (curve.Hysteresis < 0 || curve.RampUpPerSecond <= 0 || curve.RampDownPerSecond <= 0)
                errors.Add($"Curve '{name}' needs a positive ramp and a hysteresis of 0 or more.");
        }
        var fanNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in c.Fans)
        {
            if (string.IsNullOrWhiteSpace(f.Name)) errors.Add("Every fan needs a name.");
            else if (!fanNames.Add(f.Name)) errors.Add($"Two fans are named '{f.Name}'.");
            if (string.IsNullOrWhiteSpace(f.Control)) errors.Add($"Fan '{f.Name}' has no control.");
            if (!c.Curves.ContainsKey(f.Curve)) errors.Add($"Fan '{f.Name}' uses missing curve '{f.Curve}'.");
            if (f.ManualPercent is < 0 or > 100 || float.IsNaN(f.ManualPercent)) errors.Add($"Fan '{f.Name}': the manual speed must be between 0 and 100.");
            if (f.MinPercent < 0 || f.MaxPercent > 100 || f.MinPercent > f.MaxPercent)
                errors.Add($"Fan '{f.Name}' needs 0 <= min <= max <= 100.");
        }
        foreach (var (pname, p) in c.Profiles)
            foreach (var (fan, curve) in p.FanCurves)
            {
                if (!fanNames.Contains(fan)) errors.Add($"Profile '{pname}' names missing fan '{fan}'.");
                if (!c.Curves.ContainsKey(curve)) errors.Add($"Profile '{pname}' uses missing curve '{curve}'.");
            }
        if (c.Devices.LianLi.FansPerPort.Length != 4 || c.Devices.LianLi.FansPerPort.Any(n => n is < 0 or > 6))
            errors.Add("Lian Li fansPerPort needs 4 numbers from 0 to 6.");
        if (c.Devices.LianLi.FollowMotherboard.Length != 4) errors.Add("Lian Li followMotherboard needs 4 values.");
        if (c.DefaultProfile != "" && !c.Profiles.ContainsKey(c.DefaultProfile))
            errors.Add($"Default profile '{c.DefaultProfile}' does not exist.");
        foreach (var rule in c.Lighting.Concat(c.Profiles.Values.SelectMany(p => p.Lighting ?? new())))
        {
            if (LightEffects.UsesColor(rule.Mode) && !Rgb.TryParse(rule.Color, out _)) errors.Add($"Light color '{rule.Color}' is not valid.");
            if (LightEffects.UsesPalette(rule.Mode) && (rule.Colors.Count < 2 || rule.Colors.Any(x => !Rgb.TryParse(x, out _))))
                errors.Add($"The gradient for '{rule.Device}' needs at least two valid colors.");
            if (rule.Speed is < 0 or > 100 || rule.Brightness is < 0 or > 100) errors.Add($"Lighting for '{rule.Device}': speed and brightness go from 0 to 100.");
            if (rule.Mode == LightMode.Temperature)
            {
                if (string.IsNullOrWhiteSpace(rule.Sensor)) errors.Add($"Temperature lighting for '{rule.Device}' needs a sensor.");
                if (rule.Gradient.Count == 0 || rule.Gradient.Any(s => !Rgb.TryParse(s.Color, out _)))
                    errors.Add($"Temperature lighting for '{rule.Device}' needs valid gradient colors.");
            }
        }
        return errors;
    }
}

/// <summary>Loads and saves the config file; keeps a copy of the last good one.</summary>
public sealed class ConfigStore(string path)
{
    private readonly object _gate = new();
    private AircurveConfig _current = new();

    public string Path { get; } = path;
    public bool Exists => File.Exists(Path);

    public AircurveConfig Current { get { lock (_gate) return _current; } }

    public event Action<AircurveConfig>? Changed;

    public AircurveConfig Load()
    {
        var cfg = ConfigJson.Deserialize(File.ReadAllText(Path));
        lock (_gate) _current = cfg;
        return cfg;
    }

    public void Save(AircurveConfig cfg)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        if (File.Exists(Path)) File.Copy(Path, Path + ".bak", overwrite: true);
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, ConfigJson.Serialize(cfg));
        File.Move(tmp, Path, overwrite: true);
        lock (_gate) _current = cfg;
        Changed?.Invoke(cfg);
    }
}
