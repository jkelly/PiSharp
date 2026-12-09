// Decision 0022: the adapter seam implemented by Antigravity (ACP), Codex (app-server), Claude (stream-json) and Faux.
using System.Threading.Channels;

namespace PiSharp.Harnesses;

/// <summary>Discovers and starts sessions for one external coding agent harness.</summary>
public interface IHarnessAdapter
{
    /// <summary>Canonical harness id (<see cref="HarnessIds"/>).</summary>
    string Id { get; }

    /// <summary>Human-readable display name.</summary>
    string DisplayName { get; }

    /// <summary>Short protocol label (e.g. <c>ACP</c>, <c>JSON-RPC</c>, <c>stream-json</c>).</summary>
    string Protocol { get; }

    /// <summary>Probes whether the official local binary is available and gathers version/model metadata.</summary>
    Task<HarnessProbeResult> ProbeAsync(HarnessOverrideConfig? config, CancellationToken cancellationToken);

    /// <summary>Starts or resumes a live session process for a desktop thread.</summary>
    Task<IHarnessSession> StartSessionAsync(HarnessSessionOptions options, CancellationToken cancellationToken);
}

/// <summary>A live external harness session bound to one PiSharp Desktop thread.</summary>
public interface IHarnessSession : IAsyncDisposable
{
    /// <summary>The harness id.</summary>
    string HarnessId { get; }

    /// <summary>The harness's native session/thread id (persisted so a thread can resume after a restart).</summary>
    string? ExternalSessionId { get; }

    /// <summary>The currently selected model id, if known.</summary>
    string? ActiveModelId { get; }

    /// <summary>Models advertised by this live session, if any.</summary>
    IReadOnlyList<HarnessModelInfo> AvailableModels { get; }

    /// <summary>Stream of canonical events produced by the harness.</summary>
    ChannelReader<HarnessEvent> Events { get; }

    /// <summary>Sends one user prompt turn to the harness.</summary>
    Task SendPromptAsync(string content, CancellationToken cancellationToken);

    /// <summary>Cancels the currently running turn, if any.</summary>
    Task AbortAsync(CancellationToken cancellationToken);

    /// <summary>Changes the session's active model when supported by the harness.</summary>
    Task SetModelAsync(string modelId, CancellationToken cancellationToken);

    /// <summary>Changes the session's reasoning/effort level when supported by the harness.</summary>
    Task SetThinkingLevelAsync(string thinkingLevel, CancellationToken cancellationToken);

    /// <summary>Toggles plan mode when supported by the harness.</summary>
    Task SetPlanModeAsync(bool enabled, CancellationToken cancellationToken);

    /// <summary>Updates the session's access/approval mode (<c>ask</c>, <c>allowList</c>, <c>auto</c>) when supported.</summary>
    Task SetAccessModeAsync(string accessMode, CancellationToken cancellationToken) => Task.CompletedTask;
}
