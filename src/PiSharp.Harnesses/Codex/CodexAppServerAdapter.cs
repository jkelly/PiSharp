// Decision 0022: OpenAI Codex adapter via the official unmodified `codex app-server` binary (JSON-RPC 2.0 over stdio).
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace PiSharp.Harnesses.Codex;

/// <summary>Drives OpenAI Codex via its official local app-server (<c>codex app-server</c>).</summary>
public sealed class CodexAppServerAdapter : IHarnessAdapter
{
    public string Id => HarnessIds.Codex;
    public string DisplayName => "Codex";
    public string Protocol => "JSON-RPC";

    public async Task<HarnessProbeResult> ProbeAsync(HarnessOverrideConfig? config, CancellationToken cancellationToken)
    {
        var enabled = config?.Enabled ?? true;
        var binary = BinaryDiscovery.Resolve(config?.BinaryPath, "codex");
        string? version = null;
        IReadOnlyList<HarnessModelInfo> models = [];
        if (enabled && binary is not null)
        {
            var versionTask = BinaryDiscovery.ProbeVersionAsync(binary, ["--version"], cancellationToken);
            List<string> appArgs = ["app-server"];
            if (config?.ExtraArgs is { Count: > 0 } extra) appArgs.AddRange(extra);
            var modelsTask = ProbeModelsWithBinaryAsync(binary, appArgs, cancellationToken);
            version = await versionTask.ConfigureAwait(false);
            models = await modelsTask.ConfigureAwait(false);
        }

        var note = !enabled
            ? "Disabled in Settings › Harnesses"
            : binary is null
                ? "Install OpenAI Codex CLI (`codex`) and run `codex login`."
                : models.Count > 0
                    ? $"Official Codex app-server ready ({models.Count} models)"
                    : $"Official Codex app-server ready ({Path.GetFileName(binary)})";

        return new HarnessProbeResult(
            Id,
            DisplayName,
            Protocol,
            Available: enabled && binary is not null,
            BinaryPath: binary,
            Version: version,
            StatusNote: note,
            SignInHint: "Sign in with ChatGPT or an OpenAI API key via `codex login`.",
            new HarnessCapabilities(Models: true, PlanMode: false, Resume: true, Approvals: true, McpServers: false),
            models);
    }

    /// <summary>Queries <c>codex app-server</c> via JSON-RPC <c>model/list</c> to discover models for the user's login.</summary>
    internal static async Task<IReadOnlyList<HarnessModelInfo>> ProbeModelsWithBinaryAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var psi = BinaryDiscovery.CreateStartInfo(executable, arguments);
            await using var rpc = StdioJsonRpcClient.Start(psi);
            await rpc.RequestAsync("initialize", new JsonObject
            {
                ["clientInfo"] = new JsonObject
                {
                    ["name"] = "pisharp-desktop",
                    ["title"] = "PiSharp Desktop",
                    ["version"] = "1.8.0",
                },
            }, timeout.Token).ConfigureAwait(false);
            await rpc.NotifyAsync("initialized", null, timeout.Token).ConfigureAwait(false);
            var result = await rpc.RequestAsync("model/list", new JsonObject { ["includeHidden"] = false }, timeout.Token).ConfigureAwait(false) as JsonObject;
            return ParseModelListResult(result);
        }
        catch (Exception error) when (error is OperationCanceledException or HarnessException or JsonRpcRemoteException or IOException or InvalidOperationException)
        {
            return [];
        }
    }

    internal static IReadOnlyList<HarnessModelInfo> ParseModelListResult(JsonObject? result)
    {
        if (result is null) return [];
        var array = result["data"] as JsonArray ?? result["models"] as JsonArray;
        if (array is null) return [];
        var list = new List<HarnessModelInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in array.OfType<JsonObject>())
        {
            if (entry["hidden"] is JsonValue hv && hv.TryGetValue<bool>(out var hidden) && hidden) continue;
            var id = entry["id"] is JsonValue iv && iv.TryGetValue<string>(out var s) ? s : null;
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            var name = ReadStr(entry, "displayName") ?? ReadStr(entry, "name") ?? id;
            var defaultEffort = ReadStr(entry, "defaultReasoningEffort");
            var levels = new List<string>();
            if (entry["supportedReasoningEfforts"] is JsonArray efforts)
            {
                foreach (var item in efforts)
                {
                    var effort = item switch
                    {
                        JsonObject obj => ReadStr(obj, "reasoningEffort") ?? ReadStr(obj, "effort") ?? ReadStr(obj, "id"),
                        JsonValue val when val.TryGetValue<string>(out var str) => str,
                        _ => null,
                    };
                    if (!string.IsNullOrWhiteSpace(effort) && !levels.Contains(effort, StringComparer.Ordinal))
                        levels.Add(effort);
                }
            }
            list.Add(new HarnessModelInfo(id, name, Reasoning: levels.Count > 0, ContextWindow: 200_000,
                ThinkingLevels: levels, DefaultThinkingLevel: defaultEffort));
        }
        return list;

        static string? ReadStr(JsonObject obj, string key) =>
            obj[key] is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
    }

    public Task<IHarnessSession> StartSessionAsync(HarnessSessionOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Override?.Enabled == false)
            throw new HarnessException("unavailable", "Codex harness is disabled in Settings.");
        var binary = BinaryDiscovery.Resolve(options.Override?.BinaryPath, "codex")
            ?? throw new HarnessException("unavailable", "OpenAI Codex CLI (`codex`) was not found on PATH. Install `codex` or set its path in Settings › Harnesses.");
        List<string> args = ["app-server"];
        if (options.Override?.ExtraArgs is { Count: > 0 } extra) args.AddRange(extra);
        return StartWithBinaryAsync(binary, args, options, cancellationToken);
    }

    internal static async Task<IHarnessSession> StartWithBinaryAsync(
        string executable,
        IReadOnlyList<string> arguments,
        HarnessSessionOptions options,
        CancellationToken cancellationToken) =>
        await CodexAppServerSession.StartAsync(executable, arguments, options, cancellationToken).ConfigureAwait(false);
}

