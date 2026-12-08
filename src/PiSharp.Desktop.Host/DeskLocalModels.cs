// Desktop Host /v1/desk/local-models routes (docs/desktop-host-api.md, section 8).
// Exposes live GPU telemetry, GGUF inspection + VRAM fit preview, local model CRUD, explicit load/unload/pin,
// idle reclamation, and per-model llama-server logs.
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using PiSharp.Desktop.Host.LocalLlama;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.Host;

/// <summary>Maps <c>/v1/desk/local-models</c>.</summary>
internal static class DeskLocalModels
{
    private static readonly HttpClient LoopbackProxyClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    public static void Map(Desk desk, RouteGroupBuilder deskGroup)
    {
        var group = deskGroup.MapGroup("/local-models");
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context).ConfigureAwait(false);
        });

        group.MapGet("", async Task<IResult> (HttpContext http) =>
            Json(await desk.LocalLlama.SnapshotAsync(http.RequestAborted).ConfigureAwait(false)));

        group.MapPut("/settings", async Task<IResult> (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var settings = body.Deserialize<LocalLlamaGlobalSettings>(DeskJson.Options)
                ?? throw new DeskException(DurableErrorCodes.Invalid, "Send a settings JSON object.");
            return Json(await desk.LocalLlama.UpdateSettingsAsync(settings, http.RequestAborted).ConfigureAwait(false));
        });

        group.MapPost("/inspect", async Task<IResult> (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var modelPath = ReadString(body, "modelPath");
            if (string.IsNullOrWhiteSpace(modelPath))
                throw new DeskException(DurableErrorCodes.Invalid, "modelPath is required.");
            var mmprojPath = body.ContainsKey("mmprojPath") ? ReadString(body, "mmprojPath") : null;
            LocalLlamaModelConfig? overrides = null;
            if (body["config"] is JsonObject cfgObj)
                overrides = cfgObj.Deserialize<LocalLlamaModelConfig>(DeskJson.Options);
            return Json(await desk.LocalLlama.InspectAsync(modelPath, mmprojPath, overrides, http.RequestAborted).ConfigureAwait(false));
        });

        group.MapPost("", async Task<IResult> (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var originalId = ReadString(body, "originalId");
            var configNode = body["config"] is JsonObject nested ? nested : body;
            var config = configNode.Deserialize<LocalLlamaModelConfig>(DeskJson.Options)
                ?? throw new DeskException(DurableErrorCodes.Invalid, "Send a local model configuration JSON object.");
            return Json(await desk.LocalLlama.SaveModelAsync(config, string.IsNullOrWhiteSpace(originalId) ? null : originalId.Trim(), http.RequestAborted)
                .ConfigureAwait(false));
        });

        group.MapDelete("/{id}", async Task<IResult> (HttpContext http, string id) =>
        {
            await desk.LocalLlama.RemoveModelAsync(id, http.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        });

        group.MapPut("/{id}/pin", async Task<IResult> (HttpContext http, string id) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var pinned = body["pinned"] is JsonValue val && val.TryGetValue<bool>(out var flag)
                ? flag
                : throw new DeskException(DurableErrorCodes.Invalid, "pinned must be true or false.");
            return Json(desk.LocalLlama.SetPinned(id, pinned));
        });

        group.MapPost("/{id}/load", async Task<IResult> (HttpContext http, string id) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var forceEvict = ReadBool(body, "forceEvict");
            return Json(await desk.LocalLlama.LoadModelAsync(id, forceEvict, http.RequestAborted).ConfigureAwait(false));
        });

        group.MapPost("/{id}/unload", async Task<IResult> (HttpContext http, string id) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var force = ReadBool(body, "force") == true;
            var unloaded = await desk.LocalLlama.UnloadModelAsync(id, force, http.RequestAborted).ConfigureAwait(false);
            return Json(new JsonObject { ["unloaded"] = unloaded });
        });

        group.MapPost("/unload-idle", async Task<IResult> (HttpContext http) =>
        {
            var unloaded = await desk.LocalLlama.UnloadIdleModelsAsync(http.RequestAborted).ConfigureAwait(false);
            return Json(new JsonObject { ["unloaded"] = new JsonArray([.. unloaded.Select(item => JsonValue.Create(item))]) });
        });

        group.MapGet("/{id}/logs", (string id) =>
        {
            var lines = desk.LocalLlama.Logs(id);
            return Json(new JsonObject { ["lines"] = new JsonArray([.. lines.Select(line => JsonValue.Create(line))]) });
        });

        // Authenticated OpenAI-compatible inference proxy for remote peers (and local callers):
        // acquires a LocalLlamaLease (triggering live GPU VRAM checks, co-residency, auto-load, and LRU idle eviction),
        // forwards streaming SSE tokens from loopback llama-server, and releases the lease on completion.
        group.MapPost("/{id}/v1/chat/completions", async Task<IResult> (HttpContext http, string id) =>
        {
            await using var lease = await desk.LocalLlama.AcquireLeaseAsync(id, http.RequestAborted).ConfigureAwait(false);
            var target = new Uri(lease.BaseUrl.ToString().TrimEnd('/') + "/chat/completions");
            using var ms = new MemoryStream();
            await http.Request.Body.CopyToAsync(ms, http.RequestAborted).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Post, target)
            {
                Content = new ByteArrayContent(ms.ToArray()),
            };
            req.Content.Headers.ContentType = MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var ct)
                ? ct : new MediaTypeHeaderValue("application/json");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", lease.ApiKey);
            if (http.Request.Headers.Accept.Count > 0)
                req.Headers.TryAddWithoutValidation("Accept", http.Request.Headers.Accept.ToString());

            using var upstream = await LoopbackProxyClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, http.RequestAborted).ConfigureAwait(false);
            http.Response.StatusCode = (int)upstream.StatusCode;
            var respType = upstream.Content.Headers.ContentType?.ToString();
            if (!string.IsNullOrEmpty(respType)) http.Response.ContentType = respType;
            var isSse = respType is not null && respType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
            if (isSse)
            {
                http.Response.Headers.CacheControl = "no-cache";
                http.Response.Headers["X-Accel-Buffering"] = "no";
            }
            await http.Response.StartAsync(http.RequestAborted).ConfigureAwait(false);
            await using var stream = await upstream.Content.ReadAsStreamAsync(http.RequestAborted).ConfigureAwait(false);
            var buffer = new byte[isSse ? 4096 : 16384];
            int read;
            while ((read = await stream.ReadAsync(buffer, http.RequestAborted).ConfigureAwait(false)) > 0)
            {
                await http.Response.Body.WriteAsync(buffer.AsMemory(0, read), http.RequestAborted).ConfigureAwait(false);
                if (isSse) await http.Response.Body.FlushAsync(http.RequestAborted).ConfigureAwait(false);
            }
            return Results.Empty;
        });
    }

    private static string? ReadString(JsonObject body, string name) =>
        body[name] switch
        {
            null => null,
            JsonValue value when value.TryGetValue<string>(out var text) => text,
            _ => throw new DeskException(DurableErrorCodes.Invalid, $"{name} must be a string."),
        };

    private static bool? ReadBool(JsonObject body, string name) =>
        body[name] switch
        {
            null => null,
            JsonValue value when value.TryGetValue<bool>(out var flag) => flag,
            _ => throw new DeskException(DurableErrorCodes.Invalid, $"{name} must be true or false."),
        };

    private static IResult Json<T>(T value, int status = 200) => Results.Json(value, DeskJson.Options, statusCode: status);
}
