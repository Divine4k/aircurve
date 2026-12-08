using Aircurve.Core;
using OpenRGB.NET;

namespace Aircurve.Service.Hardware;

/// <summary>
/// Lighting through the OpenRGB SDK server (OpenRGB must be running with "Start Server" on).
/// OpenRGB already talks to the Lian Li UNI HUB, the NZXT Kraken and MSI Mystic Light.
/// </summary>
public sealed class OpenRgbLighting(ILogger<OpenRgbLighting> log, Func<OpenRgbConfig> settings) : ILighting
{
    private OpenRgbClient? _client;
    private Device[] _devices = [];
    private IReadOnlyList<LightDeviceInfo> _info = [];

    public bool Connected => _client?.Connected ?? false;
    public IReadOnlyList<LightDeviceInfo> Devices => Connected ? _info : [];

    public void TryConnect()
    {
        try
        {
            _client?.Dispose();
            var s = settings();
            _client = new OpenRgbClient(s.Host, s.Port, "Aircurve");
            _devices = _client.GetAllControllerData();
            _info = _devices.Select(d => new LightDeviceInfo(d.Index, d.Name, d.Type.ToString(), d.Leds.Length)).ToList();
            foreach (var d in _devices)
            {
                try { _client.SetCustomMode(d.Index); }
                catch (Exception e) { log.LogDebug(e, "No direct mode on {Device}", d.Name); }
            }
            log.LogInformation("Connected to OpenRGB: {Devices}", string.Join(", ", _info.Select(d => d.Name)));
        }
        catch (Exception e)
        {
            log.LogDebug("OpenRGB not reachable: {Message}", e.Message);
            _client?.Dispose();
            _client = null;
            _info = [];
        }
    }

    public void SetColor(int deviceIndex, Rgb color)
    {
        if (_client == null) return;
        var dev = _devices.FirstOrDefault(d => d.Index == deviceIndex);
        if (dev == null || dev.Leds.Length == 0) return;
        var colors = new Color[dev.Leds.Length];
        Array.Fill(colors, new Color(color.R, color.G, color.B));
        try { _client.UpdateLeds(deviceIndex, colors); }
        catch
        {
            // Connection dropped; the engine will reconnect on a later tick.
            _client.Dispose();
            _client = null;
            throw;
        }
    }

    public void Dispose() => _client?.Dispose();
}