/// <summary>Live session driving <c>codex app-server</c> over JSON-RPC 2.0 stdio.</summary>
public sealed class CodexAppServerSession : IHarnessSession
{
    private readonly StdioJsonRpcClient rpc;
    private readonly HarnessSessionOptions options;
    private readonly Channel<HarnessEvent> channel = Channel.CreateUnbounded<HarnessEvent>();
    private readonly Dictionary<string, string> toolNames = new(StringComparer.Ordinal);
    private string? activeModelId;
    private string? activeThinkingLevel;
    private string currentAccessMode;
    private int currentPlanMode;
    private string? activeTurnId;
    private int disposed;

    private CodexAppServerSession(StdioJsonRpcClient rpc, HarnessSessionOptions options)
    {
        this.rpc = rpc;
        this.options = options;
        activeModelId = options.ModelId;
        activeThinkingLevel = options.ThinkingLevel;
        currentAccessMode = options.AccessMode;
        currentPlanMode = options.PlanMode ? 1 : 0;
    }

    // Security review 2026-12-17 (M8): PiSharp pins Codex's approval policy and sandbox on every thread/start, thread/resume and turn/start
    // instead of leaving them to the person's ~/.codex/config.toml, where an on-request policy with a full-access sandbox ran every command
    // without PiSharp's approval card. Ask and Allow list map to "untrusted": Codex asks before anything but its known-safe read-only
    // commands, and PiSharp answers from the thread's grants and Settings › Tools' allow-list. Full access (auto) maps to "never". The
    // sandbox is read-only in plan mode, danger-full-access when the person chose Full access, and workspace-write otherwise. The values are
    // those of codex app-server's v2 schema (codex app-server generate-json-schema, codex-cli 0.174.0).

    /// <summary>The Codex <c>approvalPolicy</c> for a PiSharp access mode: <c>never</c> for <c>auto</c>, else <c>untrusted</c>.</summary>
    internal static string ApprovalPolicyFor(string? accessMode) => IsFullAccess(accessMode) ? "never" : "untrusted";

    /// <summary>The Codex <c>sandbox</c> mode of <c>thread/start</c> and <c>thread/resume</c>.</summary>
    internal static string SandboxModeFor(string? accessMode, bool planMode) =>
        planMode ? "read-only" : IsFullAccess(accessMode) ? "danger-full-access" : "workspace-write";

    /// <summary>The Codex <c>sandboxPolicy</c> of <c>turn/start</c> (the same choice as <see cref="SandboxModeFor"/>).</summary>
    internal static JsonObject SandboxPolicyFor(string? accessMode, bool planMode) => new()
    {
        ["type"] = planMode ? "readOnly" : IsFullAccess(accessMode) ? "dangerFullAccess" : "workspaceWrite",
    };

    private static bool IsFullAccess(string? accessMode) => string.Equals(accessMode, "auto", StringComparison.OrdinalIgnoreCase);

    public string HarnessId => HarnessIds.Codex;
    public string? ExternalSessionId { get; private set; }
    public string? ActiveModelId => Volatile.Read(ref activeModelId);
    public IReadOnlyList<HarnessModelInfo> AvailableModels => [];
    public ChannelReader<HarnessEvent> Events => channel.Reader;

