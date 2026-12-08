using System.Text.Json;

namespace Aircurve.Core;

public sealed record ReleaseInfo(Version Version, string Tag, string Notes, string? InstallerUrl, long InstallerSize);

public static class Releases
{
    public const string InstallerName = "AircurveSetup.exe";

    /// <summary>"v0.2.15" or "0.2.15+abc123" to a comparable version. Null when it isn't one.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim().TrimStart('v', 'V');
        var cut = t.IndexOfAny(['+', '-', ' ']);
        if (cut >= 0) t = t[..cut];
        return Version.TryParse(t, out var v) ? new Version(v.Major, v.Minor, Math.Max(v.Build, 0)) : null;
    }

    /// <summary>Reads GitHub's "latest release" answer.</summary>
    public static ReleaseInfo? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tag_name", out var tagEl)) return null;
        var tag = tagEl.GetString() ?? "";
        var version = ParseVersion(tag);
        if (version == null) return null;
        string? url = null;
        long size = 0;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            foreach (var a in assets.EnumerateArray())
                if (a.TryGetProperty("name", out var n) && string.Equals(n.GetString(), InstallerName, StringComparison.OrdinalIgnoreCase))
                {
                    url = a.GetProperty("url").GetString();
                    size = a.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                }
        var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
        return new ReleaseInfo(version, tag, notes, url, size);
    }

    /// <summary>Only ever download installers from GitHub's own API.</summary>
    public static bool IsTrustedUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.Host == "api.github.com";
}
