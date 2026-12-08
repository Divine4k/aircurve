namespace Aircurve.Core;

/// <summary>A point inside the case: every axis runs from 0 to 1.</summary>
public readonly record struct Vec3(double X, double Y, double Z);

/// <summary>
/// Where every LED sits inside the case, worked out from where a part was placed in the layout
/// view. X runs left to right as seen through the side panel, Y from the floor up, Z from the
/// far side toward the glass. The dashboard draws from the same rules (app.js, layoutPositions).
/// </summary>
public static class LightLayout
{
    public const int LedsPerFan = 16;
    // Sizes are in case lengths (a mid tower is about 45 cm long): 120 mm fans, a 47 mm LED ring,
    // and memory LEDs 12 mm apart. A case is taller than long and much less deep, so a real size
    // covers a different share of each axis.
    public const double FanSpacing = 0.267, FanRadius = 0.105, LedSpacing = 0.027;
    public static readonly Vec3 CaseSize = new(1, 1.04, 0.49);
    private static double Size(LayoutAxis a) => a switch { LayoutAxis.X => CaseSize.X, LayoutAxis.Y => CaseSize.Y, _ => CaseSize.Z };

    /// <summary>A sensible place for a part nobody has placed yet, so "across the build" works out of the box.</summary>
    public static LayoutPart Default(string device, string type, int nth = 0) => type switch
    {
        "Fans" => new() { Device = device, X = 0.5, Y = 0.95 - 0.2 * nth, Z = 0.5, Facing = LayoutAxis.Y, Along = LayoutAxis.X },
        "Cooler" => new() { Device = device, X = 0.42, Y = 0.7, Z = 0.4, Facing = LayoutAxis.Z, Along = LayoutAxis.X },
        "Graphics card" => new() { Device = device, X = 0.42, Y = 0.4, Z = 0.45, Facing = LayoutAxis.Z, Along = LayoutAxis.X },
        "Memory" => new() { Device = device, X = 0.6 + 0.035 * nth, Y = 0.7, Z = 0.3, Facing = LayoutAxis.Z, Along = LayoutAxis.Y },
        _ => new() { Device = device, X = 0.25, Y = 0.55, Z = 0.12, Facing = LayoutAxis.Z, Along = LayoutAxis.X },
    };

    /// <summary>One case length along an axis, as a share of that axis.</summary>
    private static Vec3 Unit(LayoutAxis a) => a switch { LayoutAxis.X => new(1 / Size(a), 0, 0), LayoutAxis.Y => new(0, 1 / Size(a), 0), _ => new(0, 0, 1 / Size(a)) };

    /// <summary>The direction a row runs: the chosen one, unless that is the way the part faces.</summary>
    public static LayoutAxis RowAxis(LayoutPart p) =>
        p.Along != p.Facing ? p.Along : p.Facing == LayoutAxis.X ? LayoutAxis.Y : LayoutAxis.X;

    public static Vec3[] Positions(LayoutPart part, string type, int leds)
    {
        leds = Math.Max(1, leds);
        var at = new Vec3[leds];
        var row = RowAxis(part);
        var u = Unit(row);
        if (type == "Fans" && leds >= LedsPerFan)
        {
            // The third axis: neither the way the fans face nor the way the row runs.
            var v = Unit((LayoutAxis)(3 - (int)part.Facing - (int)row));
            // The row is centered on the fans this group really has; a longer strip carries on past its end.
            var fans = part.Count > 0 ? part.Count : (leds + LedsPerFan - 1) / LedsPerFan;
            for (var i = 0; i < leds; i++)
            {
                var fan = i / LedsPerFan;
                if (part.Flip) fan = fans - 1 - fan;
                var along = (fan - (fans - 1) / 2.0) * FanSpacing;
                var a = 2 * Math.PI * (i % LedsPerFan) / LedsPerFan;
                var (c, s) = (Math.Cos(a) * FanRadius, Math.Sin(a) * FanRadius);
                at[i] = new(part.X + u.X * (along + c) + v.X * s, part.Y + u.Y * (along + c) + v.Y * s, part.Z + u.Z * (along + c) + v.Z * s);
            }
            return at;
        }
        for (var i = 0; i < leds; i++)
        {
            var along = (i - (leds - 1) / 2.0) * LedSpacing * (part.Flip ? -1 : 1);
            at[i] = new(part.X + u.X * along, part.Y + u.Y * along, part.Z + u.Z * along);
        }
        return at;
    }

    /// <summary>How far along the chosen direction each LED is, 0 to 1 across the case.</summary>
    public static double[] Along(ReadOnlySpan<Vec3> positions, LightDirection direction)
    {
        var along = new double[positions.Length];
        for (var i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            var d = direction switch
            {
                LightDirection.LeftToRight => p.X,
                LightDirection.BottomToTop => p.Y,
                LightDirection.BackToFront => p.Z,
                // The corner of the case is 0.87 away from its middle.
                _ => Math.Sqrt((p.X - 0.5) * (p.X - 0.5) + (p.Y - 0.5) * (p.Y - 0.5) + (p.Z - 0.5) * (p.Z - 0.5)) / 0.87,
            };
            along[i] = Math.Clamp(d, 0, 1);
        }
        return along;
    }
}
