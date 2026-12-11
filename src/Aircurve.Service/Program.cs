using System.Text.Json;
using Aircurve.Core;
using Aircurve.Core.Devices;
using Aircurve.Service;
using Aircurve.Service.Hardware;

var simulate = args.Contains("--simulate");
var port = int.TryParse(GetArg("--port"), out var p) ? p : 47600;
var configPath = GetArg("--config") ?? Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Aircurve", "config.json");

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Host.UseWindowsService(o => o.ServiceName = "Aircurve");
// Only this PC can reach the dashboard and API.
builder.WebHost.ConfigureKestrel(k => k.ListenLocalhost(port));
builder.Services.ConfigureHttpJsonOptions(o =>
{
    foreach (var c in ConfigJson.Options.Converters) o.SerializerOptions.Converters.Add(c);
});

// Warnings and errors also go to a small file next to the settings, so a problem can be read after the fact.
var logPath = Path.Combine(Path.GetDirectoryName(configPath) ?? ".", "service.log");
builder.Logging.AddProvider(new FileLogProvider(logPath));
AppDomain.CurrentDomain.UnhandledException += (_, e) => FileLogProvider.Write(logPath, "FATAL", "Unhandled", e.ExceptionObject?.ToString() ?? "");

var store = new ConfigStore(configPath);
IHidBus usb = !simulate && OperatingSystem.IsWindows() ? new WindowsHidBus() : new NoHidBus();
builder.Services.AddSingleton(store);
if (simulate)
{
    builder.Services.AddSingleton<IHardware, SimulatedHardware>();
    builder.Services.AddSingleton<ILighting, SimulatedLighting>();
}
else
{
    // Everything is built in: LibreHardwareMonitor for the board, CPU, GPU and Kraken pump,
    // and Aircurve's own USB drivers for the Lian Li hub and for lighting.
    var bus = usb;
    builder.Services.AddSingleton(sp =>
    {
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Aircurve.Devices");
        return new LianLiUniHub(bus, () => store.Current.Devices.LianLi, m => log.LogInformation("{Message}", m));
    });
    builder.Services.AddSingleton(sp =>
    {
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Aircurve.Devices");
        return new MsiGpuLights(new NvidiaI2c(), () => store.Current.Devices.GpuLighting, m => log.LogInformation("{Message}", m));
    });
    builder.Services.AddSingleton(sp =>
    {
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Aircurve.Devices");
        return new CorsairRamLights(new PawnIoSmbus(), () => store.Current.Devices.RamLighting, m => log.LogInformation("{Message}", m));
    });
    builder.Services.AddSingleton<LhmHardware>();
    builder.Services.AddSingleton<IHardware>(sp =>
    {
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Aircurve.Devices");
        return new CompositeHardware([sp.GetRequiredService<LhmHardware>(), sp.GetRequiredService<LianLiUniHub>()])
        {
            OnError = (part, e) => log.LogWarning("{Part}: {Message}", part.GetType().Name, e.Message),
        };
    });
    builder.Services.AddSingleton<ILighting>(sp =>
    {
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Aircurve.Devices");
        void Info(string m) => log.LogInformation("{Message}", m);
        return new ProviderLighting([
            sp.GetRequiredService<LianLiUniHub>(),
            new KrakenX3Lights(bus, () => store.Current.Devices.KrakenLighting, Info),
            new MsiMysticLight(bus, () => store.Current.Devices.MsiLighting || FansThroughBoard(), Info,
                () => FansThroughBoard()
                    ? new MsiMysticLight.FanStrip(Math.Max(1, store.Current.Devices.LianLi.FansPerPort.Max()) * 16, store.Current.Devices.MsiHeader)
                    : null),
            sp.GetRequiredService<MsiGpuLights>(),
            sp.GetRequiredService<CorsairRamLights>(),
        ]) { OnError = e => log.LogWarning("Lighting: {Message}", e.Message) };
    });
}
builder.Services.AddSingleton<IProcessSource, SystemProcessSource>();
builder.Services.AddSingleton(sp => new ControlEngine(
    sp.GetRequiredService<IHardware>(), sp.GetRequiredService<ILighting>(),
    sp.GetRequiredService<IProcessSource>(), () => store.Current));
builder.Services.AddSingleton<CalibrationJobs>();
builder.Services.AddHostedService<EngineHost>();
builder.Services.AddSingleton<Updater>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Updater>());

// Windows normally wakes sleeping threads only every 15 ms, which makes lighting frames uneven.
if (OperatingSystem.IsWindows()) TimerResolution.Raise();

var app = builder.Build();

