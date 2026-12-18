// Decision 0022: Claude CLI bidirectional stream-json NDJSON adapter tests.
using System.Text.Json.Nodes;
using PiSharp.Harnesses;
using PiSharp.Harnesses.Claude;

internal static partial class Program
{
    private static partial async Task<int> RunMockClaudeServerAsync(string[] extraArgs)
    {
        await WriteAcpAsync(new JsonObject
        {
            ["type"] = "system",
            ["subtype"] = "init",
            ["session_id"] = "cl-sess-42",
            ["model"] = "claude-sonnet-4-6",
        }).ConfigureAwait(false);

        string? line;
        while ((line = await Console.In.ReadLineAsync().ConfigureAwait(false)) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var msg = JsonNode.Parse(line) as JsonObject;
            if (msg is null) continue;
            if (msg["type"]?.GetValue<string>() == "control_request" && msg["request"]?["subtype"]?.GetValue<string>() == "initialize")
            {
                await WriteAcpAsync(new JsonObject
                {
                    ["type"] = "control_response",
                    ["response"] = new JsonObject
                    {
                        ["subtype"] = "success",
                        ["request_id"] = msg["request_id"]!.DeepClone(),
                        ["response"] = new JsonObject
                        {
                            ["models"] = new JsonArray(
                                new JsonObject
                                {
                                    ["value"] = "opus",
                                    ["displayName"] = "Claude Opus 5.5",
                                    ["supportsEffort"] = true,
                                    ["supportsThinkingOff"] = false,
                                    ["supportedEffortLevels"] = new JsonArray("low", "medium", "high", "xhigh", "max"),
                                    ["supportsAdaptiveThinking"] = true,
                                },
                                new JsonObject
                                {
                                    ["value"] = "sonnet",
                                    ["displayName"] = "Claude Sonnet 5.5",
                                    ["supportsEffort"] = true,
                                    ["supportsThinkingOff"] = true,
                                    ["supportedEffortLevels"] = new JsonArray("low", "medium", "high"),
                                    ["supportsAdaptiveThinking"] = true,
                                }),
                        },
                    },
                }).ConfigureAwait(false);
            }
            else if (msg["type"]?.GetValue<string>() == "user")
            {
                var content = msg["message"]?["content"]?.GetValue<string>() ?? "";

                await WriteAcpAsync(new JsonObject
                {
                    ["type"] = "control_request",
                    ["request_id"] = "perm-1",
                    ["request"] = new JsonObject
                    {
                        ["subtype"] = "can_use_tool",
                        ["tool_name"] = "Bash",
                        ["tool_use_id"] = "tu-1",
                        ["input"] = new JsonObject { ["command"] = "git diff" },
                    },
                }).ConfigureAwait(false);

                var ctrlLine = await Console.In.ReadLineAsync().ConfigureAwait(false);
                var ctrl = ctrlLine is null ? null : JsonNode.Parse(ctrlLine) as JsonObject;
                var behavior = ctrl?["response"]?["response"]?["behavior"]?.GetValue<string>() ?? "deny";

                await WriteAcpAsync(new JsonObject
                {
                    ["type"] = "assistant",
                    ["message"] = new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "tool_use",
                            ["id"] = "tu-1",
                            ["name"] = "Bash",
                            ["input"] = new JsonObject { ["command"] = "git diff" },
                        }),
                    },
                }).ConfigureAwait(false);

