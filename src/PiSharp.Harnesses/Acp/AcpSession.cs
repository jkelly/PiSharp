// Decision 0022: Agent Client Protocol (ACP) v2 preview + v1 client over stdio JSON-RPC 2.0.
// Used directly by AntigravityAcpAdapter (`agy acp`), and reusable for any ACP-compliant coding agent.
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace PiSharp.Harnesses.Acp;

/// <summary>Live ACP session over <see cref="StdioJsonRpcClient"/> supporting ACP v2 preview and ACP v1 fallback.</summary>
public sealed class AcpSession : IHarnessSession
{
    private readonly StdioJsonRpcClient rpc;
    private readonly HarnessSessionOptions options;
    private readonly Channel<HarnessEvent> channel = Channel.CreateUnbounded<HarnessEvent>();
    private readonly List<HarnessModelInfo> models = [];
    private readonly Dictionary<string, string> toolNames = new(StringComparer.Ordinal);
    private string? activeModelId;
    private string? activeThinkingLevel;
    private bool hasModelConfigOption;
    private bool hasThoughtLevelConfigOption;
    private string? planModeId;
    private string? defaultModeId;
    private int negotiatedVersion = 1;
    private long turnCounter;
    private int disposed;

    private AcpSession(string harnessId, StdioJsonRpcClient rpc, HarnessSessionOptions options)
    {
        HarnessId = harnessId;
        this.rpc = rpc;
        this.options = options;
    }

    public string HarnessId { get; }
    public string? ExternalSessionId { get; private set; }
    public string? ActiveModelId => Volatile.Read(ref activeModelId);
    public IReadOnlyList<HarnessModelInfo> AvailableModels => models;
    public int NegotiatedProtocolVersion => negotiatedVersion;
    public ChannelReader<HarnessEvent> Events => channel.Reader;

    /// <summary>Starts <paramref name="executable"/> with <paramref name="arguments"/>, negotiates ACP v2/v1, and opens or resumes a session.</summary>
    public static async Task<AcpSession> StartAsync(
        string harnessId,
        string executable,
        IReadOnlyList<string> arguments,
        HarnessSessionOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        AcpSession? session = null;
        var psi = BinaryDiscovery.CreateStartInfo(executable, arguments, options.WorkingDirectory);
        var rpc = StdioJsonRpcClient.Start(
            psi,
            onRequest: (method, parameters, ct) => session is not null
                ? session.HandleServerRequestAsync(method, parameters, ct)
                : Task.FromResult<JsonNode?>(new JsonObject()),
            onNotification: (method, parameters) => session?.HandleNotification(method, parameters),
            onExited: (code, reason) => session?.HandleExited(code, reason));

        session = new AcpSession(harnessId, rpc, options);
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
        // Negotiate ACP v2 preview first; fall back seamlessly to ACP v1 when the binary only supports v1.
        JsonObject? initResult = null;
        try
        {
            initResult = await SendInitializeAsync(protocolVersion: 2, cancellationToken).ConfigureAwait(false) as JsonObject;
            negotiatedVersion = ReadInt(initResult, "protocolVersion") is { } v && v >= 1 ? v : 2;
        }
        catch (JsonRpcRemoteException)
        {
            initResult = await SendInitializeAsync(protocolVersion: 1, cancellationToken).ConfigureAwait(false) as JsonObject;
            negotiatedVersion = ReadInt(initResult, "protocolVersion") is { } v && v >= 1 ? v : 1;
        }

        // Open a new session or load an existing one when resuming a desktop thread.
        var mcpServers = BuildMcpServersArray(options.DeskMcp);
        JsonObject? sessionResult = null;
        if (!string.IsNullOrWhiteSpace(options.ResumeSessionId))
        {
            var canLoad = initResult?["agentCapabilities"]?["loadSession"]?.GetValue<bool>() ?? true;
            if (canLoad)
            {
                try
                {
                    sessionResult = await rpc.RequestAsync("session/load", new JsonObject
                    {
                        ["sessionId"] = options.ResumeSessionId,
                        ["cwd"] = options.WorkingDirectory,
                        ["mcpServers"] = mcpServers.DeepClone(),
                    }, cancellationToken).ConfigureAwait(false) as JsonObject;
                    ExternalSessionId = ReadString(sessionResult, "sessionId") ?? options.ResumeSessionId;
                }
                catch (JsonRpcRemoteException)
                {
                    // Fall back to a fresh session if the previous session cannot be resumed.
                    sessionResult = null;
                }
            }
        }

        if (sessionResult is null)
        {
            sessionResult = await rpc.RequestAsync("session/new", new JsonObject
            {
                ["cwd"] = options.WorkingDirectory,
                ["mcpServers"] = mcpServers,
            }, cancellationToken).ConfigureAwait(false) as JsonObject;
            ExternalSessionId = ReadString(sessionResult, "sessionId")
                ?? throw new HarnessException("invalid", "ACP agent did not return a sessionId from session/new.");
        }

        ParseSessionMetadata(sessionResult);

        if (!string.IsNullOrWhiteSpace(options.ModelId) && !string.Equals(options.ModelId, activeModelId, StringComparison.Ordinal))
            await TrySetModelInternalAsync(options.ModelId, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(options.ThinkingLevel) && !string.Equals(options.ThinkingLevel, activeThinkingLevel, StringComparison.Ordinal))
            await SetThinkingLevelAsync(options.ThinkingLevel, cancellationToken).ConfigureAwait(false);

        if (options.PlanMode && !string.IsNullOrWhiteSpace(planModeId))
            await TrySetModeInternalAsync(planModeId, cancellationToken).ConfigureAwait(false);

        channel.Writer.TryWrite(new HarnessSessionReadyEvent(
            ExternalSessionId!,
            activeModelId,
            models.Count > 0 ? [.. models] : null,
            $"acp/v{negotiatedVersion}"));
    }

