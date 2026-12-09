// Decision 0022: Anthropic Claude Code adapter via the official unmodified `claude` CLI (`--input-format stream-json --output-format stream-json`).
// Zero Node.js wrapper dependency: speaks bidirectional NDJSON over stdio directly in C#.
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace PiSharp.Harnesses.Claude;

/// <summary>Drives Anthropic Claude Code via the official local CLI (<c>claude</c>) in bidirectional <c>stream-json</c> mode.</summary>
public sealed class ClaudeCliAdapter : IHarnessAdapter
{
    public string Id => HarnessIds.Claude;
    public string DisplayName => "Claude Code";
    public string Protocol => "stream-json";

    /// <summary>Official Claude Code CLI model aliases used as a fallback when live initialize probing is unavailable.</summary>
    internal static IReadOnlyList<HarnessModelInfo> DefaultAliases { get; } =
    [
        new("default", "Claude Default", Reasoning: true, ContextWindow: 200_000, ThinkingLevels: ["low", "medium", "high", "xhigh", "max"], DefaultThinkingLevel: "medium"),
        new("sonnet", "Claude Sonnet", Reasoning: true, ContextWindow: 200_000, ThinkingLevels: ["low", "medium", "high", "xhigh", "max"], DefaultThinkingLevel: "medium"),
        new("opus", "Claude Opus", Reasoning: true, ContextWindow: 200_000, ThinkingLevels: ["low", "medium", "high", "xhigh", "max"], DefaultThinkingLevel: "high"),
        new("haiku", "Claude Haiku", Reasoning: true, ContextWindow: 200_000, ThinkingLevels: ["low", "medium", "high", "xhigh", "max"], DefaultThinkingLevel: "medium"),
    ];

    public async Task<HarnessProbeResult> ProbeAsync(HarnessOverrideConfig? config, CancellationToken cancellationToken)
    {
        var enabled = config?.Enabled ?? true;
        var binary = BinaryDiscovery.Resolve(config?.BinaryPath, "claude");
        string? version = null;
        IReadOnlyList<HarnessModelInfo> models = [];
        if (enabled && binary is not null)
        {
            var versionTask = BinaryDiscovery.ProbeVersionAsync(binary, ["--version"], cancellationToken);
            List<string> probeArgs = ["--print", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose"];
            if (config?.ExtraArgs is { Count: > 0 } extra) probeArgs.AddRange(extra);
            var modelsTask = ProbeModelsWithBinaryAsync(binary, probeArgs, cancellationToken);
            version = await versionTask.ConfigureAwait(false);
            models = await modelsTask.ConfigureAwait(false);
            if (models.Count == 0) models = DefaultAliases;
        }

        var note = !enabled
            ? "Disabled in Settings › Harnesses"
            : binary is null
                ? "Install Claude Code CLI (`claude`) and run `claude auth login`."
                : models.Count > 0
                    ? $"Official Claude Code CLI ready ({models.Count} models)"
                    : $"Official Claude Code CLI ready ({Path.GetFileName(binary)})";

        return new HarnessProbeResult(
            Id,
            DisplayName,
            Protocol,
            Available: enabled && binary is not null,
            BinaryPath: binary,
            Version: version,
            StatusNote: note,
            SignInHint: "Sign in via `claude auth login` (uses your local `~/.claude` login inside the official CLI).",
            new HarnessCapabilities(Models: true, PlanMode: true, Resume: true, Approvals: true, McpServers: true),
            models);
    }

    /// <summary>Queries <c>claude</c> in <c>stream-json</c> mode using the <c>initialize</c> control request to list available models.</summary>
    internal static async Task<IReadOnlyList<HarnessModelInfo>> ProbeModelsWithBinaryAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var psi = BinaryDiscovery.CreateStartInfo(executable, arguments);
        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) return [];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            var initReq = new JsonObject
            {
                ["type"] = "control_request",
                ["request_id"] = "probe-init",
                ["request"] = new JsonObject { ["subtype"] = "initialize" },
            };
            await process.StandardInput.WriteLineAsync(initReq.ToJsonString().AsMemory(), timeout.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);

