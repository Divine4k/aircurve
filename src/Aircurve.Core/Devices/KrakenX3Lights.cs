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
    }
}
