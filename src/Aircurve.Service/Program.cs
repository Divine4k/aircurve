using System.Text.Json;
using Aircurve.Core;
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

var store = new ConfigStore(configPath);
builder.Services.AddSingleton(store);
if (simulate)
{
    builder.Services.AddSingleton<IHardware, SimulatedHardware>();
    builder.Services.AddSingleton<ILighting, SimulatedLighting>();
}
else
{
    builder.Services.AddSingleton<IHardware, LhmHardware>();
    builder.Services.AddSingleton<ILighting>(sp =>
        new OpenRgbLighting(sp.GetRequiredService<ILogger<OpenRgbLighting>>(), () => store.Current.OpenRgb));
}
builder.Services.AddSingleton<IProcessSource, SystemProcessSource>();
builder.Services.AddSingleton(sp => new ControlEngine(
    sp.GetRequiredService<IHardware>(), sp.GetRequiredService<ILighting>(),
    sp.GetRequiredService<IProcessSource>(), () => store.Current));
builder.Services.AddSingleton<CalibrationJobs>();
builder.Services.AddHostedService<EngineHost>();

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
app.UseStaticFiles();

var api = app.MapGroup("/api");
api.MapGet("/state", (ControlEngine e) => e.State is { } s ? Results.Ok(s) : Results.StatusCode(503));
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
api.MapPost("/profile", (ControlEngine e, ProfileRequest body) =>
{
    if (body.Name != null && !store.Current.Profiles.ContainsKey(body.Name)) return Results.NotFound();
    e.ManualProfile = body.Name;
    return Results.Ok(new { manual = e.ManualProfile });
});
api.MapPost("/calibrate/{fan}", (string fan, CalibrationJobs jobs) => jobs.Start(fan));
api.MapGet("/calibrate", (CalibrationJobs jobs) => Results.Ok(jobs.All()));

app.Run();

string? GetArg(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

record ProfileRequest(string? Name);
