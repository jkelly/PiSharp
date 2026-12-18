// Decision 0020 (docs/desktop-host-api.md, section 5.3): Tools/Mcp's implementation of the DeskTools seams, its /v1/desk routes and the
// McpOperation bridge Tools/Self's desk_*_mcp_server tools and desk-context use.
// - Open makes the desk's McpHub; Install tracks each session's registry and installs its servers; Attach starts the reconcile timer;
//   Policy answers a tool's per-tool policy (allow → Allow, ask → AlwaysAsk); Close closes every connection.
// - Routes (all under /v1/desk with the desk's token and error shape): mcp/servers (list, add, replace, patch, delete, restart, logs),
//   mcp/secrets/{key}, mcp/import and threads/{sessionId}/mcp-servers.
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using PiSharp.Durable;
using PiSharp.Durable.Hosting;
using PiSharp.WebAgent.Chat;

namespace PiSharp.Desktop.Host;

internal static partial class DeskTools
{
    static partial void OpenMcp(Desk desk) => McpHub.Open(desk);

    static partial void InstallMcp(Desk desk, HostedSessionContext context, IRegistry registry) =>
        McpHub.Of(desk)?.Track(context.SessionId, context.Cwd, registry);

    static partial void AttachMcp(Desk desk, DurableDeviceHost host) => McpHub.Of(desk)?.Attach();

    static partial void PolicyMcp(Desk desk, string sessionId, string tool, ref ToolCallPolicy? policy)
    {
        if (McpHub.Of(desk)?.PolicyOf(sessionId, tool) is { } found) policy = found;
    }

    static partial void MapMcp(Desk desk, RouteGroupBuilder group) => McpRoutes.Map(desk, group);

    static partial void CloseMcp(Desk desk, ref Task? closing)
    {
        if (McpHub.Of(desk) is { } hub) closing = hub.DisposeAsync().AsTask();
    }

    static partial void McpOperation(Desk desk, string operation, JsonObject arguments, CancellationToken token, ref Task<JsonNode?>? result) =>
        result = McpRoutes.OperateAsync(desk, operation, arguments, token);
}

/// <summary>Tools/Mcp's routes and operations.</summary>
internal static class McpRoutes
{
    private static McpHub Hub(Desk desk) => McpHub.Of(desk) ?? throw new DeskException("unavailable", "MCP servers are closed.");

