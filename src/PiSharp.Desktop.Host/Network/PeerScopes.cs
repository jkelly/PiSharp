// Security review 2026-12-17 (M3): which scope a paired peer's token needs for each route. Peers only ever reach the host through the network
// listener with their own dpi_peer_ token (the root token is refused there, HostSecurity.cs). Routes are matched by the endpoint's route
// pattern (HostGate.RouteKey: "METHOD /v1/sessions/{}/agents/{}/messages"), never by the raw path, and a route this table doesn't name is
// the owner's only. The rules:
//   - Owner only: Agent Tasks and task runs, trigger credentials, schedules, /v1/fs (folder browsing), device settings writes (budgets,
//     retention, policies, sources, preferences), and on /v1/desk everything under stop, autostart, accounts, custom providers, settings,
//     network, mcp, computer and the app session. A task, schedule or credential outlives its pairing, so a peer can't make one.
//   - Observe: every other read.
//   - Delegate (only while Settings › Network › Allow remote agent delegation is on) or Control: start a desk thread in one of the owner's
//     projects; then send a message, abort or withdraw a queued message, in a thread that peer started (NetworkManager checks the session
//     id). A thread started without the control scope runs in "ask" whatever Settings › Tools says, and can't ask for a looser mode
//     (DeskRoutes, HostGate.RequireAccessChange): the owner answers its approvals.
//   - Control: every other session, agent and desk thread or project change (a raw POST /v1/sessions, in any folder, included), and running
//     an existing Agent Task by id (POST /v1/tasks/{id}/run, the peer_run_task tool: the owner's task, with the owner's prompt and rules).
//   - Decisions (DecisionRoutes: answering approvals, questions, plan reviews, job approvals and judgments, plan mode and harness config; a
//     looser access mode, HostGate.RequireAccessChange): Control, and only in a session that peer started. The host's own sessions are the
//     person's to decide in the app (security review 2026-12-17, round 3).
//   - Gpu: local model load, unload and chat completions while Share GPU models is on.
namespace PiSharp.Desktop.Host.Network;

/// <summary>What a route needs from a peer's token.</summary>
internal enum PeerNeed
{
    /// <summary>Never a peer.</summary>
    Owner,
    Observe,
    /// <summary>Control, or Delegate while remote delegation is allowed.</summary>
    Delegate,
    Control,
    /// <summary>Gpu while GPU sharing is on.</summary>
    Gpu,
    /// <summary>Observe or Gpu (local model reads).</summary>
    ObserveOrGpu,
}

/// <summary>The route table of the header.</summary>
internal static class PeerScopes
{
    private static readonly string[] OwnerDurablePrefixes = ["/v1/tasks", "/v1/task-runs", "/v1/trigger-credentials", "/v1/schedules", "/v1/fs/", "/v1/{**}"];

    private static readonly HashSet<string> DelegatedDurableRoutes = new(StringComparer.Ordinal)
    {
        "POST /v1/sessions/{}/agents/{}/messages",
        "POST /v1/sessions/{}/agents/{}/abort",
        "DELETE /v1/sessions/{}/agents/{}/inbox/{}",
    };

    /// <summary>Delegated routes that act on one session: a peer with only the delegate scope may use them on its own sessions.</summary>
    public static bool IsSessionScoped(string? routeKey) => routeKey is not null && DelegatedDurableRoutes.Contains(routeKey);

    // Decisions a peer may make only in its own sessions, with the route value that names the session ("id" is an approval id,
    // "<session>.<task>").
    private static readonly Dictionary<string, string> DecisionRoutes = new(StringComparer.Ordinal)
    {
        ["POST /v1/desk/approvals/{}"] = "id",
        ["POST /v1/desk/threads/{}/interactions/{}"] = "sessionId",
        ["PATCH /v1/desk/threads/{}/plan-mode"] = "sessionId",
        ["PATCH /v1/desk/threads/{}/config"] = "sessionId",
        ["POST /v1/sessions/{}/agents/{}/interactions/{}"] = "s",
        ["POST /v1/sessions/{}/agents/{}/jobs/{}/approval"] = "s",
        ["POST /v1/sessions/{}/agents/{}/demo/jobs/{}/approval"] = "s",
        ["PATCH /v1/sessions/{}/agents/{}/plan-mode"] = "s",
        ["POST /v1/sessions/{}/judgments/{}/decision"] = "s",
    };

