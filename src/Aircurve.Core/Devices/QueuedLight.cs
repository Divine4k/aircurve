namespace Aircurve.Core.Devices;

/// <summary>
/// Sends frames to a slow device on its own thread, always the newest one. Without this a part
/// that takes a tenth of a second per color would hold up the fast parts and make them stutter.
/// </summary>
public sealed class QueuedLight : ILightDevice, IDisposable
{
    private readonly ILightDevice _inner;
    private readonly object _gate = new();
    private readonly object _io = new();
    private Rgb[]? _pending;
    private Exception? _error;
    private bool _stop;

    public QueuedLight(ILightDevice inner)
    {
        _inner = inner;
        new Thread(Run) { IsBackground = true, Name = $"Aircurve light: {inner.Name}" }.Start();
    }

    public string Name => _inner.Name;
    public string Type => _inner.Type;
    public int LedCount => _inner.LedCount;
    public int FrameLeds => _inner.FrameLeds;
    public int MaxFps => _inner.MaxFps;
    public void SetColor(Rgb color) => SetLeds([color]);

    public void SetLeds(ReadOnlySpan<Rgb> leds)
    {
        lock (_gate)
        {
            // A failure from an earlier frame is reported on the next one, so the caller reconnects.
            if (_error is { } e) { _error = null; throw new InvalidOperationException(e.Message, e); }
            _pending = leds.ToArray();
            Monitor.Pulse(_gate);
        }
    }

    public bool TrySetEffect(LightRule rule)
    {
        lock (_gate) _pending = null;
        // Wait for a frame that is on its way out, so the effect isn't overwritten by it.
        lock (_io) return _inner.TrySetEffect(rule);
    }

    private void Run()
    {
        while (true)
        {
            Rgb[] frame;
            lock (_gate)
            {
                while (_pending == null && !_stop) Monitor.Wait(_gate);
                if (_stop) return;
                frame = _pending!;
                _pending = null;
            }
            try { lock (_io) _inner.SetLeds(frame); }
            catch (Exception e) { lock (_gate) _error = e; }
        }
    }

    public void Dispose()
    {
        lock (_gate) { _stop = true; Monitor.Pulse(_gate); }
    }
}
