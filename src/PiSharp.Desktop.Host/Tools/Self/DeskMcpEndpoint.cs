// Decision 0020 (docs/desktop-host-api.md, section 5.2): the host as an MCP server, so outside agents (Claude Code, Pi, any MCP client) can
// drive the app. POST /v1/desk/mcp is a streamable-HTTP MCP endpoint behind the host's bearer token (the /v1/desk filter). It answers one
// JSON-RPC 2.0 message per request with application/json (never an SSE stream): initialize (protocol 2025-06-18, server pisharp-desktop),
// ping, tools/list and tools/call; notifications (notifications/initialized and any other) get 202 with no body. GET and DELETE are 405, as
// the transport allows for a server with no stream and no session to end. A request whose Origin header is not this machine's is 403.
//
// tools/list offers the desk read tools always, and the tools that change the app only while outside clients may change it
// (GET/PUT /v1/desk/settings/outside-clients, { allowChanges }, kept in <data>\outside-clients.json, off by default). An outside client's
// writes don't ask: there is no session to ask in, and turning the switch on is the consent. GET /v1/desk/mcp/connect gives the endpoint's
// URL, a `claude mcp add` command line and an mcpServers JSON entry; the last two carry the token, for the app's copy buttons.
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace PiSharp.Desktop.Host;

/// <summary>The host's own MCP endpoint and its settings.</summary>
internal static class DeskMcpEndpoint
{
    /// <summary>The MCP protocol version the endpoint speaks.</summary>
    public const string ProtocolVersion = "2025-06-18";

    /// <summary>The server's name in <c>initialize</c> and in the connect snippets.</summary>
    public const string ServerName = "pisharp-desktop";

    private const int MaxBodyBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static void Map(Desk desk, RouteGroupBuilder group)
    {
        group.MapPost("/mcp", async Task<IResult> (HttpContext http) => await HandleAsync(desk, http).ConfigureAwait(false));
        group.MapGet("/mcp", (HttpContext http) => NotAllowed(http));
        group.MapDelete("/mcp", (HttpContext http) => NotAllowed(http));
        group.MapGet("/mcp/connect", (HttpContext http) => DeskRoutes.JsonResult(Connect(desk, http)));
        group.MapGet("/settings/outside-clients", () => DeskRoutes.JsonResult(new JsonObject { ["allowChanges"] = DeskTools.SelfOf(desk).AllowChanges }));
        group.MapPut("/settings/outside-clients", async Task<IResult> (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var allow = body["allowChanges"] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag
                : throw new DeskException("invalid", "allowChanges must be true or false.");
            return DeskRoutes.JsonResult(new JsonObject { ["allowChanges"] = DeskTools.SelfOf(desk).SetAllowChanges(allow) });
        });
    }

    private static IResult NotAllowed(HttpContext http)
    {
        http.Response.Headers.Allow = "POST";
        return DeskRoutes.JsonResult(new JsonObject
        {
            ["error"] = new JsonObject { ["code"] = "method_not_allowed", ["message"] = "The PiSharp Desktop MCP endpoint takes POST only (JSON responses, no stream)." },
        }, StatusCodes.Status405MethodNotAllowed);
    }

