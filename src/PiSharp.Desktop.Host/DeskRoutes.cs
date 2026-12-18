// Decision 0019 (docs/desktop-host-api.md, section 2): the /v1/desk routes, served beside the durable device's /v1 API with the same token
// (Authorization: Bearer or X-DPI-Token, compared by hash in constant time as the device server does). Errors are the device API's
// {error: {code, message}} with its codes and statuses. Bodies are JSON of at most 256 KB.
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PiSharp.Desktop.Host.LocalLlama;
using PiSharp.Durable.Client;
using PiSharp.Durable.Hosting;
using PiSharp.Durable.Server;
using PiSharp.WebAgent.Contracts;
using PiSharp.WebAgent.Data;

namespace PiSharp.Desktop.Host;

/// <summary>Maps <c>/v1/desk</c>.</summary>
internal static class DeskRoutes
{
    private const int MaxBodyBytes = 256 * 1024;

    public static void MapDeskApi(this IEndpointRouteBuilder endpoints, Desk desk, string token, IHostApplicationLifetime lifetime)
    {
        var tokenHash = DeviceTokens.Hash(token);
        var session = endpoints.ServiceProvider.GetRequiredService<AppSession>();
        var group = endpoints.MapGroup("/v1/desk");
        group.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var path = http.Request.Path.Value?.TrimEnd('/');
            // The pairing handshake and the host's proof (security review 2026-12-17, M5) answer without a token.
            var isPublic = HttpMethods.IsPost(http.Request.Method) &&
                (string.Equals(path, "/v1/desk/network/pair", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(path, "/v1/desk/host-proof", StringComparison.OrdinalIgnoreCase));
            if (!isPublic)
            {
                var presented = http.Request.Headers.Authorization.ToString() is { Length: > 7 } header && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? header[7..].Trim() : http.Request.Headers["X-DPI-Token"].ToString();
                if (!DeviceTokens.Matches(presented, tokenHash) && !desk.Network.AuthorizeDeskRoute(presented, http))
                    return Error(DurableErrorCodes.Unauthorized, "A valid bearer token is required.");
            }
            try
            {
                return await next(context).ConfigureAwait(false);
            }
            catch (Exception failure) when (!http.Response.HasStarted)
            {
                return Failure(failure, http);
            }
            catch (Exception failure) when (failure is OperationCanceledException or IOException)
            {
                return Results.Empty;
            }
        });

        // ─── Host ───────────────────────────────────────────────────────────
        group.MapGet("/status", async Task<IResult> (HttpContext http) => Json(await desk.StatusAsync(http.RequestAborted).ConfigureAwait(false)));
        group.MapPost("/stop", (HttpContext http) =>
        {
            http.Response.OnCompleted(() =>
            {
                lifetime.StopApplication();
                return Task.CompletedTask;
            });
            return Json(new JsonObject());
        });
        group.MapPut("/autostart", async Task<IResult> (HttpContext http) =>
        {
            var body = await BodyAsync(http).ConfigureAwait(false);
            var enabled = body["enabled"] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : throw new DeskException("invalid", "enabled must be true or false.");
            return Json(new JsonObject { ["enabled"] = desk.SetAutostart(enabled) });
        });

        // Security review 2026-12-17 (M2, M5): the app session key and the host's proof that it holds the token (HostSecurity.cs).
        group.MapPost("/app-session", async Task<IResult> (HttpContext http) =>
        {
            var body = await BodyAsync(http).ConfigureAwait(false);
            session.Claim(http, String(body, "key"));
            return Json(new JsonObject { ["ok"] = true });
        });
        group.MapPost("/host-proof", async Task<IResult> (HttpContext http) =>
        {
            if (HostGate.IsNetwork(http)) return Error(DurableErrorCodes.Forbidden, "The host proves itself only on this PC.");
            var body = await BodyAsync(http).ConfigureAwait(false);
            var nonce = String(body, "nonce");
            if (nonce is not { Length: >= 16 and <= 256 }) throw new DeskException(DurableErrorCodes.Invalid, "nonce must be 16 to 256 characters.");
            return Json(new JsonObject { ["proof"] = HostProof.Compute(token, nonce, http.Connection.LocalPort), ["version"] = DataFolder.Version });
        });

