// Decision 0019 (PiSharp Desktop): the /v1/desk wire types of docs/desktop-host-api.md section 2. JSON is camelCase and times are Unix
// milliseconds; numbers are read as doubles where the host might send either an integer or a fraction.
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PiSharp.Desktop.Services;

/// <summary>The JSON options of every desk and task call.</summary>
public static class DeskJson
{
    /// <summary>camelCase, case-insensitive reads, numbers from strings, nulls left out.</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Reads <paramref name="node"/> as <typeparamref name="T"/>; null for a null node.</summary>
    public static T? Read<T>(JsonNode? node) => node is null ? default : node.Deserialize<T>(Options);

    /// <summary>Writes <paramref name="value"/> as a JSON node.</summary>
    public static JsonNode? Write<T>(T value) => JsonSerializer.SerializeToNode(value, Options);
}

/// <summary><c>GET /v1/desk/status</c>.</summary>
public sealed record DeskStatus
{
    public string? Version { get; init; }
    public int Pid { get; init; }
    public double StartedAt { get; init; }
    public string? DataDirectory { get; init; }
    public bool Faux { get; init; }
    public bool Autostart { get; init; }
    public bool TasksPaused { get; init; }
    public int ThreadsRunning { get; init; }
    public int ApprovalsWaiting { get; init; }
}

/// <summary>A project folder.</summary>
public sealed record DeskProject
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Path { get; init; }
    public bool IsGitRepository { get; init; }
    public string? Branch { get; init; }
}

/// <summary>A provider and model id.</summary>
public sealed record ModelRef(string Provider, string ModelId);

/// <summary>A thread: one durable session and its main agent.</summary>
public sealed record DeskThread
{
    public required string SessionId { get; init; }
    public long AgentId { get; init; }
    public string? ProjectId { get; init; }
    public string Name { get; init; } = "";
    public string? Cwd { get; init; }
    /// <summary><c>in-place</c> or <c>worktree</c>.</summary>
    public string Workspace { get; init; } = "in-place";
    public string? Branch { get; init; }
    public string? WorktreePath { get; init; }
    public string? BaseBranch { get; init; }
    public double CreatedAt { get; init; }
    public bool Busy { get; init; }
    /// <summary>An approval or a question is open.</summary>
    public bool Waiting { get; init; }
    /// <summary>Set when an Agent Task started the thread.</summary>
    public string? TaskRunId { get; init; }
    public string? AgentTaskId { get; init; }
    public ModelRef? Model { get; init; }
    /// <summary>Not in the contract's required fields; a host may send <c>ask</c>, <c>allowList</c> or <c>auto</c>.</summary>
    public string? AccessMode { get; init; }
    /// <summary>When the person marked the thread done (Unix ms), or null.</summary>
    public double? SettledAt { get; init; }
    /// <summary>When the person archived the thread (Unix ms), or null; the sidebar lists it under Archived.</summary>
    public double? ArchivedAt { get; init; }
    /// <summary>Decision 0022: <c>pisharp</c>, <c>antigravity</c>, <c>codex</c> or <c>claude</c>.</summary>
    public string Harness { get; init; } = "pisharp";
    public string? ExternalSessionId { get; init; }
    public string? HarnessStatus { get; init; }
    public bool IsSettled => SettledAt is not null;
    public bool IsArchived => ArchivedAt is not null;
    public bool IsExternalHarness => !string.Equals(Harness, "pisharp", StringComparison.OrdinalIgnoreCase);
    public string? HarnessLabel => Harness.ToLowerInvariant() switch
    {
        "antigravity" => "Antigravity",
        "codex" => "Codex",
        "claude" => "Claude Code",
        "pisharp" or "" => null,
        var other => other,
    };
}

/// <summary><c>POST /v1/desk/threads</c>.</summary>
public sealed record NewThreadRequest
{
    public required string ProjectId { get; init; }
    /// <summary><c>in-place</c> or <c>worktree</c>.</summary>
    public string Workspace { get; init; } = "in-place";
    public string? BaseBranch { get; init; }
    public string? Branch { get; init; }
    public ModelRef? Model { get; init; }
    public string? ThinkingLevel { get; init; }
    public string? AccessMode { get; init; }
    public bool? PlanMode { get; init; }
    public string? FirstMessage { get; init; }
    public string? Name { get; init; }
    /// <summary>Decision 0022: <c>pisharp</c>, <c>antigravity</c>, <c>codex</c> or <c>claude</c>.</summary>
    public string? Harness { get; init; }
}

/// <summary>Where an approval comes from.</summary>
public sealed record ApprovalSource
{
    /// <summary><c>thread</c> or <c>task-run</c>.</summary>
    public string Kind { get; init; } = "thread";
    public string? AgentTaskId { get; init; }
    public string? RunId { get; init; }
}

/// <summary>A tool call waiting for a person's decision.</summary>
public sealed record DeskApproval
{
    public required string Id { get; init; }
    public required string SessionId { get; init; }
    public long AgentId { get; init; }
    public long ToolTaskId { get; init; }
    public string? CallId { get; init; }
    public string Tool { get; init; } = "tool";
    public JsonNode? Arguments { get; init; }
    public double CreatedAt { get; init; }
    public ApprovalSource? Source { get; init; }
    /// <summary>Decision 0021: what a computer-use call asks for, <c>screen</c> or an app's process name (<c>notepad</c>); null otherwise.</summary>
    public string? Subject { get; init; }
    /// <summary>Security review 2026-12-17 (H3, M6): why the call asks whatever the access mode (the app's data folder, plan mode), else null.</summary>
    public string? Notice { get; init; }
    /// <summary>Security review 2026-12-17 (H3): the call asks every time; "always" answers it once and grants nothing, so the card leaves it out.</summary>
    public bool EveryTime { get; init; }
}