    /// <summary><c>GET /v1/desk/mcp/connect</c>.</summary>
    internal static JsonObject Connect(Desk desk, HttpContext http)
    {
        var url = Base(desk, http) + "/v1/desk/mcp";
        var token = File.Exists(desk.Folder.TokenFile) ? File.ReadAllText(desk.Folder.TokenFile).Trim() : "";
        var entry = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                [ServerName] = new JsonObject
                {
                    ["type"] = "http",
                    ["url"] = url,
                    ["headers"] = new JsonObject { ["Authorization"] = "Bearer " + token },
                },
            },
        };
        return new JsonObject
        {
            ["url"] = url,
            ["claudeCode"] = $"claude mcp add --transport http {ServerName} {url} --header \"Authorization: Bearer {token}\"",
            ["json"] = entry.ToJsonString(Indented),
        };
    }

    /// <summary>The host's address: host.json's url when it is this process's, else the address the request came to.</summary>
    private static string Base(Desk desk, HttpContext http)
    {
        try
        {
            if (File.Exists(desk.Folder.HostFile) && JsonNode.Parse(File.ReadAllText(desk.Folder.HostFile)) is JsonObject discovery &&
                (int?)discovery["pid"] == Environment.ProcessId && (string?)discovery["url"] is { Length: > 0 } url)
                return url.TrimEnd('/');
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            // The request's own address below.
        }
        return $"{http.Request.Scheme}://{http.Request.Host}";
    }

    private static async Task<IResult> HandleAsync(Desk desk, HttpContext http)
    {
        if (http.Request.Headers.Origin.ToString() is { Length: > 0 } origin && !IsLocal(origin))
            return DeskRoutes.JsonResult(new JsonObject
            {
                ["error"] = new JsonObject { ["code"] = "forbidden", ["message"] = "Requests from web pages are not accepted." },
            }, StatusCodes.Status403Forbidden);

        JsonNode? message;
        try { message = JsonNode.Parse(await ReadAsync(http).ConfigureAwait(false)); }
        catch (JsonException) { return Rpc(Error(null, -32700, "Parse error: the body is not JSON.")); }
        catch (InvalidDataException) { return Rpc(Error(null, -32600, "The request body is larger than 256 KB.")); }
        if (message is not JsonObject request || Field(request, "jsonrpc") != "2.0")
            return Rpc(Error(null, -32600, "Invalid request: send one JSON-RPC 2.0 object."));
        var id = request["id"]?.DeepClone();
        var method = Field(request, "method");
        // A notification (no id), or a response to us: nothing to answer.
        if (!request.ContainsKey("id") || method is null) return Results.StatusCode(StatusCodes.Status202Accepted);
        var parameters = request["params"] as JsonObject ?? [];
        try
        {
            return method switch
            {
                "initialize" => Rpc(Result(id, new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["title"] = "PiSharp Desktop", ["version"] = DataFolder.Version },
                    ["instructions"] = "Tools of the PiSharp Desktop app on this PC: its projects, threads, Agent Tasks and MCP servers, and search_app_docs over " +
                        "its documentation. The tools that change the app are offered only while Settings › Tools & MCP › App tools lets outside clients change it.",
                })),
                "ping" => Rpc(Result(id, new JsonObject())),
                "tools/list" => Rpc(Result(id, new JsonObject { ["tools"] = new JsonArray([.. Offered(desk).Select(Describe)]) })),
                "tools/call" => Rpc(await CallAsync(desk, id, parameters, http.RequestAborted).ConfigureAwait(false)),
                _ => Rpc(Error(id, -32601, $"Method not found: {method}.")),
            };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return Rpc(Error(id, -32603, "Internal error: " + error.Message));
        }
    }

    private static IEnumerable<DeskToolSpec> Offered(Desk desk)
    {
        var changes = DeskTools.SelfOf(desk).AllowChanges;
        return SelfTools.Specs.Where(spec => !spec.Writes || changes);
    }

    private static JsonNode Describe(DeskToolSpec spec) => new JsonObject
    {
        ["name"] = spec.Name,
        ["description"] = spec.Description.Replace(" Always asks the user.", "", StringComparison.Ordinal),
        ["inputSchema"] = JsonNode.Parse(spec.Schema),
        ["annotations"] = new JsonObject { ["readOnlyHint"] = !spec.Writes, ["destructiveHint"] = false, ["openWorldHint"] = false },
    };

    private static async Task<JsonObject> CallAsync(Desk desk, JsonNode? id, JsonObject parameters, CancellationToken cancellationToken)
    {
        if (Field(parameters, "name") is not string name) return Error(id, -32602, "Invalid params: name is required.");
        var spec = SelfTools.Specs.FirstOrDefault(candidate => candidate.Name == name);
        if (spec is null) return Error(id, -32602, $"Unknown tool: {name}.");
        if (spec.Writes && !DeskTools.SelfOf(desk).AllowChanges)
            return Result(id, Content($"{name} changes the app, and outside clients may not change it. The user can allow it in PiSharp Desktop: " +
                "Settings › Tools & MCP › App tools.", true));
        var arguments = parameters["arguments"] switch
        {
            null => new JsonObject(),
            JsonObject given => (JsonObject)given.DeepClone(),
            _ => null,
        };
        if (arguments is null) return Error(id, -32602, "Invalid params: arguments must be an object.");
        // Security review 2026-12-17 (M2): with the token alone a thread can't start looser than "ask", as on POST /v1/desk/threads.
        if (name == "desk_start_thread" && arguments["accessMode"] is JsonValue access && access.TryGetValue<string>(out var mode) && mode != "ask")
            return Result(id, Content("Outside clients can start a thread only with accessMode \"ask\" or none; change it in PiSharp Desktop.", true));
        // (Round 4) and without one the thread asks, whatever Settings › Tools says (as POST /v1/desk/threads without the app key).
        if (name == "desk_start_thread" && arguments["accessMode"] is null) arguments["accessMode"] = "ask";
        // Nor add an MCP server or change its command (it runs as soon as it is saved), nor let a task run tools without asking (HostSecurity.cs).
        if (name == "desk_add_mcp_server" || (name == "desk_update_mcp_server" && arguments.ContainsKey("config")))
            return Result(id, Content("Outside clients can't add an MCP server or change its command; do it in PiSharp Desktop (Settings › Tools & MCP).", true));
        if (name is "desk_create_task" or "desk_update_task")
        {
            var stored = name == "desk_update_task" && arguments["taskId"] is JsonValue task && task.TryGetValue<string>(out var taskId)
                ? desk.Host.AgentTask(taskId)?.Approvals : null;
            var change = (JsonObject)arguments.DeepClone();
            change.Remove("taskId");
            if (HostGate.TaskChangeNeedsAppKey(change, stored))
                return Result(id, Content("Outside clients can't let an Agent Task run tools without asking (approvals auto-allow or allow rules); make it ask, or change it in PiSharp Desktop.", true));
        }
        try
        {
            return Result(id, Content(await SelfTools.RunAsync(desk, name, arguments, null, cancellationToken).ConfigureAwait(false), false));
        }
        catch (Exception error) when (SelfTools.IsDeskFailure(error))
        {
            return Result(id, Content(error.Message, true));
        }
    }

    private static JsonObject Content(string text, bool error) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = error,
    };

    private static JsonObject Result(JsonNode? id, JsonObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    private static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    private static IResult Rpc(JsonObject message) =>
        Results.Text(message.ToJsonString(), "application/json", System.Text.Encoding.UTF8, StatusCodes.Status200OK);

    private static string? Field(JsonObject json, string name) =>
        json[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool IsLocal(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    private static async Task<string> ReadAsync(HttpContext http)
    {
        if (http.Request.ContentLength > MaxBodyBytes) throw new InvalidDataException("too large");
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await http.Request.Body.ReadAsync(chunk, http.RequestAborted).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxBodyBytes) throw new InvalidDataException("too large");
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }
}
