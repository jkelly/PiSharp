// Decision 0022: ACP v2 preview + ACP v1 fallback tests with scripted mock stdio ACP servers.
using System.Text.Json.Nodes;
using PiSharp.Harnesses;
using PiSharp.Harnesses.Acp;

internal static partial class Program
{
    private static partial async Task<int> RunMockAcpServerAsync(bool v2)
    {
        string? line;
        var currentModel = "gemini-4-neon";
        while ((line = await Console.In.ReadLineAsync().ConfigureAwait(false)) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var msg = JsonNode.Parse(line) as JsonObject;
            if (msg is null) continue;
            var method = msg["method"]?.GetValue<string>();
            var id = msg["id"];
            var parameters = msg["params"] as JsonObject;

            if (method == "initialize" && id is not null)
            {
                var requested = parameters?["protocolVersion"]?.GetValue<int>() ?? 1;
                if (!v2 && requested > 1)
                {
                    await WriteAcpAsync(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id.DeepClone(),
                        ["error"] = new JsonObject { ["code"] = -32602, ["message"] = "Only ACP v1 is supported" },
                    }).ConfigureAwait(false);
                    continue;
                }
                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = v2 ? 2 : 1,
                        ["agentCapabilities"] = new JsonObject { ["loadSession"] = true },
                    },
                }).ConfigureAwait(false);
            }
            else if (method is "session/new" or "session/load" && id is not null)
            {
                var sessionId = method == "session/load"
                    ? parameters?["sessionId"]?.GetValue<string>() ?? "acp-sess-1"
                    : "acp-sess-1";
                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["sessionId"] = sessionId,
                        ["models"] = new JsonObject
                        {
                            ["currentModelId"] = currentModel,
                            ["availableModels"] = new JsonArray(
                                new JsonObject { ["modelId"] = "gemini-4-neon", ["name"] = "Gemini 4 Neon" },
                                new JsonObject { ["modelId"] = "gemini-4-carbon", ["name"] = "Gemini 4 Carbon" }),
                        },
                        ["modes"] = new JsonObject
                        {
                            ["currentModeId"] = "code",
                            ["availableModes"] = new JsonArray(
                                new JsonObject { ["id"] = "code", ["name"] = "Code" },
                                new JsonObject { ["id"] = "plan", ["name"] = "Plan" }),
                        },
                    },
                }).ConfigureAwait(false);
            }
            else if (method == "session/set_model" && id is not null)
            {
                currentModel = parameters?["modelId"]?.GetValue<string>() ?? currentModel;
                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["result"] = new JsonObject(),
                }).ConfigureAwait(false);
            }
            else if (method == "session/set_mode" && id is not null)
            {
                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["result"] = new JsonObject(),
                }).ConfigureAwait(false);
            }
            else if (method == "session/prompt" && id is not null)
            {
                var promptText = parameters?["prompt"]?[0]?["text"]?.GetValue<string>() ?? "";
                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "session/update",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = "acp-sess-1",
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "agent_thought_chunk",
                            ["content"] = new JsonObject { ["type"] = "text", ["text"] = "Thinking about ACP..." },
                        },
                    },
                }).ConfigureAwait(false);

                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "session/update",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = "acp-sess-1",
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "tool_call",
                            ["toolCallId"] = "tc-1",
                            ["title"] = "run_command",
                            ["kind"] = "execute",
                            ["rawInput"] = new JsonObject { ["command"] = "git status" },
                        },
                    },
                }).ConfigureAwait(false);

                // Ask client for permission!
                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 500,
                    ["method"] = "session/request_permission",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = "acp-sess-1",
                        ["toolCall"] = new JsonObject
                        {
                            ["toolCallId"] = "tc-1",
                            ["title"] = "run_command",
                            ["kind"] = "execute",
                            ["rawInput"] = new JsonObject { ["command"] = "git status" },
                        },
                        ["options"] = new JsonArray(
                            new JsonObject { ["optionId"] = "opt-once", ["name"] = "Allow once", ["kind"] = "allow_once" },
                            new JsonObject { ["optionId"] = "opt-deny", ["name"] = "Reject", ["kind"] = "reject_once" }),
                    },
                }).ConfigureAwait(false);

                var permLine = await Console.In.ReadLineAsync().ConfigureAwait(false);
                var permReply = permLine is null ? null : JsonNode.Parse(permLine) as JsonObject;
                var selected = permReply?["result"]?["outcome"]?["optionId"]?.GetValue<string>();
                var allowed = selected == "opt-once";

                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "session/update",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = "acp-sess-1",
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "tool_call_update",
                            ["toolCallId"] = "tc-1",
                            ["status"] = allowed ? "completed" : "failed",
                            ["rawOutput"] = allowed ? "On branch feature/desktop" : "Permission rejected",
                        },
                    },
                }).ConfigureAwait(false);

                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "session/update",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = "acp-sess-1",
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "agent_message_chunk",
                            ["content"] = new JsonObject { ["type"] = "text", ["text"] = $"[{currentModel}] {(allowed ? "OK" : "DENIED")}: {promptText}" },
                        },
                    },
                }).ConfigureAwait(false);

                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
                }).ConfigureAwait(false);
            }
        }
        return 0;
    }

    private static async Task WriteAcpAsync(JsonObject obj)
    {
        await Console.Out.WriteLineAsync(obj.ToJsonString()).ConfigureAwait(false);
        await Console.Out.FlushAsync().ConfigureAwait(false);
    }

    private static async Task<int> RunLiveAcpSmokeAsync()
    {
        var adapter = new AntigravityAcpAdapter();
        var probe = await adapter.ProbeAsync(null, CancellationToken.None).ConfigureAwait(false);
        Console.WriteLine($"Probe: available={probe.Available}, binary={probe.BinaryPath}, version={probe.Version}");
        if (!probe.Available) return 1;

        var tempDir = Path.Combine(Path.GetTempPath(), "pisharp-acp-smoke-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            await using var session = (AcpSession)await adapter.StartSessionAsync(new HarnessSessionOptions
            {
                WorkingDirectory = tempDir,
                AccessMode = "ask",
                OnPermissionRequest = (req, _) =>
                {
                    Console.WriteLine($"[Permission Request] tool={req.Tool} title={req.Title}");
                    return Task.FromResult(new HarnessPermissionResponse(HarnessPermissionChoice.Deny, "Smoke test denies tools."));
                },
            }, CancellationToken.None).ConfigureAwait(false);

            Console.WriteLine($"Session ready: protocol=v{session.NegotiatedProtocolVersion}, sessionId={session.ExternalSessionId}, activeModel={session.ActiveModelId}, models={session.AvailableModels.Count}");
            foreach (var m in session.AvailableModels.Take(10))
                Console.WriteLine($"  model: {m.Id} ({m.Name})");

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await session.SendPromptAsync("Reply with only the single word PONG and nothing else.", cts.Token).ConfigureAwait(false);

            var text = "";
            var thoughts = "";
            string? stopReason = null;
            string? error = null;
            while (await session.Events.WaitToReadAsync(cts.Token).ConfigureAwait(false))
            {
                while (session.Events.TryRead(out var ev))
                {
                    switch (ev)
                    {
                        case HarnessTextDeltaEvent d: text += d.Delta; break;
                        case HarnessThinkingDeltaEvent t: thoughts += t.Delta; break;
                        case HarnessUsageEvent u: Console.WriteLine($"[Usage] in={u.InputTokens} out={u.OutputTokens} cost=${u.CostUsd}"); break;
                        case HarnessNoticeEvent n: Console.WriteLine($"[Notice] {n.Text}"); break;
                        case HarnessTurnCompletedEvent c: stopReason = c.StopReason; error = c.Error; break;
                        case HarnessExitedEvent x: Console.WriteLine($"[Exited] code={x.ExitCode} reason={x.Reason}"); break;
                    }
                }
                if (stopReason is not null) break;
            }
            Console.WriteLine($"Reply: {text.Trim()}");
            if (thoughts.Length > 0) Console.WriteLine($"Thoughts length: {thoughts.Length} chars");
            Console.WriteLine($"StopReason: {stopReason}, Error: {error ?? "(none)"}");
            return stopReason == "end_turn" && text.Contains("PONG", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static IEnumerable<(string, Func<Task>)> AcpCases()
    {
        yield return Case("acp.parse-agy-models-output", () =>
        {
            const string sample = """
                Fetching available models...
                gemini-4-neon-high	Gemini 4 Neon (High)
                gemini-4-neon-xhigh	Gemini 4 Neon (XHigh)
                gemini-4-neon-medium	Gemini 4 Neon (Medium)
                gemini-4-neon-low	Gemini 4 Neon (Low)
                gemini-4-carbon-medium	Gemini 4 Carbon (Medium)
                gemini-4-carbon-high	Gemini 4 Carbon (High)
                gemini-pro-orchestrator-neon	Orchestrator (Neon)
                """;
            var models = AntigravityAcpAdapter.ParseModelsOutput(sample);
            Equal(3, models.Count, "grouped base model count");
            Equal("gemini-4-neon", models[0].Id, "grouped neon id");
            Equal("Gemini 4 Neon", models[0].Name, "grouped neon display name");
            Check(models[0].ThinkingLevels!.SequenceEqual(["low", "medium", "high", "xhigh"]), "neon effort levels");
            Equal("high", models[0].DefaultThinkingLevel, "neon default effort");
            Equal("gemini-4-carbon", models[1].Id, "grouped carbon id");
            Check(models[1].ThinkingLevels!.SequenceEqual(["medium", "high"]), "carbon effort levels");
            Equal("gemini-pro-orchestrator-neon", models[2].Id, "orchestrator id preserved");
            Equal(0, models[2].ThinkingLevels!.Count, "orchestrator has no effort variants");
        });

        yield return Case("acp.v2-negotiate-stream-and-approve", async () =>
        {
            var (exe, prefix) = SelfMock("acp-v2");
            var permissionRequested = false;
            await using var session = await AcpSession.StartAsync(HarnessIds.Antigravity, exe, prefix, new HarnessSessionOptions
            {
                WorkingDirectory = Path.GetTempPath(),
                ModelId = "gemini-4-carbon",
                OnPermissionRequest = (req, _) =>
                {
                    permissionRequested = true;
                    Equal("tc-1", req.CallId, "toolCallId");
                    Equal("git status", req.Arguments["command"]?.GetValue<string>(), "command arg");
                    return Task.FromResult(new HarnessPermissionResponse(HarnessPermissionChoice.AllowOnce));
                },
            }, CancellationToken.None).ConfigureAwait(false);

            Equal(2, session.NegotiatedProtocolVersion, "ACP v2 negotiated");
            Equal("acp-sess-1", session.ExternalSessionId, "sessionId");
            Equal("gemini-4-carbon", session.ActiveModelId, "model switched via session/set_model");
            Equal(2, session.AvailableModels.Count, "available models");

            await session.SendPromptAsync("check git", CancellationToken.None).ConfigureAwait(false);
            var text = "";
            var thoughts = "";
            var toolResult = "";
            var done = false;
            while (await session.Events.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                while (session.Events.TryRead(out var ev))
                {
                    switch (ev)
                    {
                        case HarnessTextDeltaEvent d: text += d.Delta; break;
                        case HarnessThinkingDeltaEvent t: thoughts += t.Delta; break;
                        case HarnessToolCompletedEvent tc: toolResult = tc.Result; break;
                        case HarnessTurnCompletedEvent c: Equal("end_turn", c.StopReason, "stopReason"); done = true; break;
                    }
                }
                if (done) break;
            }
            Check(permissionRequested, "permission callback invoked");
            Check(thoughts.Contains("ACP", StringComparison.Ordinal), "thinking captured");
            Equal("On branch feature/desktop", toolResult, "tool result");
            Equal("[gemini-4-carbon] OK: check git", text, "assistant reply");
        });

        yield return Case("acp.v1-fallback-and-deny", async () =>
        {
            var (exe, prefix) = SelfMock("acp-v1");
            await using var session = await AcpSession.StartAsync(HarnessIds.Antigravity, exe, prefix, new HarnessSessionOptions
            {
                WorkingDirectory = Path.GetTempPath(),
                OnPermissionRequest = (_, _) => Task.FromResult(new HarnessPermissionResponse(HarnessPermissionChoice.Deny, "Not allowed")),
            }, CancellationToken.None).ConfigureAwait(false);

            Equal(1, session.NegotiatedProtocolVersion, "fell back to ACP v1");
            await session.SendPromptAsync("try command", CancellationToken.None).ConfigureAwait(false);
            var text = "";
            var toolErrored = false;
            var done = false;
            while (await session.Events.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                while (session.Events.TryRead(out var ev))
                {
                    if (ev is HarnessTextDeltaEvent d) text += d.Delta;
                    if (ev is HarnessToolCompletedEvent tc) toolErrored = tc.IsError;
                    if (ev is HarnessTurnCompletedEvent) done = true;
                }
                if (done) break;
            }
            Check(toolErrored, "denied tool marked failed");
            Check(text.Contains("DENIED", StringComparison.Ordinal), "reply saw denial");
        });

        // Security review 2026-12-17 (L1): without a permission callback the ACP agent's request is rejected.
        yield return Case("acp.missing-permission-callback-rejects", async () =>
        {
            var (exe, prefix) = SelfMock("acp-v1");
            await using var session = await AcpSession.StartAsync(HarnessIds.Antigravity, exe, prefix, new HarnessSessionOptions
            {
                WorkingDirectory = Path.GetTempPath(),
            }, CancellationToken.None).ConfigureAwait(false);
            await session.SendPromptAsync("try command", CancellationToken.None).ConfigureAwait(false);
            var text = "";
            var done = false;
            while (!done && await session.Events.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
                while (session.Events.TryRead(out var ev))
                {
                    if (ev is HarnessTextDeltaEvent d) text += d.Delta;
                    if (ev is HarnessTurnCompletedEvent) done = true;
                }
            Check(text.Contains("DENIED", StringComparison.Ordinal), "no callback means reject: " + text);
        });
    }
}
