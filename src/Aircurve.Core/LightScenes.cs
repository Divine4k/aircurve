namespace Aircurve.Core;

/// <summary>
/// Animated patterns on a flat canvas, the view through the glass side of the case. Every LED
/// shows the color of the canvas at the spot where it sits, so the whole PC mimics the pattern.
/// x runs left to right and y from the floor up, both 0 to 1. The dashboard previews a pattern by
/// asking the service for the canvas, so this is the only place the patterns are written.
/// </summary>
public static class LightScenes
{
    public static readonly IReadOnlyList<(string Id, string Name)> All =
    [
        ("plasma", "Plasma"), ("aurora", "Aurora"), ("fire", "Fire"), ("ripples", "Ripples"), ("swirl", "Swirl"),
        ("lava", "Lava lamp"), ("rain", "Rain"), ("scanner", "Scanner"), ("stars", "Starlight"), ("bands", "Color bands"),
    ];

    /// <summary>How fast the pattern's clock runs: speed 0 is a slow drift, 100 is lively.</summary>
    public static double Rate(int speed) => 0.15 * Math.Pow(20, Math.Clamp(speed, 0, 100) / 100.0);

    /// <summary>The engine passes Unix seconds; that is far too big for the noise maths, so the clock wraps about once an hour.</summary>
    public static double Clock(double seconds) => seconds % 4096.0;

    public static void Render(LightRule rule, double seconds, ReadOnlySpan<Vec3> positions, Span<Rgb> leds)
    {
        var palette = Palette(rule);
        var t = Clock(seconds) * Rate(rule.Speed);
        var brightness = Math.Clamp(rule.Brightness, 0, 100) / 100.0;
        for (var i = 0; i < leds.Length; i++)
        {
            var p = positions.Length > 0 ? positions[Math.Min(i, positions.Length - 1)] : new Vec3(0.5, 0.5, 0.5);
            leds[i] = Scale(Sample(rule.Scene, p.X, p.Y, t, palette), brightness);
        }
    }

    /// <summary>The whole canvas as a grid of colors, row 0 at the floor, for the dashboard's preview.</summary>
    public static byte[] Canvas(LightRule rule, double seconds, int width, int height)
    {
        var palette = Palette(rule);
        var t = Clock(seconds) * Rate(rule.Speed);
        var brightness = Math.Clamp(rule.Brightness, 0, 100) / 100.0;
        var data = new byte[width * height * 3];
        for (var j = 0; j < height; j++)
            for (var i = 0; i < width; i++)
            {
                var c = Scale(Sample(rule.Scene, (i + 0.5) / width, (j + 0.5) / height, t, palette), brightness);
                var o = (j * width + i) * 3;
                data[o] = c.R; data[o + 1] = c.G; data[o + 2] = c.B;
            }
        return data;
    }

    private static List<Rgb> Palette(LightRule rule)
    {
        var colors = new List<Rgb>();
        foreach (var c in rule.Colors) if (Rgb.TryParse(c, out var rgb)) colors.Add(rgb);
        return colors;
    }

    /// <summary>A color from the chosen palette, looping; the rainbow when no colors were chosen.</summary>
    private static Rgb Pick(List<Rgb> palette, double v)
    {
        v -= Math.Floor(v);
        if (palette.Count == 0) return LightEffects.Hue(v);
        if (palette.Count == 1) return palette[0];
        var x = v * palette.Count;
        var i = (int)Math.Floor(x) % palette.Count;
        return Rgb.Lerp(palette[i], palette[(i + 1) % palette.Count], (float)(x - Math.Floor(x)));
    }

