// PiSharp Durable Web (decision 0008): the hub and UI for durable devices. It binds 127.0.0.1:5181 unless --urls names another loopback
// address, keeps its registry under %LOCALAPPDATA%\PiSharpDurableWeb, and lists this computer's `pisharp durable serve` as `local`. Its
// renderers, guard and shared static files come from PiSharp.Web.Common (decision 0011).
// Security review 2026-12-17: every request needs this start's token (M1, LocalAccess: a one-time launch link for the browser, printed at
// start and opened by --open; Authorization: Bearer for scripts, from access.json in the data folder); it listens on loopback only, whether
// the address comes from --urls or Kestrel:Endpoints, and stops if it was bound anywhere else (L3); and scripts load only from its own script
// folders, so a device's answer passed on by the proxy can never run as the hub (M9).
using Microsoft.AspNetCore.DataProtection;
using PiSharp.Durable.Web.Hub;
using PiSharp.Web.Common;

WebApplicationBuilder builder;
bool open;
try
{
    (open, var hostArgs) = LocalAccessOptions.TakeOpenSwitch(args);
    builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = hostArgs, ContentRootPath = AppContext.BaseDirectory });
    if (string.IsNullOrEmpty(builder.Configuration["urls"]) && string.IsNullOrEmpty(builder.Configuration["ASPNETCORE_URLS"]))
        builder.WebHost.UseUrls("http://127.0.0.1:5181");
    LoopbackBinding.CheckConfiguration(builder.Configuration);
}
catch (Exception error) when (error is ArgumentException or InvalidOperationException)
{
    // An address beyond loopback, or a bad --open: say why, without a stack trace, and start nothing.
    Console.Error.WriteLine("PiSharp Durable Web: " + error.Message);
    return 2;
}
// The content root is the output folder (so appsettings.json is found from any working directory); a build output serves wwwroot through
// its static web assets manifest, a publish output from its own wwwroot.
builder.WebHost.UseStaticWebAssets();
var hub = builder.Configuration.GetSection("Hub").Get<HubOptions>() ?? new HubOptions();
Directory.CreateDirectory(hub.DataDirectory);
builder.Services.AddSingleton(hub);
var protection = builder.Services.AddDataProtection().SetApplicationName("PiSharpDurableWeb")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Join(hub.DataDirectory, "keys")));
if (OperatingSystem.IsWindows()) protection.ProtectKeysWithDpapi();
builder.Services.AddSingleton<DeviceRegistry>();
builder.Services.AddSingleton<LocalDevice>();
builder.Services.AddSingleton<DeviceMonitor>();
builder.Services.AddHostedService(services => services.GetRequiredService<DeviceMonitor>());
builder.Services.AddSingleton<DeviceProxy>();
builder.Services.AddSingleton<StreamMux>();
builder.Services.AddWebCommon();
builder.Services.AddHostGuard(guard =>
{
    guard.AllowedHosts.AddRange(hub.AllowedHosts);
    guard.AllowedPorts.AddRange(hub.AllowedPorts);
    guard.MisdirectedMessage = "Misdirected request: this hub answers only localhost.";
    guard.ContentSecurityPolicy = HostGuardOptions.DefaultContentSecurityPolicy;
    guard.ScriptPaths.AddRange(HubScriptPaths.All);
});
builder.Services.AddLocalAccess(access =>
{
    access.AppName = "PiSharp Durable Web";
    access.AccessFile = Path.Join(hub.DataDirectory, "access.json");
    access.CookiePrefix = "pisharp-hub";
    access.OpenBrowser = open;
});
builder.Services.AddSingleton<DeviceClients>();
builder.Services.AddHttpClient(DeviceProxy.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddControllersWithViews();

var app = builder.Build();
var localAccess = app.Services.GetRequiredService<LocalAccess>();
app.UseHostGuard();
app.UseLocalAccess();
app.UseStaticFiles();
app.MapGet("/api/stream", (HttpContext http, StreamMux mux) => mux.OpenAsync(http));
app.MapPut("/api/stream/{streamId}", async (HttpContext http, string streamId, StreamMux mux) =>
{
    try
    {
        var body = await System.Text.Json.JsonSerializer.DeserializeAsync<StreamSubscriptions>(http.Request.Body,
            PiSharp.Durable.Client.DurableWire.Options, http.RequestAborted).ConfigureAwait(false);
        return Results.Json(new { subs = mux.Subscribe(streamId, body?.Subs ?? []) });
    }
    catch (KeyNotFoundException closed)
    {
        return Results.Json(new { error = new { code = "not_found", message = closed.Message } }, statusCode: 404);
    }
    catch (Exception failure) when (failure is ArgumentException or System.Text.Json.JsonException)
    {
        return Results.Json(new { error = new { code = "invalid", message = failure.Message } }, statusCode: 400);
    }
});
app.Map("/api/devices/{id}/v1/{**path}", (HttpContext http, string id, string? path, DeviceProxy proxy) => proxy.HandleAsync(http, id, path ?? ""));
app.MapControllers();
app.Run();
// Bound beyond loopback (L3): LocalAccessService said why and stopped the app.
return localAccess.BindingRefused ? 2 : 0;

/// <summary>The body of <c>PUT /api/stream/{streamId}</c>.</summary>
internal sealed record StreamSubscriptions(IReadOnlyList<string> Subs);

/// <summary>Security review 2026-12-17 (M9): the only folders the hub's pages load scripts from: its own <c>/js/</c>, and PiSharp.Web.Common's
/// modules and Bootstrap bundle. <c>/api/</c> is not among them, so nothing the device proxy passes on can run as a script.</summary>
internal static class HubScriptPaths
{
    public static readonly string[] All = ["/js/", WebCommonAssets.Root + "/js/", WebCommonAssets.Root + "/lib/bootstrap/js/"];
}
