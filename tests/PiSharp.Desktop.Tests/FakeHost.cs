using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PiSharp.Desktop.Services;

/// <summary>A request the fake host saw.</summary>
internal sealed record SeenRequest(string Method, string Path, string Query, string? Authorization, JsonNode? Body)
{
    /// <summary>The X-PiSharp-App-Key header (security review 2026-12-17, M2), or "".</summary>
    public string AppKey { get; init; } = "";
}

/// <summary>An in-process stand-in for PiSharp.Desktop.Host on a free loopback port: answers <c>/healthz</c>, the host proof (M5) and the
/// app session claim (M2), records every request and answers each with <see cref="Respond"/> (default <c>200 {}</c>). Its data folder
/// holds a real <c>host.json</c> and <c>token</c>.</summary>
internal sealed class FakeHost : IAsyncDisposable
{
    public const string Token = "fake-token-0123456789";

    private readonly WebApplication app;
    private readonly List<SeenRequest> seen = [];

    private FakeHost(WebApplication app, string dataDirectory)
    {
        this.app = app;
        DataDirectory = dataDirectory;
    }

    public string DataDirectory { get; }
    public Uri Url { get; private set; } = null!;

    /// <summary>The answer to a request: status and JSON body.</summary>
    public Func<SeenRequest, (int Status, string Json)> Respond { get; set; } = _ => (200, "{}");

    public IReadOnlyList<SeenRequest> Seen { get { lock (seen) return [.. seen]; } }

    /// <summary>The secret the host proof is made with: <see cref="Token"/>, unless a test plays a host that doesn't hold it.</summary>
    public string ProofSecret { get; set; } = Token;

    /// <summary>Requests other than the health checks, host proofs and app session claims.</summary>
    public IReadOnlyList<SeenRequest> Calls => [.. Seen.Where(request => request.Path is not ("/healthz" or "/v1/desk/host-proof" or "/v1/desk/app-session"))];

    public static async Task<FakeHost> StartAsync(bool writeDiscovery = true)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var host = new FakeHost(app, Program.Temp("host"));
        app.Run(host.HandleAsync);
        await app.StartAsync();
        host.Url = new Uri(app.Urls.First().TrimEnd('/') + "/");
        if (writeDiscovery) host.WriteDiscovery();
        return host;
    }

    /// <summary>Writes host.json and token naming this host, into its own data folder or <paramref name="folder"/>.</summary>
    public void WriteDiscovery(string? folder = null)
    {
        folder ??= DataDirectory;
        File.WriteAllText(Path.Combine(folder, "host.json"),
            new JsonObject { ["url"] = Url.ToString().TrimEnd('/'), ["pid"] = Environment.ProcessId, ["version"] = "1.7.0", ["startedAt"] = 0, ["dataDirectory"] = folder }
                .ToJsonString());
        File.WriteAllText(Path.Combine(folder, "token"), Token + "\n");
    }

    /// <summary>A connected <see cref="AppServices"/> for this host.</summary>
    public async Task<AppServices> ServicesAsync()
    {
        var connection = new HostConnection(new HostConnectionOptions { DataDirectory = DataDirectory });
        Program.Check(await connection.ConnectAsync(startIfMissing: false), "connects to the fake host: " + connection.Message);
        return new AppServices { Host = connection, Ui = new InlineDispatcher() };
    }

    private async Task HandleAsync(HttpContext http)
    {
        var authorization = http.Request.Headers.Authorization.ToString();
        using var reader = new StreamReader(http.Request.Body);
        var text = await reader.ReadToEndAsync();
        var request = new SeenRequest(http.Request.Method, http.Request.Path.ToString(), http.Request.QueryString.ToString(), authorization,
            text.Length == 0 ? null : JsonNode.Parse(text)) { AppKey = http.Request.Headers["X-PiSharp-App-Key"].ToString() };
        lock (seen) seen.Add(request);
        if (request.Method == "POST" && request.Path == "/v1/desk/host-proof")
        {
            // The host's proof (M5), worked out here as the host does, not with the app's helper.
            var nonce = (string?)request.Body?["nonce"] ?? "";
            var data = Encoding.UTF8.GetBytes($"pisharp-desktop-host-proof/v1\n{nonce}\n{Url.Port.ToString(CultureInfo.InvariantCulture)}");
            var proof = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(ProofSecret), data)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync(new JsonObject { ["proof"] = proof }.ToJsonString());
            return;
        }
        if (authorization != "Bearer " + Token)
        {
            http.Response.StatusCode = 401;
            await http.Response.WriteAsync("""{"error":{"code":"unauthorized","message":"Bad token."}}""");
            return;
        }
        if (request.Path == "/healthz")
        {
            await http.Response.WriteAsync("ok");
            return;
        }
        if (request.Method == "POST" && request.Path == "/v1/desk/app-session")
        {
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync("""{"ok":true}""");
            return;
        }
        var (status, json) = Respond(request);
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/json";
        await http.Response.WriteAsync(json);
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
        try { Directory.Delete(DataDirectory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