    public static Rgb Sample(string? scene, double x, double y, double t, List<Rgb> palette)
    {
        switch (scene)
        {
            case "aurora":
            {
                // Curtains of light that sway sideways and fade toward the floor.
                var sway = Noise(x * 2.2 + t * 0.25, t * 0.18, 3.1);
                var curtain = Noise(x * 5 + sway * 2.5, t * 0.3, 9.7);
                var height = Math.Clamp((y - 0.15 + 0.5 * Noise(x * 3, t * 0.2, 1.3)) * 1.4, 0, 1);
                return Scale(Pick(palette, 0.35 + 0.35 * sway + 0.15 * y), Math.Pow(curtain, 1.6) * height * 1.5);
            }
            case "fire":
            {
                // Flames rise: the noise scrolls upward and cools with height.
                var flicker = Noise(x * 4.5, y * 3 - t * 1.6, t * 0.5) * 0.7 + Noise(x * 9, y * 6 - t * 2.4, 4.2) * 0.3;
                var heat = Math.Clamp(flicker * 1.7 - y * 1.15 + 0.25, 0, 1);
                if (palette.Count > 0) return Scale(Pick(palette, heat * 0.999), Math.Min(1, heat * 1.6));
                return new Rgb(B(Math.Min(1, heat * 2.2)), B(Math.Clamp(heat * 2.2 - 0.75, 0, 1)), B(Math.Clamp(heat * 3 - 2.3, 0, 1)));
            }
            case "ripples":
            {
                var d = Math.Sqrt((x - 0.5) * (x - 0.5) + (y - 0.5) * (y - 0.5));
                var wave = 0.5 + 0.5 * Math.Sin((d * 9 - t * 2.2) * Math.PI);
                return Scale(Pick(palette, d * 1.2 - t * 0.12), 0.12 + 0.88 * wave * wave);
            }
            case "swirl":
            {
                var d = Math.Sqrt((x - 0.5) * (x - 0.5) + (y - 0.5) * (y - 0.5));
                var a = Math.Atan2(y - 0.5, x - 0.5) / (2 * Math.PI);
                return Pick(palette, a + d * 1.4 - t * 0.25);
            }
            case "lava":
            {
                // Slow blobs: thick noise, pushed toward its extremes so the blobs have edges.
                var n = Noise(x * 2.4 + t * 0.12, y * 2.4 - t * 0.2, t * 0.15);
                var blob = Smooth(Math.Clamp((n - 0.35) * 3.2, 0, 1));
                return Scale(Pick(palette, 0.1 + n * 0.7 + t * 0.03), 0.1 + 0.9 * blob);
            }
            case "rain":
            {
                // Each column has its own drop, speed and start, falling with a short tail.
                const int columns = 14;
                var col = Math.Min(columns - 1, (int)(x * columns));
                var speed = 0.5 + Hash(col, 1, 7);
                var head = 1.3 - Frac(t * 0.45 * speed + Hash(col, 2, 7)) * 1.6;
                var behind = y - head;
                var drop = behind >= 0 && behind < 0.3 ? Math.Pow(1 - behind / 0.3, 2) : 0;
                return Scale(Pick(palette, 0.55 + Hash(col, 3, 7) * 0.2), drop);
            }
            case "scanner":
            {
                // A bright bar that runs side to side and leaves a glow behind.
                var pos = 0.5 + 0.5 * Math.Sin(t * 1.6);
                var d = Math.Abs(x - pos);
                return Scale(Pick(palette, 0.0 + t * 0.02), Math.Clamp(1 - d * 4.5, 0, 1) * Math.Clamp(1 - d * 4.5, 0, 1) + 0.03);
            }
            case "stars":
            {
                // A dim sky where cells twinkle on their own time.
                var (cx, cy) = (Math.Floor(x * 16), Math.Floor(y * 12));
                var seed = Hash((int)cx, (int)cy, 5);
                var twinkle = Math.Pow(Math.Max(0, Math.Sin(t * (0.6 + seed * 1.8) + seed * 40)), 6);
                return Scale(Pick(palette, seed + t * 0.01), 0.05 + 0.95 * twinkle * (seed > 0.35 ? 1 : 0.2));
            }
            case "bands":
                // Slanted stripes of color sliding across.
                return Pick(palette, x * 1.1 + y * 0.6 - t * 0.3);
            default:
            {
                // Plasma: a few slow waves added together.
                var v = Math.Sin(x * 6.2 + t) + Math.Sin(y * 5.1 - t * 0.8) + Math.Sin((x + y) * 4.3 + t * 0.6)
                    + Math.Sin(Math.Sqrt((x - 0.5) * (x - 0.5) + (y - 0.5) * (y - 0.5)) * 9 - t * 1.2);
                return Pick(palette, v * 0.14 + t * 0.04);
            }
        }
    }

    private static byte B(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
    private static Rgb Scale(Rgb c, double k) { k = Math.Clamp(k, 0, 1); return new((byte)Math.Round(c.R * k), (byte)Math.Round(c.G * k), (byte)Math.Round(c.B * k)); }
    private static double Frac(double v) => v - Math.Floor(v);
    private static double Smooth(double v) => v * v * (3 - 2 * v);

    /// <summary>A repeatable pseudo-random number, 0 to 1, for a grid point.</summary>
    private static double Hash(int x, int y, int z)
    {
        unchecked
        {
            var h = (uint)(x * 374761393 + y * 668265263 + z * 1274126177);
            h = (h ^ (h >> 13)) * 1274126177u;
            return ((h ^ (h >> 16)) & 0xFFFFFF) / (double)0x1000000;
        }
    }

    /// <summary>Smooth noise, 0 to 1: random values on a grid, blended between grid points.</summary>
    private static double Noise(double x, double y, double z)
    {
        int xi = (int)Math.Floor(x), yi = (int)Math.Floor(y), zi = (int)Math.Floor(z);
        double fx = Smooth(x - xi), fy = Smooth(y - yi), fz = Smooth(z - zi);
        double Mix(double a, double b, double k) => a + (b - a) * k;
        double Plane(int zz) => Mix(Mix(Hash(xi, yi, zz), Hash(xi + 1, yi, zz), fx), Mix(Hash(xi, yi + 1, zz), Hash(xi + 1, yi + 1, zz), fx), fy);
        return Mix(Plane(zi), Plane(zi + 1), fz);
    }
}
