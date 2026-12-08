namespace Aircurve.Core.Devices;

/// <summary>The motherboard's memory bus (SMBus), where RAM lighting chips sit next to the memory's own chips.</summary>
public interface ISmbus
{
    /// <summary>Why the bus can't be used, or null when it can.</summary>
    string? Unavailable { get; }
    /// <summary>Holds the bus for one conversation, so other monitoring tools don't talk over it.</summary>
    IDisposable Hold();
    byte ReadByteData(byte address, byte command);
    void WriteByteData(byte address, byte command, byte value);
    void WriteWordData(byte address, byte command, ushort value);
    /// <summary>One SMBus block write of at most 32 bytes.</summary>
    void WriteBlockData(byte address, byte command, ReadOnlySpan<byte> data);
}

public sealed class NoSmbus : ISmbus
{
    public string? Unavailable => "Not available on this system.";
    public IDisposable Hold() => throw new NotSupportedException();
    public byte ReadByteData(byte address, byte command) => throw new NotSupportedException();
    public void WriteByteData(byte address, byte command, byte value) => throw new NotSupportedException();
    public void WriteWordData(byte address, byte command, ushort value) => throw new NotSupportedException();
    public void WriteBlockData(byte address, byte command, ReadOnlySpan<byte> data) => throw new NotSupportedException();
}

/// <summary>
/// Lighting on Corsair RGB memory (Vengeance RGB, Dominator). Each stick has its own lighting
/// chip on the memory bus. Protocol as documented by the OpenRGB project.
///
/// The memory bus also carries chips that must never be written to (the memory's own data chip
/// and its power chip). So this driver only ever writes to an address after that address has
/// identified itself as a Corsair lighting chip, using reads alone, and it never tries others.
/// </summary>
public sealed class CorsairRamLights(ISmbus bus, Func<bool> enabled, Action<string>? log = null) : ILightProvider
{
    private const ushort CorsairVendor = 0x1B1C;
    private const byte RegBinaryStart = 0x21, RegColorBlock1 = 0x31, RegColorBlock2 = 0x32, RegReadBinary = 0x40,
        RegChecksum = 0x42, RegIdentity1 = 0x43, RegIdentity2 = 0x44, RegDeviceInfo = 0x61;

    /// <summary>Known sticks by product id: name, LEDs, and whether LED 1 is at the far end.</summary>
    private static readonly Dictionary<ushort, (string Name, int Leds, bool Reverse)> Models = new()
    {
        [0x0100] = ("Corsair Vengeance RGB Pro", 10, false), [0x0101] = ("Corsair Vengeance RGB Pro", 10, false),
        [0x0200] = ("Corsair Dominator Platinum RGB", 12, true), [0x0201] = ("Corsair Dominator Platinum RGB", 12, true),
        [0x0300] = ("Corsair Vengeance RGB Pro SL", 10, false), [0x0301] = ("Corsair Vengeance RGB Pro SL", 10, false),
        [0x0400] = ("Corsair Vengeance RGB RS", 6, false), [0x0401] = ("Corsair Vengeance RGB RS", 6, false),
        [0x0600] = ("Corsair Dominator Platinum RGB DDR5", 12, true), [0x0601] = ("Corsair Dominator Platinum RGB DDR5", 12, true),
        [0x0700] = ("Corsair Vengeance RGB DDR5", 10, false), [0x0701] = ("Corsair Vengeance RGB DDR5", 10, false),
        [0x0900] = ("Corsair Vengeance RGB DDR5", 10, false), [0x0901] = ("Corsair Vengeance RGB DDR5", 10, false),
        [0x0910] = ("Corsair Vengeance RGB DDR5", 10, false), [0x0911] = ("Corsair Vengeance RGB DDR5", 10, false),
    };

    /// <summary>The only addresses Corsair lighting chips use.</summary>
    public static readonly byte[] Addresses = [0x58, 0x59, 0x5A, 0x5B, 0x5C, 0x5D, 0x5E, 0x5F, 0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F];

    private List<Stick> _sticks = new();
    private DateTimeOffset _lastLook = DateTimeOffset.MinValue;

    public string Status { get; private set; } = "Not looked for yet.";

    public IEnumerable<ILightDevice> Discover()
    {
        if (!enabled()) { _sticks = new(); Status = "Turned off in Settings."; return []; }
        if (_sticks.Count == 0 && DateTimeOffset.UtcNow - _lastLook > TimeSpan.FromMinutes(2))
        {
            _lastLook = DateTimeOffset.UtcNow;
            try { Find(); }
            catch (Exception e) { Status = $"Could not read the memory bus: {e.Message}"; }
        }
        return _sticks;
    }

    private void Find()
    {
        if (bus.Unavailable is { } why) { Status = $"The memory bus can't be reached: {why}"; return; }
        var found = new List<Stick>();
        var notes = new List<string>();
        using (bus.Hold())
        {
            foreach (var address in Addresses)
            {
                if (!LooksLikeCorsair(address)) continue;
                var info = ReadDeviceInfo(address);
                if (info == null) { notes.Add($"the chip at {address:X2} gave unreadable details"); continue; }
                var (vendor, product, protocol) = info.Value;
                if (vendor != CorsairVendor || !Models.TryGetValue(product, out var model))
                {
                    notes.Add($"unknown stick {vendor:X4}:{product:X4}");
                    continue;
                }
                if (protocol < 4) { notes.Add($"{model.Name} with an older firmware (protocol {protocol})"); continue; }
                found.Add(new Stick(this, address, $"{model.Name} stick {found.Count + 1}", model.Leds, model.Reverse));
            }
        }
        _sticks = found;
        Status = found.Count > 0
            ? $"Connected: {found.Count} × {found[0].Name[..found[0].Name.LastIndexOf(" stick", StringComparison.Ordinal)]}."
            : notes.Count > 0 ? $"Found memory lighting Aircurve doesn't drive: {string.Join("; ", notes)}."
            : "No Corsair RGB memory answered on the memory bus.";
        if (found.Count > 0) log?.Invoke($"Corsair memory lighting found: {string.Join(", ", found.Select(s => $"{s.Name} at {s.Address:X2}"))}.");
    }

