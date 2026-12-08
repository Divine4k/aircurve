namespace Aircurve.Core.Devices;

/// <summary>An I2C line on a graphics card, as the card's own driver exposes it.</summary>
public interface II2cBus
{
    string Name { get; }
    /// <summary>PCI ids as the driver reports them: device in the high word, vendor in the low word.</summary>
    uint DeviceId { get; }
    uint SubsystemId { get; }
    byte ReadByte(byte address, byte register);
    void WriteByte(byte address, byte register, byte value);
}

public interface IGpuI2c
{
    IReadOnlyList<II2cBus> Buses();
}

public sealed class NoGpuI2c : IGpuI2c
{
    public IReadOnlyList<II2cBus> Buses() => [];
}

/// <summary>
/// Lighting on MSI GeForce RTX 40-series cards (Gaming, Suprim). The card has a small lighting
/// chip at I2C address 0x68; Aircurve sets it to one static color and changes that color.
/// Nothing is saved to the card, so it goes back to its own setting after a power cycle.
/// Register layout as documented by the OpenRGB project.
/// </summary>
public sealed class MsiGpuLights(IGpuI2c gpus, Func<bool> enabled, Action<string>? log = null, Action<TimeSpan>? sleep = null) : ILightProvider
{
    public const byte Address = 0x68;
    private const ushort Nvidia = 0x10DE, Msi = 0x1462;
    private const byte RegMode = 0x22, RegUnknown = 0x2E, RegRed = 0x30, RegGreen = 0x31, RegBlue = 0x32, RegBrightness = 0x36;
    private const byte RegSpeed = 0x38, RegControl = 0x46;
    private const byte ModeIdle = 0x1C, ModeStatic = 0x13, ModeRainbow = 0x08;

    private readonly Action<TimeSpan> _sleep = sleep ?? Thread.Sleep;
    private II2cBus? _bus;
    private bool _prepared;
    private DateTimeOffset _lastLook = DateTimeOffset.MinValue;

    public string Status { get; private set; } = "Not looked for yet.";

    public IEnumerable<ILightDevice> Discover()
    {
        if (!enabled()) { _bus = null; Status = "Turned off in Settings."; yield break; }
        // Asking the graphics driver is not free, so a card that isn't there is only looked for now and then.
        if (_bus == null && DateTimeOffset.UtcNow - _lastLook > TimeSpan.FromMinutes(1))
        {
            _lastLook = DateTimeOffset.UtcNow;
            try { Find(); }
            catch (Exception e) { Status = $"Could not ask the graphics driver: {e.Message}"; }
        }
        if (_bus != null) yield return new Light(this);
    }

    private void Find()
    {
        var all = gpus.Buses();
        if (all.Count == 0) { Status = "No NVIDIA graphics card found through the NVIDIA driver."; return; }
        var msi = all.Where(b => (b.DeviceId & 0xFFFF) == Nvidia && (b.SubsystemId & 0xFFFF) == Msi).ToList();
        if (msi.Count == 0) { Status = $"{all[0].Name} is not an MSI card, so this driver leaves it alone."; return; }
        foreach (var bus in msi)
        {
            try
            {
                // Only a card that really has the lighting chip answers here. Cards without lights don't.
                bus.ReadByte(Address, RegMode);
                _bus = bus;
                _prepared = false;
                Status = $"Connected: {bus.Name}.";
                log?.Invoke($"MSI graphics card lighting found ({bus.Name}, subsystem {bus.SubsystemId:X8}).");
                return;
            }
            catch (Exception e)
            {
                Status = $"{bus.Name}: no lighting chip answered ({e.Message}). Cards without RGB, like Ventus, have none.";
            }
        }
    }

    private void Set(Rgb color)
    {
        var bus = _bus ?? throw new InvalidOperationException("the graphics card is not connected");
        try
        {
            if (!_prepared)
            {
                Write(bus, RegUnknown, 0x00);
                Write(bus, RegMode, ModeIdle);
            }
            Write(bus, RegRed, color.R);
            Write(bus, RegGreen, color.G);
            Write(bus, RegBlue, color.B);
            if (!_prepared) Write(bus, RegBrightness, 100);
            Write(bus, RegMode, ModeStatic);
            _prepared = true;
        }
        catch (Exception e)
        {
            _bus = null;
            Status = $"The graphics card stopped answering: {e.Message}";
            throw;
        }
    }

    /// <summary>The card's own rainbow, for the two rainbow-like effects. Everything else is sent as colors.</summary>
    private bool SetEffect(LightRule rule)
    {
        if (rule.Mode is not (LightMode.Rainbow or LightMode.Spectrum)) return false;
        var bus = _bus ?? throw new InvalidOperationException("the graphics card is not connected");
        try
        {
            Write(bus, RegControl, (byte)(rule.Reverse ? 0x02 : 0x00));
            Write(bus, RegUnknown, 0x00);
            Write(bus, RegMode, ModeIdle);
            // Brightness goes in five steps of 20; speed has three steps where 4 is the slowest.
            Write(bus, RegBrightness, (byte)(20 * Math.Clamp((int)Math.Ceiling(rule.Brightness / 20.0), 1, 5)));
            Write(bus, RegSpeed, rule.Speed switch { < 34 => 0x04, < 67 => 0x02, _ => 0x01 });
            Write(bus, RegMode, ModeRainbow);
            _prepared = false;   // the static setup has to be redone before the next plain color
            return true;
        }
        catch (Exception e)
        {
            _bus = null;
            Status = $"The graphics card stopped answering: {e.Message}";
            throw;
        }
    }

    private void Write(II2cBus bus, byte register, byte value)
    {
        bus.WriteByte(Address, register, value);
        // The chip needs a moment after each write.
        _sleep(TimeSpan.FromMilliseconds(20));
    }

    public void Dispose() => _bus = null;

    private sealed class Light(MsiGpuLights owner) : ILightDevice
    {
        public string Name => "MSI graphics card";
        public string Type => "Graphics card";
        public int LedCount => 0;
        public int MaxFps => 5;
        public void SetColor(Rgb color) => owner.Set(color);
        public bool TrySetEffect(LightRule rule) => owner.SetEffect(rule);
    }
}
