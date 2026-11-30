// Decision 0020 (PiSharp Desktop tools): the wire types of docs/desktop-host-api.md section 5: MCP servers and their tools (5.3), the import
// sources, skills and script tools (5.4), the host's own MCP endpoint's connect snippets and the outside-clients switch (5.2), and the
// app's list of its desk_* tools with the ones that always ask (5.1).
using System.Text.Json.Nodes;

namespace PiSharp.Desktop.Services;

/// <summary>An MCP server (<c>McpServer</c>).</summary>
public sealed record McpServerInfo
{
    public required string Name { get; init; }
    /// <summary><c>user</c> or <c>project</c>.</summary>
    public string Scope { get; init; } = "user";
    public string? ProjectId { get; init; }
    /// <summary>The config file the entry is in.</summary>
    public string? Source { get; init; }
    /// <summary><c>stdio</c> or <c>http</c>.</summary>
    public string Transport { get; init; } = "stdio";
    public string? Command { get; init; }
    public IReadOnlyList<string>? Args { get; init; }
    public string? Url { get; init; }
    public bool Enabled { get; init; }
    public bool Trusted { get; init; }
    /// <summary><c>direct</c>, <c>deferred</c>, <c>codemode</c> or <c>hidden</c>.</summary>
    public string? Exposure { get; init; }
    /// <summary><c>disabled</c>, <c>untrusted</c>, <c>idle</c>, <c>connecting</c>, <c>connected</c>, <c>failed</c> or <c>needs-auth</c>.</summary>
    public string State { get; init; } = "idle";
    public string? Error { get; init; }
    public IReadOnlyList<McpToolInfo> Tools { get; init; } = [];
    /// <summary>The raw entry; <c>env</c>, <c>headers</c> and <c>oauth.clientSecret</c> values that are not <c>secret:…</c> references come as <c>"•••"</c>.</summary>
    public JsonObject? Config { get; init; }
    /// <summary><c>oauth</c> when the server signs in with OAuth, else null.</summary>
    public string? Auth { get; init; }
    /// <summary>For an OAuth server: whether tokens are stored.</summary>
    public bool? SignedIn { get; init; }
}

/// <summary>An OAuth sign-in (<c>McpSignIn</c>): <c>pending</c> (with the authorization URL), <c>done</c>, <c>failed</c> or <c>cancelled</c>.</summary>
public sealed record McpSignInInfo
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public string? ProjectId { get; init; }
    public string State { get; init; } = "pending";
    public string? Url { get; init; }
    public string? Error { get; init; }
}

/// <summary>A tool of an MCP server (<c>McpTool</c>).</summary>
public sealed record McpToolInfo
{
    /// <summary>The server's name for the tool; the key of <c>toolPolicy</c>.</summary>
    public required string Name { get; init; }
    /// <summary>The name the model sees: <c>&lt;server&gt;__&lt;tool&gt;</c>.</summary>
    public string ToolName { get; init; } = "";
    public string? Description { get; init; }
    /// <summary><c>allow</c>, <c>ask</c>, <c>deny</c> or null (the access mode decides).</summary>
    public string? Policy { get; init; }
    public bool? ReadOnlyHint { get; init; }
}

/// <summary>One file <c>GET /v1/desk/mcp/import</c> found.</summary>
public sealed record McpImportSource
{
    /// <summary><c>claude-code</c>, <c>claude-desktop</c>, <c>vscode</c>, <c>cursor</c> or <c>pi</c>.</summary>
    public required string Source { get; init; }
    public required string Path { get; init; }
    public IReadOnlyList<McpImportServer> Servers { get; init; } = [];
}

/// <summary>A server in an import source.</summary>
public sealed record McpImportServer
{
    public required string Name { get; init; }
    public string Transport { get; init; } = "stdio";
    public string? Summary { get; init; }
    /// <summary>A server of that name already exists.</summary>
    public bool Exists { get; init; }
}