    public static async Task<CodexAppServerSession> StartAsync(
        string executable,
        IReadOnlyList<string> arguments,
        HarnessSessionOptions options,
        CancellationToken cancellationToken)
    {
        CodexAppServerSession? session = null;
        var psi = BinaryDiscovery.CreateStartInfo(executable, arguments, options.WorkingDirectory);
        var rpc = StdioJsonRpcClient.Start(
            psi,
            onRequest: (method, parameters, ct) => session is not null
                ? session.HandleServerRequestAsync(method, parameters, ct)
                : Task.FromResult<JsonNode?>(new JsonObject()),
            onNotification: (method, parameters) => session?.HandleNotification(method, parameters),
            onExited: (code, reason) => session?.HandleExited(code, reason));

        session = new CodexAppServerSession(rpc, options);
        try
        {
            await session.InitializeAndOpenAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task InitializeAndOpenAsync(CancellationToken cancellationToken)
    {
        await rpc.RequestAsync("initialize", new JsonObject
        {
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "pisharp-desktop",
                ["title"] = "PiSharp Desktop",
                ["version"] = "1.8.0",
            },
        }, cancellationToken).ConfigureAwait(false);
        await rpc.NotifyAsync("initialized", null, cancellationToken).ConfigureAwait(false);

        var approvalPolicy = ApprovalPolicyFor(options.AccessMode);
        var sandbox = SandboxModeFor(options.AccessMode, options.PlanMode);
        JsonObject? threadResult = null;
        if (!string.IsNullOrWhiteSpace(options.ResumeSessionId))
        {
            try
            {
                threadResult = await rpc.RequestAsync("thread/resume", new JsonObject
                {
                    ["threadId"] = options.ResumeSessionId,
                    ["cwd"] = options.WorkingDirectory,
                    ["approvalPolicy"] = approvalPolicy,
                    ["sandbox"] = sandbox,
                }, cancellationToken).ConfigureAwait(false) as JsonObject;
            }
            catch (JsonRpcRemoteException)
            {
                threadResult = null;
            }
        }

        if (threadResult is null)
        {
            var startParams = new JsonObject
            {
                ["cwd"] = options.WorkingDirectory,
                ["approvalPolicy"] = approvalPolicy,
                ["sandbox"] = sandbox,
            };
            if (!string.IsNullOrWhiteSpace(options.ModelId)) startParams["model"] = options.ModelId;
            threadResult = await rpc.RequestAsync("thread/start", startParams, cancellationToken).ConfigureAwait(false) as JsonObject;
        }

        ExternalSessionId = ReadString(threadResult?["thread"] as JsonObject, "id")
            ?? ReadString(threadResult, "threadId")
            ?? throw new HarnessException("invalid", "Codex app-server did not return a thread id.");

        if (ReadString(threadResult?["thread"] as JsonObject, "model") is { Length: > 0 } model)
            Volatile.Write(ref activeModelId, model);

        channel.Writer.TryWrite(new HarnessSessionReadyEvent(ExternalSessionId, ActiveModelId, null, "codex-app-server"));
    }

    public async Task SendPromptAsync(string content, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(CodexAppServerSession));
        var threadId = ExternalSessionId ?? throw new HarnessException("invalid", "Codex thread is not open.");
        var turnParams = new JsonObject
        {
            ["threadId"] = threadId,
            ["input"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = content,
            }),
        };
        if (ActiveModelId is { Length: > 0 } model) turnParams["model"] = model;
        if (Volatile.Read(ref activeThinkingLevel) is { Length: > 0 } effort && !string.Equals(effort, "off", StringComparison.OrdinalIgnoreCase))
            turnParams["effort"] = effort;
        var accessMode = Volatile.Read(ref currentAccessMode);
        var planMode = Volatile.Read(ref currentPlanMode) != 0;
        turnParams["approvalPolicy"] = ApprovalPolicyFor(accessMode);
        turnParams["sandboxPolicy"] = SandboxPolicyFor(accessMode, planMode);