// A web page in a browser could otherwise POST to localhost. Requiring a custom header
// makes the browser ask first (CORS preflight), which this server never allows.
app.Use(async (ctx, next) =>
{
    if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)
        && ctx.Request.Headers["X-Aircurve"] != "1")
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next();
});
app.UseDefaultFiles();
// The window must always check for the current page: after an update a remembered copy would be the old app,
// and with the service stopped it would look like a running app that shows nothing.
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache" });

var api = app.MapGroup("/api");
api.MapGet("/state", (ControlEngine e) => { Viewers.Seen(); return e.State is { } s ? Results.Ok(s) : Results.StatusCode(503); });
// The little the tray icon needs, so it never asks for every sensor in the PC.
api.MapGet("/tray", (ControlEngine e, Updater u) => e.State is { } s
    ? Results.Ok(new { mixes = s.Mixes, activeProfile = s.ActiveProfile, emergency = s.Emergency, update = u.Status.State })
    : Results.StatusCode(503));
api.MapGet("/usage", () => { var (cpu, memory) = Usage.Now(); return Results.Ok(new { cpuPercent = cpu, memoryMb = memory }); });
api.MapGet("/autostart", () => Results.Ok(new { available = Autostart.Available, enabled = Autostart.Enabled }));
api.MapPost("/autostart", (AutostartRequest body) =>
{
    try { Autostart.Set(body.Enabled); }
    catch (Exception ex) { return Results.BadRequest(new { errors = new[] { ex.Message } }); }
    return Results.Ok(new { available = Autostart.Available, enabled = Autostart.Enabled });
});
api.MapGet("/hardware", (IHardware hw, ILighting light, ControlEngine e) =>
{
    lock (e.HardwareLock) return Results.Ok(new { sensors = hw.Sensors, controls = hw.Controls, lights = light.Devices });
});
api.MapGet("/config", () => Results.Text(ConfigJson.Serialize(store.Current), "application/json"));
api.MapPut("/config", async (HttpRequest req) =>
{
    AircurveConfig cfg;
    try { cfg = ConfigJson.Deserialize(await new StreamReader(req.Body).ReadToEndAsync()); }
    catch (JsonException e) { return Results.BadRequest(new { errors = new[] { $"Not valid JSON: {e.Message}" } }); }
    var errors = ConfigValidator.Validate(cfg);
    if (errors.Count > 0) return Results.BadRequest(new { errors });
    store.Save(cfg);
    return Results.Ok(new { saved = true });
});
// What a fresh install would set up on this PC. The dashboard uses it for "reset to default".
api.MapGet("/defaults", (IHardware hw, ControlEngine e) =>
{
    lock (e.HardwareLock) return Results.Text(ConfigJson.Serialize(StarterConfig.Create(hw.Sensors, hw.Controls)), "application/json");
});
api.MapPost("/profile", (ControlEngine e, ProfileRequest body) =>
{
    if (body.Name != null && !store.Current.Profiles.ContainsKey(body.Name)) return Results.NotFound();
    e.ManualProfile = body.Name;
    return Results.Ok(new { manual = e.ManualProfile });
});
// Switches one fan between its curve and a fixed speed, straight away and without the Save bar.
api.MapPost("/fans/manual", (ManualRequest body) =>
{
    if (float.IsNaN(body.Percent) || body.Percent is < 0 or > 100) return Results.BadRequest(new { errors = new[] { "The speed must be between 0 and 100." } });
    var cfg = ConfigJson.Deserialize(ConfigJson.Serialize(store.Current));
    var fan = cfg.Fans.FirstOrDefault(f => f.Name.Equals(body.Name, StringComparison.OrdinalIgnoreCase));
    if (fan == null) return Results.NotFound();
    fan.Manual = body.Manual;
    fan.ManualPercent = body.Percent;
    store.Save(cfg);
    return Results.Ok(new { fan.Name, fan.Manual, fan.ManualPercent });
});
// Renaming a fan is applied at once, like a manual speed. Profiles follow the new name.
api.MapPost("/fans/rename", (RenameRequest body) =>
{
    var to = (body.To ?? "").Trim();
    if (to.Length is 0 or > 60) return Results.BadRequest(new { errors = new[] { "The name must be 1 to 60 characters." } });
    var cfg = ConfigJson.Deserialize(ConfigJson.Serialize(store.Current));
    var fan = cfg.Fans.FirstOrDefault(f => f.Name.Equals(body.Name, StringComparison.OrdinalIgnoreCase));
    if (fan == null) return Results.NotFound();
    if (cfg.Fans.Any(f => f != fan && f.Name.Equals(to, StringComparison.OrdinalIgnoreCase))) return Results.BadRequest(new { errors = new[] { $"Another fan is already called '{to}'." } });
    foreach (var p in cfg.Profiles.Values)
        if (p.FanCurves.Remove(fan.Name, out var curve)) p.FanCurves[to] = curve;
    fan.Name = to;
    store.Save(cfg);
    return Results.Ok(new { fan.Name });
});
// What Aircurve's own USB drivers can see. Handy when a device doesn't show up.
api.MapGet("/devices", (ControlEngine e, IServiceProvider sp) =>
{
    lock (e.HardwareLock)
    {
        try
        {
            var drivers = new[]
            {
                (Name: "Lian Li UNI HUB", Vid: LianLiUniHub.VendorId, Pids: LianLiUniHub.ProductIds),
                (Name: "NZXT Kraken", Vid: KrakenX3Lights.VendorId, Pids: KrakenX3Lights.ProductIds),
                (Name: "MSI motherboard lighting", Vid: MsiMysticLight.VendorId, Pids: MsiMysticLight.ProductIds),
            }.Select(d => new { driver = d.Name, found = usb.Find(d.Vid, d.Pids) }).ToList();
            return Results.Ok(new
            {
                drivers,
                hubStatus = sp.GetService<LianLiUniHub>() is { } hub ? hub.Status + hub.LightTiming : null,
                gpuStatus = sp.GetService<MsiGpuLights>()?.Status,
                ramStatus = sp.GetService<CorsairRamLights>()?.Status,
                // Everything from Lian Li's two USB vendor ids, recognised or not, so an
                // unknown hub model can be told apart from a hub Windows can't see at all.
                lianLiHid = UsbScan.LianLiVendors.SelectMany(v => usb.Find(v, [])).ToList(),
                lianLiUsb = UsbScan.Registry(UsbScan.LianLiVendors),
            });
        }
        catch (Exception ex) { return Results.Problem(ex.Message); }
    }
});
// The colors being shown right now, LED by LED, for the live preview.
api.MapGet("/lights", (ControlEngine e) => Results.Ok(e.Lights));
api.MapGet("/update", (Updater u) => Results.Ok(u.Status));
api.MapPost("/update/check", async (Updater u) => Results.Ok(await u.CheckAsync()));
api.MapPost("/update/install", (Updater u) => u.StartInstall());
api.MapPost("/hub/lighttest/{variant:int}", async (int variant, ControlEngine e, IServiceProvider sp) =>
{
    if (sp.GetService<LianLiUniHub>() is not { } hub) return Results.Ok(new LianLiUniHub.LightTestResult(false, "The fan hub driver is not running here.", 0));
    if (variant is < 1 or > 4) return Results.BadRequest();
    var result = await Task.Run(() => hub.RunLightTest(variant));
    // Put the saved lighting back on every part.
    e.ResendLights();
    return Results.Ok(result);
});
// The dashboard previews a pattern by asking for its canvas: the patterns are only written once, here.
api.MapPost("/scene/canvas", async (HttpRequest req) =>
{
    const int w = 40, h = 26;
    LightRule rule;
    try { rule = JsonSerializer.Deserialize<LightRule>(await new StreamReader(req.Body).ReadToEndAsync(), ConfigJson.Options) ?? new(); }
    catch (JsonException) { return Results.BadRequest(); }
    var seconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    return Results.Ok(new { w, h, data = Convert.ToBase64String(LightScenes.Canvas(rule, seconds, w, h)) });
});
api.MapGet("/scenes", () => Results.Ok(LightScenes.All.Select(s => new { id = s.Id, name = s.Name })));
api.MapPost("/monitor/reset", (ControlEngine e) => { e.ResetMinMax(); return Results.Ok(); });
api.MapPost("/calibrate/{fan}", (string fan, CalibrationJobs jobs) => jobs.Start(fan));
api.MapGet("/calibrate", (CalibrationJobs jobs) => Results.Ok(jobs.All()));

try { app.Run(); }
catch (Exception e)
{
    FileLogProvider.Write(logPath, "FATAL", "Startup", e.ToString());
    throw;
}

bool FansThroughBoard() => store.Current.Devices.LianLi is { Enabled: true, LightsThroughMotherboard: true };

string? GetArg(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

record ProfileRequest(string? Name);
record ManualRequest(string Name, bool Manual, float Percent);
record RenameRequest(string Name, string? To);
record AutostartRequest(bool Enabled);

static partial class TimerResolution
{
    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint milliseconds);
    public static void Raise() { try { TimeBeginPeriod(1); } catch { /* smoother lighting is a nice-to-have */ } }
}