    private Task<JsonNode?> SendInitializeAsync(int protocolVersion, CancellationToken cancellationToken) =>
        rpc.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = protocolVersion,
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "pisharp-desktop",
                ["title"] = "PiSharp Desktop",
                ["version"] = "1.8.0",
            },
            ["clientCapabilities"] = new JsonObject
            {
                ["fs"] = new JsonObject
                {
                    ["readTextFile"] = true,
                    ["writeTextFile"] = true,
                },
                ["terminal"] = false,
            },
        }, cancellationToken);

    private static JsonArray BuildMcpServersArray(HarnessMcpEndpoint? deskMcp)
    {
        var array = new JsonArray();
        if (deskMcp is not null)
        {
            array.Add(new JsonObject
            {
                ["type"] = "http",
                ["name"] = deskMcp.Name,
                ["url"] = deskMcp.Url,
                ["headers"] = new JsonArray(new JsonObject
                {
                    ["name"] = "Authorization",
                    ["value"] = "Bearer " + deskMcp.BearerToken,
                }),
            });
        }
        return array;
    }

    private void ParseSessionMetadata(JsonObject? result)
    {
        if (result is null) return;
        if (result["models"] is JsonObject modelsObj)
        {
            if (ReadString(modelsObj, "currentModelId") is { Length: > 0 } current)
                Volatile.Write(ref activeModelId, current);
            if (modelsObj["availableModels"] is JsonArray available)
            {
                models.Clear();
                foreach (var entry in available.OfType<JsonObject>())
                {
                    var id = ReadString(entry, "modelId") ?? ReadString(entry, "id");
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    var name = ReadString(entry, "name") ?? id;
                    models.Add(new HarnessModelInfo(id, name));
                }
            }
        }
        if (result["configOptions"] is JsonArray configOptions)
        {
            var thoughtLevels = new List<string>();
            string? currentThought = null;
            var configModels = new List<(string Id, string Name)>();
            foreach (var cfg in configOptions.OfType<JsonObject>())
            {
                var cfgId = ReadString(cfg, "id");
                if (cfgId == "model")
                {
                    hasModelConfigOption = true;
                    if (ReadString(cfg, "currentValue") is { Length: > 0 } currentModel)
                        Volatile.Write(ref activeModelId, currentModel);
                    if (cfg["options"] is JsonArray opts)
                        foreach (var opt in opts.OfType<JsonObject>())
                            if (ReadString(opt, "value") is { Length: > 0 } val)
                                configModels.Add((val, ReadString(opt, "name") ?? val));
                }
                else if (cfgId == "thought_level")
                {
                    hasThoughtLevelConfigOption = true;
                    currentThought = ReadString(cfg, "currentValue");
                    if (!string.IsNullOrWhiteSpace(currentThought))
                        Volatile.Write(ref activeThinkingLevel, currentThought);
                    if (cfg["options"] is JsonArray opts)
                        foreach (var opt in opts.OfType<JsonObject>())
                            if (ReadString(opt, "value") is { Length: > 0 } val)
                                thoughtLevels.Add(val);
                }
            }
            if (configModels.Count > 0 && models.Count == 0)
            {
                foreach (var (id, name) in configModels)
                    models.Add(new HarnessModelInfo(id, name, Reasoning: thoughtLevels.Count > 0, ContextWindow: 1_000_000,
                        ThinkingLevels: thoughtLevels.Count > 0 ? [.. thoughtLevels] : null, DefaultThinkingLevel: currentThought));
            }
        }
        if (result["modes"] is JsonObject modesObj)
        {
            defaultModeId = ReadString(modesObj, "currentModeId");
            if (modesObj["availableModes"] is JsonArray availableModes)
            {
                foreach (var mode in availableModes.OfType<JsonObject>())
                {
                    var id = ReadString(mode, "id");
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    if (id.Contains("plan", StringComparison.OrdinalIgnoreCase)) planModeId ??= id;
                    else defaultModeId ??= id;
                }
            }
        }
    }

    public Task SendPromptAsync(string content, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(AcpSession));
        var sessionId = ExternalSessionId ?? throw new HarnessException("invalid", "ACP session is not open.");
        var turnId = $"acp-turn-{Interlocked.Increment(ref turnCounter)}";
        _ = Task.Run(() => RunPromptTurnAsync(sessionId, turnId, content), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task RunPromptTurnAsync(string sessionId, string turnId, string content)
    {
        channel.Writer.TryWrite(new HarnessTurnStartedEvent(turnId, ActiveModelId));
        try
        {
            var payload = new JsonObject
            {
                ["sessionId"] = sessionId,
                ["prompt"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = content,
                }),
            };
            if (negotiatedVersion >= 2) payload["idempotencyKey"] = turnId;

            var result = await rpc.RequestAsync("session/prompt", payload).ConfigureAwait(false) as JsonObject;
            var stopReason = ReadString(result, "stopReason") ?? "end_turn";
            if (result?["usage"] is JsonObject usage) EmitUsage(usage);
            channel.Writer.TryWrite(new HarnessTurnCompletedEvent(turnId, stopReason == "cancelled" ? "aborted" : stopReason));
        }
        catch (OperationCanceledException)
        {
            channel.Writer.TryWrite(new HarnessTurnCompletedEvent(turnId, "aborted", "Aborted."));
        }
        catch (Exception error)
        {
            channel.Writer.TryWrite(new HarnessTurnCompletedEvent(turnId, "error", error.Message));
        }
    }

    public async Task AbortAsync(CancellationToken cancellationToken)
    {
        if (ExternalSessionId is not { Length: > 0 } sessionId) return;
        try
        {
            await rpc.NotifyAsync("session/cancel", new JsonObject { ["sessionId"] = sessionId }, cancellationToken).ConfigureAwait(false);
        }
        catch { /* Best effort if process already exited. */ }
    }

    public Task SetModelAsync(string modelId, CancellationToken cancellationToken) =>
        TrySetModelInternalAsync(modelId, cancellationToken);

    public async Task SetThinkingLevelAsync(string thinkingLevel, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(thinkingLevel) || ExternalSessionId is not { Length: > 0 } sessionId) return;
        if (hasThoughtLevelConfigOption)
        {
            try
            {
                await rpc.RequestAsync("session/set_config_option", new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["configId"] = "thought_level",
                    ["value"] = thinkingLevel,
                }, cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref activeThinkingLevel, thinkingLevel);
                return;
            }
            catch (JsonRpcRemoteException)
            {
                // Fall back to suffixed session/set_model below if config option fails.
            }
        }
        if (ActiveModelId is { Length: > 0 } modelId)
        {
            try
            {
                await rpc.RequestAsync("session/set_model", new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["modelId"] = $"{modelId}-{thinkingLevel}",
                }, cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref activeThinkingLevel, thinkingLevel);
            }
            catch (JsonRpcRemoteException) { /* Best effort when ACP agent ignores suffixed model id. */ }
        }
    }

    private async Task TrySetModelInternalAsync(string modelId, CancellationToken cancellationToken)
    {
        if (ExternalSessionId is not { Length: > 0 } sessionId) return;
        if (hasModelConfigOption)
        {
            try
            {
                await rpc.RequestAsync("session/set_config_option", new JsonObject
                {
                    ["sessionId"] = sessionId,
                    ["configId"] = "model",
                    ["value"] = modelId,
                }, cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref activeModelId, modelId);
                return;
            }
            catch (JsonRpcRemoteException) { /* Fall through to session/set_model. */ }
        }
        try
        {
            await rpc.RequestAsync("session/set_model", new JsonObject
            {
                ["sessionId"] = sessionId,
                ["modelId"] = modelId,
            }, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref activeModelId, modelId);
        }
        catch (JsonRpcRemoteException error)
        {
            throw new HarnessException("invalid", $"Could not switch ACP model to \"{modelId}\": {error.Message}", error);
        }
    }

    public async Task SetPlanModeAsync(bool enabled, CancellationToken cancellationToken)
    {
        var target = enabled ? (planModeId ?? "plan") : (defaultModeId ?? "default");
        await TrySetModeInternalAsync(target, cancellationToken).ConfigureAwait(false);
    }

    private async Task TrySetModeInternalAsync(string modeId, CancellationToken cancellationToken)
    {
        if (ExternalSessionId is not { Length: > 0 } sessionId) return;
        try
        {
            await rpc.RequestAsync("session/set_mode", new JsonObject
            {
                ["sessionId"] = sessionId,
                ["modeId"] = modeId,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonRpcRemoteException)
        {
            // Mode switching is optional in ACP implementations.
        }
    }

    private void HandleNotification(string method, JsonObject? parameters)
    {
        if (method != "session/update" || parameters is null) return;
        var update = parameters["update"] as JsonObject ?? parameters;
        var kind = ReadString(update, "sessionUpdate") ?? ReadString(update, "type");
        switch (kind)
        {
            case "agent_message_chunk":
                if (ExtractContentText(update["content"]) is { Length: > 0 } text)
                    channel.Writer.TryWrite(new HarnessTextDeltaEvent(text));
                break;

            case "agent_thought_chunk":
                if (ExtractContentText(update["content"]) is { Length: > 0 } thought)
                    channel.Writer.TryWrite(new HarnessThinkingDeltaEvent(thought));
                break;

            case "tool_call":
            {
                var callId = ReadString(update, "toolCallId") ?? ("acp_" + Guid.NewGuid().ToString("N")[..8]);
                var name = ReadString(update, "title") ?? ReadString(update, "kind") ?? "tool";
                toolNames[callId] = name;
                channel.Writer.TryWrite(new HarnessToolStartedEvent(callId, name, update["rawInput"]?.DeepClone()));
                break;
            }

            case "tool_call_update":
            {
                var callId = ReadString(update, "toolCallId");
                if (string.IsNullOrWhiteSpace(callId)) break;
                var status = ReadString(update, "status");
                var name = ReadString(update, "title") ?? (toolNames.TryGetValue(callId, out var existing) ? existing : "tool");
                toolNames[callId] = name;
                var output = ExtractToolUpdateOutput(update);
                if (status is "completed" or "failed")
                {
                    channel.Writer.TryWrite(new HarnessToolCompletedEvent(callId, name, output ?? "", IsError: status == "failed"));
                }
                else
                {
                    var mappedStatus = status switch
                    {
                        "in_progress" => "running",
                        "pending" => "pending",
                        _ => status,
                    };
                    channel.Writer.TryWrite(new HarnessToolUpdatedEvent(callId, mappedStatus, output, update["rawInput"]?.DeepClone()));
                }
                break;
            }

            case "plan":
                if (update["entries"] is JsonArray entries && entries.Count > 0)
                {
                    var summary = string.Join("\n", entries.OfType<JsonObject>()
                        .Select(item => $"- [{ReadString(item, "status") ?? "pending"}] {ReadString(item, "content") ?? ""}"));
                    channel.Writer.TryWrite(new HarnessNoticeEvent(summary));
                }
                break;

            case "usage_update":
            case "cost_update":
                EmitUsage(update);
                break;
        }
    }

    private void EmitUsage(JsonObject usage)
    {
        var input = ReadDouble(usage, "inputTokens") ?? ReadDouble(usage, "input") ?? 0;
        var output = ReadDouble(usage, "outputTokens") ?? ReadDouble(usage, "output") ?? 0;
        var cacheRead = ReadDouble(usage, "cacheReadTokens") ?? ReadDouble(usage, "cacheRead") ?? 0;
        var cacheWrite = ReadDouble(usage, "cacheWriteTokens") ?? ReadDouble(usage, "cacheWrite") ?? 0;
        var cost = ReadDouble(usage, "costUsd") ?? ReadDouble(usage, "cost") ?? 0;
        if (input > 0 || output > 0 || cost > 0)
            channel.Writer.TryWrite(new HarnessUsageEvent(input, output, cacheRead, cacheWrite, cost, ActiveModelId));
    }

    private async Task<JsonNode?> HandleServerRequestAsync(string method, JsonObject? parameters, CancellationToken cancellationToken)
    {
        switch (method)
        {
            case "session/request_permission":
                return await HandlePermissionRequestAsync(parameters, cancellationToken).ConfigureAwait(false);

            case "fs/read_text_file":
                return HandleReadTextFile(parameters);

            case "fs/write_text_file":
                return HandleWriteTextFile(parameters);

            default:
                throw new JsonRpcRemoteException(-32601, $"Unsupported ACP client method: {method}");
        }
    }

    private async Task<JsonNode?> HandlePermissionRequestAsync(JsonObject? parameters, CancellationToken cancellationToken)
    {
        var toolCall = parameters?["toolCall"] as JsonObject;
        var callId = ReadString(toolCall, "toolCallId") ?? ("perm_" + Guid.NewGuid().ToString("N")[..8]);
        var tool = ReadString(toolCall, "kind") ?? ReadString(toolCall, "title") ?? "tool";
        var title = ReadString(toolCall, "title");
        var args = toolCall?["rawInput"] is JsonObject rawObj
            ? (JsonObject)rawObj.DeepClone()
            : new JsonObject();
        if (!string.IsNullOrWhiteSpace(title) && !args.ContainsKey("title"))
            args["title"] = title;
        // The files the tool call says it touches, so the host can check them when rawInput names none.
        if (toolCall?["locations"] is JsonArray locations && !args.ContainsKey("paths"))
        {
            var paths = new JsonArray();
            foreach (var location in locations.OfType<JsonObject>())
                if (ReadString(location, "path") is { Length: > 0 } path) paths.Add(path);
            if (paths.Count > 0) args["paths"] = paths;
        }

        var acpOptions = new List<HarnessPermissionOption>();
        if (parameters?["options"] is JsonArray optArray)
        {
            foreach (var opt in optArray.OfType<JsonObject>())
            {
                var optId = ReadString(opt, "optionId");
                if (string.IsNullOrWhiteSpace(optId)) continue;
                acpOptions.Add(new HarnessPermissionOption(optId, ReadString(opt, "name") ?? optId, ReadString(opt, "kind") ?? "allow_once"));
            }
        }

        var response = await HarnessPermissions.AskAsync(options, new HarnessPermissionRequest(callId, tool, args, title, acpOptions), cancellationToken)
            .ConfigureAwait(false);

        var chosenId = response.OptionId ?? SelectOptionId(acpOptions, response.Choice);
        if (chosenId is null)
        {
            return new JsonObject
            {
                ["outcome"] = new JsonObject { ["outcome"] = "cancelled" },
            };
        }
        return new JsonObject
        {
            ["outcome"] = new JsonObject
            {
                ["outcome"] = "selected",
                ["optionId"] = chosenId,
            },
        };
    }

    private static string? SelectOptionId(IReadOnlyList<HarnessPermissionOption> options, HarnessPermissionChoice choice)
    {
        if (options.Count == 0) return null;
        string[] preferredKinds = choice switch
        {
            HarnessPermissionChoice.AllowAlways => ["allow_always", "allow_once"],
            HarnessPermissionChoice.AllowOnce => ["allow_once", "allow_always"],
            HarnessPermissionChoice.Deny => ["reject_once", "reject_always"],
            _ => ["reject_once"],
        };
        foreach (var kind in preferredKinds)
            if (options.FirstOrDefault(o => string.Equals(o.Kind, kind, StringComparison.OrdinalIgnoreCase)) is { } match)
                return match.OptionId;
        return choice == HarnessPermissionChoice.Deny ? null : options[0].OptionId;
    }

    private JsonObject HandleReadTextFile(JsonObject? parameters)
    {
        var path = ResolveSafeWorkspacePath(ReadString(parameters, "path"));
        if (!File.Exists(path)) throw new JsonRpcRemoteException(-32002, $"File not found: {path}");
        var lines = File.ReadAllLines(path);
        var startLine = Math.Max(1, ReadInt(parameters, "line") ?? 1);
        var limit = ReadInt(parameters, "limit");
        var slice = lines.Skip(startLine - 1);
        if (limit is > 0) slice = slice.Take(limit.Value);
        return new JsonObject { ["content"] = string.Join("\n", slice) };
    }

    private JsonObject HandleWriteTextFile(JsonObject? parameters)
    {
        var path = ResolveSafeWorkspacePath(ReadString(parameters, "path"));
        var content = ReadString(parameters, "content") ?? "";
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        File.WriteAllText(path, content);
        return new JsonObject();
    }

    private string ResolveSafeWorkspacePath(string? requestedPath)
    {
        if (string.IsNullOrWhiteSpace(requestedPath))
            throw new JsonRpcRemoteException(-32602, "path is required.");
        var full = Path.GetFullPath(Path.IsPathFullyQualified(requestedPath)
            ? requestedPath
            : Path.Combine(options.WorkingDirectory, requestedPath));
        return full;
    }

    private void HandleExited(int? exitCode, string? reason)
    {
        channel.Writer.TryWrite(new HarnessExitedEvent(exitCode, reason));
        channel.Writer.TryComplete();
    }

    private static string? ExtractContentText(JsonNode? content)
    {
        if (content is JsonObject obj && ReadString(obj, "text") is { } text) return text;
        if (content is JsonArray arr)
        {
            var parts = arr.OfType<JsonObject>().Select(o => ReadString(o, "text") ?? ExtractContentText(o["content"])).Where(s => !string.IsNullOrEmpty(s));
            var joined = string.Join("", parts);
            return joined.Length > 0 ? joined : null;
        }
        return null;
    }

    private static string? ExtractToolUpdateOutput(JsonObject update)
    {
        if (ExtractContentText(update["content"]) is { Length: > 0 } contentText) return contentText;
        if (update["rawOutput"] is JsonValue val && val.TryGetValue<string>(out var s)) return s;
        if (update["rawOutput"] is JsonNode raw) return raw.ToJsonString();
        return null;
    }

    private static string? ReadString(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? ReadInt(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;

    private static double? ReadDouble(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.TryGetValue<double>(out var n) ? n : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await rpc.DisposeAsync().ConfigureAwait(false);
        channel.Writer.TryComplete();
    }
}