/// <summary>A skill (<c>GET /v1/desk/skills</c>).</summary>
public sealed record SkillInfo
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string Scope { get; init; } = "user";
    public string Path { get; init; } = "";
}

/// <summary>A script tool (<c>GET /v1/desk/script-tools</c>).</summary>
public sealed record ScriptToolInfo
{
    public required string Name { get; init; }
    public string ToolName { get; init; } = "";
    public string? Description { get; init; }
    public string Scope { get; init; } = "user";
    public string Path { get; init; } = "";
    /// <summary><c>read</c>, <c>write</c> or <c>exec</c>.</summary>
    public string Effect { get; init; } = "exec";
    public bool Trusted { get; init; }
    public string? Error { get; init; }
}

/// <summary><c>GET /v1/desk/mcp/connect</c>: the host's MCP endpoint and two ways to add it to another client. Both snippets carry the
/// host's token.</summary>
public sealed record McpConnectInfo
{
    public string Url { get; init; } = "";
    /// <summary>A <c>claude mcp add --transport http …</c> command line.</summary>
    public string ClaudeCode { get; init; } = "";
    /// <summary>An <c>mcpServers</c> entry: the host may send it as text or as a JSON object.</summary>
    public JsonNode? Json { get; init; }

    /// <summary><see cref="Json"/> as text: a string as it is, an object indented.</summary>
    public string JsonText => Json switch
    {
        null => "",
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        var node => node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
    };
}

/// <summary>An <c>mcp</c> event of <c>/v1/desk/events</c>.</summary>
public sealed record McpChange
{
    public string? Name { get; init; }
    public string? ProjectId { get; init; }
}

/// <summary>One of the app's own tools (section 5.2's table).</summary>
public sealed record AppToolInfo(string Name, string Effect, string Description)
{
    public bool AlwaysAsks => Effect == "always asks";
    public string Label => AlwaysAsks ? "Always asks" : "Read";
}

/// <summary>The app's own tools, and which tools always ask (section 5.1).</summary>
public static class DeskToolCatalog
{
    /// <summary>The tools that change the app: they ask in every access mode, auto included.</summary>
    public static IReadOnlySet<string> AlwaysAsk { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "desk_create_task", "desk_update_task", "desk_run_task", "desk_pause_task",
        "desk_start_thread",
        "desk_add_mcp_server", "desk_update_mcp_server", "desk_remove_mcp_server",
    };

    /// <summary>True for a tool of <see cref="AlwaysAsk"/>.</summary>
    public static bool AlwaysAsks(string? tool) => tool is not null && AlwaysAsk.Contains(tool);

    /// <summary>The <c>desk</c> extension's tools and <c>search_app_docs</c>, in the contract's order.</summary>
    public static IReadOnlyList<AppToolInfo> Tools { get; } =
    [
        new("desk_status", "read", "The host's status and the count of MCP servers."),
        new("desk_list_projects", "read", "The project folders."),
        new("desk_list_threads", "read", "Threads, newest first, without transcripts."),
        new("desk_read_thread", "read", "A thread's last messages, as text."),
        new("desk_list_tasks", "read", "Agent Tasks; trigger tokens are never shown."),
        new("desk_task_runs", "read", "A task's runs."),
        new("desk_list_mcp_servers", "read", "MCP servers, with secrets masked."),
        new("search_app_docs", "read", "Searches PiSharp Desktop's own documentation."),
        new("desk_create_task", "always asks", "Creates an Agent Task."),
        new("desk_update_task", "always asks", "Changes an Agent Task."),
        new("desk_run_task", "always asks", "Runs a task now."),
        new("desk_pause_task", "always asks", "Pauses or resumes a task."),
        new("desk_start_thread", "always asks", "Starts a new thread."),
        new("desk_add_mcp_server", "always asks", "Adds an MCP server."),
        new("desk_update_mcp_server", "always asks", "Turns an MCP server on or off, or changes its config."),
        new("desk_remove_mcp_server", "always asks", "Removes an MCP server."),
    ];
}
