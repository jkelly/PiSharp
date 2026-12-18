// Decision 0019 (docs/desktop-host-api.md, section 2): the /v1/desk wire types. JSON is camelCase, times are Unix milliseconds (UTC), and
// optional fields are left out when they have no value.
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PiSharp.Desktop.Host;

/// <summary>The wire's JSON options.</summary>
internal static class DeskJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static JsonNode ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, Options) ?? JsonValue.Create((string?)null)!;
}

/// <summary>A model reference.</summary>
internal sealed record DeskModelRef(string Provider, string ModelId);

/// <summary>GET /v1/desk/status.</summary>
internal sealed record DeskStatus(string Version, int Pid, long StartedAt, string DataDirectory, bool Faux, bool Autostart, bool TasksPaused,
    int ThreadsRunning, int ApprovalsWaiting);

/// <summary>A project.</summary>
internal sealed record DeskProject(string Id, string Name, string Path, bool IsGitRepository, string? Branch);

/// <summary>A thread.</summary>
internal sealed record DeskThread(string SessionId, long AgentId, string? ProjectId, string Name, string Cwd, string Workspace, string? Branch,
    string? WorktreePath, string? BaseBranch, long CreatedAt, bool Busy, bool Waiting, string? TaskRunId, string? AgentTaskId, DeskModelRef? Model)
{
    /// <summary>The thread's access mode, when it has its own (not in the contract's Thread type; sent so the app can show it).</summary>
    public string? AccessMode { get; init; }
    /// <summary>When the thread was marked done (Unix ms), or null.</summary>
    public long? SettledAt { get; init; }
    /// <summary>When the thread was archived (Unix ms), or null.</summary>
    public long? ArchivedAt { get; init; }
    /// <summary>Decision 0022: the harness running this thread (<c>pisharp</c>, <c>antigravity</c>, <c>codex</c> or <c>claude</c>).</summary>
    public string Harness { get; init; } = PiSharp.Harnesses.HarnessIds.PiSharp;
    /// <summary>Decision 0022: the external harness's own session/thread id, when known.</summary>
    public string? ExternalSessionId { get; init; }
    /// <summary>Decision 0022: runtime status of an external harness thread (<c>idle</c>, <c>starting</c>, <c>ready</c>, <c>exited</c>, <c>error</c>).</summary>
    public string? HarnessStatus { get; init; }
}

/// <summary>POST /v1/desk/threads.</summary>
internal sealed record NewThread
{
    public string? ProjectId { get; init; }
    public string? Workspace { get; init; }
    public string? BaseBranch { get; init; }
    public string? Branch { get; init; }
    public DeskModelRef? Model { get; init; }
    public string? ThinkingLevel { get; init; }
    public string? AccessMode { get; init; }
    public bool? PlanMode { get; init; }
    public string? FirstMessage { get; init; }
    public string? Name { get; init; }
    /// <summary>Decision 0022: <c>pisharp</c> (default), <c>antigravity</c>, <c>codex</c> or <c>claude</c>.</summary>
    public string? Harness { get; init; }
}

/// <summary>Where an approval comes from.</summary>
internal sealed record DeskApprovalSource(string Kind, string? AgentTaskId = null, string? RunId = null)
{
    public static DeskApprovalSource Thread { get; } = new("thread");
}

/// <summary>A pending tool approval.</summary>
internal sealed record DeskApproval(string Id, string SessionId, long AgentId, long ToolTaskId, string CallId, string Tool, JsonObject Arguments,
    long CreatedAt, DeskApprovalSource Source)
{
    /// <summary>Decision 0021: what the call asks for, when an area names it (computer use: <c>screen</c> or an app), else null.</summary>
    public string? Subject { get; init; }

    /// <summary>Security review 2026-12-17 (H3, M6): why the call asks whatever the access mode (its data folder, plan mode), else null.</summary>
    public string? Notice { get; init; }

    /// <summary>Security review 2026-12-17 (H3): the call asks every time; <c>always</c> answers it once and grants nothing.</summary>
    public bool EveryTime { get; init; }
}

/// <summary>A model of GET /v1/desk/models.</summary>
internal sealed record DeskModel(string Id, string Name, bool Reasoning, int ContextWindow, double? InputPrice, double? OutputPrice,
    IReadOnlyList<string>? ThinkingLevels = null, string? DefaultThinkingLevel = null);

/// <summary>A provider of GET /v1/desk/models.</summary>
internal sealed record DeskProvider(string Id, string Name, string? LogoKey, bool Connected, IReadOnlyList<DeskModel> Models);

/// <summary>GET /v1/desk/models.</summary>
internal sealed record DeskModels(IReadOnlyList<DeskProvider> Providers, DeskModelRef? Default);

/// <summary>An account.</summary>
internal sealed record DeskAccount(string Id, string Provider, string Label, string Kind, string Status, string? Masked, string? Plan);

/// <summary>POST /v1/desk/accounts/sign-in's answer.</summary>
internal sealed record DeskSignInStarted(string FlowId, string? Url, string? UserCode, string? VerificationUrl);

/// <summary>GET /v1/desk/accounts/sign-in/{flowId}.</summary>
internal sealed record DeskSignInState(string State, string? Error, string? AccountId);

/// <summary>What links a session to an Agent Task run (filled in by the Agent Tasks wiring).</summary>
internal sealed record TaskLink(string AgentTaskId, string RunId, string? ProjectId);
