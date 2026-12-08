namespace Aircurve.Core;

/// <summary>
/// Turns a lighting rule into colors for every LED of a device at one moment in time.
/// All devices share the same clock, so moving effects stay in step across the whole PC.
/// </summary>
public static class LightEffects
{
    /// <summary>Effects that change by themselves and so need many frames a second.</summary>
    public static bool Animated(LightMode mode) =>
        mode is LightMode.Breathing or LightMode.Spectrum or LightMode.Rainbow or LightMode.Gradient or LightMode.Comet or LightMode.Scene;

    /// <summary>Seconds for one full cycle: speed 0 is slow and calm, 100 is fast.</summary>
    public static double Period(LightMode mode, int speed)
    {
        var s = Math.Clamp(speed, 0, 100) / 100.0;
        var (slow, fast) = mode switch
        {
            LightMode.Breathing => (9.0, 1.2),
            LightMode.Spectrum => (40.0, 3.0),
            LightMode.Comet => (5.0, 0.6),
            _ => (16.0, 1.5),
        };
        // Even steps on the slider should feel like even steps in speed.
        return slow * Math.Pow(fast / slow, s);
    }

    /// <summary>Effects that can sweep across the whole case instead of running around each part.</summary>
    public static bool Spatial(LightMode mode) => mode is LightMode.Rainbow or LightMode.Gradient or LightMode.Comet;

    /// <param name="along">
    /// For an effect that sweeps across the case: how far along the sweep each LED sits, 0 to 1.
    /// Without it the effect runs around the part, from its first LED to its last.
    /// </param>
    public static void Render(LightRule rule, double seconds, float? temperature, Span<Rgb> leds, ReadOnlySpan<double> along = default)
    {
        var n = leds.Length;
        if (n == 0) return;
        if (along.Length == n && Spatial(rule.Mode)) { RenderAcross(rule, seconds, leds, along); return; }
        var phase = Frac(seconds / Period(rule.Mode, rule.Speed));
        if (rule.Reverse) phase = 1 - phase;
        var baseColor = Rgb.TryParse(rule.Color, out var parsed) ? parsed : Rgb.Black;

        switch (rule.Mode)
        {
            case LightMode.Off:
                leds.Fill(Rgb.Black);
                return;
            case LightMode.Static:
                leds.Fill(baseColor);
                break;
            case LightMode.Temperature:
                leds.Fill(TemperatureColor(rule, temperature));
                break;
            case LightMode.Breathing:
                // Never fully dark, so the PC doesn't look switched off between breaths.
                leds.Fill(Scale(baseColor, 0.06 + 0.94 * (0.5 - 0.5 * Math.Cos(phase * 2 * Math.PI))));
                break;
            case LightMode.Spectrum:
                leds.Fill(Hue(phase));
                break;
            case LightMode.Rainbow:
                for (var i = 0; i < n; i++) leds[i] = Hue(Frac((double)i / n + phase));
                break;
            case LightMode.Gradient:
                var palette = Palette(rule);
                for (var i = 0; i < n; i++) leds[i] = Sample(palette, Frac((double)i / n + phase));
                break;
            case LightMode.Comet:
                if (n == 1)
                {
                    leds[0] = Scale(baseColor, Math.Pow(1 - phase, 2));
                    break;
                }
                var head = phase * n;
                var tail = Math.Max(2.0, n / 3.0);
                for (var i = 0; i < n; i++)
                {
                    // How far this LED is behind the head, going round the loop.
                    var behind = rule.Reverse ? Frac((i - head) / n) * n : Frac((head - i) / n) * n;
                    leds[i] = Scale(baseColor, behind < tail ? Math.Pow(1 - behind / tail, 2) : 0);
                }
                break;
        }

        var brightness = Math.Clamp(rule.Brightness, 0, 100) / 100.0;
        if (brightness < 1) for (var i = 0; i < n; i++) leds[i] = Scale(leds[i], brightness);
    }

    private static void RenderAcross(LightRule rule, double seconds, Span<Rgb> leds, ReadOnlySpan<double> along)
    {
        var n = leds.Length;
        var phase = Frac(seconds / Period(rule.Mode, rule.Speed));
        var baseColor = Rgb.TryParse(rule.Color, out var parsed) ? parsed : Rgb.Black;
        var palette = rule.Mode == LightMode.Gradient ? Palette(rule) : null;
        // The comet starts a tail's length before the case and leaves it completely before the next one.
        const double tail = 0.35;
        var head = phase * (1 + tail);
        for (var i = 0; i < n; i++)
        {
            // Backward runs the same picture from the other end.
            var u = rule.Reverse ? 1 - along[i] : along[i];
            switch (rule.Mode)
            {
                case LightMode.Rainbow: leds[i] = Hue(Frac(u - phase)); break;
                case LightMode.Gradient: leds[i] = Sample(palette!, Frac(u - phase)); break;
                default:
                    var behind = head - u;
                    leds[i] = Scale(baseColor, behind >= 0 && behind < tail ? Math.Pow(1 - behind / tail, 2) : 0);
                    break;
            }
        }
        var brightness = Math.Clamp(rule.Brightness, 0, 100) / 100.0;
        if (brightness < 1) for (var i = 0; i < n; i++) leds[i] = Scale(leds[i], brightness);
    }

    public static Rgb TemperatureColor(LightRule rule, float? temperature)
    {
        var stops = rule.Gradient.OrderBy(s => s.Temperature).ToList();
        if (stops.Count == 0) return Rgb.Black;
        // No reading: show the hottest color so a broken sensor is visible.
        var t = temperature ?? float.MaxValue;
        if (t <= stops[0].Temperature) return Rgb.Parse(stops[0].Color);
        for (var i = 1; i < stops.Count; i++)
            if (t <= stops[i].Temperature)
            {
                var (a, b) = (stops[i - 1], stops[i]);
                var span = b.Temperature - a.Temperature;
                return Rgb.Lerp(Rgb.Parse(a.Color), Rgb.Parse(b.Color), span <= 0 ? 1 : (t - a.Temperature) / span);
            }
        return Rgb.Parse(stops[^1].Color);
    }

    private static List<Rgb> Palette(LightRule rule)
    {
        var colors = new List<Rgb>();
        foreach (var c in rule.Colors) if (Rgb.TryParse(c, out var rgb)) colors.Add(rgb);
        if (colors.Count == 0) colors.Add(Rgb.TryParse(rule.Color, out var one) ? one : Rgb.Black);
        return colors;
    }

    /// <summary>A point on a palette that loops back to its first color.</summary>
    private static Rgb Sample(List<Rgb> palette, double position)
    {
        if (palette.Count == 1) return palette[0];
        var x = position * palette.Count;
        var i = (int)Math.Floor(x) % palette.Count;
        return Rgb.Lerp(palette[i], palette[(i + 1) % palette.Count], (float)(x - Math.Floor(x)));
    }

    public static Rgb Hue(double h)
    {
        var x = Frac(h) * 6;
        var f = x - Math.Floor(x);
        byte B(double v) => (byte)Math.Round(v * 255);
        return (int)Math.Floor(x) switch
        {
            0 => new(255, B(f), 0),
            1 => new(B(1 - f), 255, 0),
            2 => new(0, 255, B(f)),
            3 => new(0, B(1 - f), 255),
            4 => new(B(f), 0, 255),
            _ => new(255, 0, B(1 - f)),
        };
    }

    private static Rgb Scale(Rgb c, double k) =>
        new((byte)Math.Round(c.R * k), (byte)Math.Round(c.G * k), (byte)Math.Round(c.B * k));

    private static double Frac(double v) => v - Math.Floor(v);
}
