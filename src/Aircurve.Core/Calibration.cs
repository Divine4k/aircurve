namespace Aircurve.Core;

public sealed record CalibrationPoint(float Percent, float Rpm);
public sealed record CalibrationResult(string Fan, float MaxRpm, float? StopPercent, float? StartPercent, IReadOnlyList<CalibrationPoint> Points);

/// <summary>
/// Measures a fan: full speed, then down in steps to find where it stops, then up to find where it starts.
/// The engine leaves the fan alone while this runs. Other fans keep following their curves.
/// </summary>
public sealed class Calibrator(ControlEngine engine, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(4);
    public float Step { get; init; } = 10;

    public async Task<CalibrationResult> RunAsync(FanConfig fan, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (fan.RpmSensor is null) throw new InvalidOperationException($"{fan.Name} has no RPM sensor, so it can't be measured.");
        engine.Hold(fan.Name);
        try
        {
            var points = new List<CalibrationPoint>();
            async Task<float> Measure(float pct)
            {
                engine.SetRaw(fan.Control, pct);
                await _delay(Settle, ct);
                var rpm = engine.ReadRaw(fan.RpmSensor!) ?? 0;
                points.Add(new(pct, rpm));
                progress?.Report($"{pct:0}% → {rpm:0} RPM");
                return rpm;
            }

            var max = await Measure(100);
            if (max <= 0) throw new InvalidOperationException($"{fan.Name} reads 0 RPM at 100%. Check the RPM sensor and the cable.");

            float? stop = null;
            for (var p = 100 - Step; p >= 0; p -= Step)
            {
                if (await Measure(p) <= 0) { stop = p; break; }
            }

            float? start = null;
            if (stop is { } s)
            {
                for (var p = s; p <= 100; p += Step / 2)
                {
                    if (await Measure(p) > 0) { start = p; break; }
                }
            }
            return new CalibrationResult(fan.Name, max, stop, start, points);
        }
        finally
        {
            engine.Unhold(fan.Name);
        }
    }

    /// <summary>Copies a result into the fan's settings with a safety margin.</summary>
    public static void Apply(FanConfig fan, CalibrationResult r)
    {
        fan.MaxRpm = r.MaxRpm;
        if (r.StopPercent is { } stop)
        {
            fan.MinPercent = Math.Min(100, stop + 10);
            fan.StartPercent = Math.Min(100, (r.StartPercent ?? stop) + 10);
        }
        else
        {
            // Never stopped, even at 0%: the lowest setting is safe.
            fan.MinPercent = 0;
            fan.StartPercent = null;
        }
    }
}