            while (!timeout.IsCancellationRequested)
            {
                var line = await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonObject? frame;
                try { frame = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { continue; }
                if (frame?["type"]?.GetValue<string>() != "control_response") continue;
                var resp = frame["response"] as JsonObject;
                if (resp?["request_id"]?.GetValue<string>() != "probe-init") continue;
                var payload = resp["response"] as JsonObject ?? resp;
                return ParseInitializeModels(payload);
            }
            return [];
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return [];
        }
        finally
        {
            try { process.StandardInput.Close(); } catch { }
            BinaryDiscovery.TryKillTree(process);
        }
    }

    internal static IReadOnlyList<HarnessModelInfo> ParseInitializeModels(JsonObject? payload)
    {
        if (payload?["models"] is not JsonArray arr) return [];
        var list = new List<HarnessModelInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in arr.OfType<JsonObject>())
        {
            var id = ReadStr(entry, "value") ?? ReadStr(entry, "resolvedModel") ?? ReadStr(entry, "id");
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            var name = ReadStr(entry, "displayName") ?? ReadStr(entry, "name") ?? id;
            var supportsEffort = entry["supportsEffort"] is JsonValue se && se.TryGetValue<bool>(out var seFlag) ? seFlag : true;
            var supportsThinkingOff = entry["supportsThinkingOff"] is JsonValue sto && sto.TryGetValue<bool>(out var stoFlag) && stoFlag;
            var levels = new List<string>();
            if (supportsEffort)
            {
                if (supportsThinkingOff) levels.Add("off");
                if (entry["supportedEffortLevels"] is JsonArray effortArr)
                {
                    foreach (var item in effortArr)
                        if (item is JsonValue v && v.TryGetValue<string>(out var lvl) && !string.IsNullOrWhiteSpace(lvl) && !levels.Contains(lvl, StringComparer.Ordinal))
                            levels.Add(lvl);
                }
            }
            var reasoning = supportsEffort || (entry["supportsAdaptiveThinking"] is JsonValue rv && rv.TryGetValue<bool>(out var r) && r);
            var defaultEffort = levels.Contains("high", StringComparer.Ordinal) ? "high" : levels.FirstOrDefault();
            list.Add(new HarnessModelInfo(id, name, reasoning, 200_000, ThinkingLevels: levels, DefaultThinkingLevel: defaultEffort));
        }
        return list;

        static string? ReadStr(JsonObject obj, string key) =>
            obj[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
    }

    public Task<IHarnessSession> StartSessionAsync(HarnessSessionOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Override?.Enabled == false)
            throw new HarnessException("unavailable", "Claude Code harness is disabled in Settings.");
        var binary = BinaryDiscovery.Resolve(options.Override?.BinaryPath, "claude")
            ?? throw new HarnessException("unavailable", "Claude Code CLI (`claude`) was not found on PATH. Install `claude` or set its path in Settings › Harnesses.");

        var args = BuildArguments(options);
        return StartWithBinaryAsync(binary, args, options, cancellationToken);
    }

    internal static List<string> BuildArguments(HarnessSessionOptions options)
    {
        List<string> args =
        [
            "--print",
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--verbose",
            "--include-partial-messages",
        ];
        if (!string.IsNullOrWhiteSpace(options.ModelId))
        {
            args.Add("--model");
            args.Add(options.ModelId);
        }
        if (!string.IsNullOrWhiteSpace(options.ThinkingLevel) && !string.Equals(options.ThinkingLevel, "off", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("--effort");
            args.Add(options.ThinkingLevel);
        }
        if (!string.IsNullOrWhiteSpace(options.ResumeSessionId))
        {
            args.Add("--resume");
            args.Add(options.ResumeSessionId);
        }
        args.Add("--permission-prompt-tool");
        args.Add("stdio");
        args.Add("--permission-mode");
        args.Add(options.PlanMode
            ? "plan"
            : string.Equals(options.AccessMode, "auto", StringComparison.OrdinalIgnoreCase)
                ? "bypassPermissions"
                : "default");
        if (options.Override?.ExtraArgs is { Count: > 0 } extra) args.AddRange(extra);
        return args;
    }

    internal static Task<IHarnessSession> StartWithBinaryAsync(
        string executable,
        IReadOnlyList<string> arguments,
        HarnessSessionOptions options,
        CancellationToken cancellationToken)
    {
        var session = ClaudeCliSession.Start(executable, arguments, options);
        return Task.FromResult<IHarnessSession>(session);
    }
}