/// <summary>The three answers to an approval.</summary>
public static class ApprovalChoices
{
    public const string AllowOnce = "allow-once";
    public const string Always = "always";
    public const string Deny = "deny";
}

/// <summary><c>GET /v1/desk/models</c>.</summary>
public sealed record DeskModelCatalog
{
    public IReadOnlyList<DeskProvider> Providers { get; init; } = [];
    public ModelRef? Default { get; init; }

    /// <summary>Decision 0022: returns a catalog with available external harnesses appended as connected providers.</summary>
    public DeskModelCatalog WithHarnesses(IReadOnlyList<DeskHarnessInfo> harnesses)
    {
        ArgumentNullException.ThrowIfNull(harnesses);
        var baseProviders = Providers.Where(p => !p.IsExternalHarness).ToList();
        var merged = new List<DeskProvider>(baseProviders.Count + harnesses.Count);
        foreach (var harness in harnesses)
        {
            if (!harness.Available) continue;
            IReadOnlyList<DeskModel> models = harness.Models.Count > 0
                ? [.. harness.Models.Select(m => new DeskModel
                {
                    Id = m.Id,
                    Name = string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name,
                    Reasoning = m.Reasoning,
                    ContextWindow = m.ContextWindow,
                    ThinkingLevels = m.ThinkingLevels,
                    DefaultThinkingLevel = m.DefaultThinkingLevel,
                })]
                : [new DeskModel { Id = "default", Name = $"{harness.Name} Default", Reasoning = true, ContextWindow = 200_000 }];
            merged.Add(new DeskProvider
            {
                Id = harness.Id,
                Name = harness.Name,
                LogoKey = harness.Id switch
                {
                    "antigravity" => "google",
                    "codex" => "openai",
                    "claude" => "anthropic",
                    _ => harness.Id,
                },
                Connected = true,
                Harness = harness.Id,
                Protocol = harness.Protocol,
                Models = models,
            });
        }
        merged.AddRange(baseProviders);
        return this with { Providers = merged };
    }
}

/// <summary>A provider with its models (either a built-in PiSharp API provider or an external coding-agent harness).</summary>
public sealed record DeskProvider
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public string? LogoKey { get; init; }
    public bool Connected { get; init; }
    /// <summary>Decision 0022: external harness id (<c>antigravity</c>, <c>codex</c>, <c>claude</c>), or null for PiSharp's built-in harness.</summary>
    public string? Harness { get; init; }
    /// <summary>Decision 0022: protocol label (<c>ACP</c>, <c>JSON-RPC</c>, <c>stream-json</c>) for external harnesses.</summary>
    public string? Protocol { get; init; }
    public IReadOnlyList<DeskModel> Models { get; init; } = [];
    public bool IsExternalHarness => !string.IsNullOrWhiteSpace(Harness) && !string.Equals(Harness, "pisharp", StringComparison.OrdinalIgnoreCase);
    public string EffectiveLogoKey => string.IsNullOrWhiteSpace(LogoKey) ? Id : LogoKey;
    public string BadgeText => IsExternalHarness ? (Protocol ?? "Harness") : (Connected ? "Connected" : "Not connected");
}

/// <summary>A model of a provider.</summary>
public sealed record DeskModel
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public bool Reasoning { get; init; }
    public double ContextWindow { get; init; }
    public double? InputPrice { get; init; }
    public double? OutputPrice { get; init; }
    /// <summary>Supported effort/thinking levels in canonical order (e.g. <c>off</c>, <c>minimal</c>, <c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c>, <c>max</c>, <c>ultra</c>).</summary>
    public IReadOnlyList<string>? ThinkingLevels { get; init; }
    /// <summary>Default effort/thinking level for this model, when advertised.</summary>
    public string? DefaultThinkingLevel { get; init; }
}

/// <summary>The Workbench <c>ToolsSettings</c>.</summary>
public sealed record ToolsSettings
{
    public string? WorkingDirectory { get; init; }
    /// <summary><c>ask</c>, <c>allowList</c> or <c>auto</c>.</summary>
    public string ApprovalMode { get; init; } = "ask";
    /// <summary><c>[ToolAllowRule]</c>, kept as JSON so a save sends back what was read.</summary>
    public JsonArray? AllowList { get; init; }
}

/// <summary>A provider account.</summary>
public sealed record DeskAccount
{
    public required string Id { get; init; }
    public string Provider { get; init; } = "";
    public string? Label { get; init; }
    /// <summary><c>apiKey</c>, <c>oauth</c>, <c>environment</c> or <c>ambient</c>.</summary>
    public string Kind { get; init; } = "apiKey";
    public string? Status { get; init; }
    public string? Masked { get; init; }
    public string? Plan { get; init; }
}

/// <summary><c>POST /v1/desk/accounts/sign-in</c>'s answer.</summary>
public sealed record SignInStart
{
    public required string FlowId { get; init; }
    public string? Url { get; init; }
    public string? UserCode { get; init; }
    public string? VerificationUrl { get; init; }
}

/// <summary><c>GET /v1/desk/accounts/sign-in/{flowId}</c>.</summary>
public sealed record SignInState
{
    /// <summary><c>pending</c>, <c>done</c> or <c>failed</c>.</summary>
    public string State { get; init; } = "pending";
    public string? Error { get; init; }
    public string? AccountId { get; init; }
}

/// <summary>A <c>tasks</c> event of <c>/v1/desk/events</c>.</summary>
public sealed record DeskTaskChange
{
    public string? TaskId { get; init; }
    public string? RunId { get; init; }
}