    /// <summary>Whether <paramref name="routeKey"/> is a decision; then <paramref name="session"/> is the session it decides in (null when the
    /// request names none).</summary>
    public static bool IsDecision(string? routeKey, Microsoft.AspNetCore.Routing.RouteValueDictionary values, out string? session)
    {
        session = null;
        if (routeKey is null || !DecisionRoutes.TryGetValue(routeKey, out var name)) return false;
        session = values[name] as string;
        if (name == "id" && session is not null) session = session.LastIndexOf('.') is > 0 and var dot ? session[..dot] : null;
        return true;
    }

    /// <summary>Whether <paramref name="client"/> started <paramref name="session"/>.</summary>
    public static bool Started(PairedClientRecord client, string? session) =>
        session is { Length: > 0 } && client.CreatedSessions.Contains(session, StringComparer.Ordinal);

    private static readonly string[] OwnerDeskPrefixes =
    [
        "/v1/desk/stop", "/v1/desk/autostart", "/v1/desk/accounts", "/v1/desk/custom-providers", "/v1/desk/settings", "/v1/desk/network",
        "/v1/desk/mcp", "/v1/desk/computer", "/v1/desk/app-session", "/v1/desk/host-proof",
    ];

    /// <summary>The need of a durable device route (<c>/v1</c>, not <c>/v1/desk</c>).</summary>
    public static PeerNeed ForDurable(string? routeKey)
    {
        if (routeKey is null) return PeerNeed.Owner;
        if (DelegatedDurableRoutes.Contains(routeKey)) return PeerNeed.Delegate;
        if (routeKey == "POST /v1/tasks/{}/run") return PeerNeed.Control;
        var (method, path) = Split(routeKey);
        if (OwnerDurablePrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal))) return PeerNeed.Owner;
        if (method is "GET" or "HEAD") return PeerNeed.Observe;
        return path.StartsWith("/v1/sessions", StringComparison.Ordinal) ? PeerNeed.Control : PeerNeed.Owner;
    }

    /// <summary>The need of a <c>/v1/desk</c> route.</summary>
    public static PeerNeed ForDesk(string? routeKey)
    {
        if (routeKey is null) return PeerNeed.Owner;
        var (method, path) = Split(routeKey);
        if (OwnerDeskPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal))) return PeerNeed.Owner;
        var read = method is "GET" or "HEAD";
        if (path.StartsWith("/v1/desk/local-models", StringComparison.Ordinal))
        {
            if (read) return PeerNeed.ObserveOrGpu;
            return path is "/v1/desk/local-models/{}/v1/chat/completions" or "/v1/desk/local-models/{}/load" or "/v1/desk/local-models/{}/unload"
                or "/v1/desk/local-models/unload-idle" ? PeerNeed.Gpu : PeerNeed.Owner;
        }
        if (read) return PeerNeed.Observe;
        if (routeKey == "POST /v1/desk/threads") return PeerNeed.Delegate;
        if (path.StartsWith("/v1/desk/threads", StringComparison.Ordinal) || path.StartsWith("/v1/desk/projects", StringComparison.Ordinal) ||
            path.StartsWith("/v1/desk/approvals/", StringComparison.Ordinal))
            return PeerNeed.Control;
        return PeerNeed.Owner;
    }

    /// <summary>Whether <paramref name="scopes"/> meet <paramref name="need"/> under <paramref name="settings"/>.</summary>
    public static bool Allows(PeerNeed need, IReadOnlyList<string> scopes, NetworkSettings settings) => need switch
    {
        PeerNeed.Observe => Has(scopes, NetworkScopes.Observe),
        PeerNeed.Control => Has(scopes, NetworkScopes.Control),
        PeerNeed.Delegate => Has(scopes, NetworkScopes.Control) || (settings.AllowRemoteDelegation && Has(scopes, NetworkScopes.Delegate)),
        PeerNeed.Gpu => settings.ShareGpuModels && Has(scopes, NetworkScopes.Gpu),
        PeerNeed.ObserveOrGpu => Has(scopes, NetworkScopes.Observe) || Has(scopes, NetworkScopes.Gpu),
        _ => false,
    };

    private static bool Has(IReadOnlyList<string> scopes, string scope) => scopes.Contains(scope, StringComparer.Ordinal);

    private static (string Method, string Path) Split(string routeKey)
    {
        var space = routeKey.IndexOf(' ', StringComparison.Ordinal);
        return space < 0 ? ("", routeKey) : (routeKey[..space], routeKey[(space + 1)..]);
    }
}