/// <summary>Live session speaking bidirectional NDJSON (<c>stream-json</c>) to <c>claude</c>.</summary>
public sealed class ClaudeCliSession : IHarnessSession
{
    private static readonly JsonSerializerOptions CompactJson = new() { WriteIndented = false };

    private readonly Process process;
    private readonly HarnessSessionOptions options;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly Channel<HarnessEvent> channel = Channel.CreateUnbounded<HarnessEvent>();
    private readonly Dictionary<string, string> toolNames = new(StringComparer.Ordinal);
    private readonly Queue<string> stderrTail = new();
    private readonly Lock stderrGate = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Task stdoutLoop;
    private readonly Task stderrLoop;
    private string? externalSessionId;
    private string? activeModelId;
    private string? activeTurnId;
    private string currentAccessMode;
    private int currentPlanMode;
    private bool streamedDeltasInCurrentMessage;
    private long turnCounter;
    private long controlCounter;
    private int disposed;

    private ClaudeCliSession(Process process, HarnessSessionOptions options)
    {
        this.process = process;
        this.options = options;
        externalSessionId = options.ResumeSessionId;
        activeModelId = options.ModelId;
        currentAccessMode = options.AccessMode;
        currentPlanMode = options.PlanMode ? 1 : 0;
        stdoutLoop = Task.Run(ReadStdoutAsync);
        stderrLoop = Task.Run(ReadStderrAsync);
    }

    public string HarnessId => HarnessIds.Claude;
    public string? ExternalSessionId => Volatile.Read(ref externalSessionId);
    public string? ActiveModelId => Volatile.Read(ref activeModelId);
    public IReadOnlyList<HarnessModelInfo> AvailableModels => [];
    public ChannelReader<HarnessEvent> Events => channel.Reader;

