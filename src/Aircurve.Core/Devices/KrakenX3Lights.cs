namespace Aircurve.Core.Devices;

/// <summary>
/// Lighting for the NZXT Kraken X53, X63 and X73: the ring and the logo on the pump head.
/// Pump speed and coolant temperature come from LibreHardwareMonitor; this only sets colors.
/// The command layout was documented by the liquidctl project.
/// </summary>
public sealed class KrakenX3Lights(IHidBus bus, Func<bool> enabled, Action<string>? log = null) : ILightProvider
{
    public const int VendorId = 0x1E71;
    public static readonly int[] ProductIds = [0x2007, 0x2014];
    private const byte Ring = 0b010, Logo = 0b100;
    private IHidDevice? _dev;

    public IEnumerable<ILightDevice> Discover()
    {
        if (!enabled()) { Drop(); yield break; }
        if (_dev == null)
        {
            try
            {
                var pick = bus.Find(VendorId, ProductIds).OrderByDescending(c => c.MaxOutputLength).FirstOrDefault();
                if (pick != null)
                {
                    _dev = bus.Open(pick);
                    log?.Invoke($"NZXT Kraken lighting found ({pick.Product}).");
                }
            }
            catch (Exception e) { log?.Invoke($"NZXT Kraken lighting could not be opened: {e.Message}"); }
        }
        if (_dev != null) yield return new Light(this);
    }

    /// <summary>The 64-byte "fixed color" command for one channel.</summary>
    public static byte[] FixedColorPacket(byte channel, Rgb color)
    {
        var p = new byte[64];
        p[0] = 0x2A; p[1] = 0x04;          // set lighting
        p[2] = channel; p[3] = channel;
        p[4] = 0x00;                        // mode: fixed
        p[5] = 0x32; p[6] = 0x00;           // speed (unused for a fixed color)
        p[7] = color.G; p[8] = color.R; p[9] = color.B;   // first of 16 color slots, green first
        const int footer = 7 + 16 * 3;
        p[footer] = 0x00;                   // direction
        p[footer + 1] = 0x01;               // one color
        p[footer + 2] = 0x00;
        p[footer + 3] = channel == Ring ? (byte)8 : (byte)1;   // LEDs on this channel
        p[footer + 4] = 0x03;
        return p;
    }

    // The cooler's own effects: mode byte, the byte after the colors that goes with it, and its five speeds (slow to fast).
    private static readonly Dictionary<LightMode, (byte Mode, byte Related, ushort[] Speeds)> Effects = new()
    {
        [LightMode.Gradient] = (0x01, 0x08, [0x0050, 0x003C, 0x0028, 0x0014, 0x000A]),   // "fading" between up to 8 colors
        [LightMode.Spectrum] = (0x02, 0x00, [0x015E, 0x012C, 0x00FA, 0x0096, 0x0050]),   // "spectrum wave"
        [LightMode.Rainbow] = (0x0B, 0x00, [0x015E, 0x012C, 0x00FA, 0x0096, 0x0050]),    // "rainbow flow"
        [LightMode.Breathing] = (0x07, 0x08, [0x0028, 0x001E, 0x0014, 0x000A, 0x0004]),
        [LightMode.Comet] = (0x10, 0x04, [0x0014, 0x0014, 0x0014, 0x0014, 0x0014]),      // "loading"
    };

    /// <summary>The 64-byte command that starts one of the cooler's own effects on a channel, or null when it has none.</summary>
    public static byte[]? EffectPacket(byte channel, LightRule rule)
    {
        if (!Effects.TryGetValue(rule.Mode, out var fx)) return null;
        var k = Math.Clamp(rule.Brightness, 0, 100) / 100f;
        Rgb Dim(Rgb c) => new((byte)(c.R * k), (byte)(c.G * k), (byte)(c.B * k));
        var colors = new List<Rgb>();
        if (rule.Mode == LightMode.Gradient)
            colors.AddRange(rule.Colors.Select(x => Rgb.TryParse(x, out var c) ? c : Rgb.Black).Take(8).Select(Dim));
        else if (rule.Mode is LightMode.Breathing or LightMode.Comet)
            colors.Add(Dim(Rgb.TryParse(rule.Color, out var c) ? c : Rgb.Black));
        if (colors.Count == 0) colors.Add(Rgb.Black);   // effects that make their own colors still carry one slot

        var p = new byte[64];
        p[0] = 0x2A; p[1] = 0x04;
        p[2] = channel; p[3] = channel;
        p[4] = fx.Mode;
        var speed = fx.Speeds[Math.Clamp(rule.Speed / 21, 0, 4)];
        p[5] = (byte)speed; p[6] = (byte)(speed >> 8);
        for (var i = 0; i < colors.Count; i++)
        {
            p[7 + i * 3] = colors[i].G; p[8 + i * 3] = colors[i].R; p[9 + i * 3] = colors[i].B;
        }
        const int footer = 7 + 16 * 3;
        p[footer] = (byte)(rule.Reverse ? 0x02 : 0x00);
        p[footer + 1] = (byte)colors.Count;
        p[footer + 2] = fx.Related;
        p[footer + 3] = channel == Ring ? (byte)8 : (byte)1;
        p[footer + 4] = 0x03;
        return p;
    }

    private bool SetEffect(LightRule rule)
    {
        if (_dev == null) throw new InvalidOperationException("the Kraken is not connected");
        var ring = EffectPacket(Ring, rule);
        if (ring == null) return false;
        // The logo is a single light, so a chase means nothing there: it breathes in the same color instead.
        var logoRule = rule.Mode == LightMode.Comet ? new LightRule { Mode = LightMode.Breathing, Color = rule.Color, Speed = rule.Speed, Brightness = rule.Brightness } : rule;
        try
        {
            _dev.Write(ring);
            _dev.Write(EffectPacket(Logo, logoRule)!);
            return true;
        }
        catch
        {
            Drop();
            throw;
        }
    }

    private void Set(Rgb color)
    {
        if (_dev == null) throw new InvalidOperationException("the Kraken is not connected");
        try
        {
            _dev.Write(FixedColorPacket(Ring, color));
            _dev.Write(FixedColorPacket(Logo, color));
        }
        catch
        {
            Drop();
            throw;
        }
    }

    private void Drop()
    {
        try { _dev?.Dispose(); } catch { /* already gone */ }
        _dev = null;
    }

    public void Dispose() => Drop();

    private sealed class Light(KrakenX3Lights owner) : ILightDevice
    {
        public string Name => "NZXT Kraken";
        public string Type => "Cooler";
        public int LedCount => 9;
        public void SetColor(Rgb color) => owner.Set(color);
        // The cooler takes colors quickly, so Aircurve draws its effects. That keeps it in step with the
        // graphics card and memory; its own effects (SetEffect) ran on a clock nothing else shared.
        public bool TrySetEffect(LightRule rule) => false;
    }
}
