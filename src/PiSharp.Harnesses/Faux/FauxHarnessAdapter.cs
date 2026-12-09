// Decision 0022: deterministic in-process faux harness for --faux mode and automated host/UI tests.
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace PiSharp.Harnesses.Faux;

/// <summary>A deterministic fake external harness that supports streaming, thinking, tool approval prompts, abort and model switches.</summary>
public sealed class FauxHarnessAdapter(string id, string displayName, string protocol = "Faux") : IHarnessAdapter
{
    public string Id { get; } = id;
    public string DisplayName { get; } = displayName;
    public string Protocol { get; } = protocol;

    public IReadOnlyList<HarnessModelInfo> Models { get; } =
    [
        new($"{id}-default", $"{displayName} Default", Reasoning: true, ContextWindow: 200_000,
            ThinkingLevels: ["low", "medium", "high", "xhigh", "max"], DefaultThinkingLevel: "high"),
        new($"{id}-fast", $"{displayName} Fast", Reasoning: false, ContextWindow: 128_000,
            ThinkingLevels: []),
    ];

    public Task<HarnessProbeResult> ProbeAsync(HarnessOverrideConfig? config, CancellationToken cancellationToken)
    {
        var enabled = config?.Enabled ?? true;
        return Task.FromResult(new HarnessProbeResult(
            Id,
            DisplayName,
            Protocol,
            Available: enabled,
            BinaryPath: enabled ? $"faux://{Id}" : null,
            Version: "faux-1.0",
            StatusNote: enabled ? "Faux harness ready" : "Disabled in settings",
            SignInHint: $"Faux mode ({Id})",
            new HarnessCapabilities(Models: true, PlanMode: true, Resume: true, Approvals: true, McpServers: true),
            Models));
    }

    public Task<IHarnessSession> StartSessionAsync(HarnessSessionOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Task.FromResult<IHarnessSession>(new FauxHarnessSession(this, options));
    }

    private sealed class FauxHarnessSession : IHarnessSession
    {
        private readonly FauxHarnessAdapter adapter;
        private readonly HarnessSessionOptions options;
        private readonly Channel<HarnessEvent> channel = Channel.CreateUnbounded<HarnessEvent>();
        private readonly Lock gate = new();
        private CancellationTokenSource? activeTurn;
        private string activeModel;
        private string? activeThinkingLevel;
        private bool planMode;
        private long turnCounter;
        private int disposed;

        public FauxHarnessSession(FauxHarnessAdapter adapter, HarnessSessionOptions options)
        {
            this.adapter = adapter;
            this.options = options;
            ExternalSessionId = options.ResumeSessionId ?? $"faux-{adapter.Id}-{Guid.NewGuid():N}"[..24];
            activeModel = options.ModelId ?? adapter.Models[0].Id;
            activeThinkingLevel = options.ThinkingLevel;
            planMode = options.PlanMode;
            channel.Writer.TryWrite(new HarnessSessionReadyEvent(ExternalSessionId, activeModel, adapter.Models, "faux/1"));
        }

        public string HarnessId => adapter.Id;
        public string? ExternalSessionId { get; }
        public string? ActiveModelId => Volatile.Read(ref activeModel);
        public IReadOnlyList<HarnessModelInfo> AvailableModels => adapter.Models;
        public ChannelReader<HarnessEvent> Events => channel.Reader;

        public Task SendPromptAsync(string content, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(FauxHarnessSession));
            var turnId = $"turn-{Interlocked.Increment(ref turnCounter)}";
            CancellationTokenSource cts;
            lock (gate)
            {
                activeTurn?.Cancel();
                activeTurn?.Dispose();
                activeTurn = new CancellationTokenSource();
                cts = activeTurn;
            }
            _ = Task.Run(() => RunTurnAsync(turnId, content, cts.Token), cts.Token);
            return Task.CompletedTask;
        }