        var result = await rpc.RequestAsync("turn/start", turnParams, cancellationToken).ConfigureAwait(false) as JsonObject;
        var turnId = ReadString(result?["turn"] as JsonObject, "id")
            ?? ReadString(result, "turnId")
            ?? ("codex-turn-" + Guid.NewGuid().ToString("N")[..8]);
        Volatile.Write(ref activeTurnId, turnId);
        channel.Writer.TryWrite(new HarnessTurnStartedEvent(turnId, ActiveModelId));
    }

    public async Task AbortAsync(CancellationToken cancellationToken)
    {
        if (ExternalSessionId is not { Length: > 0 } threadId) return;
        var payload = new JsonObject { ["threadId"] = threadId };
        if (Volatile.Read(ref activeTurnId) is { Length: > 0 } turnId) payload["turnId"] = turnId;
        try { await rpc.RequestAsync("turn/interrupt", payload, cancellationToken).ConfigureAwait(false); }
        catch { /* Best effort. */ }
    }

    public Task SetModelAsync(string modelId, CancellationToken cancellationToken)
    {
        Volatile.Write(ref activeModelId, modelId);
        return Task.CompletedTask;
    }

    public Task SetThinkingLevelAsync(string thinkingLevel, CancellationToken cancellationToken)
    {
        Volatile.Write(ref activeThinkingLevel, thinkingLevel);
        return Task.CompletedTask;
    }

    /// <summary>Codex has no plan mode of its own; the flag only makes the next turns' sandbox read-only.</summary>
    public Task SetPlanModeAsync(bool enabled, CancellationToken cancellationToken)
    {
        Volatile.Write(ref currentPlanMode, enabled ? 1 : 0);
        return Task.CompletedTask;
    }

    public Task SetAccessModeAsync(string accessMode, CancellationToken cancellationToken)
    {
        Volatile.Write(ref currentAccessMode, accessMode);
        return Task.CompletedTask;
    }

    private void HandleNotification(string method, JsonObject? parameters)
    {
        if (parameters is null) return;
        switch (method)
        {
            case "item/agentMessage/delta":
            case "codex/event/agent_message_delta":
            {
                var delta = ReadString(parameters, "delta") ?? ReadString(parameters["msg"] as JsonObject, "delta");
                if (!string.IsNullOrEmpty(delta)) channel.Writer.TryWrite(new HarnessTextDeltaEvent(delta));
                break;
            }

            case "item/reasoning/summaryTextDelta":
            case "item/reasoning/textDelta":
            {
                var delta = ReadString(parameters, "delta");
                if (!string.IsNullOrEmpty(delta)) channel.Writer.TryWrite(new HarnessThinkingDeltaEvent(delta));
                break;
            }

            case "item/started":
            {
                var item = parameters["item"] as JsonObject;
                var type = ReadString(item, "type");
                if (type is "commandExecution" or "fileChange" or "mcpToolCall" or "toolCall")
                {
                    var callId = ReadString(item, "id") ?? ("cx_" + Guid.NewGuid().ToString("N")[..8]);
                    var name = ToolNameOf(item, type);
                    toolNames[callId] = name;
                    channel.Writer.TryWrite(new HarnessToolStartedEvent(callId, name, ToolArgsOf(item)));
                }
                break;
            }

            case "item/commandExecution/outputDelta":
            case "item/fileChange/outputDelta":
            {
                var callId = ReadString(parameters, "itemId") ?? ReadString(parameters, "id");
                var delta = ReadString(parameters, "delta");
                if (!string.IsNullOrWhiteSpace(callId) && !string.IsNullOrEmpty(delta))
                    channel.Writer.TryWrite(new HarnessToolUpdatedEvent(callId, "running", delta));
                break;
            }

            case "item/completed":
            {
                var item = parameters["item"] as JsonObject;
                var type = ReadString(item, "type");
                if (type is "commandExecution" or "fileChange" or "mcpToolCall" or "toolCall")
                {
                    var callId = ReadString(item, "id") ?? "";
                    var name = toolNames.TryGetValue(callId, out var existing) ? existing : ToolNameOf(item, type);
                    var status = ReadString(item, "status");
                    var isError = status is "failed" or "declined" or "error" || (item?["exitCode"] is JsonValue ec && ec.TryGetValue<int>(out var code) && code != 0);
                    var output = ReadString(item, "aggregatedOutput") ?? ReadString(item, "output") ?? ReadString(item, "result") ?? (isError ? "Failed" : "Completed");
                    channel.Writer.TryWrite(new HarnessToolCompletedEvent(callId, name, output, isError));
                }
                break;
            }

            case "thread/tokenUsage/updated":
            {
                var usage = parameters["tokenUsage"] as JsonObject ?? parameters;
                var last = usage["last"] as JsonObject ?? usage["total"] as JsonObject ?? usage;
                var input = ReadDouble(last, "inputTokens") ?? ReadDouble(last, "input_tokens") ?? 0;
                var output = ReadDouble(last, "outputTokens") ?? ReadDouble(last, "output_tokens") ?? 0;
                var cached = ReadDouble(last, "cachedInputTokens") ?? ReadDouble(last, "cached_input_tokens") ?? 0;
                if (input > 0 || output > 0)
                    channel.Writer.TryWrite(new HarnessUsageEvent(input, output, cached, 0, 0, ActiveModelId));
                break;
            }

            case "turn/completed":
            {
                var turn = parameters["turn"] as JsonObject ?? parameters;
                var turnId = ReadString(turn, "id") ?? Volatile.Read(ref activeTurnId) ?? "turn";
                var status = ReadString(turn, "status") ?? "completed";
                var error = ReadString(turn["error"] as JsonObject, "message") ?? ReadString(turn, "error");
                var stopReason = status switch
                {
                    "interrupted" or "cancelled" => "aborted",
                    "failed" or "error" => "error",
                    _ => "end_turn",
                };
                Volatile.Write(ref activeTurnId, null);
                channel.Writer.TryWrite(new HarnessTurnCompletedEvent(turnId, stopReason, error));
                break;
            }
        }
    }

    private async Task<JsonNode?> HandleServerRequestAsync(string method, JsonObject? parameters, CancellationToken cancellationToken)
    {
        if (method is "item/commandExecution/requestApproval" or "item/fileChange/requestApproval" or "execCommandApproval" or "applyPatchApproval")
        {
            var callId = ReadString(parameters, "itemId") ?? ReadString(parameters, "callId") ?? ("cx_perm_" + Guid.NewGuid().ToString("N")[..8]);
            var tool = method.Contains("fileChange", StringComparison.OrdinalIgnoreCase) || method.Contains("Patch", StringComparison.OrdinalIgnoreCase)
                ? "edit"
                : "bash";
            var args = new JsonObject();
            if (ReadString(parameters, "command") is { } cmd) args["command"] = cmd;
            else if (parameters?["command"] is JsonArray cmdArr) args["command"] = string.Join(" ", cmdArr.Select(n => n?.ToString() ?? ""));
            if (ReadString(parameters, "reason") is { } reason) args["reason"] = reason;
            if (ReadString(parameters, "cwd") is { } cwd) args["cwd"] = cwd;
            // The files a patch touches (applyPatchApproval's fileChanges keys, a changes list's paths) and the folder a file change asks to
            // write in (grantRoot), so the host can check them; item/fileChange/requestApproval names no file, and the host then asks.
            if (ReadString(parameters, "grantRoot") is { } grantRoot) args["grantRoot"] = grantRoot;
            var paths = new JsonArray();
            if (parameters?["fileChanges"] is JsonObject fileChanges)
                foreach (var (path, _) in fileChanges) paths.Add(path);
            if (parameters?["changes"] is JsonArray changes)
                foreach (var change in changes.OfType<JsonObject>())
                    if (ReadString(change, "path") is { } path) paths.Add(path);
            if (paths.Count > 0) args["paths"] = paths;

            var reply = await HarnessPermissions.AskAsync(options, new HarnessPermissionRequest(callId, tool, args, ReadString(parameters, "reason")), cancellationToken)
                .ConfigureAwait(false);
            var decision = reply.Choice;

            var codexDecision = decision switch
            {
                HarnessPermissionChoice.AllowAlways => "acceptForSession",
                HarnessPermissionChoice.AllowOnce => "accept",
                _ => "decline",
            };
            return new JsonObject { ["decision"] = codexDecision };
        }
        throw new JsonRpcRemoteException(-32601, $"Unsupported Codex client request: {method}");
    }

    private void HandleExited(int? exitCode, string? reason)
    {
        channel.Writer.TryWrite(new HarnessExitedEvent(exitCode, reason));
        channel.Writer.TryComplete();
    }

    private static string ToolNameOf(JsonObject? item, string? type) =>
        ReadString(item, "tool") ?? ReadString(item, "name") ?? type switch
        {
            "commandExecution" => "bash",
            "fileChange" => "edit",
            _ => "tool",
        };

    private static JsonObject ToolArgsOf(JsonObject? item)
    {
        var args = new JsonObject();
        if (item is null) return args;
        if (ReadString(item, "command") is { } cmd) args["command"] = cmd;
        if (item["arguments"] is JsonObject argObj) return (JsonObject)argObj.DeepClone();
        if (item["changes"] is JsonNode changes) args["changes"] = changes.DeepClone();
        return args;
    }

    private static string? ReadString(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static double? ReadDouble(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.TryGetValue<double>(out var n) ? n : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await rpc.DisposeAsync().ConfigureAwait(false);
        channel.Writer.TryComplete();
    }
}
