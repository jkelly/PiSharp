// Decision 0022: runtime for one external-harness thread. Persists canonical AgentModel entries to `<data>\harnesses\<id>.jsonl`,
// projects live HarnessEvents into standard `AgentModel` SSE frames (`snapshot` + `batch`), and bridges permission prompts through
// PiSharp Desktop's shared ApprovalBroker.
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using PiSharp.Harnesses;
using PiSharp.WebAgent.Chat;
using PiSharp.WebAgent.Contracts;
using PiSharp.WebAgent.Data;

namespace PiSharp.Desktop.Host.Harnesses;

/// <summary>Manages transcript state, live SSE subscribers, and child process lifecycle for one external harness thread.</summary>
internal sealed class ExternalThreadRuntime : IAsyncDisposable
{
    private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };

    private readonly string sessionId;
    private readonly string harnessId;
    private readonly string transcriptPath;
    private readonly IHarnessAdapter adapter;
    private readonly Desk desk;
    private readonly HarnessSettingsStore settingsStore;
    private readonly Func<HarnessMcpEndpoint?> deskMcpProvider;
    private readonly Lock stateGate = new();
    private readonly SemaphoreSlim startGate = new(1, 1);
    private readonly List<JsonObject> entries = [];
    private readonly List<Channel<JsonObject>> subscribers = [];
    private readonly Dictionary<string, JsonObject> liveTools = new(StringComparer.Ordinal);
    private readonly Dictionary<long, PendingInteraction> pendingInteractions = [];
    private readonly List<JsonObject> currentTurnToolCalls = [];

    private sealed record PendingInteraction(long TaskId, string CallId, string Tool, TaskCompletionSource<JsonObject> Completion);
    private readonly StringBuilder currentText = new();
    private readonly StringBuilder currentThinking = new();
    private readonly Dictionary<string, (double Input, double Output, double CacheRead, double CacheWrite, double Cost)> usageByModel = new(StringComparer.Ordinal);

    private IHarnessSession? liveSession;
    private Task? pumpTask;
    private long nextEntryId;
    private long nextApprovalTaskId;
    private bool busy;
    private string status = "idle";
    private string? activeModelId;
    private string? activeThinkingLevel;
    private string? externalSessionId;
    private JsonObject? runFailure;
    private int disposed;

    public ExternalThreadRuntime(
        string sessionId,
        string harnessId,
        string transcriptPath,
        IHarnessAdapter adapter,
        Desk desk,
        HarnessSettingsStore settingsStore,
        Func<HarnessMcpEndpoint?> deskMcpProvider,
        string? initialModelId,
        string? initialThinkingLevel,
        string? initialExternalSessionId)
    {
        this.sessionId = sessionId;
        this.harnessId = harnessId;
        this.transcriptPath = transcriptPath;
        this.adapter = adapter;
        this.desk = desk;
        this.settingsStore = settingsStore;
        this.deskMcpProvider = deskMcpProvider;
        activeModelId = initialModelId;
        activeThinkingLevel = initialThinkingLevel;
        externalSessionId = initialExternalSessionId;
        LoadTranscriptFromDisk();
    }

    public string SessionId => sessionId;
    public string HarnessId => harnessId;
    public bool Busy { get { lock (stateGate) return busy; } }
    public bool HasPendingInteraction { get { lock (stateGate) return pendingInteractions.Count > 0; } }
    public string Status { get { lock (stateGate) return status; } }
    public string? ActiveModelId { get { lock (stateGate) return activeModelId; } }
    public string? ExternalSessionId { get { lock (stateGate) return externalSessionId; } }

    public async Task SendMessageAsync(string content, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw new DeskException("invalid", "content is required.");
        if (Volatile.Read(ref disposed) != 0)
            throw new DeskException("conflict", "Thread is closed.");

        var session = await EnsureSessionStartedAsync(cancellationToken).ConfigureAwait(false);

        // Append user entry immediately and broadcast so the transcript shows it at once.
        var userEntry = AppendEntryLocked("pi.user", new JsonArray(new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = content }),
        }));
        BroadcastBatch(new JsonObject { ["type"] = "entry_appended", ["entry"] = userEntry.DeepClone() });

        await session.SendPromptAsync(content, cancellationToken).ConfigureAwait(false);
    }

    public async Task AbortAsync(CancellationToken cancellationToken)
    {
        IHarnessSession? current;
        lock (stateGate) current = liveSession;
        CancelPendingInteractions();
        desk.Broker.Forget(sessionId, notify: true);
        if (current is not null)
            await current.AbortAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetAccessModeAsync(string? accessMode, CancellationToken cancellationToken)
    {
        IHarnessSession? current;
        lock (stateGate) current = liveSession;
        if (current is null) return;
        var effective = accessMode ?? MapToolsApprovalMode(desk.Settings.Get<ToolsSettings>().ApprovalMode);
        await current.SetAccessModeAsync(effective, cancellationToken).ConfigureAwait(false);
    }

    public void AnswerInteraction(long taskId, JsonObject answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        PendingInteraction? pending;
        lock (stateGate)
            pendingInteractions.TryGetValue(taskId, out pending);
        if (pending is null)
            throw new DeskException("not_found", $"No pending interaction {taskId} on thread {sessionId}.");
        pending.Completion.TrySetResult((JsonObject)answer.DeepClone());
    }

    public async Task ConfigureAsync(string? modelId, string? thinkingLevel, bool? planMode, CancellationToken cancellationToken)
    {
        IHarnessSession? current;
        bool isBusy;
        lock (stateGate) { current = liveSession; isBusy = busy; }
        var agentChanged = false;
        if (!string.IsNullOrWhiteSpace(modelId))
        {
            if (current is not null)
                await current.SetModelAsync(modelId, cancellationToken).ConfigureAwait(false);
            lock (stateGate) activeModelId = modelId;
            UpdateThreadRecord(record => record with { ModelProvider = harnessId, ModelId = modelId });
            agentChanged = true;
            desk.Events.Signal(DeskEventKinds.Threads);
        }
        if (!string.IsNullOrWhiteSpace(thinkingLevel))
        {
            lock (stateGate) activeThinkingLevel = thinkingLevel;
            UpdateThreadRecord(record => record with { ThinkingLevel = thinkingLevel });
            if (current is not null)
            {
                if (harnessId == HarnessIds.Claude && !isBusy && !string.IsNullOrWhiteSpace(ExternalSessionId))
                {
                    // Recycle idle Claude CLI so the next turn starts cleanly with --resume <id> --effort <level>.
                    lock (stateGate) { if (ReferenceEquals(liveSession, current)) liveSession = null; status = "idle"; }
                    await current.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    await current.SetThinkingLevelAsync(thinkingLevel, cancellationToken).ConfigureAwait(false);
                }
            }
            agentChanged = true;
        }
        if (planMode is { } enabled)
        {
            if (current is not null)
                await current.SetPlanModeAsync(enabled, cancellationToken).ConfigureAwait(false);
            UpdateThreadRecord(record => record with { PlanMode = enabled });
            agentChanged = true;
            desk.Events.Signal(DeskEventKinds.Threads);
        }
        if (agentChanged)
        {
            JsonObject agentState;
            lock (stateGate) agentState = BuildAgentStateLocked();
            BroadcastBatch(new JsonObject { ["type"] = "agent_changed", ["agent"] = agentState });
        }
    }

    public bool GetPlanMode() => desk.Store.Thread(sessionId)?.PlanMode == true;

    public async Task StreamEventsAsync(HttpContextLike http, CancellationToken stopping)
    {
        var channel = Channel.CreateBounded<JsonObject>(new BoundedChannelOptions(512) { FullMode = BoundedChannelFullMode.DropOldest });
        JsonObject initial;
        lock (stateGate)
        {
            initial = BuildSnapshotFrameLocked();
            subscribers.Add(channel);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(http.Aborted, stopping);
        var token = linked.Token;
        try
        {
            await WriteSseFrameAsync(http, initial, token).ConfigureAwait(false);
            while (!token.IsCancellationRequested)
            {
                using var ping = CancellationTokenSource.CreateLinkedTokenSource(token);
                ping.CancelAfter(TimeSpan.FromSeconds(15));
                bool ready;
                try { ready = await channel.Reader.WaitToReadAsync(ping.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    await http.WriteAsync(": ping\n\n", token).ConfigureAwait(false);
                    continue;
                }
                if (!ready) break;
                while (channel.Reader.TryRead(out var frame))
                    await WriteSseFrameAsync(http, frame, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException) { }
        finally
        {
            lock (stateGate) subscribers.Remove(channel);
        }
    }

    private async Task<IHarnessSession> EnsureSessionStartedAsync(CancellationToken cancellationToken)
    {
        lock (stateGate)
            if (liveSession is { } existing) return existing;

        await startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (stateGate)
                if (liveSession is { } existing) return existing;

            var record = desk.Store.Thread(sessionId) ?? throw new DeskException("not_found", $"No thread {sessionId}.");
            var cwd = record.WorktreePath ?? record.Cwd ?? throw new DeskException("invalid", "Thread has no working directory.");
            // Security review 2026-12-17 (M8): every start (a new thread, a resumed one, a recycled Claude CLI) needs a trusted folder.
            desk.Harnesses.RequireTrustedFolder(harnessId, record.ProjectId, cwd);
            var overrideCfg = settingsStore.GetFor(harnessId);
            var effectiveAccess = record.AccessMode ?? MapToolsApprovalMode(desk.Settings.Get<ToolsSettings>().ApprovalMode);

            lock (stateGate) status = "starting";
            desk.Events.Signal(DeskEventKinds.Threads);

            IHarnessSession started;
            try
            {
                started = await adapter.StartSessionAsync(new HarnessSessionOptions
                {
                    WorkingDirectory = cwd,
                    ModelId = ActiveModelId ?? record.ModelId,
                    ThinkingLevel = activeThinkingLevel ?? record.ThinkingLevel,
                    PlanMode = record.PlanMode == true,
                    ResumeSessionId = ExternalSessionId ?? record.ExternalSessionId,
                    AccessMode = effectiveAccess,
                    Override = overrideCfg,
                    DeskMcp = overrideCfg.PassDeskMcp ? deskMcpProvider() : null,
                    OnPermissionRequest = HandlePermissionRequestAsync,
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (HarnessException error)
            {
                lock (stateGate) status = "error";
                desk.Events.Signal(DeskEventKinds.Threads);
                throw new DeskException(error.Code, error.Message);
            }

            lock (stateGate)
            {
                liveSession = started;
                status = "ready";
                if (started.ExternalSessionId is { Length: > 0 } extId) externalSessionId = extId;
                if (started.ActiveModelId is { Length: > 0 } modelId) activeModelId = modelId;
            }
            UpdateThreadRecord(r => r with
            {
                ExternalSessionId = ExternalSessionId ?? r.ExternalSessionId,
                ModelProvider = harnessId,
                ModelId = ActiveModelId ?? r.ModelId,
            });
            pumpTask = Task.Run(() => PumpEventsAsync(started));
            desk.Events.Signal(DeskEventKinds.Threads);
            return started;
        }
        finally
        {
            startGate.Release();
        }
    }

    private async Task<HarnessPermissionResponse> HandlePermissionRequestAsync(HarnessPermissionRequest request, CancellationToken cancellationToken)
    {
        if (string.Equals(request.Tool, "ExitPlanMode", StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.Tool, "exit_plan_mode", StringComparison.OrdinalIgnoreCase))
        {
            return await HandlePlanApprovalInteractionAsync(request, cancellationToken).ConfigureAwait(false);
        }

        if ((string.Equals(request.Tool, "AskUserQuestion", StringComparison.OrdinalIgnoreCase)
                || string.Equals(request.Tool, "ask_user_question", StringComparison.OrdinalIgnoreCase))
            && request.Arguments["questions"] is JsonArray)
        {
            return await HandleQuestionInteractionAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var record = desk.Store.Thread(sessionId);
        var toolsSettings = desk.Settings.Get<ToolsSettings>();
        var effectiveMode = record?.AccessMode ?? MapToolsApprovalMode(toolsSettings.ApprovalMode);
        var (tool, arguments, shell) = CanonicalTool(request.Tool, request.Arguments);
        // Security review 2026-12-17 (H3, M2): a harness call that reaches the host's data folder (its token, script tools, MCP servers)
        // asks every time, like a built-in tool's call: no access mode, grant or allow-list answers it, the card offers no "Always"
        // (ApprovalGrantable.Never), and an "Always" answer allows only this call, never the harness's own session-wide allow.
        var everyTime = ReachesDataFolder(record, request, tool, arguments, shell);

        if (!request.RequiresUserInteraction && !everyTime)
        {
            if (effectiveMode == "auto")
                return new HarnessPermissionResponse(HarnessPermissionChoice.AllowOnce);

            // Check per-thread grants first (works in ask and allowList modes), then Settings › Tools allow-list in allowList mode.
            if (ToolAllowList.Allows(desk.Broker.Grants(sessionId), tool, arguments))
                return new HarnessPermissionResponse(HarnessPermissionChoice.AllowOnce);

            if (effectiveMode == "allowList" && toolsSettings.AllowList is { Count: > 0 } allowList && ToolAllowList.Allows(allowList, tool, arguments))
                return new HarnessPermissionResponse(HarnessPermissionChoice.AllowOnce);
        }

        var taskId = Interlocked.Increment(ref nextApprovalTaskId);
        var approvalRequest = new ApprovalRequest(sessionId, AgentId: 1, taskId, request.CallId, tool, (JsonObject)arguments.DeepClone())
        {
            Grantable = everyTime ? ApprovalGrantable.Never : ApprovalGrantable.Any,
            Notice = everyTime ? WebApproval.EveryTimeNotice : null,
        };
        try
        {
            var decision = await desk.Broker.WaitAsync(approvalRequest, cancellationToken).ConfigureAwait(false);
            desk.Broker.Stored(approvalRequest);
            return decision.Choice switch
            {
                ApprovalChoice.AllowOnce => new HarnessPermissionResponse(HarnessPermissionChoice.AllowOnce),
                // A shell command's "Always" is PiSharp's exact command grant, checked above; the harness only allows this call, so
                // its own "always" (ACP allow_always, Codex acceptForSession) never widens it (security review 2026-12-17, L1).
                ApprovalChoice.AllowChat or ApprovalChoice.AllowAlways =>
                    new HarnessPermissionResponse(shell || everyTime ? HarnessPermissionChoice.AllowOnce : HarnessPermissionChoice.AllowAlways),
                _ => new HarnessPermissionResponse(HarnessPermissionChoice.Deny, decision.Reason),
            };
        }
        catch (OperationCanceledException)
        {
            return new HarnessPermissionResponse(HarnessPermissionChoice.Deny, "Cancelled");
        }
    }

    /// <summary>The prefix of the command a shell prompt gets when the harness sent none: an exact rule for it never matches a real command.</summary>
    internal const string NoCommandShown = "(no command shown) ";

    /// <summary>Whether a harness permission prompt reaches the host's data folder. Harness threads are not host sessions, so the thread's
    /// own folder (its worktree, else its project) resolves relative paths. A file tool (Claude's Read, Write, Edit; Codex's file change;
    /// ACP's read, edit, delete and move kinds) is checked on every file it names, and on none it counts as reaching the folder: Codex asks
    /// for a file change outside its workspace without naming the file (a grantRoot is a folder, not a file it names).</summary>
    private bool ReachesDataFolder(ThreadRecord? record, HarnessPermissionRequest request, string tool, JsonObject arguments, bool shell)
    {
        var cwd = record?.WorktreePath ?? record?.Cwd;
        bool Reaches(string name, JsonObject json) => DataFolderGuard.Reaches(desk.Folder.Root, desk.Worktrees.Root, cwd, name, json);
        // Every path-named argument (a command's cwd, Codex's grantRoot, a Glob or Grep path) is also scanned as a non-file tool's, so a
        // folder above the data folder counts too: a grant on %LOCALAPPDATA% reaches it.
        if (Reaches(request.Tool, request.Arguments) || Reaches("harness", request.Arguments)
            || (!ReferenceEquals(arguments, request.Arguments) && Reaches(tool, arguments))) return true;
        if (shell || HarnessFileTool(request.Tool) is not { } kind) return false;
        var paths = HarnessFilePaths(request.Arguments);
        return paths.Count == 0 || paths.Any(path => Reaches(kind, new JsonObject { ["path"] = path }));
    }

    /// <summary>The built-in file tool (read, write or edit) a harness tool name stands for, or null when it is not a file tool.</summary>
    internal static string? HarnessFileTool(string tool) => tool.ToLowerInvariant() switch
    {
        "read" or "notebookread" or "view" or "read_file" => "read",
        "write" or "write_file" or "create" => "write",
        "edit" or "multiedit" or "notebookedit" or "str_replace" or "apply_patch" or "patch" or "delete" or "move" => "edit",
        _ => null,
    };

    /// <summary>Every path a harness file tool's arguments name: the usual path keys at the top level and the "paths" list the Codex and
    /// ACP adapters fill from a patch's files or a tool call's locations.</summary>
    internal static IReadOnlyList<string> HarnessFilePaths(JsonObject arguments)
    {
        var paths = new List<string>();
        foreach (var key in (string[])["path", "file_path", "filePath", "notebook_path", "abs_path", "absolutePath", "destination", "new_path"])
            if (arguments[key] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                paths.Add(text);
        if (arguments["paths"] is JsonArray list)
            foreach (var item in list)
                if (item is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                    paths.Add(text);
        return paths;
    }

    /// <summary>A harness tool prompt as PiSharp's approval card, grants and allow-list see it. Security review 2026-12-17 (L1): each harness
    /// names its shell tool differently (Claude Code's <c>Bash</c> and <c>PowerShell</c>, ACP's <c>execute</c> kind, Codex's <c>bash</c>),
    /// and only <c>bash</c> and <c>powershell</c> with a <c>command</c> get exact command rules (ToolAllowList.RulesFor), so "Always" on a
    /// Claude Bash or ACP execute prompt used to allow every later command. A shell prompt becomes <c>bash</c> (or <c>powershell</c>) with its
    /// command (an argv array is joined with spaces); one without a command gets <see cref="NoCommandShown"/> and a hash of its arguments, so
    /// "Always" never stores a whole-tool rule. Every other tool keeps its name and arguments.</summary>
    internal static (string Tool, JsonObject Arguments, bool Shell) CanonicalTool(string tool, JsonObject arguments)
    {
        var shell = tool.ToLowerInvariant() switch
        {
            "bash" or "execute" or "shell" => "bash",
            "powershell" => "powershell",
            _ => null,
        };
        if (shell is null) return (tool, arguments, false);
        var canonical = (JsonObject)arguments.DeepClone();
        var command = arguments["command"] switch
        {
            JsonValue value when value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) => text,
            JsonArray argv when argv.Count > 0 && argv.All(part => part is JsonValue item && item.TryGetValue<string>(out _)) =>
                string.Join(" ", argv.Select(part => part!.GetValue<string>())),
            _ => null,
        };
        canonical["command"] = command is { } shown && ToolAllowList.SplitCommand(shown).Count > 0
            ? shown
            : NoCommandShown + "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(arguments.ToJsonString(CompactJson))));
        return (shell, canonical, true);
    }

    private async Task<HarnessPermissionResponse> HandlePlanApprovalInteractionAsync(HarnessPermissionRequest request, CancellationToken cancellationToken)
    {
        var planFile = ReadStringArg(request.Arguments, "planFilePath") ?? ReadStringArg(request.Arguments, "planFile");
        var plan = ReadStringArg(request.Arguments, "plan") ?? "";
        if (string.IsNullOrWhiteSpace(plan) && !string.IsNullOrWhiteSpace(planFile))
        {
            try { if (File.Exists(planFile)) plan = await File.ReadAllTextAsync(planFile, cancellationToken).ConfigureAwait(false); }
            catch (IOException) { }
        }
        if (string.IsNullOrWhiteSpace(plan))
            plan = "The agent finished writing a plan and is ready to start implementing.";

        var details = new JsonObject
        {
            ["kind"] = "pisharp.plan-approval",
            ["state"] = "pending",
            ["plan"] = plan,
        };
        if (!string.IsNullOrWhiteSpace(planFile)) details["planFile"] = planFile;

        var answer = await WaitForInteractionAsync(request.CallId, request.Tool, details, cancellationToken).ConfigureAwait(false);
        if (answer is null)
            return new HarnessPermissionResponse(HarnessPermissionChoice.Deny, "Cancelled");

        var approved = answer["approved"] is JsonValue av && av.TryGetValue<bool>(out var flag) && flag;
        SetInteractionResolved(request.CallId, details, approved ? "approved" : "rejected");

        if (approved)
        {
            UpdateThreadRecord(record => record with { PlanMode = false });
            JsonObject agentState;
            lock (stateGate) agentState = BuildAgentStateLocked();
            BroadcastBatch(new JsonObject { ["type"] = "agent_changed", ["agent"] = agentState });
            desk.Events.Signal(DeskEventKinds.Threads);
            return new HarnessPermissionResponse(HarnessPermissionChoice.AllowOnce);
        }

        var feedback = ReadStringArg(answer, "feedback");
        var denyReason = !string.IsNullOrWhiteSpace(feedback)
            ? $"Keep planning. User feedback: {feedback}"
            : "User chose to keep planning. Do not start implementing yet; revise the plan or wait for further instructions.";
        return new HarnessPermissionResponse(HarnessPermissionChoice.Deny, denyReason);
    }

    private async Task<HarnessPermissionResponse> HandleQuestionInteractionAsync(HarnessPermissionRequest request, CancellationToken cancellationToken)
    {
        var questions = request.Arguments["questions"] as JsonArray ?? new JsonArray();
        var details = new JsonObject
        {
            ["kind"] = "pisharp.questions",
            ["state"] = "pending",
            ["questions"] = questions.DeepClone(),
        };

        var answer = await WaitForInteractionAsync(request.CallId, request.Tool, details, cancellationToken).ConfigureAwait(false);
        if (answer is null)
            return new HarnessPermissionResponse(HarnessPermissionChoice.Deny, "Cancelled");

        var declined = answer["decline"] is JsonValue dv && dv.TryGetValue<bool>(out var flag) && flag;
        SetInteractionResolved(request.CallId, details, declined ? "declined" : "answered");
        if (declined)
            return new HarnessPermissionResponse(HarnessPermissionChoice.Deny, "User declined to answer.");

        var updatedInput = (JsonObject)request.Arguments.DeepClone();
        var mappedAnswers = new JsonObject();
        if (answer["answers"] is JsonArray answerList)
        {
            for (var i = 0; i < Math.Min(questions.Count, answerList.Count); i++)
            {
                var qText = ReadStringArg(questions[i] as JsonObject, "question") ?? $"Question {i + 1}";
                var aObj = answerList[i] as JsonObject;
                var parts = new List<string>();
                if (aObj?["selected"] is JsonArray selectedArr)
                {
                    foreach (var s in selectedArr)
                        if (s is JsonValue sv && sv.TryGetValue<string>(out var label) && !string.IsNullOrWhiteSpace(label))
                            parts.Add(label);
                }
                if (ReadStringArg(aObj, "other") is { Length: > 0 } other)
                    parts.Add(other);
                mappedAnswers[qText] = string.Join(", ", parts);
            }
        }
        updatedInput["answers"] = mappedAnswers;
        return new HarnessPermissionResponse(HarnessPermissionChoice.AllowOnce, UpdatedInput: updatedInput);
    }

    private async Task<JsonObject?> WaitForInteractionAsync(string callId, string toolName, JsonObject details, CancellationToken cancellationToken)
    {
        var taskId = Interlocked.Increment(ref nextApprovalTaskId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingInteraction(taskId, callId, toolName, tcs);

        lock (stateGate)
        {
            pendingInteractions[taskId] = pending;
            if (!liveTools.TryGetValue(callId, out var slot))
            {
                slot = new JsonObject
                {
                    ["callId"] = callId,
                    ["name"] = toolName,
                    ["status"] = "running",
                    ["output"] = "",
                };
                liveTools[callId] = slot;
            }
            slot["taskId"] = taskId;
            slot["status"] = "running";
            slot["details"] = details.DeepClone();
        }

        BroadcastBatch(new JsonObject
        {
            ["type"] = "tool_execution_update",
            ["toolCallId"] = callId,
            ["toolName"] = toolName,
            ["taskId"] = taskId,
            ["status"] = "running",
            ["details"] = details.DeepClone(),
        });
        desk.Events.Signal(DeskEventKinds.Threads, DeskEventKinds.Status);

        try
        {
            return await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            SetInteractionResolved(callId, details, "cancelled");
            return null;
        }
        finally
        {
            lock (stateGate) pendingInteractions.Remove(taskId);
            desk.Events.Signal(DeskEventKinds.Threads, DeskEventKinds.Status);
        }
    }

    private void SetInteractionResolved(string callId, JsonObject details, string state)
    {
        var resolved = (JsonObject)details.DeepClone();
        resolved["state"] = state;
        lock (stateGate)
        {
            if (liveTools.TryGetValue(callId, out var slot))
                slot["details"] = resolved.DeepClone();
        }
        BroadcastBatch(new JsonObject
        {
            ["type"] = "tool_execution_update",
            ["toolCallId"] = callId,
            ["details"] = resolved,
        });
    }

    private void CancelPendingInteractions()
    {
        PendingInteraction[] active;
        lock (stateGate)
        {
            active = [.. pendingInteractions.Values];
            pendingInteractions.Clear();
        }
        foreach (var item in active)
            item.Completion.TrySetCanceled();
    }

    private static string? ReadStringArg(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    private async Task PumpEventsAsync(IHarnessSession session)
    {
        try
        {
            await foreach (var ev in session.Events.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
                ApplyHarnessEvent(ev);
        }
        catch (Exception error)
        {
            desk.Log.LogWarning(error, "External harness {Harness} event pump for {Session} ended with error.", harnessId, sessionId);
        }
        finally
        {
            var wasBusy = false;
            lock (stateGate)
            {
                if (ReferenceEquals(liveSession, session)) liveSession = null;
                wasBusy = busy;
                busy = false;
                if (status != "error") status = "exited";
            }
            if (wasBusy)
                BroadcastBatch(new JsonObject { ["type"] = "run_end" });
            desk.Events.Signal(DeskEventKinds.Threads, DeskEventKinds.Status);
        }
    }

    private void ApplyHarnessEvent(HarnessEvent ev)
    {
        switch (ev)
        {
            case HarnessSessionReadyEvent ready:
            {
                lock (stateGate)
                {
                    externalSessionId = ready.ExternalSessionId;
                    if (!string.IsNullOrWhiteSpace(ready.ActiveModelId)) activeModelId = ready.ActiveModelId;
                    status = "ready";
                }
                if (ready.Models is { Count: > 0 } liveModels)
                    desk.Harnesses.UpdateDiscoveredModels(harnessId, liveModels);
                UpdateThreadRecord(r => r with
                {
                    ExternalSessionId = ready.ExternalSessionId,
                    ModelProvider = harnessId,
                    ModelId = ActiveModelId ?? r.ModelId,
                });
                BroadcastBatch(new JsonObject { ["type"] = "agent_changed", ["agent"] = BuildAgentStateLocked() });
                desk.Events.Signal(DeskEventKinds.Threads);
                break;
            }

            case HarnessTurnStartedEvent started:
            {
                JsonObject liveStart;
                lock (stateGate)
                {
                    busy = true;
                    runFailure = null;
                    currentText.Clear();
                    currentThinking.Clear();
                    currentTurnToolCalls.Clear();
                    liveTools.Clear();
                    if (!string.IsNullOrWhiteSpace(started.ModelId)) activeModelId = started.ModelId;
                    liveStart = BuildLiveAssistantMessageLocked();
                }
                BroadcastBatch(
                    new JsonObject { ["type"] = "run_start" },
                    new JsonObject { ["type"] = "message_start", ["message"] = liveStart });
                desk.Events.Signal(DeskEventKinds.Threads, DeskEventKinds.Status);
                break;
            }

            case HarnessThinkingDeltaEvent thinking:
            {
                JsonObject snapshotMessage;
                lock (stateGate)
                {
                    currentThinking.Append(thinking.Delta);
                    snapshotMessage = BuildLiveAssistantMessageLocked();
                }
                BroadcastBatch(new JsonObject
                {
                    ["type"] = "message_update",
                    ["changes"] = new JsonArray(new JsonObject { ["type"] = "message", ["message"] = snapshotMessage }),
                });
                break;
            }

            case HarnessTextDeltaEvent text:
            {
                JsonObject snapshotMessage;
                lock (stateGate)
                {
                    currentText.Append(text.Delta);
                    snapshotMessage = BuildLiveAssistantMessageLocked();
                }
                BroadcastBatch(new JsonObject
                {
                    ["type"] = "message_update",
                    ["changes"] = new JsonArray(new JsonObject { ["type"] = "message", ["message"] = snapshotMessage }),
                });
                break;
            }

            case HarnessToolStartedEvent toolStart:
            {
                JsonObject snapshotMessage;
                JsonNode? existingTaskId = null;
                JsonNode? existingDetails = null;
                lock (stateGate)
                {
                    var callBlock = new JsonObject
                    {
                        ["type"] = "toolCall",
                        ["id"] = toolStart.CallId,
                        ["name"] = toolStart.Name,
                        ["arguments"] = toolStart.Arguments?.DeepClone() ?? new JsonObject(),
                    };
                    if (!currentTurnToolCalls.Any(c => c["id"]?.GetValue<string>() == toolStart.CallId))
                        currentTurnToolCalls.Add(callBlock);
                    if (liveTools.TryGetValue(toolStart.CallId, out var existing))
                    {
                        existingTaskId = existing["taskId"]?.DeepClone();
                        existingDetails = existing["details"]?.DeepClone();
                    }
                    var slot = new JsonObject
                    {
                        ["callId"] = toolStart.CallId,
                        ["name"] = toolStart.Name,
                        ["status"] = "running",
                        ["output"] = "",
                    };
                    if (existingTaskId is not null) slot["taskId"] = existingTaskId.DeepClone();
                    if (existingDetails is not null) slot["details"] = existingDetails.DeepClone();
                    liveTools[toolStart.CallId] = slot;
                    snapshotMessage = BuildLiveAssistantMessageLocked();
                }
                var events = new List<JsonObject>
                {
                    new()
                    {
                        ["type"] = "message_update",
                        ["changes"] = new JsonArray(new JsonObject { ["type"] = "message", ["message"] = snapshotMessage }),
                    },
                    new()
                    {
                        ["type"] = "tool_execution_start",
                        ["toolCallId"] = toolStart.CallId,
                        ["toolName"] = toolStart.Name,
                        ["status"] = "running",
                        ["args"] = toolStart.Arguments?.DeepClone() ?? new JsonObject(),
                    },
                };
                if (existingTaskId is not null) events[1]["taskId"] = existingTaskId.DeepClone();
                if (existingDetails is not null)
                {
                    var detailUpdate = new JsonObject
                    {
                        ["type"] = "tool_execution_update",
                        ["toolCallId"] = toolStart.CallId,
                        ["toolName"] = toolStart.Name,
                        ["status"] = "running",
                        ["details"] = existingDetails.DeepClone(),
                    };
                    if (existingTaskId is not null) detailUpdate["taskId"] = existingTaskId.DeepClone();
                    events.Add(detailUpdate);
                }
                BroadcastBatch([.. events]);
                break;
            }

            case HarnessToolUpdatedEvent toolUpdate:
            {
                var updateEvent = new JsonObject
                {
                    ["type"] = "tool_execution_update",
                    ["toolCallId"] = toolUpdate.CallId,
                };
                if (!string.IsNullOrWhiteSpace(toolUpdate.Status)) updateEvent["status"] = toolUpdate.Status;
                if (toolUpdate.Arguments is not null) updateEvent["args"] = toolUpdate.Arguments.DeepClone();
                if (!string.IsNullOrEmpty(toolUpdate.Output))
                {
                    updateEvent["output"] = new JsonObject { ["append"] = toolUpdate.Output };
                    lock (stateGate)
                    {
                        if (liveTools.TryGetValue(toolUpdate.CallId, out var slot))
                            slot["output"] = (slot["output"]?.GetValue<string>() ?? "") + toolUpdate.Output;
                    }
                }
                BroadcastBatch(updateEvent);
                break;
            }

            case HarnessToolCompletedEvent toolEnd:
            {
                JsonObject resultEntry;
                lock (stateGate)
                {
                    liveTools.Remove(toolEnd.CallId);
                    resultEntry = AppendEntryLocked("pi.tool-result", new JsonArray(new JsonObject
                    {
                        ["role"] = "toolResult",
                        ["toolCallId"] = toolEnd.CallId,
                        ["toolName"] = toolEnd.Name,
                        ["isError"] = toolEnd.IsError,
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = toolEnd.Result }),
                    }));
                }
                BroadcastBatch(new JsonObject
                {
                    ["type"] = "tool_execution_end",
                    ["toolCallId"] = toolEnd.CallId,
                    ["toolName"] = toolEnd.Name,
                    ["entry"] = resultEntry.DeepClone(),
                });
                break;
            }

            case HarnessUsageEvent usage:
            {
                JsonObject usageObj;
                lock (stateGate)
                {
                    var key = usage.ModelId ?? activeModelId ?? harnessId;
                    usageByModel.TryGetValue(key, out var prev);
                    usageByModel[key] = (
                        prev.Input + usage.InputTokens,
                        prev.Output + usage.OutputTokens,
                        prev.CacheRead + usage.CacheReadTokens,
                        prev.CacheWrite + usage.CacheWriteTokens,
                        prev.Cost + usage.CostUsd);
                    usageObj = BuildUsageStateLocked();
                }
                BroadcastBatch(new JsonObject { ["type"] = "usage_changed", ["usage"] = usageObj });
                break;
            }

            case HarnessTurnCompletedEvent completed:
            {
                JsonObject? assistantEntry = null;
                JsonObject? failureObj = null;
                lock (stateGate)
                {
                    busy = false;
                    liveTools.Clear();
                    if (currentThinking.Length > 0 || currentText.Length > 0 || currentTurnToolCalls.Count > 0)
                    {
                        var assistantMessage = BuildLiveAssistantMessageLocked();
                        assistantMessage["stopReason"] = completed.StopReason;
                        assistantEntry = AppendEntryLocked("pi.assistant", new JsonArray(assistantMessage));
                    }
                    currentThinking.Clear();
                    currentText.Clear();
                    currentTurnToolCalls.Clear();
                    if (!string.IsNullOrWhiteSpace(completed.Error))
                    {
                        failureObj = new JsonObject
                        {
                            ["reason"] = completed.StopReason,
                            ["message"] = completed.Error,
                        };
                        runFailure = (JsonObject)failureObj.DeepClone();
                    }
                }
                var batch = new List<JsonObject>();
                if (assistantEntry is not null)
                    batch.Add(new JsonObject { ["type"] = "message_end", ["entry"] = assistantEntry.DeepClone() });
                var runEnd = new JsonObject { ["type"] = "run_end" };
                if (failureObj is not null) runEnd["failure"] = failureObj;
                batch.Add(runEnd);
                BroadcastBatch([.. batch]);
                desk.Events.Signal(DeskEventKinds.Threads, DeskEventKinds.Status);
                break;
            }

            case HarnessPlanModeChangedEvent planChanged:
            {
                UpdateThreadRecord(record => record with { PlanMode = planChanged.Enabled });
                JsonObject agentState;
                lock (stateGate) agentState = BuildAgentStateLocked();
                BroadcastBatch(new JsonObject { ["type"] = "agent_changed", ["agent"] = agentState });
                desk.Events.Signal(DeskEventKinds.Threads);
                break;
            }

            case HarnessNoticeEvent notice:
            {
                JsonObject noticeEntry;
                lock (stateGate)
                {
                    noticeEntry = AppendCustomEntryLocked("harness.notice", new JsonObject { ["text"] = notice.Text, ["isError"] = notice.IsError });
                }
                BroadcastBatch(new JsonObject { ["type"] = "entry_appended", ["entry"] = noticeEntry.DeepClone() });
                break;
            }

            case HarnessExitedEvent exited:
            {
                lock (stateGate)
                {
                    status = exited.ExitCode is null or 0 ? "exited" : "error";
                }
                desk.Events.Signal(DeskEventKinds.Threads);
                break;
            }
        }
    }

    private JsonObject BuildLiveAssistantMessageLocked()
    {
        var blocks = new JsonArray();
        if (currentThinking.Length > 0)
            blocks.Add(new JsonObject { ["type"] = "thinking", ["thinking"] = currentThinking.ToString() });
        if (currentText.Length > 0)
            blocks.Add(new JsonObject { ["type"] = "text", ["text"] = currentText.ToString() });
        foreach (var call in currentTurnToolCalls)
            blocks.Add(call.DeepClone());

        return new JsonObject
        {
            ["role"] = "assistant",
            ["provider"] = harnessId,
            ["model"] = activeModelId ?? harnessId,
            ["stopReason"] = "pending",
            ["content"] = blocks,
        };
    }

    private JsonObject BuildAgentStateLocked()
    {
        var record = desk.Store.Thread(sessionId);
        var state = new JsonObject
        {
            ["model"] = new JsonObject
            {
                ["provider"] = harnessId,
                ["modelId"] = activeModelId ?? record?.ModelId ?? harnessId,
            },
            ["cwd"] = record?.WorktreePath ?? record?.Cwd ?? "",
            ["planMode"] = record?.PlanMode == true,
        };
        if ((activeThinkingLevel ?? record?.ThinkingLevel) is { Length: > 0 } thinking)
            state["thinkingLevel"] = thinking;
        return state;
    }

    private JsonObject BuildUsageStateLocked()
    {
        var models = new JsonObject();
        foreach (var (model, u) in usageByModel)
        {
            models[model] = new JsonObject
            {
                ["input"] = u.Input,
                ["output"] = u.Output,
                ["cacheRead"] = u.CacheRead,
                ["cacheWrite"] = u.CacheWrite,
                ["totalTokens"] = u.Input + u.Output + u.CacheRead + u.CacheWrite,
                ["cost"] = new JsonObject { ["total"] = u.Cost },
            };
        }
        return new JsonObject { ["models"] = models };
    }

    private JsonObject BuildSnapshotFrameLocked()
    {
        var entryArr = new JsonArray();
        foreach (var e in entries) entryArr.Add(e.DeepClone());
        var toolsArr = new JsonArray();
        foreach (var t in liveTools.Values) toolsArr.Add(t.DeepClone());

        var snapshot = new JsonObject
        {
            ["entries"] = entryArr,
            ["tools"] = toolsArr,
            ["agent"] = BuildAgentStateLocked(),
            ["usage"] = BuildUsageStateLocked(),
        };
        if (busy)
        {
            snapshot["run"] = new JsonObject();
            snapshot["generation"] = new JsonObject { ["message"] = BuildLiveAssistantMessageLocked() };
        }
        if (runFailure is not null) snapshot["runFailure"] = runFailure.DeepClone();

        return new JsonObject
        {
            ["type"] = "snapshot",
            ["snapshot"] = snapshot,
            ["inbox"] = new JsonArray(),
        };
    }

    private JsonObject AppendEntryLocked(string kind, JsonArray modelMessages)
    {
        var entry = new JsonObject
        {
            ["id"] = ++nextEntryId,
            ["kind"] = kind,
            ["model"] = modelMessages,
        };
        entries.Add(entry);
        PersistEntry(entry);
        return entry;
    }

    private JsonObject AppendCustomEntryLocked(string kind, JsonObject data)
    {
        var entry = new JsonObject
        {
            ["id"] = ++nextEntryId,
            ["kind"] = kind,
            ["data"] = data,
        };
        entries.Add(entry);
        PersistEntry(entry);
        return entry;
    }

    private void PersistEntry(JsonObject entry)
    {
        try
        {
            if (Path.GetDirectoryName(transcriptPath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            File.AppendAllText(transcriptPath, entry.ToJsonString(CompactJson) + "\n", Encoding.UTF8);
        }
        catch (IOException error)
        {
            desk.Log.LogWarning(error, "Could not persist external harness entry for {Session}.", sessionId);
        }
    }

    private void LoadTranscriptFromDisk()
    {
        if (!File.Exists(transcriptPath)) return;
        try
        {
            foreach (var line in File.ReadLines(transcriptPath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (JsonNode.Parse(line) is not JsonObject entry) continue;
                entries.Add(entry);
                if (entry["id"] is JsonValue idVal && idVal.TryGetValue<long>(out var id) && id > nextEntryId)
                    nextEntryId = id;
            }
        }
        catch (Exception error) when (error is IOException or JsonException)
        {
            desk.Log.LogWarning(error, "Could not load external harness transcript {Path}.", transcriptPath);
        }
    }

    private void BroadcastBatch(params JsonObject[] events)
    {
        var frame = new JsonObject
        {
            ["type"] = "batch",
            ["events"] = new JsonArray([.. events.Select(e => (JsonNode)e)]),
        };
        Channel<JsonObject>[] targets;
        lock (stateGate) targets = [.. subscribers];
        foreach (var ch in targets) ch.Writer.TryWrite(frame);
    }

    private static Task WriteSseFrameAsync(HttpContextLike http, JsonObject frame, CancellationToken token) =>
        http.WriteAsync($"data: {frame.ToJsonString(CompactJson)}\n\n", token);

    private void UpdateThreadRecord(Func<ThreadRecord, ThreadRecord> update)
    {
        if (desk.Store.Thread(sessionId) is { } current)
            desk.Store.SetThread(sessionId, update(current));
    }

    private static string MapToolsApprovalMode(ToolApprovalMode mode) => mode switch
    {
        ToolApprovalMode.Auto => "auto",
        ToolApprovalMode.AllowList => "allowList",
        _ => "ask",
    };

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        IHarnessSession? current;
        Task? pump;
        lock (stateGate)
        {
            current = liveSession;
            liveSession = null;
            pump = pumpTask;
        }
        CancelPendingInteractions();
        desk.Broker.Forget(sessionId, notify: false);
        if (current is not null) await current.DisposeAsync().ConfigureAwait(false);
        if (pump is not null)
        {
            try { await pump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        startGate.Dispose();
    }
}