    /// <summary>Two reads that only a Corsair lighting chip answers this way. Nothing is written.</summary>
    private bool LooksLikeCorsair(byte address)
    {
        try
        {
            if (bus.ReadByteData(address, RegIdentity1) is not (0x1A or 0x1B or 0x1C)) return false;
            return bus.ReadByteData(address, RegIdentity2) is 0x01 or 0x03 or 0x04;
        }
        catch { return false; }   // nothing at this address
    }

    private (ushort Vendor, ushort Product, byte Protocol)? ReadDeviceInfo(byte address)
    {
        try
        {
            bus.WriteByteData(address, RegDeviceInfo, 0x00);
            bus.WriteByteData(address, RegBinaryStart, 0x00);
            var data = new byte[32];
            for (var i = 0; i < data.Length; i++) data[i] = bus.ReadByteData(address, RegReadBinary);
            // A wrong checksum means the answer can't be trusted, so the stick is left alone.
            if (Crc8(data) != bus.ReadByteData(address, RegChecksum)) return null;
            return ((ushort)(data[0] | data[1] << 8), (ushort)(data[2] | data[3] << 8), data[28]);
        }
        catch { return null; }
    }

    /// <summary>The direct-color packet: LED count, red/green/blue per LED, then a checksum.</summary>
    public static byte[] ColorPacket(ReadOnlySpan<Rgb> leds, bool reverse)
    {
        var packet = new byte[leds.Length * 3 + 2];
        packet[0] = (byte)leds.Length;
        for (var i = 0; i < leds.Length; i++)
        {
            var c = leds[reverse ? leds.Length - 1 - i : i];
            packet[1 + i * 3] = c.R; packet[2 + i * 3] = c.G; packet[3 + i * 3] = c.B;
        }
        packet[^1] = Crc8(packet.AsSpan(0, packet.Length - 1));
        return packet;
    }

    public static byte Crc8(ReadOnlySpan<byte> data)
    {
        byte crc = 0;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++) crc = (byte)((crc & 0x80) != 0 ? (crc << 1) ^ 0x07 : crc << 1);
        }
        return crc;
    }

    private void Send(Stick stick, ReadOnlySpan<Rgb> leds)
    {
        Span<Rgb> frame = stackalloc Rgb[stick.Leds];
        for (var i = 0; i < frame.Length; i++) frame[i] = leds.Length == 0 ? Rgb.Black : leds[Math.Min(i, leds.Length - 1)];
        var packet = ColorPacket(frame, stick.Reverse);
        try
        {
            using (bus.Hold())
            {
                if (!stick.NoBlocks)
                {
                    try
                    {
                        bus.WriteBlockData(stick.Address, RegColorBlock1, packet.AsSpan(0, Math.Min(32, packet.Length)));
                        if (packet.Length > 32) bus.WriteBlockData(stick.Address, RegColorBlock2, packet.AsSpan(32));
                        return;
                    }
                    catch (NotSupportedException) { stick.NoBlocks = true; }
                }
                WriteAsWords(stick.Address, packet);
            }
        }
        catch (Exception e)
        {
            _sticks = new();
            Status = $"The memory lighting stopped answering: {e.Message}";
            throw;
        }
    }

    /// <summary>
    /// Corsair's second way to send the same packet where block writes aren't possible: five
    /// bytes at a time, as two word writes, with the middle byte split across the two commands.
    /// </summary>
    private void WriteAsWords(byte address, byte[] packet)
    {
        var i = 0;
        while (i < packet.Length)
        {
            byte reg0 = (byte)(i == 0 ? 0x90 : 0xA0), reg1 = 0;
            ushort word0 = packet[i++], word1 = 0;
            if (i < packet.Length) word0 |= (ushort)(packet[i++] << 8);
            if (i < packet.Length)
            {
                reg1 = 0xA0;
                reg0 |= (byte)(packet[i] & 0x0F);
                reg1 |= (byte)((packet[i] & 0xF0) >> 4);
                i++;
            }
            if (i < packet.Length) word1 = packet[i++];
            if (i < packet.Length) word1 |= (ushort)(packet[i++] << 8);
            bus.WriteWordData(address, reg0, word0);
            if (reg1 > 0) bus.WriteWordData(address, reg1, word1);
        }
    }

    public void Dispose() => _sticks = new();

    private sealed class Stick(CorsairRamLights owner, byte address, string name, int leds, bool reverse) : ILightDevice
    {
        public byte Address => address;
        public int Leds => leds;
        public bool Reverse => reverse;
        public bool NoBlocks { get; set; }
        public string Name => name;
        public string Type => "Memory";
        public int LedCount => leds;
        public int FrameLeds => leds;
        public int MaxFps => 20;
        public void SetColor(Rgb color) => owner.Send(this, [color]);
        public void SetLeds(ReadOnlySpan<Rgb> frame) => owner.Send(this, frame);
    }
}
