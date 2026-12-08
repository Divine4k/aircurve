using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using Aircurve.Core;

namespace Aircurve.Service;

public sealed record UpdateStatus(string Current, string? Latest, bool Available, string State, string? Message, string? Notes, int Progress, DateTimeOffset? CheckedAt);

/// <summary>
/// Finds new versions in the GitHub repository's releases and installs them: downloads the
/// setup program and runs it silently. Setup stops this service, swaps the files and starts it again.
/// </summary>
public sealed class Updater(ConfigStore store, ILogger<Updater> log) : BackgroundService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly object _gate = new();
    private readonly string _folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(store.Path))!, "update");
    private ReleaseInfo? _latest;
    private string _state = "idle";
    private string? _message;
    private int _progress;
    private DateTimeOffset? _checkedAt;

    public static Version Current { get; } =
        Releases.ParseVersion(Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion)
        ?? new Version(0, 0, 0);

    public UpdateStatus Status
    {
        get
        {
            lock (_gate)
                return new UpdateStatus(Current.ToString(3), _latest?.Version.ToString(3), _latest != null && _latest.Version > Current,
                    _state, _message, _latest?.Notes, _progress, _checkedAt);
        }
    }

    private void Set(string state, string? message = null, int progress = 0)
    {
        lock (_gate) { _state = state; _message = message; _progress = progress; }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // A finished update leaves its setup file here; clear it out.
        try { if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true); } catch { /* still in use */ }
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), ct);
            while (!ct.IsCancellationRequested)
            {
                if (store.Current.Updates.CheckAutomatically) await CheckAsync(ct);
                await Task.Delay(TimeSpan.FromHours(6), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private HttpRequestMessage Request(string url, string accept)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("Aircurve", Current.ToString(3)));
        req.Headers.Accept.ParseAdd(accept);
        var token = store.Current.Updates.Token.Trim();
        if (token != "") req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    public async Task<UpdateStatus> CheckAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_state is "downloading" or "installing" or "checking") return Status;
            _state = "checking"; _message = null;
        }
        try
        {
            var repo = store.Current.Updates.Repository.Trim();
            using var res = await Http.SendAsync(Request($"https://api.github.com/repos/{repo}/releases/latest", "application/vnd.github+json"), ct);
            if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                Set("error", store.Current.Updates.Token.Trim() == ""
                    ? "Can't see any releases. If the repository is private, add a GitHub token below or make the repository public."
                    : "GitHub refused the token, or there are no releases yet.");
                return Status;
            }
            res.EnsureSuccessStatusCode();
            var info = Releases.Parse(await res.Content.ReadAsStringAsync(ct));
            lock (_gate) { _latest = info; _checkedAt = DateTimeOffset.UtcNow; }
            Set("idle", info == null ? "The newest release has no version number Aircurve understands." : null);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Set("error", $"Couldn't reach GitHub: {e.Message}");
        }
        return Status;
    }

    /// <summary>Downloads and starts the newest setup. Returns at once; progress shows in Status.</summary>
    public IResult StartInstall()
    {
        ReleaseInfo? target;
        lock (_gate)
        {
            if (_state is "downloading" or "installing") return Results.Conflict();
            target = _latest;
            if (target == null || target.Version <= Current) return Results.BadRequest(new { errors = new[] { "There's no newer version to install." } });
            if (!OperatingSystem.IsWindows()) return Results.BadRequest(new { errors = new[] { "Updates install on Windows only." } });
            if (!Releases.IsTrustedUrl(target.InstallerUrl)) return Results.BadRequest(new { errors = new[] { "That release has no setup file." } });
            _state = "downloading"; _message = null; _progress = 0;
        }
        _ = Task.Run(() => InstallAsync(target));
        return Results.Accepted();
    }

    private async Task InstallAsync(ReleaseInfo target)
    {
        try
        {
            Directory.CreateDirectory(_folder);
            var file = Path.Combine(_folder, Releases.InstallerName);
            using (var res = await Http.SendAsync(Request(target.InstallerUrl!, "application/octet-stream"), HttpCompletionOption.ResponseHeadersRead))
            {
                res.EnsureSuccessStatusCode();
                await using var src = await res.Content.ReadAsStreamAsync();
                await using var dst = File.Create(file);
                var buffer = new byte[1 << 16];
                long done = 0;
                int n;
                while ((n = await src.ReadAsync(buffer)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, n));
                    done += n;
                    if (target.InstallerSize > 0) Set("downloading", null, (int)(done * 100 / target.InstallerSize));
                }
            }
            var size = new FileInfo(file).Length;
            if (target.InstallerSize > 0 && size != target.InstallerSize)
                throw new IOException($"the download is incomplete ({size} of {target.InstallerSize} bytes)");

            Set("installing", $"Installing {target.Version.ToString(3)}. Aircurve restarts in a moment.", 100);
            log.LogWarning("Updating from {From} to {To}", Current, target.Version);
            // Give the tray icon and the dashboard a moment to notice before setup closes them.
            await Task.Delay(TimeSpan.FromSeconds(5));
            Process.Start(new ProcessStartInfo(file, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-") { UseShellExecute = false });
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Update failed");
            Set("error", $"The update failed: {e.Message}");
        }
    }
}