        // ─── Projects ───────────────────────────────────────────────────────
        group.MapGet("/projects", async Task<IResult> (HttpContext http) => Json(await desk.ProjectsAsync(http.RequestAborted).ConfigureAwait(false)));
        group.MapPost("/projects", async Task<IResult> (HttpContext http) =>
        {
            var body = await BodyAsync(http).ConfigureAwait(false);
            return Json(await desk.AddProjectAsync(String(body, "path"), String(body, "name"), http.RequestAborted).ConfigureAwait(false));
        });
        group.MapDelete("/projects/{id}", (string id) =>
        {
            desk.RemoveProject(id);
            return Results.NoContent();
        });

        // ─── Threads ────────────────────────────────────────────────────────
        group.MapGet("/threads", async Task<IResult> (HttpContext http) => Json(await desk.ThreadsAsync(http.RequestAborted).ConfigureAwait(false)));
        group.MapPost("/threads", async Task<IResult> (HttpContext http) =>
        {
            var body = await BodyAsync(http).ConfigureAwait(false);
            var request = body.Deserialize<NewThread>(DeskJson.Options) ?? new NewThread();
            // Security review 2026-12-17 (M2): an access mode looser than "ask" needs the app (or a peer with the control scope). (M3) A peer
            // without the control scope gets "ask" whatever Settings › Tools says.
            if (request.AccessMode is { } requested && requested != "ask") HostGate.RequireAccessChange(http, session);
            if (http.Items[HostGate.PeerItem] is Network.PairedClientRecord peer && !peer.Scopes.Contains(Network.NetworkScopes.Control, StringComparer.Ordinal))
                request = request with { AccessMode = "ask" };
            // (Round 4) Without the app key and without a mode, the thread asks whatever Settings › Tools says, so a script can't start a
            // thread that inherits a looser global mode. The app (with the key) still gets the global default.
            if (request.AccessMode is null && !session.Verify(http)) request = request with { AccessMode = "ask" };
            return Json(await desk.CreateThreadAsync(request, http.RequestAborted).ConfigureAwait(false));
        });
        group.MapPatch("/threads/{sessionId}", async (HttpContext http, string sessionId) =>
        {
            var body = await BodyAsync(http).ConfigureAwait(false);
            var name = String(body, "name");
            // accessMode: "ask" | "allowList" | "auto", or null for Settings › Tools; checked before anything changes.
            var access = body.ContainsKey("accessMode") ? (true, String(body, "accessMode")) : (false, null);
            if (access.Item2 is { } mode) Desk.ParseMode(mode);
            // Security review 2026-12-17 (M2): only "ask" is never looser, so anything else (null follows Settings › Tools) needs the app.
            if (access.Item1 && access.Item2 != "ask") HostGate.RequireAccessChange(http, session);
            // settled / archived: true or false (decision 0019's thread actions: mark done, archive and restore).
            var settled = Flag(body, "settled");
            var archived = Flag(body, "archived");
            if (name is not null) await desk.RenameThreadAsync(sessionId, name, http.RequestAborted).ConfigureAwait(false);
            if (settled is not null || archived is not null)
            {
                var changed = await desk.SetThreadStateAsync(sessionId, settled, archived, http.RequestAborted).ConfigureAwait(false);
                if (!access.Item1) return Json(changed);
            }
            if (access.Item1) return Json(await desk.SetAccessModeAsync(sessionId, access.Item2, http.RequestAborted).ConfigureAwait(false));
            return Json(await desk.GetThreadAsync(sessionId, http.RequestAborted).ConfigureAwait(false));
        });
        group.MapDelete("/threads/{sessionId}", async (HttpContext http, string sessionId) =>
        {
            var remove = http.Request.Query["removeWorktree"].ToString() is { Length: > 0 } flag &&
                (bool.TryParse(flag, out var parsed) ? parsed : throw new DeskException("invalid", "removeWorktree must be true or false."));
            await desk.DeleteThreadAsync(sessionId, remove, http.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        });

        // ─── Approvals and events ───────────────────────────────────────────
        group.MapGet("/approvals", () => Json(desk.Approvals()));
        group.MapPost("/approvals/{id}", async (HttpContext http, string id) =>
        {
            var body = await BodyAsync(http).ConfigureAwait(false);
            await desk.AnswerApprovalAsync(id, String(body, "choice"), String(body, "reason"), http.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        });
        group.MapGet("/events", async Task<IResult> (HttpContext http) =>
        {
            http.Response.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            await http.Response.StartAsync(http.RequestAborted).ConfigureAwait(false);
            await desk.Events.StreamAsync(new HttpContextLike(http), (kind, token) => SnapshotAsync(desk, kind, token), lifetime.ApplicationStopping)
                .ConfigureAwait(false);
            return Results.Empty;
        });

        // ─── Models, tools, accounts ────────────────────────────────────────
        group.MapGet("/models", () => Json(desk.Models()));
        group.MapGet("/settings/tools", () => Results.Json(desk.Settings.Get<ToolsSettings>(), SettingsStore.JsonOptions));
        group.MapPut("/settings/tools", async Task<IResult> (HttpContext http) =>
        {
            var body = await BodyAsync(http).ConfigureAwait(false);
            var tools = body.Deserialize<ToolsSettings>(SettingsStore.JsonOptions) ?? throw new DeskException("invalid", "A ToolsSettings object is required.");
            var saved = await desk.Settings.SaveAsync(tools, http.RequestAborted).ConfigureAwait(false);
            return Results.Json(saved, SettingsStore.JsonOptions);
        });
        group.MapGet("/accounts", () => Json(desk.Accounts()));
        group.MapPost("/accounts/api-key", async Task<IResult> (HttpContext http) =>
        {
            var body = await BodyAsync(http).ConfigureAwait(false);
            Dictionary<string, string>? settingsMap = null;
            if (body["settings"] is { } rawSettings)
            {
                if (rawSettings is not JsonObject settingsObj)
                    throw new DeskException(DurableErrorCodes.Invalid, "settings must be a JSON object.");
                settingsMap = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (k, v) in settingsObj)
                {
                    if (v is null) continue;
                    if (v is JsonValue value && value.TryGetValue<string>(out var text))
                        settingsMap[k] = text;
                    else
                        throw new DeskException(DurableErrorCodes.Invalid, $"settings.{k} must be a string or null.");
                }
            }
            return Json(await desk.AddApiKeyAsync(String(body, "provider"), String(body, "key"), String(body, "label"), settingsMap, http.RequestAborted).ConfigureAwait(false));
        });
        group.MapDelete("/accounts/{id}", async (HttpContext http, string id) =>
        {
            await desk.RemoveAccountAsync(id, http.RequestAborted).ConfigureAwait(false);
            return Results.NoContent();
        });
        group.MapPost("/accounts/sign-in", async Task<IResult> (HttpContext http) =>
        {
            var body = await BodyAsync(http).ConfigureAwait(false);
            return Json(await desk.StartSignInAsync(String(body, "provider"), String(body, "method"), http.RequestAborted).ConfigureAwait(false));
        });
        group.MapGet("/accounts/sign-in/{flowId}", (string flowId) => Json(desk.SignInStatusOf(flowId)));

        // Decision 0020 (section 5): MCP servers, the app's own tools, skills and script tools.
        DeskTools.Map(desk, group);
        // Custom providers (models.json CRUD, discovery, preview, import/export, overrides).
        DeskCustomProviders.Map(desk, group);
        // Local GGUF models & GPU memory manager (local-models.json + llama-server pool).
        DeskLocalModels.Map(desk, group);
        // Networked PiSharp peers, pinned TLS pairing, LAN discovery & multi-host proxy.
        DeskNetwork.Map(desk, group);
        // Decision 0022 (section 7): external coding agent harnesses (Antigravity ACP, Codex app-server, Claude CLI).
        Harnesses.HarnessRoutes.Map(desk, group, lifetime);
    }