        public Task AbortAsync(CancellationToken cancellationToken)
        {
            lock (gate) activeTurn?.Cancel();
            return Task.CompletedTask;
        }

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken)
        {
            Volatile.Write(ref activeModel, modelId);
            channel.Writer.TryWrite(new HarnessNoticeEvent($"Switched model to {modelId}."));
            return Task.CompletedTask;
        }

        public Task SetThinkingLevelAsync(string thinkingLevel, CancellationToken cancellationToken)
        {
            Volatile.Write(ref activeThinkingLevel, thinkingLevel);
            channel.Writer.TryWrite(new HarnessNoticeEvent($"Switched effort to {thinkingLevel}."));
            return Task.CompletedTask;
        }

        public Task SetPlanModeAsync(bool enabled, CancellationToken cancellationToken)
        {
            planMode = enabled;
            channel.Writer.TryWrite(new HarnessNoticeEvent(enabled ? "Plan mode enabled." : "Plan mode disabled."));
            return Task.CompletedTask;
        }

        private async Task RunTurnAsync(string turnId, string content, CancellationToken token)
        {
            var model = ActiveModelId;
            channel.Writer.TryWrite(new HarnessTurnStartedEvent(turnId, model));
            try
            {
                channel.Writer.TryWrite(new HarnessThinkingDeltaEvent($"[{adapter.DisplayName}] Analyzing prompt in {options.WorkingDirectory}..."));

                if (content.Contains("[[slow]]", StringComparison.OrdinalIgnoreCase))
                {
                    channel.Writer.TryWrite(new HarnessTextDeltaEvent("Working slowly... "));
                    await Task.Delay(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                }

                if (content.Contains("[[plan]]", StringComparison.OrdinalIgnoreCase))
                {
                    var callId = "call_" + Guid.NewGuid().ToString("N")[..8];
                    var args = new JsonObject
                    {
                        ["plan"] = "# Faux Plan\n\n1. Create hello.txt\n2. Verify contents",
                        ["planFilePath"] = Path.Join(options.WorkingDirectory, "plan.md"),
                    };
                    channel.Writer.TryWrite(new HarnessToolStartedEvent(callId, "ExitPlanMode", args));
                    var allowed = true;
                    string? denyReason = null;
                    if (options.OnPermissionRequest is { } ask)
                    {
                        var response = await ask(
                            new HarnessPermissionRequest(callId, "ExitPlanMode", args, "Exit plan mode", RequiresUserInteraction: true),
                            token).ConfigureAwait(false);
                        allowed = response.Allowed;
                        denyReason = response.Reason;
                    }
                    if (!allowed)
                    {
                        channel.Writer.TryWrite(new HarnessToolCompletedEvent(callId, "ExitPlanMode", denyReason ?? "Keep planning.", IsError: true));
                        channel.Writer.TryWrite(new HarnessTextDeltaEvent($"Keeping plan open ({denyReason ?? "rejected"})."));
                    }
                    else
                    {
                        planMode = false;
                        channel.Writer.TryWrite(new HarnessPlanModeChangedEvent(false));
                        channel.Writer.TryWrite(new HarnessToolCompletedEvent(callId, "ExitPlanMode", "User has approved your plan.", IsError: false));
                        channel.Writer.TryWrite(new HarnessTextDeltaEvent($"[{adapter.DisplayName}] Plan approved; implementing now."));
                    }
                }
                else if (content.Contains("[[tool]]", StringComparison.OrdinalIgnoreCase))
                {
                    var callId = "call_" + Guid.NewGuid().ToString("N")[..8];
                    var args = new JsonObject { ["command"] = "echo hello-from-faux" };
                    channel.Writer.TryWrite(new HarnessToolStartedEvent(callId, "bash", args));
                    var allowed = true;
                    string? denyReason = null;
                    if (options.OnPermissionRequest is { } ask)
                    {
                        var response = await ask(new HarnessPermissionRequest(callId, "bash", args, "Run bash command"), token).ConfigureAwait(false);
                        allowed = response.Allowed;
                        denyReason = response.Reason;
                    }
                    if (!allowed)
                    {
                        channel.Writer.TryWrite(new HarnessToolCompletedEvent(callId, "bash", denyReason ?? "Denied by user.", IsError: true));
                        channel.Writer.TryWrite(new HarnessTextDeltaEvent($"Tool call denied ({denyReason ?? "denied"})."));
                    }
                    else
                    {
                        channel.Writer.TryWrite(new HarnessToolUpdatedEvent(callId, "running", "hello-from-faux\n"));
                        channel.Writer.TryWrite(new HarnessToolCompletedEvent(callId, "bash", "hello-from-faux", IsError: false));
                        channel.Writer.TryWrite(new HarnessTextDeltaEvent($"[{adapter.DisplayName}] Ran bash tool and received: hello-from-faux."));
                    }
                }
                else
                {
                    var prefix = planMode ? $"[{adapter.DisplayName} / Plan] " : $"[{adapter.DisplayName}] ";
                    channel.Writer.TryWrite(new HarnessTextDeltaEvent(prefix));
                    channel.Writer.TryWrite(new HarnessTextDeltaEvent($"Reply ({model}): {content}"));
                }

                channel.Writer.TryWrite(new HarnessUsageEvent(InputTokens: 42, OutputTokens: 24, CostUsd: 0.001, ModelId: model));
                channel.Writer.TryWrite(new HarnessTurnCompletedEvent(turnId, "end_turn"));
            }
            catch (OperationCanceledException)
            {
                channel.Writer.TryWrite(new HarnessTurnCompletedEvent(turnId, "aborted", "Aborted by user."));
            }
            catch (Exception error)
            {
                channel.Writer.TryWrite(new HarnessTurnCompletedEvent(turnId, "error", error.Message));
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return ValueTask.CompletedTask;
            lock (gate)
            {
                activeTurn?.Cancel();
                activeTurn?.Dispose();
                activeTurn = null;
            }
            channel.Writer.TryWrite(new HarnessExitedEvent(0, "disposed"));
            channel.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
