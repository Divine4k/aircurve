using System.Globalization;

namespace Aircurve.Core;

public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static Rgb Black => new(0, 0, 0);

    public static Rgb Parse(string hex)
    {
        var s = hex.Trim().TrimStart('#');
        if (s.Length == 3) s = string.Concat(s.Select(c => $"{c}{c}"));
        if (s.Length != 6 || !int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
            throw new FormatException($"'{hex}' is not a color like #ff8800.");
        return new((byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }

    public static bool TryParse(string? hex, out Rgb color)
    {
        try { color = Parse(hex ?? ""); return true; }
        catch (FormatException) { color = Black; return false; }
    }

    public static Rgb Lerp(Rgb a, Rgb b, float t)
    {
        t = Math.Clamp(t, 0, 1);
        return new((byte)MathF.Round(a.R + (b.R - a.R) * t),
                   (byte)MathF.Round(a.G + (b.G - a.G) * t),
                   (byte)MathF.Round(a.B + (b.B - a.B) * t));
    }

    public override string ToString() => $"#{R:x2}{G:x2}{B:x2}";
}