    // ─── For the tool areas (Tools/*) ───────────────────────────────────────

    /// <summary>A JSON answer with the desk's options.</summary>
    internal static IResult JsonResult<T>(T value, int status = 200) => Json(value, status);

    /// <summary>The request's JSON object body (at most 256 KB; empty is <c>{}</c>).</summary>
    internal static Task<JsonObject> ReadBodyAsync(HttpContext http) => BodyAsync(http);

    private static async Task<JsonNode> SnapshotAsync(Desk desk, string kind, CancellationToken token) => kind switch
    {
        DeskEventKinds.Approvals => DeskJson.ToNode(desk.Approvals()),
        DeskEventKinds.Threads => DeskJson.ToNode(await desk.ThreadsAsync(token).ConfigureAwait(false)),
        DeskEventKinds.Status => DeskJson.ToNode(await desk.StatusAsync(token).ConfigureAwait(false)),
        _ => new JsonObject(),
    };

    private static IResult Json<T>(T value, int status = 200) => Results.Json(value, DeskJson.Options, statusCode: status);

    private static IResult Error(string code, string message) =>
        Results.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }, DeskJson.Options,
            statusCode: DurableErrorCodes.Status(code));

    private static IResult Failure(Exception failure, HttpContext http) => failure switch
    {
        DeskException desk => Error(desk.Code, desk.Message),
        DurableHostException known => Error(known.Code, known.Message),
        InsufficientVramException vram => Error(DurableErrorCodes.Conflict, vram.Message),
        KeyNotFoundException missing => Error(DurableErrorCodes.NotFound, missing.Message),
        FileNotFoundException missingFile => Error(DurableErrorCodes.NotFound, missingFile.Message),
        HttpRequestException netErr => Error(DurableErrorCodes.Unavailable, PiSharp.WebAgent.Credentials.SecretText.Scrub(netErr.Message)),
        PiSharp.WebAgent.Credentials.CredentialUnavailableException unavailable => Error(DurableErrorCodes.Unavailable, PiSharp.WebAgent.Credentials.SecretText.Scrub(unavailable.Message)),
        OperationCanceledException when http.RequestAborted.IsCancellationRequested => Results.Empty,
        ArgumentException or FormatException or JsonException or InvalidOperationException or InvalidDataException =>
            Error(DurableErrorCodes.Invalid, PiSharp.WebAgent.Credentials.SecretText.Scrub(failure.Message)),
        _ => Error(DurableErrorCodes.Internal, PiSharp.WebAgent.Credentials.SecretText.Scrub(failure.Message)),
    };

    private static async Task<JsonObject> BodyAsync(HttpContext http)
    {
        if (http.Request.ContentLength > MaxBodyBytes) throw new DeskException(DurableErrorCodes.TooLarge, "The request body is larger than 256 KB.");
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await http.Request.Body.ReadAsync(chunk, http.RequestAborted).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxBodyBytes) throw new DeskException(DurableErrorCodes.TooLarge, "The request body is larger than 256 KB.");
        }
        if (buffer.Length == 0) return [];
        return JsonNode.Parse(buffer.ToArray()) as JsonObject ?? throw new DeskException(DurableErrorCodes.Invalid, "The body must be a JSON object.");
    }

    private static string? String(JsonObject body, string name) =>
        body[name] switch
        {
            null => null,
            JsonValue value when value.TryGetValue<string>(out var text) => text,
            _ => throw new DeskException(DurableErrorCodes.Invalid, $"{name} must be a string."),
        };

    private static bool? Flag(JsonObject body, string name) =>
        body[name] switch
        {
            null => null,
            JsonValue value when value.TryGetValue<bool>(out var flag) => flag,
            _ => throw new DeskException(DurableErrorCodes.Invalid, $"{name} must be true or false."),
        };
}
