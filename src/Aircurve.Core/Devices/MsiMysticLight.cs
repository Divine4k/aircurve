namespace Aircurve.Core.Devices;

/// <summary>
/// Lighting on MSI motherboards that use the 185-byte Mystic Light report (the MAG Z690
/// Tomahawk WiFi is one): the board's own LEDs plus the JRGB and JRAINBOW headers.
///
/// It reads the board's current settings, changes only color and effect for each zone, and
/// writes them back without saving to the board's memory, so a reboot restores what was there.
/// The report layout was documented by the OpenRGB project. Off unless turned on in Settings.
/// </summary>
public sealed class MsiMysticLight(IHidBus bus, Func<bool> enabled, Action<string>? log = null) : ILightProvider
{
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
        if (_dev != null) yield return new Light(this);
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
        if (_dev == null || _state == null) throw new InvalidOperationException("MSI lighting is not connected");
        try
        {
            _state = WithStaticColor(_state, color);
            _dev.SetFeature(_state);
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
        _state = null;
    }

    public void Dispose() => Drop();

    private sealed class Light(MsiMysticLight owner) : ILightDevice
    {
        public string Name => "MSI motherboard";
        public string Type => "Motherboard";
        public int LedCount => 0;
        public int MaxFps => 4;
        public void SetColor(Rgb color) => owner.Set(color);
    }
}
