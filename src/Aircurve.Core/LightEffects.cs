namespace Aircurve.Core;

/// <summary>
/// Turns a lighting rule into colors for every LED of a device at one moment in time.
/// All devices share the same clock, so moving effects stay in step across the whole PC.
/// </summary>
public static class LightEffects
{
    /// <summary>Effects that change by themselves and so need many frames a second.</summary>
    public static bool Animated(LightMode mode) =>
        mode is not (LightMode.Static or LightMode.Temperature or LightMode.Off);

    /// <summary>Effects built on the one color the user picks.</summary>
    public static bool UsesColor(LightMode mode) =>
        mode is LightMode.Static or LightMode.Breathing or LightMode.Comet or LightMode.Pulse or LightMode.Strobe or LightMode.Wave or LightMode.Chase
            or LightMode.Bounce or LightMode.Spinner or LightMode.Twinkle or LightMode.Lightning or LightMode.Candle or LightMode.MeteorRain;

    /// <summary>Effects built on a list of at least two colors.</summary>
    public static bool UsesPalette(LightMode mode) =>
        mode is LightMode.Gradient or LightMode.ColorShift or LightMode.Wipe or LightMode.Aurora or LightMode.Police;

    /// <summary>Seconds for one full cycle: speed 0 is slow and calm, 100 is fast.</summary>
    public static double Period(LightMode mode, int speed)
    {
        var s = Math.Clamp(speed, 0, 100) / 100.0;
        var (slow, fast) = mode switch
        {
            LightMode.Breathing => (9.0, 1.2),
            LightMode.Spectrum => (40.0, 3.0),
            LightMode.Comet or LightMode.RainbowComet => (5.0, 0.6),
            LightMode.Pulse => (2.4, 0.7),
            LightMode.Strobe => (1.5, 0.25),
            LightMode.ColorShift => (30.0, 2.0),
            LightMode.Wave or LightMode.Chase or LightMode.Spinner => (6.0, 0.5),
            LightMode.Bounce => (5.0, 0.7),
            LightMode.Wipe => (12.0, 1.5),
            LightMode.Police => (2.0, 0.5),
            LightMode.MeteorRain => (8.0, 1.2),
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
        // The clock for effects with chance in them. Real time is too big for the hash maths, so it wraps about once an hour.
        var random = seconds % 4096.0 * RandomRate(rule.Speed);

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
            case LightMode.Pulse:
                // A heartbeat: a strong beat, a softer one right after, then a rest.
                leds.Fill(Scale(baseColor, 0.05 + 0.95 * Math.Max(Beat(phase, 0), 0.7 * Beat(phase, 0.18))));
                break;
            case LightMode.Strobe:
                leds.Fill(phase < 0.12 ? baseColor : Rgb.Black);
                break;
            case LightMode.ColorShift:
                leds.Fill(Sample(Palette(rule), phase));
                break;
            case LightMode.Wave:
                {
                    var waves = n >= 12 ? 2 : 1;
                    for (var i = 0; i < n; i++)
                        leds[i] = Scale(baseColor, 0.08 + 0.92 * (0.5 + 0.5 * Math.Cos(2 * Math.PI * ((double)i / n * waves - phase))));
                    break;
                }
            case LightMode.Chase:
                {
                    var dashes = Math.Max(1, (int)Math.Round(n / 8.0));
                    for (var i = 0; i < n; i++)
                    {
                        var x = Frac((double)i / n * dashes - phase);
                        leds[i] = Scale(baseColor, Math.Clamp((0.25 - Math.Abs(x - 0.25)) / 0.08, 0, 1));
                    }
                    break;
                }
            case LightMode.Bounce:
                {
                    // One light running to the end and back.
                    var there = phase < 0.5 ? phase * 2 : 2 - phase * 2;
                    if (n == 1) { leds[0] = Scale(baseColor, 0.1 + 0.9 * there); break; }
                    var pos = there * (n - 1);
                    var width = Math.Max(1.5, n / 8.0);
                    for (var i = 0; i < n; i++) leds[i] = Scale(baseColor, Math.Pow(Math.Max(0, 1 - Math.Abs(i - pos) / width), 2));
                    break;
                }
            case LightMode.Spinner:
                {
                    var heads = Math.Max(1, (int)Math.Round(n / 8.0));
                    for (var i = 0; i < n; i++) leds[i] = Scale(baseColor, Math.Pow(Frac((double)i / n * heads - phase), 3));
                    break;
                }
            case LightMode.Wipe:
                {
                    // Each color in turn pours over the one before it.
                    var colors = Palette(rule);
                    var at = phase * colors.Count;
                    var k = Math.Min(colors.Count - 1, (int)Math.Floor(at));
                    var filled = at - k;
                    for (var i = 0; i < n; i++) leds[i] = (i + 0.5) / n <= filled ? colors[k] : colors[(k + colors.Count - 1) % colors.Count];
                    break;
                }
            case LightMode.Twinkle:
            case LightMode.Confetti:
                {
                    var confetti = rule.Mode == LightMode.Confetti;
                    for (var i = 0; i < n; i++)
                    {
                        // Every LED has its own rhythm; in each beat it either sparkles or stays quiet.
                        var at = random + Hash(i, 1) * 8;
                        var beat = (int)Math.Floor(at);
                        var spark = Hash(i, beat) < (confetti ? 0.4 : 0.3) ? Math.Pow(Math.Sin(Math.PI * (at - beat)), 2) : 0;
                        leds[i] = confetti ? Scale(Hue(Hash(beat, i + 77)), spark) : Scale(baseColor, 0.12 + 0.88 * spark);
                    }
                    break;
                }
            case LightMode.Fire:
                for (var i = 0; i < n; i++)
                {
                    var heat = 0.25 + 0.75 * (0.65 * Noise(i * 0.35, random * 1.6) + 0.35 * Noise(i * 0.9 + 40, random * 3.1));
                    leds[i] = new Rgb(Byte(Math.Min(1, heat * 1.5)), Byte(Math.Clamp((heat - 0.35) * 1.4, 0, 1) * 0.85), Byte(Math.Clamp((heat - 0.8) * 2, 0, 1) * 0.4));
                }
                break;
            case LightMode.Aurora:
                {
                    var colors = Palette(rule);
                    for (var i = 0; i < n; i++)
                    {
                        var where = Noise(i * 0.12, random * 0.35) * (colors.Count - 1.0) / colors.Count;
                        leds[i] = Scale(Sample(colors, where), 0.3 + 0.7 * Noise(i * 0.2 + 50, random * 0.5));
                    }
                    break;
                }
            case LightMode.Lightning:
                {
                    // Quiet most of the time; now and then a flickering flash on the whole PC at once.
                    var storm = random * 0.6;
                    var slot = (int)Math.Floor(storm);
                    var into = storm - slot;
                    var flash = Hash(slot, 9) < 0.45 && into < 0.5 ? (Hash(slot, 100 + (int)Math.Floor(into * 16)) > 0.4 ? 1.0 : 0.25) * (1 - into * 2) : 0;
                    leds.Fill(Scale(Rgb.Lerp(baseColor, new Rgb(255, 255, 255), 0.6f), 0.04 + 0.96 * flash));
                    break;
                }
            case LightMode.Police:
                {
                    var colors = Palette(rule);
                    var (left, right) = (colors[0], colors[colors.Count > 1 ? 1 : 0]);
                    var leftTurn = phase < 0.5;
                    var into = Frac(phase * 2);
                    var on = into < 0.3 || (into > 0.45 && into < 0.75);
                    for (var i = 0; i < n; i++)
                    {
                        var isLeft = n == 1 ? leftTurn : i < n / 2.0;
                        leds[i] = on && isLeft == leftTurn ? (isLeft ? left : right) : Rgb.Black;
                    }
                    break;
                }
            case LightMode.Candle:
                for (var i = 0; i < n; i++)
                    leds[i] = Scale(baseColor, 0.35 + 0.65 * (0.7 * Noise(3.3, random * 2.2) + 0.3 * Noise(i * 0.5 + 9, random * 3.5)));
                break;
            case LightMode.MeteorRain:
                for (var i = 0; i < n; i++)
                {
                    var level = 0.0;
                    for (var m = 0; m < 3; m++)
                    {
                        var behind = Frac(phase * (m + 1) + m * 0.37 - (double)i / n);
                        if (n == 1) behind = Frac(phase * (m + 1) + m * 0.37);
                        if (behind < 0.2) level = Math.Max(level, Math.Pow(1 - behind / 0.2, 2) * (1 - 0.25 * m));
                    }
                    leds[i] = Scale(baseColor, level);
                }
                break;
            case LightMode.RainbowComet:
                {
                    if (n == 1) { leds[0] = Scale(Hue(phase), Math.Pow(1 - phase, 2)); break; }
                    for (var i = 0; i < n; i++)
                    {
                        var behind = Frac(phase - (double)i / n);
                        leds[i] = Scale(Hue((double)i / n + phase), behind < 0.4 ? Math.Pow(1 - behind / 0.4, 2) : 0);
                    }
                    break;
                }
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

    /// <summary>Beats a second for effects with chance in them: speed 0 is 0.4, 100 is 4.</summary>
    public static double RandomRate(int speed) => 0.4 * Math.Pow(10, Math.Clamp(speed, 0, 100) / 100.0);

    private static double Beat(double phase, double start)
    {
        var x = (phase - start) / 0.14;
        return x is >= 0 and <= 1 ? Math.Pow(Math.Sin(Math.PI * x), 2) : 0;
    }

    /// <summary>A repeatable "random" number from 0 to 1 for a pair of whole numbers. app.js has the same one.</summary>
    public static double Hash(int a, int b)
    {
        unchecked
        {
            var x = (uint)a * 374761393u + (uint)b * 668265263u;
            x = (x ^ (x >> 13)) * 1274126177u;
            x ^= x >> 16;
            return x / 4294967296.0;
        }
    }

    /// <summary>Smooth noise from 0 to 1.</summary>
    public static double Noise(double x, double y)
    {
        var (xi, yi) = ((int)Math.Floor(x), (int)Math.Floor(y));
        var (fx, fy) = (x - xi, y - yi);
        fx = fx * fx * (3 - 2 * fx); fy = fy * fy * (3 - 2 * fy);
        var top = Hash(xi, yi) + (Hash(xi + 1, yi) - Hash(xi, yi)) * fx;
        var bottom = Hash(xi, yi + 1) + (Hash(xi + 1, yi + 1) - Hash(xi, yi + 1)) * fx;
        return top + (bottom - top) * fy;
    }

    private static byte Byte(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);

    private static Rgb Scale(Rgb c, double k) =>
        new((byte)Math.Round(c.R * k), (byte)Math.Round(c.G * k), (byte)Math.Round(c.B * k));

    private static double Frac(double v) => v - Math.Floor(v);
}
