// Decision 0020 (docs/desktop-host-api.md, section 5.2): Tools/Self, the app's own tools. It implements DeskTools' *Self seams:
// - Install puts two extensions in every session's registry: desk-context (the prompt section, DeskContext.cs) and desk (the desk_* tools and
//   search_app_docs, SelfTools.cs), both bound to that session;
// - Policy answers Allow for the read tools and AlwaysAsk for the tools that change the app (5.1);
// - Map serves the host as an MCP server (POST /v1/desk/mcp, its connect info and the outside-clients switch, DeskMcpEndpoint.cs).
// Per-desk state (the open device, the section's short-lived cache of MCP server and skill names, the outside-clients switch) lives in a
// ConditionalWeakTable keyed by the desk, so nothing here is static per process beyond that table.
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Routing;
using PiSharp.Durable;
using PiSharp.Durable.Hosting;
using PiSharp.WebAgent.Chat;

namespace PiSharp.Desktop.Host;

internal static partial class DeskTools
{
    private static readonly ConditionalWeakTable<Desk, SelfState> SelfStates = new();

    /// <summary>The Tools/Self state of <paramref name="desk"/>.</summary>
    internal static SelfState SelfOf(Desk desk) => SelfStates.GetValue(desk, open => new SelfState(open));

    static partial void OpenSelf(Desk desk) => SelfOf(desk).LoadOutsideClients();

    static partial void InstallSelf(Desk desk, HostedSessionContext context, IRegistry registry)
    {
        registry.Install(DeskContext.CreateExtension(desk, context.SessionId));
        registry.Install(SelfTools.CreateExtension(desk, context.SessionId));
    }

    static partial void AttachSelf(Desk desk, DurableDeviceHost host) => SelfOf(desk).Host = host;

    static partial void PolicySelf(Desk desk, string sessionId, string tool, ref ToolCallPolicy? policy)
    {
        if (SelfTools.Reads.Contains(tool)) policy = ToolCallPolicy.Allow;
        else if (SelfTools.Writes.Contains(tool)) policy = ToolCallPolicy.AlwaysAsk;
    }

    static partial void MapSelf(Desk desk, RouteGroupBuilder group) => DeskMcpEndpoint.Map(desk, group);

    static partial void CloseSelf(Desk desk, ref Task? closing)
    {
        if (SelfStates.TryGetValue(desk, out var state))
        {
            state.Host = null;
            state.Fetches.Clear();
        }
    }
}

/// <summary>What Tools/Self keeps for one desk.</summary>
internal sealed class SelfState(Desk desk)
{
    private readonly Lock gate = new();
    private bool allowChanges;

    /// <summary>The open device (set once it is open, cleared as the desk closes).</summary>
    public DurableDeviceHost? Host { get; set; }

    /// <summary>The section's cache of the MCP and skills areas' answers for a session, by <c>area:sessionId</c>.</summary>
    public ConcurrentDictionary<string, CachedFetch> Fetches { get; } = new(StringComparer.Ordinal);

    /// <summary><c>&lt;data&gt;\outside-clients.json</c>.</summary>
    public string OutsideClientsFile => Path.Join(desk.Folder.Root, "outside-clients.json");

    /// <summary>Whether outside MCP clients may call the tools that change the app (off by default).</summary>
    public bool AllowChanges
    {
        get { lock (gate) return allowChanges; }
    }

    public void LoadOutsideClients()
    {
        var loaded = false;
        try
        {
            if (File.Exists(OutsideClientsFile) &&
                System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(OutsideClientsFile)) is System.Text.Json.Nodes.JsonObject json &&
                json["allowChanges"] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<bool>(out var flag))
                loaded = flag;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // A broken file is the default: off.
        }
        lock (gate) allowChanges = loaded;
    }

    public bool SetAllowChanges(bool enabled)
    {
        lock (gate)
        {
            var temporary = OutsideClientsFile + ".tmp";
            File.WriteAllText(temporary, new System.Text.Json.Nodes.JsonObject { ["allowChanges"] = enabled }.ToJsonString());
            File.Move(temporary, OutsideClientsFile, overwrite: true);
            allowChanges = enabled;
            return enabled;
        }
    }
}

/// <summary>An answer fetched for the section (null on failure), and when the fetch started (Environment.TickCount64).</summary>
internal sealed record CachedFetch(Task<System.Text.Json.Nodes.JsonNode?> Fetch, long StartedAt);