    public static ClaudeCliSession Start(string executable, IReadOnlyList<string> arguments, HarnessSessionOptions options)
    {
        var psi = BinaryDiscovery.CreateStartInfo(executable, arguments, options.WorkingDirectory);
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
                throw new HarnessException("unavailable", $"Could not start Claude CLI \"{executable}\".");
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            process.Dispose();
            throw new HarnessException("unavailable", $"Could not start Claude CLI \"{executable}\": {error.Message}", error);
        }
        return new ClaudeCliSession(process, options);
    }

    public async Task SendPromptAsync(string content, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(ClaudeCliSession));
        var turnId = $"claude-turn-{Interlocked.Increment(ref turnCounter)}";
        Volatile.Write(ref activeTurnId, turnId);
        streamedDeltasInCurrentMessage = false;
        channel.Writer.TryWrite(new HarnessTurnStartedEvent(turnId, ActiveModelId));

        var userFrame = new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject
            {
                ["role"] = "user",
                ["content"] = content,
            },
        };
        if (ExternalSessionId is { Length: > 0 } sid) userFrame["session_id"] = sid;
        await WriteLineAsync(userFrame, cancellationToken).ConfigureAwait(false);
    }

    public async Task AbortAsync(CancellationToken cancellationToken)
    {
        var reqId = $"ctrl-{Interlocked.Increment(ref controlCounter)}";
        try
        {
            await WriteLineAsync(new JsonObject
            {
                ["type"] = "control_request",
                ["request_id"] = reqId,
                ["request"] = new JsonObject { ["subtype"] = "interrupt" },
            }, cancellationToken).ConfigureAwait(false);
        }
        catch { /* Best effort. */ }
    }

    public async Task SetModelAsync(string modelId, CancellationToken cancellationToken)
    {
        Volatile.Write(ref activeModelId, modelId);
        var reqId = $"ctrl-{Interlocked.Increment(ref controlCounter)}";
        try
        {
            await WriteLineAsync(new JsonObject
            {
                ["type"] = "control_request",
                ["request_id"] = reqId,
                ["request"] = new JsonObject
                {
                    ["subtype"] = "set_model",
                    ["model"] = modelId,
                },
            }, cancellationToken).ConfigureAwait(false);
        }
        catch { /* Model override will also apply on next session restart. */ }
    }

    public async Task SetThinkingLevelAsync(string thinkingLevel, CancellationToken cancellationToken)
    {
        var reqId = $"ctrl-{Interlocked.Increment(ref controlCounter)}";
        try
        {
            await WriteLineAsync(new JsonObject
            {
                ["type"] = "control_request",
                ["request_id"] = reqId,
                ["request"] = new JsonObject
                {
                    ["subtype"] = "set_effort",
                    ["effort"] = thinkingLevel,
                },
            }, cancellationToken).ConfigureAwait(false);
        }
        catch { /* Effort override also applies on session launch via --effort. */ }
    }

    public async Task SetPlanModeAsync(bool enabled, CancellationToken cancellationToken)
    {
        Volatile.Write(ref currentPlanMode, enabled ? 1 : 0);
        var mode = enabled ? "plan" : EffectiveNonPlanMode(Volatile.Read(ref currentAccessMode));
        await SendPermissionModeAsync(mode, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetAccessModeAsync(string accessMode, CancellationToken cancellationToken)
    {
        Volatile.Write(ref currentAccessMode, accessMode);
        if (Volatile.Read(ref currentPlanMode) != 0) return;
        await SendPermissionModeAsync(EffectiveNonPlanMode(accessMode), cancellationToken).ConfigureAwait(false);
    }

    private static string EffectiveNonPlanMode(string? accessMode) =>
        string.Equals(accessMode, "auto", StringComparison.OrdinalIgnoreCase) ? "bypassPermissions" : "default";

    private async Task SendPermissionModeAsync(string mode, CancellationToken cancellationToken)
    {
        var reqId = $"ctrl-{Interlocked.Increment(ref controlCounter)}";
        try
        {
            await WriteLineAsync(new JsonObject
            {
                ["type"] = "control_request",
                ["request_id"] = reqId,
                ["request"] = new JsonObject
                {
                    ["subtype"] = "set_permission_mode",
                    ["mode"] = mode,
                },
            }, cancellationToken).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task WriteLineAsync(JsonObject frame, CancellationToken cancellationToken)
    {
        var line = frame.ToJsonString(CompactJson);
        await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(ClaudeCliSession));
            await process.StandardInput.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writeGate.Release();
        }
    }

    private async Task ReadStdoutAsync()
    {
        int? exitCode = null;
        string? reason = null;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var line = await process.StandardOutput.ReadLineAsync(stop.Token).ConfigureAwait(false);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonObject? frame;
                try { frame = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { continue; }
                if (frame is null) continue;

                var type = ReadString(frame, "type");
                if (ReadString(frame, "session_id") is { Length: > 0 } sid && ExternalSessionId != sid)
                {
                    Volatile.Write(ref externalSessionId, sid);
                }

                switch (type)
                {
                    case "system":
                    {
                        var sysSub = ReadString(frame, "subtype");
                        if (sysSub == "init")
                        {
                            if (ReadString(frame, "model") is { Length: > 0 } model)
                                Volatile.Write(ref activeModelId, model);
                            if (ReadString(frame, "permissionMode") is { Length: > 0 } initPerm)
                            {
                                var isPlan = string.Equals(initPerm, "plan", StringComparison.OrdinalIgnoreCase);
                                var prev = Interlocked.Exchange(ref currentPlanMode, isPlan ? 1 : 0);
                                if ((prev != 0) != isPlan)
                                    channel.Writer.TryWrite(new HarnessPlanModeChangedEvent(isPlan));
                            }
                            if (ExternalSessionId is { Length: > 0 } initSid)
                                channel.Writer.TryWrite(new HarnessSessionReadyEvent(initSid, ActiveModelId, null, "claude-stream-json"));
                        }
                        else if (sysSub == "status" && ReadString(frame, "permissionMode") is { Length: > 0 } statusPerm)
                        {
                            var isPlan = string.Equals(statusPerm, "plan", StringComparison.OrdinalIgnoreCase);
                            var prev = Interlocked.Exchange(ref currentPlanMode, isPlan ? 1 : 0);
                            if ((prev != 0) != isPlan)
                                channel.Writer.TryWrite(new HarnessPlanModeChangedEvent(isPlan));
                        }
                        break;
                    }

                    case "stream_event":
                        HandleStreamEvent(frame["event"] as JsonObject);
                        break;

                    case "assistant":
                        HandleAssistantMessage(frame["message"] as JsonObject);
                        break;

                    case "user":
                        HandleToolResultMessage(frame["message"] as JsonObject);
                        break;

                    case "control_request":
                        _ = Task.Run(() => HandleControlRequestAsync(frame), stop.Token);
                        break;

                    case "result":
                        HandleResultFrame(frame);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            reason = error.Message;
        }
        finally
        {
            try
            {
                if (!process.HasExited) await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                if (process.HasExited) exitCode = process.ExitCode;
            }
            catch { }

            if (string.IsNullOrWhiteSpace(reason))
            {
                lock (stderrGate)
                    if (stderrTail.Count > 0) reason = string.Join("\n", stderrTail);
            }
            channel.Writer.TryWrite(new HarnessExitedEvent(exitCode, reason));
            channel.Writer.TryComplete();
        }
    }

    private void HandleStreamEvent(JsonObject? ev)
    {
        if (ev is null) return;
        var evType = ReadString(ev, "type");
        if (evType == "content_block_delta" && ev["delta"] is JsonObject delta)
        {
            var deltaType = ReadString(delta, "type");
            if (deltaType == "text_delta" && ReadString(delta, "text") is { Length: > 0 } text)
            {
                streamedDeltasInCurrentMessage = true;
                channel.Writer.TryWrite(new HarnessTextDeltaEvent(text));
            }
            else if (deltaType == "thinking_delta" && ReadString(delta, "thinking") is { Length: > 0 } thought)
            {
                streamedDeltasInCurrentMessage = true;
                channel.Writer.TryWrite(new HarnessThinkingDeltaEvent(thought));
            }
        }
        else if (evType == "message_start")
        {
            streamedDeltasInCurrentMessage = false;
        }
    }

    private void HandleAssistantMessage(JsonObject? message)
    {
        if (message is null) return;
        if (ReadString(message, "model") is { Length: > 0 } model)
            Volatile.Write(ref activeModelId, model);

        if (message["content"] is JsonArray blocks)
        {
            foreach (var block in blocks.OfType<JsonObject>())
            {
                var blockType = ReadString(block, "type");
                if (blockType == "tool_use")
                {
                    var callId = ReadString(block, "id") ?? ("cl_" + Guid.NewGuid().ToString("N")[..8]);
                    var name = ReadString(block, "name") ?? "tool";
                    toolNames[callId] = name;
                    channel.Writer.TryWrite(new HarnessToolStartedEvent(callId, name, block["input"]?.DeepClone()));
                }
                else if (!streamedDeltasInCurrentMessage)
                {
                    if (blockType == "text" && ReadString(block, "text") is { Length: > 0 } text)
                        channel.Writer.TryWrite(new HarnessTextDeltaEvent(text));
                    else if (blockType == "thinking" && ReadString(block, "thinking") is { Length: > 0 } thought)
                        channel.Writer.TryWrite(new HarnessThinkingDeltaEvent(thought));
                }
            }
        }
        streamedDeltasInCurrentMessage = false;
    }

    private void HandleToolResultMessage(JsonObject? message)
    {
        if (message?["content"] is not JsonArray blocks) return;
        foreach (var block in blocks.OfType<JsonObject>())
        {
            if (ReadString(block, "type") != "tool_result") continue;
            var callId = ReadString(block, "tool_use_id") ?? "";
            var name = toolNames.TryGetValue(callId, out var existing) ? existing : "tool";
            var isError = block["is_error"] is JsonValue ev && ev.TryGetValue<bool>(out var flag) && flag;
            var resultText = block["content"] switch
            {
                JsonValue v when v.TryGetValue<string>(out var s) => s,
                JsonArray arr => string.Join("\n", arr.OfType<JsonObject>().Select(o => ReadString(o, "text") ?? o.ToJsonString())),
                JsonNode node => node.ToJsonString(),
                _ => "",
            };
            channel.Writer.TryWrite(new HarnessToolCompletedEvent(callId, name, resultText, isError));
        }
    }

    private async Task HandleControlRequestAsync(JsonObject frame)
    {
        var reqId = ReadString(frame, "request_id") ?? "";
        var request = frame["request"] as JsonObject;
        var subtype = ReadString(request, "subtype");
        if (subtype != "can_use_tool") return;

        var toolName = ReadString(request, "tool_name") ?? "tool";
        var callId = ReadString(request, "tool_use_id") ?? ("cl_perm_" + reqId);
        var input = request?["input"] is JsonObject inputObj ? (JsonObject)inputObj.DeepClone() : new JsonObject();
        var description = ReadString(request, "description");
        var requiresUserInteraction =
            (request?["requires_user_interaction"] is JsonValue rui && rui.TryGetValue<bool>(out var flag) && flag)
            || string.Equals(toolName, "ExitPlanMode", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "AskUserQuestion", StringComparison.OrdinalIgnoreCase);

        var response = new HarnessPermissionResponse(HarnessPermissionChoice.AllowOnce);
        if (options.OnPermissionRequest is { } ask)
        {
            try
            {
                response = await ask(
                    new HarnessPermissionRequest(callId, toolName, input, Title: description, RequiresUserInteraction: requiresUserInteraction),
                    stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                response = new HarnessPermissionResponse(HarnessPermissionChoice.Deny, "Cancelled");
            }
        }

        JsonObject inner = response.Allowed
            ? new JsonObject { ["behavior"] = "allow", ["updatedInput"] = response.UpdatedInput?.DeepClone() ?? input.DeepClone() }
            : new JsonObject { ["behavior"] = "deny", ["message"] = response.Reason ?? "Denied by user." };

        var controlReply = new JsonObject
        {
            ["type"] = "control_response",
            ["response"] = new JsonObject
            {
                ["subtype"] = "success",
                ["request_id"] = reqId,
                ["response"] = inner,
            },
        };
        try { await WriteLineAsync(controlReply, stop.Token).ConfigureAwait(false); }
        catch { }

        if (response.Allowed && string.Equals(toolName, "ExitPlanMode", StringComparison.OrdinalIgnoreCase))
        {
            Volatile.Write(ref currentPlanMode, 0);
            if (string.Equals(Volatile.Read(ref currentAccessMode), "auto", StringComparison.OrdinalIgnoreCase))
                await SendPermissionModeAsync("bypassPermissions", stop.Token).ConfigureAwait(false);
        }
    }

    private void HandleResultFrame(JsonObject frame)
    {
        if (frame["usage"] is JsonObject usage)
        {
            var input = ReadDouble(usage, "input_tokens") ?? 0;
            var output = ReadDouble(usage, "output_tokens") ?? 0;
            var cacheRead = ReadDouble(usage, "cache_read_input_tokens") ?? 0;
            var cacheWrite = ReadDouble(usage, "cache_creation_input_tokens") ?? 0;
            var cost = ReadDouble(frame, "total_cost_usd") ?? 0;
            if (input > 0 || output > 0 || cost > 0)
                channel.Writer.TryWrite(new HarnessUsageEvent(input, output, cacheRead, cacheWrite, cost, ActiveModelId));
        }

        var turnId = Volatile.Read(ref activeTurnId) ?? "claude-turn";
        Volatile.Write(ref activeTurnId, null);
        var isError = frame["is_error"] is JsonValue ev && ev.TryGetValue<bool>(out var flag) && flag;
        var subtype = ReadString(frame, "subtype") ?? "success";
        var error = isError ? (ReadString(frame, "result") ?? subtype) : null;
        var stopReason = subtype.Contains("interrupt", StringComparison.OrdinalIgnoreCase)
            ? "aborted"
            : isError ? "error" : "end_turn";
        channel.Writer.TryWrite(new HarnessTurnCompletedEvent(turnId, stopReason, error));
    }

    private async Task ReadStderrAsync()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var line = await process.StandardError.ReadLineAsync(stop.Token).ConfigureAwait(false);
                if (line is null) break;
                lock (stderrGate)
                {
                    stderrTail.Enqueue(line);
                    while (stderrTail.Count > 40) stderrTail.Dequeue();
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (IOException) { }
    }

    private static string? ReadString(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static double? ReadDouble(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.TryGetValue<double>(out var n) ? n : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await stop.CancelAsync().ConfigureAwait(false);
        try { process.StandardInput.Close(); } catch { }
        try
        {
            if (!process.HasExited)
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch { }
        BinaryDiscovery.TryKillTree(process);
        try { await Task.WhenAll(stdoutLoop, stderrLoop).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        process.Dispose();
        writeGate.Dispose();
        stop.Dispose();
        channel.Writer.TryComplete();
    }
}