    public static void Map(Desk desk, RouteGroupBuilder group)
    {
        group.MapGet("/mcp/servers", (HttpContext http) => DeskRoutes.JsonResult(Hub(desk).Views(Query(http, "projectId"))));
        group.MapPost("/mcp/servers", async Task<IResult> (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            return DeskRoutes.JsonResult(Hub(desk).Add(String(body, "name"), String(body, "scope"), String(body, "projectId"), body["config"]));
        });
        group.MapPut("/mcp/servers/{name}", async Task<IResult> (HttpContext http, string name) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            return DeskRoutes.JsonResult(Hub(desk).Replace(name, Query(http, "projectId"), body["config"]));
        });
        group.MapPatch("/mcp/servers/{name}", async Task<IResult> (HttpContext http, string name) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            return DeskRoutes.JsonResult(Hub(desk).Patch(name, Query(http, "projectId"), Bool(body, "enabled"), Bool(body, "trusted"), Policies(body)));
        });
        group.MapDelete("/mcp/servers/{name}", async Task<IResult> (HttpContext http, string name) =>
        {
            await Hub(desk).RemoveAsync(name, Query(http, "projectId")).ConfigureAwait(false);
            return Results.NoContent();
        });
        group.MapPost("/mcp/servers/{name}/restart", async Task<IResult> (HttpContext http, string name) =>
            DeskRoutes.JsonResult(await Hub(desk).RestartAsync(name, Query(http, "projectId"), http.RequestAborted).ConfigureAwait(false)));
        group.MapPost("/mcp/servers/{name}/sign-in", async Task<IResult> (HttpContext http, string name) =>
            DeskRoutes.JsonResult(await Hub(desk).StartSignInAsync(name, Query(http, "projectId"), http.RequestAborted).ConfigureAwait(false)));
        group.MapPost("/mcp/servers/{name}/sign-out", async Task<IResult> (HttpContext http, string name) =>
            DeskRoutes.JsonResult(await Hub(desk).SignOutAsync(name, Query(http, "projectId")).ConfigureAwait(false)));
        group.MapGet("/mcp/sign-ins/{id}", (string id) => DeskRoutes.JsonResult(Hub(desk).SignInView(id)));
        group.MapPost("/mcp/sign-ins/{id}/redirect", async Task<IResult> (HttpContext http, string id) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            return DeskRoutes.JsonResult(await Hub(desk).CompleteSignInAsync(id, String(body, "url"), http.RequestAborted).ConfigureAwait(false));
        });
        group.MapDelete("/mcp/sign-ins/{id}", async Task<IResult> (string id) =>
        {
            await Hub(desk).CancelSignInAsync(id).ConfigureAwait(false);
            return Results.NoContent();
        });
        group.MapGet("/mcp/servers/{name}/logs", (HttpContext http, string name) =>
        {
            var tail = 200;
            if (Query(http, "tail") is { } text && (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out tail) || tail < 1))
                throw new DeskException("invalid", "tail must be a positive number.");
            return DeskRoutes.JsonResult(new JsonObject
            {
                ["lines"] = new JsonArray([.. Hub(desk).Logs(name, Query(http, "projectId"), Math.Min(tail, 500)).Select(line => (JsonNode?)line)]),
            });
        });

        group.MapPut("/mcp/secrets/{key}", async Task<IResult> (HttpContext http, string key) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var value = String(body, "value") ?? throw new DeskException("invalid", "value is required.");
            var hub = Hub(desk);
            hub.Secrets.Set(McpSecrets.CheckKey(key), value);
            hub.Reconcile();
            hub.Signal(null, null);
            return Results.NoContent();
        });
        group.MapDelete("/mcp/secrets/{key}", (string key) =>
        {
            var hub = Hub(desk);
            hub.Secrets.Remove(McpSecrets.CheckKey(key));
            hub.Signal(null, null);
            return Results.NoContent();
        });

        group.MapGet("/mcp/import", (HttpContext http) =>
        {
            var hub = Hub(desk);
            var projectId = Query(http, "projectId");
            var existing = hub.Definitions(projectId).Select(definition => definition.Name).ToHashSet(StringComparer.Ordinal);
            return DeskRoutes.JsonResult(McpImport.List(projectId is null ? null : hub.ProjectPath(projectId), existing));
        });
        group.MapPost("/mcp/import", async Task<IResult> (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            return DeskRoutes.JsonResult(Import(Hub(desk), body));
        });

        group.MapGet("/threads/{sessionId}/mcp-servers", (string sessionId) =>
        {
            var session = desk.Host.ResolveSession(sessionId);
            return DeskRoutes.JsonResult(Choice(Hub(desk).State.ThreadChoice(session.Id)));
        });
        group.MapPut("/threads/{sessionId}/mcp-servers", async Task<IResult> (HttpContext http, string sessionId) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var session = desk.Host.ResolveSession(sessionId);
            if (!body.ContainsKey("servers")) throw new DeskException("invalid", "servers is required: an array of server names, or null.");
            var names = Names(body["servers"], "servers", allowNull: true);
            var hub = Hub(desk);
            hub.State.SetThreadChoice(session.Id, names);
            hub.Reconcile();
            hub.Signal(null, null);
            return DeskRoutes.JsonResult(Choice(names));
        });
    }

    private static JsonObject Choice(IReadOnlyList<string>? names) =>
        new() { ["servers"] = names is null ? null : new JsonArray([.. names.Select(name => (JsonNode?)name)]) };

    private static IReadOnlyList<McpServerView> Import(McpHub hub, JsonObject body)
    {
        var names = Names(body["names"], "names", allowNull: false)!;
        if (names.Count == 0) throw new DeskException("invalid", "names must name at least one server.");
        var (path, projectId) = hub.TargetOf(String(body, "scope"), String(body, "projectId"));
        var sourceProject = String(body, "projectId") is { } id ? hub.ProjectPath(id) : null;
        var entries = McpImport.Read(String(body, "source"), String(body, "path"), names, sourceProject);
        var existing = hub.Definitions(projectId).Where(definition => definition.ProjectId == projectId).Select(definition => definition.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, entry) in entries)
        {
            if (existing.Contains(name)) throw new DeskException("conflict", $"The MCP server \"{name}\" already exists in that scope.");
            if (McpConfigFiles.Define(name, entry, projectId, path).Error is { } error) throw new DeskException("invalid", error);
        }
        McpConfigFiles.Edit(path, servers =>
        {
            foreach (var (name, entry) in entries) servers[name] = entry.DeepClone();
        });
        // Changed: reconciles, signals and re-reads the file. Security review 2026-12-17 (H3): user servers need trust; the person imported
        // these, so they are trusted as imported (project servers still wait for Trust).
        return [.. entries.Select(pair => hub.Patch(pair.Name, projectId, null, projectId is null ? true : null, null))];
    }

    // ─── Bridge (DeskTools.McpOperation) ────────────────────────────────────

    public static async Task<JsonNode?> OperateAsync(Desk desk, string operation, JsonObject arguments, CancellationToken token)
    {
        await Task.Yield();
        token.ThrowIfCancellationRequested();
        var hub = Hub(desk);
        switch (operation)
        {
            case "list":
                return DeskJson.ToNode(hub.Views(String(arguments, "projectId")));
            case "add":
                return DeskJson.ToNode(hub.Add(String(arguments, "name"), String(arguments, "scope"), String(arguments, "projectId"), arguments["config"]));
            case "update":
            {
                var name = String(arguments, "name") ?? throw new DeskException("invalid", "name is required.");
                var projectId = String(arguments, "projectId");
                var view = arguments["config"] is { } config ? hub.Replace(name, projectId, config) : null;
                if (Bool(arguments, "enabled") is not null || view is null) view =hub.Patch(name, projectId, Bool(arguments, "enabled"), null, null);
                return DeskJson.ToNode(view);
            }
            case "remove":
                await hub.RemoveAsync(String(arguments, "name") ?? throw new DeskException("invalid", "name is required."), String(arguments, "projectId"))
                    .ConfigureAwait(false);
                return new JsonObject { ["removed"] = true };
            case "session":
            {
                var sessionId = String(arguments, "sessionId") ?? throw new DeskException("invalid", "sessionId is required.");
                return new JsonArray([.. hub.ServersOf(sessionId).Select(definition => (JsonNode?)definition.Name)]);
            }
            default:
                throw new DeskException("invalid", $"Unknown MCP operation \"{operation}\".");
        }
    }

    // ─── Helpers ────────────────────────────────────────────────────────────

    private static string? Query(HttpContext http, string name) => http.Request.Query[name].ToString() is { Length: > 0 } value ? value : null;

    private static string? String(JsonObject body, string name) => body[name] switch
    {
        null => null,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => throw new DeskException("invalid", $"{name} must be a string."),
    };

    private static bool? Bool(JsonObject body, string name) => body[name] switch
    {
        null => null,
        JsonValue value when value.TryGetValue<bool>(out var flag) => flag,
        _ => throw new DeskException("invalid", $"{name} must be true or false."),
    };

    private static List<string>? Names(JsonNode? node, string field, bool allowNull) => node switch
    {
        null when allowNull => null,
        JsonArray items => [.. items.Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text
            : throw new DeskException("invalid", $"{field} must be an array of strings."))],
        _ => throw new DeskException("invalid", $"{field} must be an array of strings" + (allowNull ? " or null." : ".")),
    };

    private static Dictionary<string, string?>? Policies(JsonObject body)
    {
        if (body["toolPolicy"] is null) return null;
        if (body["toolPolicy"] is not JsonObject map) throw new DeskException("invalid", "toolPolicy must map tool names to allow, ask, deny or null.");
        var policies = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (tool, value) in map)
            policies[tool] = value switch
            {
                null => null,
                JsonValue text when text.TryGetValue<string>(out var policy) => policy,
                _ => throw new DeskException("invalid", $"The policy of \"{tool}\" must be allow, ask, deny or null."),
            };
        return policies;
    }
}
