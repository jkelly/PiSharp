// Decision 0020 (docs/desktop-host-api.md, section 5): the seams of the desk's tools. Four areas implement them, each in its own folder:
// Tools/Mcp (MCP servers the person adds), Tools/Self (the app's own context, desk_* tools, app docs and the host's own MCP endpoint),
// Tools/Skills (skills and script tools) and Tools/Computer (decision 0021, section 6: computer use). Without an area's files every one of
// its seams is a no-op.
//
// Order: Open runs before the device opens; Install runs for every session's registry as the session opens (after the default registry
// and web-approval); Attach runs once the device is open; Map maps the area's routes under /v1/desk; Close runs as the desk closes, before
// the device closes. Policy answers a tool call's approval policy (WebApproval.SetCallPolicy): AlwaysAsk from any area wins over Allow, and
// a call that reaches the host's data folder asks every time whatever the areas say (security review 2026-12-17, H3: DataFolderGuard).
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;
using PiSharp.Durable;
using PiSharp.Durable.Hosting;
using PiSharp.WebAgent.Chat;

namespace PiSharp.Desktop.Host;

/// <summary>The desk's tool seams (no-ops without the area files).</summary>
internal static partial class DeskTools
{
    // ─── MCP servers (Tools/Mcp) ────────────────────────────────────────────
    static partial void OpenMcp(Desk desk);
    static partial void InstallMcp(Desk desk, HostedSessionContext context, IRegistry registry);
    static partial void AttachMcp(Desk desk, DurableDeviceHost host);
    static partial void PolicyMcp(Desk desk, string sessionId, string tool, ref ToolCallPolicy? policy);
    static partial void MapMcp(Desk desk, RouteGroupBuilder group);
    static partial void CloseMcp(Desk desk, ref Task? closing);

    // ─── The app itself (Tools/Self) ────────────────────────────────────────
    static partial void OpenSelf(Desk desk);
    static partial void InstallSelf(Desk desk, HostedSessionContext context, IRegistry registry);
    static partial void AttachSelf(Desk desk, DurableDeviceHost host);
    static partial void PolicySelf(Desk desk, string sessionId, string tool, ref ToolCallPolicy? policy);
    static partial void MapSelf(Desk desk, RouteGroupBuilder group);
    static partial void CloseSelf(Desk desk, ref Task? closing);

    // ─── Skills and script tools (Tools/Skills) ─────────────────────────────
    static partial void OpenSkills(Desk desk);
    static partial void InstallSkills(Desk desk, HostedSessionContext context, IRegistry registry);
    static partial void AttachSkills(Desk desk, DurableDeviceHost host);
    static partial void PolicySkills(Desk desk, string sessionId, string tool, ref ToolCallPolicy? policy);
    static partial void MapSkills(Desk desk, RouteGroupBuilder group);
    static partial void CloseSkills(Desk desk, ref Task? closing);

    // ─── Computer use (Tools/Computer, decision 0021) ───────────────────────
    static partial void OpenComputer(Desk desk);
    static partial void InstallComputer(Desk desk, HostedSessionContext context, IRegistry registry);
    static partial void AttachComputer(Desk desk, DurableDeviceHost host);
    static partial void PolicyComputer(Desk desk, string sessionId, string tool, ref ToolCallPolicy? policy);
    static partial void MapComputer(Desk desk, RouteGroupBuilder group);
    static partial void CloseComputer(Desk desk, ref Task? closing);

    // ─── Network peers & delegation (Tools/Network) ─────────────────────────
    static partial void InstallNetwork(Desk desk, HostedSessionContext context, IRegistry registry);
    static partial void PolicyNetwork(Desk desk, string sessionId, string tool, ref ToolCallPolicy? policy);
    // The approval card's subject (what the call asks for: "screen" or an app), and a change to a person's answer before the broker gets it
    // (Tools/Computer turns "always" into a grant of the app instead of the whole tool); afterDecided runs once the decision was accepted.
    static partial void SubjectComputer(Desk desk, ApprovalRequest request, ref string? subject);
    static partial void AnswerComputer(Desk desk, ApprovalRequest request, ref ApprovalDecision decision, ref Action? afterDecided);

    /// <summary>The subject of an approval card, or null.</summary>
    public static string? Subject(Desk desk, ApprovalRequest request)
    {
        string? subject = null;
        SubjectComputer(desk, request, ref subject);
        return subject;
    }

    /// <summary>The decision the broker gets for a person's <paramref name="decision"/>, and what runs once it was accepted.</summary>
    public static (ApprovalDecision Decision, Action? AfterDecided) Answer(Desk desk, ApprovalRequest request, ApprovalDecision decision)
    {
        Action? after = null;
        AnswerComputer(desk, request, ref decision, ref after);
        return (decision, after);
    }

