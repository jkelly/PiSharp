// Decision 0020 (PiSharp Desktop tools): the /v1/desk routes of docs/desktop-host-api.md section 5: the outside-clients switch and the
// connect snippets (5.2), MCP servers, their secrets, import and a thread's server choice (5.3), and skills and script tools (5.4).
using System.Globalization;
using System.Text.Json.Nodes;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.Services;

public sealed partial class DeskClient
{
    // ---- 5.2 the app itself ----

    /// <summary><c>GET /v1/desk/settings/outside-clients</c>: whether outside MCP clients may change the app.</summary>
    public async Task<bool> OutsideClientsAsync(CancellationToken cancellationToken = default) =>
        AllowChanges(await device.GetAsync("/v1/desk/settings/outside-clients", cancellationToken: cancellationToken).ConfigureAwait(false), false);

    /// <summary><c>PUT /v1/desk/settings/outside-clients</c> with <c>{ allowChanges }</c>.</summary>
    public async Task<bool> SetOutsideClientsAsync(bool allowChanges, CancellationToken cancellationToken = default) =>
        AllowChanges(await device.SendAsync(HttpMethod.Put, "/v1/desk/settings/outside-clients", new JsonObject { ["allowChanges"] = allowChanges },
            cancellationToken: cancellationToken).ConfigureAwait(false), allowChanges);

    private static bool AllowChanges(JsonNode? answer, bool fallback) =>
        answer?["allowChanges"] is JsonValue value && value.TryGetValue<bool>(out var on) ? on : fallback;