                await WriteAcpAsync(new JsonObject
                {
                    ["type"] = "user",
                    ["message"] = new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "tool_result",
                            ["tool_use_id"] = "tu-1",
                            ["content"] = behavior == "allow" ? "diff clean" : "denied",
                            ["is_error"] = behavior != "allow",
                        }),
                    },
                }).ConfigureAwait(false);

                await WriteAcpAsync(new JsonObject
                {
                    ["type"] = "stream_event",
                    ["event"] = new JsonObject
                    {
                        ["type"] = "content_block_delta",
                        ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = $"Claude ({behavior}): {content}" },
                    },
                }).ConfigureAwait(false);

                await WriteAcpAsync(new JsonObject
                {
                    ["type"] = "result",
                    ["subtype"] = "success",
                    ["is_error"] = false,
                    ["total_cost_usd"] = 0.012,
                    ["usage"] = new JsonObject { ["input_tokens"] = 80, ["output_tokens"] = 20 },
                }).ConfigureAwait(false);
            }
        }
        return 0;
    }

    private static IEnumerable<(string, Func<Task>)> ClaudeCases()
    {
        yield return Case("claude.probe-initialize-models", async () =>
        {
            var (exe, prefix) = SelfMock("claude");
            var models = await ClaudeCliAdapter.ProbeModelsWithBinaryAsync(exe, prefix, CancellationToken.None).ConfigureAwait(false);
            Equal(2, models.Count, "claude models from initialize");
            Equal("opus", models[0].Id, "first claude model id");
            Equal("Claude Opus 5.5", models[0].Name, "first claude model name");
            Check(models[0].ThinkingLevels!.SequenceEqual(["low", "medium", "high", "xhigh", "max"]), "opus effort levels");
            Check(models[1].ThinkingLevels!.SequenceEqual(["off", "low", "medium", "high"]), "sonnet prepends off when supportsThinkingOff");

            var args = ClaudeCliAdapter.BuildArguments(new HarnessSessionOptions { WorkingDirectory = ".", ModelId = "opus", ThinkingLevel = "xhigh" });
            Check(args.Contains("--effort") && args.Contains("xhigh"), "BuildArguments passes --effort xhigh");
            Check(args.Contains("--permission-prompt-tool") && args.Contains("stdio"), "BuildArguments passes --permission-prompt-tool stdio in ask mode");

            var planArgs = ClaudeCliAdapter.BuildArguments(new HarnessSessionOptions { WorkingDirectory = ".", PlanMode = true, AccessMode = "ask" });
            Check(planArgs.Contains("--permission-prompt-tool") && planArgs.Contains("stdio"), "BuildArguments passes --permission-prompt-tool stdio in plan mode");
            Check(planArgs.Contains("--permission-mode") && planArgs.Contains("plan"), "BuildArguments passes --permission-mode plan");

            var autoArgs = ClaudeCliAdapter.BuildArguments(new HarnessSessionOptions { WorkingDirectory = ".", PlanMode = false, AccessMode = "auto" });
            Check(autoArgs.Contains("--permission-prompt-tool") && autoArgs.Contains("stdio"), "BuildArguments passes --permission-prompt-tool stdio in auto mode");
            Check(autoArgs.Contains("--permission-mode") && autoArgs.Contains("bypassPermissions"), "BuildArguments passes --permission-mode bypassPermissions");
        });

        yield return Case("claude.stream-json-permission-and-result", async () =>
        {
            var (exe, prefix) = SelfMock("claude");
            var asked = false;
            await using var session = ClaudeCliSession.Start(exe, prefix, new HarnessSessionOptions
            {
                WorkingDirectory = Path.GetTempPath(),
                OnPermissionRequest = (req, _) =>
                {
                    asked = true;
                    Equal("Bash", req.Tool, "claude tool");
                    Equal("git diff", req.Arguments["command"]?.GetValue<string>(), "claude command");
                    return Task.FromResult(new HarnessPermissionResponse(HarnessPermissionChoice.AllowOnce));
                },
            });

            await session.SendPromptAsync("inspect diff", CancellationToken.None).ConfigureAwait(false);
            var text = "";
            var cost = 0.0;
            var toolDone = "";
            var done = false;
            while (await session.Events.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                while (session.Events.TryRead(out var ev))
                {
                    if (ev is HarnessTextDeltaEvent d) text += d.Delta;
                    if (ev is HarnessToolCompletedEvent tc) toolDone = tc.Result;
                    if (ev is HarnessUsageEvent u) cost = u.CostUsd;
                    if (ev is HarnessTurnCompletedEvent c) { Equal("end_turn", c.StopReason, "stopReason"); done = true; }
                }
                if (done) break;
            }
            Check(asked, "permission requested");
            Equal("cl-sess-42", session.ExternalSessionId, "claude session_id");
            Equal("diff clean", toolDone, "tool result");
            Equal("Claude (allow): inspect diff", text, "claude reply");
            Equal(0.012, cost, "claude cost");
        });

        // Security review 2026-12-17 (L1): a session without a permission callback denies, it no longer allows.
        yield return Case("claude.missing-permission-callback-denies", async () =>
        {
            var (exe, prefix) = SelfMock("claude");
            await using var session = ClaudeCliSession.Start(exe, prefix, new HarnessSessionOptions { WorkingDirectory = Path.GetTempPath() });
            await session.SendPromptAsync("inspect diff", CancellationToken.None).ConfigureAwait(false);
            var text = "";
            var done = false;
            while (!done && await session.Events.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
                while (session.Events.TryRead(out var ev))
                {
                    if (ev is HarnessTextDeltaEvent d) text += d.Delta;
                    if (ev is HarnessTurnCompletedEvent) done = true;
                }
            Equal("Claude (deny): inspect diff", text, "no callback means deny");
        });
    }
}