    // ─── Bridges between areas ──────────────────────────────────────────────
    // Tools/Mcp implements McpOperation for Tools/Self's desk_*_mcp_server tools and desk-context:
    //   "list"     { projectId? }                              → [McpServer]
    //   "add"      { name, scope, projectId?, config }         → McpServer
    //   "update"   { name, projectId?, enabled?, config? }     → McpServer
    //   "remove"   { name, projectId? }                        → { removed: true }
    //   "session"  { sessionId }                               → [string] (the names of the servers that session uses)
    // Tools/Skills implements SkillsOperation for desk-context:
    //   "session"  { sessionId }                               → { skills: [string], scriptTools: [string] }
    // Failures throw DeskException (code and message as the routes answer).
    static partial void McpOperation(Desk desk, string operation, JsonObject arguments, CancellationToken token, ref Task<JsonNode?>? result);
    static partial void SkillsOperation(Desk desk, string operation, JsonObject arguments, CancellationToken token, ref Task<JsonNode?>? result);

    /// <summary>An operation of Tools/Mcp; <c>unavailable</c> without it.</summary>
    public static Task<JsonNode?> McpAsync(Desk desk, string operation, JsonObject arguments, CancellationToken token)
    {
        Task<JsonNode?>? result = null;
        McpOperation(desk, operation, arguments, token, ref result);
        return result ?? Task.FromException<JsonNode?>(new DeskException("unavailable", "MCP servers are not part of this host."));
    }

    /// <summary>An operation of Tools/Skills; <c>unavailable</c> without it.</summary>
    public static Task<JsonNode?> SkillsAsync(Desk desk, string operation, JsonObject arguments, CancellationToken token)
    {
        Task<JsonNode?>? result = null;
        SkillsOperation(desk, operation, arguments, token, ref result);
        return result ?? Task.FromException<JsonNode?>(new DeskException("unavailable", "Skills and script tools are not part of this host."));
    }

    public static void Open(Desk desk)
    {
        OpenMcp(desk);
        OpenSelf(desk);
        OpenSkills(desk);
        OpenComputer(desk);
    }

    public static void Install(Desk desk, HostedSessionContext context, IRegistry registry)
    {
        InstallMcp(desk, context, registry);
        InstallSelf(desk, context, registry);
        InstallSkills(desk, context, registry);
        InstallComputer(desk, context, registry);
        InstallNetwork(desk, context, registry);
    }

    public static void Attach(Desk desk, DurableDeviceHost host)
    {
        AttachMcp(desk, host);
        AttachSelf(desk, host);
        AttachSkills(desk, host);
        AttachComputer(desk, host);
    }

    /// <summary>A call's policy with its arguments (WebApproval.SetCallPolicy). Security review 2026-12-17 (H3, M2): a call that reaches the
    /// host's data folder asks every time, before any area's answer (DataFolderGuard).</summary>
    public static ToolCallPolicy? Policy(Desk desk, string sessionId, string tool, JsonObject arguments) =>
        DataFolderGuard.Reaches(desk, sessionId, tool, arguments) ? ToolCallPolicy.AskEveryTime : Policy(desk, sessionId, tool);

    public static ToolCallPolicy? Policy(Desk desk, string sessionId, string tool)
    {
        ToolCallPolicy? mcp = null, self = null, skills = null, computer = null, network = null;
        PolicyMcp(desk, sessionId, tool, ref mcp);
        PolicySelf(desk, sessionId, tool, ref self);
        PolicySkills(desk, sessionId, tool, ref skills);
        PolicyComputer(desk, sessionId, tool, ref computer);
        PolicyNetwork(desk, sessionId, tool, ref network);
        ToolCallPolicy?[] answers = [mcp, self, skills, computer, network];
        if (answers.Contains(ToolCallPolicy.AlwaysAsk)) return ToolCallPolicy.AlwaysAsk;
        return answers.Contains(ToolCallPolicy.Allow) ? ToolCallPolicy.Allow : null;
    }

    public static void Map(Desk desk, RouteGroupBuilder group)
    {
        MapMcp(desk, group);
        MapSelf(desk, group);
        MapSkills(desk, group);
        MapComputer(desk, group);
    }

    public static async Task CloseAsync(Desk desk)
    {
        Task? mcp = null, self = null, skills = null, computer = null;
        CloseComputer(desk, ref computer);
        CloseSkills(desk, ref skills);
        CloseSelf(desk, ref self);
        CloseMcp(desk, ref mcp);
        foreach (var closing in new[] { computer, skills, self, mcp })
        {
            if (closing is null) continue;
            try { await closing.ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException) { desk.Log.LogDeskToolsCloseFailed(error); }
        }
    }
}

internal static partial class DeskToolsLog
{
    [Microsoft.Extensions.Logging.LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "Closing the desk's tools failed")]
    public static partial void LogDeskToolsCloseFailed(this Microsoft.Extensions.Logging.ILogger logger, Exception error);
}
