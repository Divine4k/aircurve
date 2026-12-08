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
    private const byte ModeIdle = 0x1C, ModeStatic = 0x13;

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

    private Rgb? _shown;
    private int _failures;

    private void Set(Rgb color)
    {
        var bus = _bus ?? throw new InvalidOperationException("the graphics card is not connected");
        try
        {
            if (!_prepared)
            {
                Write(bus, RegUnknown, 0x00);
                Write(bus, RegMode, ModeIdle);
                _shown = null;
            }
            // Every write costs time on this slow line, so only the parts of the color that changed are sent.
            if (_shown?.R != color.R) Write(bus, RegRed, color.R);
            if (_shown?.G != color.G) Write(bus, RegGreen, color.G);
            if (_shown?.B != color.B) Write(bus, RegBlue, color.B);
            if (!_prepared) Write(bus, RegBrightness, 100);
            if (_shown != color) Write(bus, RegMode, ModeStatic);
            _shown = color;
            _prepared = true;
            _failures = 0;
            if (Status.StartsWith("The graphics card missed")) Status = $"Connected: {bus.Name}.";
        }
        catch (Exception e)
        {
            // The driver shares this line with its own work, so one refused frame is normal: skip it
            // and carry on. Only a card that keeps refusing is treated as gone.
            _shown = null;
            if (++_failures < 25) { Status = $"The graphics card missed a color ({e.Message}); carrying on."; return; }
            _bus = null;
            _failures = 0;
            Status = $"The graphics card stopped answering: {e.Message}";
            throw;
        }
    }

    private void Write(II2cBus bus, byte register, byte value)
    {
        // The driver sometimes answers "busy"; a short wait and another try gets through.
        for (var attempt = 0; ; attempt++)
        {
            try { bus.WriteByte(Address, register, value); break; }
            catch (IOException) when (attempt < 3) { _sleep(TimeSpan.FromMilliseconds(30)); }
        }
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
    }
}
