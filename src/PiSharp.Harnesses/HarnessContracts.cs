// Decision 0022: canonical contracts shared across ACP (Antigravity), Codex app-server, Claude stream-json and Faux harnesses.
using System.Text.Json.Nodes;

namespace PiSharp.Harnesses;

/// <summary>An error raised by a harness adapter with a desk-friendly error code.</summary>
public sealed class HarnessException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}

/// <summary>What capabilities an external harness supports.</summary>
public sealed record HarnessCapabilities(
    bool Models = true,
    bool PlanMode = false,
    bool Resume = true,
    bool Approvals = true,
    bool McpServers = false);

/// <summary>A model advertised by an external harness, including its supported reasoning/effort levels.</summary>
public sealed record HarnessModelInfo(
    string Id,
    string Name,
    bool Reasoning = true,
    int ContextWindow = 200_000,
    IReadOnlyList<string>? ThinkingLevels = null,
    string? DefaultThinkingLevel = null);

/// <summary>Probe result describing whether a harness binary is installed and ready.</summary>
public sealed record HarnessProbeResult(
    string Id,
    string Name,
    string Protocol,
    bool Available,
    string? BinaryPath,
    string? Version,
    string? StatusNote,
    string SignInHint,
    HarnessCapabilities Capabilities,
    IReadOnlyList<HarnessModelInfo> Models);

/// <summary>Per-harness user settings persisted by the host.</summary>
public sealed record HarnessOverrideConfig
{
    public bool Enabled { get; init; } = true;
    public string? BinaryPath { get; init; }
    public IReadOnlyList<string> ExtraArgs { get; init; } = [];
    public bool PassDeskMcp { get; init; }
}

/// <summary>Optional local MCP server descriptor passed into a harness session.</summary>
public sealed record HarnessMcpEndpoint(string Name, string Url, string BearerToken);

/// <summary>Options used to open or resume a harness session.</summary>
public sealed record HarnessSessionOptions
{
    public required string WorkingDirectory { get; init; }
    public string? ModelId { get; init; }
    public string? ThinkingLevel { get; init; }
    public bool PlanMode { get; init; }
    /// <summary>The harness's own session/thread id when resuming an earlier conversation.</summary>
    public string? ResumeSessionId { get; init; }
    /// <summary>PiSharp Desktop access mode (<c>ask</c>, <c>allowList</c>, <c>auto</c>).</summary>
    public string AccessMode { get; init; } = "ask";
    public HarnessOverrideConfig? Override { get; init; }
    public HarnessMcpEndpoint? DeskMcp { get; init; }
    /// <summary>Callback invoked when the harness requests human approval before executing a tool. Without one, every request is
    /// denied (security review 2026-12-17, L1: a missing callback used to mean allow).</summary>
    public Func<HarnessPermissionRequest, CancellationToken, Task<HarnessPermissionResponse>>? OnPermissionRequest { get; init; }
}

/// <summary>Asks a session's <see cref="HarnessSessionOptions.OnPermissionRequest"/>; fails closed when there is none.</summary>
internal static class HarnessPermissions
{
    /// <summary>The reason a request gets when no callback is set.</summary>
    public const string NoHandlerReason = "No permission handler is set, so PiSharp denied the call.";

    /// <summary>The callback's answer, or <see cref="HarnessPermissionChoice.Deny"/> when <paramref name="options"/> has no callback
    /// (security review 2026-12-17, L1).</summary>
    public static Task<HarnessPermissionResponse> AskAsync(HarnessSessionOptions options, HarnessPermissionRequest request, CancellationToken cancellationToken) =>
        options.OnPermissionRequest is { } ask
            ? ask(request, cancellationToken)
            : Task.FromResult(new HarnessPermissionResponse(HarnessPermissionChoice.Deny, NoHandlerReason));
}

/// <summary>How a user answered a harness permission prompt.</summary>
public enum HarnessPermissionChoice
{
    AllowOnce,
    AllowAlways,
    Deny,
}

/// <summary>A tool permission request initiated by an external harness.</summary>
public sealed record HarnessPermissionRequest(
    string CallId,
    string Tool,
    JsonObject Arguments,
    string? Title = null,
    IReadOnlyList<HarnessPermissionOption>? Options = null,
    bool RequiresUserInteraction = false);

/// <summary>A protocol-supplied option (for ACP <c>session/request_permission</c> option mapping).</summary>
public sealed record HarnessPermissionOption(string OptionId, string Name, string Kind);

/// <summary>The client's answer to a <see cref="HarnessPermissionRequest"/>.</summary>
public sealed record HarnessPermissionResponse(
    HarnessPermissionChoice Choice,
    string? Reason = null,
    string? OptionId = null,
    JsonObject? UpdatedInput = null)
{
    public bool Allowed => Choice != HarnessPermissionChoice.Deny;
}

/// <summary>Canonical event emitted by any external harness session.</summary>
public abstract record HarnessEvent
{
    private protected HarnessEvent() { }
}

public sealed record HarnessSessionReadyEvent(
    string ExternalSessionId,
    string? ActiveModelId = null,
    IReadOnlyList<HarnessModelInfo>? Models = null,
    string? ProtocolVersion = null) : HarnessEvent;

public sealed record HarnessTurnStartedEvent(string TurnId, string? ModelId = null) : HarnessEvent;
public sealed record HarnessTextDeltaEvent(string Delta) : HarnessEvent;
public sealed record HarnessThinkingDeltaEvent(string Delta) : HarnessEvent;
public sealed record HarnessToolStartedEvent(string CallId, string Name, JsonNode? Arguments) : HarnessEvent;
public sealed record HarnessToolUpdatedEvent(string CallId, string? Status, string? Output, JsonNode? Arguments = null) : HarnessEvent;
public sealed record HarnessToolCompletedEvent(string CallId, string Name, string Result, bool IsError = false) : HarnessEvent;
public sealed record HarnessUsageEvent(double InputTokens, double OutputTokens, double CacheReadTokens = 0, double CacheWriteTokens = 0, double CostUsd = 0, string? ModelId = null) : HarnessEvent;
public sealed record HarnessTurnCompletedEvent(string TurnId, string StopReason = "end_turn", string? Error = null) : HarnessEvent;
public sealed record HarnessPlanModeChangedEvent(bool Enabled) : HarnessEvent;
public sealed record HarnessNoticeEvent(string Text, bool IsError = false) : HarnessEvent;
public sealed record HarnessExitedEvent(int? ExitCode, string? Reason = null) : HarnessEvent;