    /// <summary><c>GET /v1/desk/mcp/connect</c>.</summary>
    public async Task<McpConnectInfo> McpConnectAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<McpConnectInfo>(await device.GetAsync("/v1/desk/mcp/connect", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? new();

    // ---- 5.3 MCP servers ----

    /// <summary><c>GET /v1/desk/mcp/servers?projectId=</c>: the user servers, plus the project's when one is given.</summary>
    public async Task<IReadOnlyList<McpServerInfo>> McpServersAsync(string? projectId = null, CancellationToken cancellationToken = default) =>
        DeskJson.Read<List<McpServerInfo>>(await device.GetAsync("/v1/desk/mcp/servers" + Query(("projectId", projectId)), cancellationToken: cancellationToken)
            .ConfigureAwait(false)) ?? [];

    /// <summary><c>POST /v1/desk/mcp/servers</c> with <c>{ name, scope, projectId?, config }</c>; <c>409</c> when the name exists.</summary>
    public async Task<McpServerInfo> AddMcpServerAsync(string name, string scope, string? projectId, JsonObject config, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["name"] = name, ["scope"] = scope };
        if (projectId is not null) body["projectId"] = projectId;
        body["config"] = config;
        return Server(await device.SendAsync(HttpMethod.Post, "/v1/desk/mcp/servers", body, cancellationToken: cancellationToken).ConfigureAwait(false));
    }

    /// <summary><c>PUT /v1/desk/mcp/servers/{name}?projectId=</c> with <c>{ config }</c>: <c>"•••"</c> values keep their stored values.</summary>
    public async Task<McpServerInfo> ReplaceMcpServerAsync(string name, string? projectId, JsonObject config, CancellationToken cancellationToken = default) =>
        Server(await device.SendAsync(HttpMethod.Put, ServerPath(name, projectId), new JsonObject { ["config"] = config },
            cancellationToken: cancellationToken).ConfigureAwait(false));

    /// <summary><c>PATCH /v1/desk/mcp/servers/{name}?projectId=</c> with <see cref="McpPatchBody"/>.</summary>
    public async Task<McpServerInfo> UpdateMcpServerAsync(string name, string? projectId, bool? enabled = null, bool? trusted = null,
        IReadOnlyDictionary<string, string?>? toolPolicy = null, CancellationToken cancellationToken = default) =>
        Server(await device.SendAsync(HttpMethod.Patch, ServerPath(name, projectId), McpPatchBody(enabled, trusted, toolPolicy),
            cancellationToken: cancellationToken).ConfigureAwait(false));

    /// <summary><c>{ enabled?, trusted?, toolPolicy?: { "&lt;tool&gt;": "allow" | "ask" | "deny" | null } }</c>: a null policy is sent as
    /// JSON null (back to the access mode).</summary>
    public static JsonObject McpPatchBody(bool? enabled, bool? trusted, IReadOnlyDictionary<string, string?>? toolPolicy)
    {
        var body = new JsonObject();
        if (enabled is { } on) body["enabled"] = on;
        if (trusted is { } trust) body["trusted"] = trust;
        if (toolPolicy is { Count: > 0 })
        {
            var policies = new JsonObject();
            foreach (var (tool, policy) in toolPolicy) policies[tool] = policy is null ? null : JsonValue.Create(policy);
            body["toolPolicy"] = policies;
        }
        return body;
    }

    /// <summary><c>DELETE /v1/desk/mcp/servers/{name}?projectId=</c>.</summary>
    public Task RemoveMcpServerAsync(string name, string? projectId, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Delete, ServerPath(name, projectId), cancellationToken: cancellationToken);

    /// <summary><c>POST /v1/desk/mcp/servers/{name}/restart?projectId=</c>: connects now and lists the tools.</summary>
    public async Task<McpServerInfo> RestartMcpServerAsync(string name, string? projectId, CancellationToken cancellationToken = default) =>
        Server(await device.SendAsync(HttpMethod.Post, ServerPath(name, null, "/restart") + Query(("projectId", projectId)), new JsonObject(),
            timeout: TimeSpan.FromSeconds(90), cancellationToken: cancellationToken).ConfigureAwait(false));

    /// <summary><c>POST /v1/desk/mcp/servers/{name}/sign-in?projectId=</c>: starts an OAuth sign-in; the answer has the URL to open.</summary>
    public async Task<McpSignInInfo> StartMcpSignInAsync(string name, string? projectId, CancellationToken cancellationToken = default) =>
        SignIn(await device.SendAsync(HttpMethod.Post, ServerPath(name, null, "/sign-in") + Query(("projectId", projectId)), new JsonObject(),
            timeout: TimeSpan.FromSeconds(60), cancellationToken: cancellationToken).ConfigureAwait(false));

    /// <summary><c>GET /v1/desk/mcp/sign-ins/{id}</c>.</summary>
    public async Task<McpSignInInfo> McpSignInAsync(string id, CancellationToken cancellationToken = default) =>
        SignIn(await device.GetAsync("/v1/desk/mcp/sign-ins/" + Uri.EscapeDataString(id), cancellationToken: cancellationToken).ConfigureAwait(false));

    /// <summary><c>POST /v1/desk/mcp/sign-ins/{id}/redirect</c> with <c>{ url }</c>: the redirect URL from the browser's address bar.</summary>
    public async Task<McpSignInInfo> CompleteMcpSignInAsync(string id, string redirectUrl, CancellationToken cancellationToken = default) =>
        SignIn(await device.SendAsync(HttpMethod.Post, "/v1/desk/mcp/sign-ins/" + Uri.EscapeDataString(id) + "/redirect", new JsonObject { ["url"] = redirectUrl },
            timeout: TimeSpan.FromSeconds(90), cancellationToken: cancellationToken).ConfigureAwait(false));

    /// <summary><c>DELETE /v1/desk/mcp/sign-ins/{id}</c>.</summary>
    public Task CancelMcpSignInAsync(string id, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Delete, "/v1/desk/mcp/sign-ins/" + Uri.EscapeDataString(id), cancellationToken: cancellationToken);

    /// <summary><c>POST /v1/desk/mcp/servers/{name}/sign-out?projectId=</c>: forgets the server's tokens.</summary>
    public async Task<McpServerInfo> SignOutMcpServerAsync(string name, string? projectId, CancellationToken cancellationToken = default) =>
        Server(await device.SendAsync(HttpMethod.Post, ServerPath(name, null, "/sign-out") + Query(("projectId", projectId)), new JsonObject(),
            timeout: TimeSpan.FromSeconds(90), cancellationToken: cancellationToken).ConfigureAwait(false));

    private static McpSignInInfo SignIn(JsonNode? answer) =>
        DeskJson.Read<McpSignInInfo>(answer) ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no sign-in.");

    /// <summary><c>GET /v1/desk/mcp/servers/{name}/logs?projectId=&amp;tail=</c>.</summary>
    public async Task<IReadOnlyList<string>> McpLogsAsync(string name, string? projectId, int tail = 200, CancellationToken cancellationToken = default)
    {
        var answer = await device.GetAsync(ServerPath(name, null, "/logs") + Query(("projectId", projectId), ("tail", tail.ToString(CultureInfo.InvariantCulture))),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return DeskJson.Read<List<string>>(answer?["lines"]) ?? [];
    }

    /// <summary><c>PUT /v1/desk/mcp/secrets/{key}</c> with <c>{ value }</c>. The host never sends a value back.</summary>
    public Task SetMcpSecretAsync(string key, string value, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Put, "/v1/desk/mcp/secrets/" + Uri.EscapeDataString(key), new JsonObject { ["value"] = value }, cancellationToken: cancellationToken);

    /// <summary><c>DELETE /v1/desk/mcp/secrets/{key}</c>.</summary>
    public Task RemoveMcpSecretAsync(string key, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Delete, "/v1/desk/mcp/secrets/" + Uri.EscapeDataString(key), cancellationToken: cancellationToken);

    /// <summary><c>GET /v1/desk/mcp/import?projectId=</c>: the other apps' config files that exist.</summary>
    public async Task<IReadOnlyList<McpImportSource>> McpImportSourcesAsync(string? projectId = null, CancellationToken cancellationToken = default) =>
        DeskJson.Read<List<McpImportSource>>(await device.GetAsync("/v1/desk/mcp/import" + Query(("projectId", projectId)), cancellationToken: cancellationToken)
            .ConfigureAwait(false)) ?? [];

    /// <summary><c>POST /v1/desk/mcp/import</c> with <c>{ source, path, names, scope, projectId? }</c>.</summary>
    public async Task<IReadOnlyList<McpServerInfo>> ImportMcpAsync(string source, string path, IReadOnlyList<string> names, string scope, string? projectId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(names);
        var body = new JsonObject
        {
            ["source"] = source,
            ["path"] = path,
            ["names"] = new JsonArray([.. names.Select(name => (JsonNode)JsonValue.Create(name)!)]),
            ["scope"] = scope,
        };
        if (projectId is not null) body["projectId"] = projectId;
        return DeskJson.Read<List<McpServerInfo>>(await device.SendAsync(HttpMethod.Post, "/v1/desk/mcp/import", body, cancellationToken: cancellationToken)
            .ConfigureAwait(false)) ?? [];
    }

    /// <summary><c>GET /v1/desk/threads/{sessionId}/mcp-servers</c>: the thread's own server names, or null for the default set.</summary>
    public async Task<IReadOnlyList<string>?> ThreadMcpServersAsync(string sessionId, CancellationToken cancellationToken = default) =>
        DeskJson.Read<List<string>>((await device.GetAsync(ThreadServersPath(sessionId), cancellationToken: cancellationToken).ConfigureAwait(false))?["servers"]);

    /// <summary><c>PUT /v1/desk/threads/{sessionId}/mcp-servers</c> with <c>{ servers }</c>; null goes back to the default set.</summary>
    public async Task<IReadOnlyList<string>?> SetThreadMcpServersAsync(string sessionId, IReadOnlyList<string>? servers, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["servers"] = servers is null ? null : new JsonArray([.. servers.Select(name => (JsonNode)JsonValue.Create(name)!)]) };
        var answer = await device.SendAsync(HttpMethod.Put, ThreadServersPath(sessionId), body, cancellationToken: cancellationToken).ConfigureAwait(false);
        return answer is JsonObject json && json.ContainsKey("servers") ? DeskJson.Read<List<string>>(json["servers"]) : servers;
    }

    // ---- 5.4 skills and script tools ----

    /// <summary><c>GET /v1/desk/skills?projectId=</c>.</summary>
    public async Task<IReadOnlyList<SkillInfo>> SkillsAsync(string? projectId = null, CancellationToken cancellationToken = default) =>
        DeskJson.Read<List<SkillInfo>>(await device.GetAsync("/v1/desk/skills" + Query(("projectId", projectId)), cancellationToken: cancellationToken)
            .ConfigureAwait(false)) ?? [];

    /// <summary><c>GET /v1/desk/script-tools?projectId=</c>.</summary>
    public async Task<IReadOnlyList<ScriptToolInfo>> ScriptToolsAsync(string? projectId = null, CancellationToken cancellationToken = default) =>
        DeskJson.Read<List<ScriptToolInfo>>(await device.GetAsync("/v1/desk/script-tools" + Query(("projectId", projectId)), cancellationToken: cancellationToken)
            .ConfigureAwait(false)) ?? [];

    /// <summary><c>PATCH /v1/desk/script-tools/{name}?projectId=</c> with <c>{ trusted }</c>.</summary>
    public async Task<ScriptToolInfo> SetScriptToolTrustAsync(string name, string? projectId, bool trusted, CancellationToken cancellationToken = default) =>
        DeskJson.Read<ScriptToolInfo>(await device.SendAsync(HttpMethod.Patch, "/v1/desk/script-tools/" + Uri.EscapeDataString(name) + Query(("projectId", projectId)),
            new JsonObject { ["trusted"] = trusted }, cancellationToken: cancellationToken).ConfigureAwait(false))
            ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no script tool.");

    /// <summary><c>POST /v1/desk/script-tools/reload</c>.</summary>
    public Task ReloadScriptToolsAsync(CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Post, "/v1/desk/script-tools/reload", new JsonObject(), cancellationToken: cancellationToken);

    // ---- paths ----

    private static McpServerInfo Server(JsonNode? answer) =>
        DeskJson.Read<McpServerInfo>(answer) ?? throw new DurableApiException(DurableErrorCodes.Internal, "The host sent no MCP server.");

    private static string ServerPath(string name, string? projectId, string suffix = "") =>
        "/v1/desk/mcp/servers/" + Uri.EscapeDataString(name) + suffix + Query(("projectId", projectId));

    private static string ThreadServersPath(string sessionId) => "/v1/desk/threads/" + Uri.EscapeDataString(sessionId) + "/mcp-servers";

    /// <summary><c>?a=1&amp;b=2</c> from the pairs whose value is not null or empty; empty when none is.</summary>
    internal static string Query(params (string Name, string? Value)[] pairs)
    {
        var parts = pairs.Where(pair => !string.IsNullOrEmpty(pair.Value)).Select(pair => pair.Name + "=" + Uri.EscapeDataString(pair.Value!)).ToList();
        return parts.Count == 0 ? "" : "?" + string.Join('&', parts);
    }
}
