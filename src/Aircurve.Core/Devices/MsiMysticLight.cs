namespace Aircurve.Core.Devices;

/// <summary>
/// Lighting on MSI motherboards that use the 185-byte Mystic Light report (the MAG Z690
/// Tomahawk WiFi is one): the board's own LEDs plus the JRGB and JRAINBOW headers.
///
/// It reads the board's current settings, changes only color and effect for each zone, and
/// writes them back without saving to the board's memory, so a reboot restores what was there.
/// The report layout was documented by the OpenRGB project. Off unless turned on in Settings.
/// </summary>
public sealed class MsiMysticLight(IHidBus bus, Func<bool> enabled, Action<string>? log = null,
    Func<MsiMysticLight.FanStrip?>? fanStrip = null, Action<TimeSpan>? sleep = null) : ILightProvider
{
    /// <summary>Fans lit through an addressable (JRAINBOW) header: how many LEDs, and which header (0 = all three).</summary>
    public sealed record FanStrip(int Leds, int Header);

    public const int PerLedReportLength = 725;
    public const int MaxStripLeds = 200;
    private const byte PerLedReportId = 0x53, DirectEffect = 0x25;
    private readonly Action<TimeSpan> _sleep = sleep ?? Thread.Sleep;
    private readonly object _io = new();
    private bool _perLed;
    private Rgb _board;

    public const int VendorId = 0x1462;
    /// <summary>Boards confirmed to use this report. The product id matches the board's MS-xxxx number.</summary>
    public static readonly int[] ProductIds = [0x7D32];
    public const int ReportLength = 185;
    private const byte ReportId = 0x52;
    private const int SaveFlagOffset = 184;
    /// <summary>Where each zone starts: JRGB1, JRAINBOW1, JRAINBOW2, onboard, onboard 1.</summary>
    private static readonly int[] ZoneOffsets = [1, 31, 42, 74, 84];

    private IHidDevice? _dev;
    private byte[]? _state;

    public IEnumerable<ILightDevice> Discover()
    {
        if (!enabled()) { Drop(); yield break; }
        if (_dev == null)
        {
            try
            {
                var pick = bus.Find(VendorId, ProductIds).FirstOrDefault(c => c.MaxFeatureLength >= ReportLength);
                if (pick != null)
                {
                    var dev = bus.Open(pick);
                    var current = dev.GetFeature(ReportId, ReportLength);
                    // Anything but the exact layout we know means a different board generation: leave it alone.
                    if (current.Length is not (ReportLength or ReportLength + 1) || current[0] != ReportId)
                    {
                        dev.Dispose();
                        log?.Invoke($"MSI lighting: unexpected report ({current.Length} bytes), so Aircurve won't touch it.");
                    }
                    else
                    {
                        _dev = dev;
                        _state = current.AsSpan(0, ReportLength).ToArray();
                        log?.Invoke($"MSI motherboard lighting found ({pick.Product}).");
                    }
                }
            }
            catch (Exception e) { log?.Invoke($"MSI lighting could not be opened: {e.Message}"); }
        }
        if (_dev != null)
        {
            if (fanStrip?.Invoke() is { } strip) yield return new StripLight(this, strip);
            yield return new Light(this);
        }
    }

    /// <summary>
    /// The settings report that switches the three addressable headers to "colors come one LED at
    /// a time", with the board's own LED and the JRGB header following the same stream of packets.
    /// Values as OpenRGB sends them for boards of this generation. Never saved to the board.
    /// </summary>
    public static byte[] PerLedEnableReport()
    {
        var r = new byte[ReportLength];
        r[0] = ReportId;
        void Zone(int o, byte effect, byte speed, byte flags) { r[o] = effect; r[o + 4] = speed; r[o + 8] = flags; }
        Zone(1, 0x01, 0x08, 0x80);                           // JRGB1
        Zone(11, 0x01, 0x2A, 0x80);                          // JPIPE1
        Zone(21, 0x01, 0x2A, 0x80);                          // JPIPE2
        Zone(31, DirectEffect, 0x29, 0x80); r[41] = 200;     // JRAINBOW1: up to 200 LEDs
        Zone(42, DirectEffect, 0x29, 0x80); r[52] = 240;     // JRAINBOW2: up to 240 LEDs
        r[53] = DirectEffect; r[57] = 0x29; r[61] = 0x82; r[63] = 240;   // JRAINBOW3 (the JCORSAIR slot)
        Zone(64, 0x01, 0x28, 0x80);
        Zone(74, DirectEffect, 0x29 | 0x80, 0x80 | 0x01 | 0x10 | 0x20);   // board LED, with JRGB following it
        for (var o = 84; o <= 164; o += 10) Zone(o, 0x01, 0x28, 0x80);
        Zone(174, 0x01, 0x2A, 0x80);                         // JRGB2
        r[SaveFlagOffset] = 0;
        return r;
    }

    /// <summary>One packet of colors. Target 1-3 is a JRAINBOW header; 0 is the board's own LED and the JRGB header.</summary>
    public static byte[] PerLedReport(int target, ReadOnlySpan<Rgb> leds)
    {
        var r = new byte[PerLedReportLength];
        r[0] = PerLedReportId;
        r[1] = DirectEffect;
        (r[2], r[3]) = target switch { 1 => ((byte)4, (byte)0), 2 => ((byte)4, (byte)1), 3 => ((byte)5, (byte)0), _ => ((byte)6, (byte)0) };
        for (var i = 0; i < Math.Min(leds.Length, 240); i++)
        {
            r[5 + i * 3] = leds[i].R; r[6 + i * 3] = leds[i].G; r[7 + i * 3] = leds[i].B;
        }
        return r;
    }

    private void SendPerLed(int target, ReadOnlySpan<Rgb> leds)
    {
        if (_dev == null) throw new InvalidOperationException("MSI lighting is not connected");
        if (!_perLed)
        {
            _dev.SetFeature(PerLedEnableReport());
            _sleep(TimeSpan.FromMilliseconds(20));
            _perLed = true;
        }
        _dev.SetFeature(PerLedReport(target, leds));
        // The board needs this long before the next packet.
        _sleep(TimeSpan.FromMilliseconds(13));
    }

    private void SetStrip(FanStrip strip, ReadOnlySpan<Rgb> leds)
    {
        lock (_io)
        {
            try
            {
                if (strip.Header is >= 1 and <= 3) SendPerLed(strip.Header, leds);
                else for (var header = 1; header <= 3; header++) SendPerLed(header, leds);
            }
            catch
            {
                Drop();
                throw;
            }
        }
    }

    /// <summary>Returns a copy of the report with every zone set to one static color.</summary>
    public static byte[] WithStaticColor(ReadOnlySpan<byte> current, Rgb color)
    {
        if (current.Length != ReportLength) throw new ArgumentException("needs the 185-byte report");
        var next = current.ToArray();
        foreach (var o in ZoneOffsets)
        {
            next[o] = 0x01;                                 // effect: static
            next[o + 1] = color.R; next[o + 2] = color.G; next[o + 3] = color.B;
            next[o + 4] = (byte)((next[o + 4] & 0x83) | (10 << 2));   // full brightness, keep speed and sync bits
            next[o + 5] = color.R; next[o + 6] = color.G; next[o + 7] = color.B;
            next[o + 8] |= 0x80;                            // use this color, not the rainbow
        }
        next[SaveFlagOffset] = 0;                           // don't write to the board's memory
        return next;
    }

    private void Set(Rgb color)
    {
        lock (_io)
        {
            if (_dev == null || _state == null) throw new InvalidOperationException("MSI lighting is not connected");
            try
            {
                if (fanStrip?.Invoke() != null)
                {
                    // While the headers take colors one LED at a time, the board's own LED and the JRGB
                    // header are the first two colors of their own packet.
                    if (_perLed && color == _board) return;
                    SendPerLed(0, [color, color]);
                    _board = color;
                    return;
                }
                _perLed = false;
                _state = WithStaticColor(_state, color);
                _dev.SetFeature(_state);
            }
            catch
            {
                Drop();
                throw;
            }
        }
    }

    private void Drop()
    {
        try { _dev?.Dispose(); } catch { /* already gone */ }
        _dev = null;
        _state = null;
        _perLed = false;
    }

    public void Dispose() => Drop();

    private sealed class StripLight(MsiMysticLight owner, FanStrip strip) : ILightDevice
    {
        private readonly int _leds = Math.Clamp(strip.Leds, 16, MaxStripLeds);
        public string Name => "Lian Li fans (through the motherboard)";
        public string Type => "Fans";
        public int LedCount => _leds;
        public int FrameLeds => _leds;
        // One packet and a 13 ms wait per header.
        public int MaxFps => strip.Header is >= 1 and <= 3 ? 30 : 20;
        public void SetColor(Rgb color)
        {
            Span<Rgb> all = stackalloc Rgb[_leds];
            all.Fill(color);
            owner.SetStrip(strip, all);
        }
        public void SetLeds(ReadOnlySpan<Rgb> leds) => owner.SetStrip(strip, leds);
    }

    private sealed class Light(MsiMysticLight owner) : ILightDevice
    {
        public string Name => "MSI motherboard";
        public string Type => "Motherboard";
        public int LedCount => 0;
        public int MaxFps => 4;
        public void SetColor(Rgb color) => owner.Set(color);
    }
}
