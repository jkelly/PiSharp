// Decision 0022: Codex app-server adapter tests with a scripted mock JSON-RPC stdio server.
using System.Text.Json.Nodes;
using PiSharp.Harnesses;
using PiSharp.Harnesses.Codex;

internal static partial class Program
{
    private static partial async Task<int> RunMockCodexServerAsync()
    {
        string? line;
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
                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["result"] = new JsonObject { ["userAgent"] = "codex-mock/1.0" },
                }).ConfigureAwait(false);
            }
            else if (method == "model/list" && id is not null)
            {
                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["data"] = new JsonArray(
                            new JsonObject
                            {
                                ["id"] = "gpt-6.2-sol",
                                ["displayName"] = "GPT-6.2-Sol",
                                ["hidden"] = false,
                                ["defaultReasoningEffort"] = "low",
                                ["supportedReasoningEfforts"] = new JsonArray(
                                    new JsonObject { ["reasoningEffort"] = "low" },
                                    new JsonObject { ["reasoningEffort"] = "high" },
                                    new JsonObject { ["reasoningEffort"] = "xhigh" },
                                    new JsonObject { ["reasoningEffort"] = "ultra" }),
                            },
                            new JsonObject { ["id"] = "internal-hidden", ["name"] = "Hidden", ["hidden"] = true }),
                    },
                }).ConfigureAwait(false);
            }
            else if (method is "thread/start" or "thread/resume" && id is not null)
            {
                var tid = method == "thread/resume"
                    ? parameters?["threadId"]?.GetValue<string>() ?? "cx-thread-1"
                    : "cx-thread-1";
                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["thread"] = new JsonObject { ["id"] = tid, ["model"] = parameters?["model"]?.DeepClone() ?? "gpt-5.4-codex" },
                    },
                }).ConfigureAwait(false);
            }
            else if (method == "turn/start" && id is not null)
            {
                var prompt = parameters?["input"]?[0]?["text"]?.GetValue<string>() ?? "";
                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["result"] = new JsonObject { ["turn"] = new JsonObject { ["id"] = "cx-turn-1" } },
                }).ConfigureAwait(false);

                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "item/started",
                    ["params"] = new JsonObject
                    {
                        ["item"] = new JsonObject { ["id"] = "cmd-1", ["type"] = "commandExecution", ["command"] = "dotnet --version" },
                    },
                }).ConfigureAwait(false);

                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 700,
                    ["method"] = "item/commandExecution/requestApproval",
                    ["params"] = new JsonObject
                    {
                        ["itemId"] = "cmd-1",
                        ["command"] = "dotnet --version",
                        ["reason"] = "Check SDK version",
                    },
                }).ConfigureAwait(false);

                var replyLine = await Console.In.ReadLineAsync().ConfigureAwait(false);
                var reply = replyLine is null ? null : JsonNode.Parse(replyLine) as JsonObject;
                var decision = reply?["result"]?["decision"]?.GetValue<string>();
                var accepted = decision is "accept" or "acceptForSession";

                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "item/completed",
                    ["params"] = new JsonObject
                    {
                        ["item"] = new JsonObject
                        {
                            ["id"] = "cmd-1",
                            ["type"] = "commandExecution",
                            ["status"] = accepted ? "completed" : "declined",
                            ["aggregatedOutput"] = accepted ? "10.0.400" : "Declined",
                        },
                    },
                }).ConfigureAwait(false);

                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "item/agentMessage/delta",
                    ["params"] = new JsonObject { ["delta"] = $"Codex ({decision}): {prompt}" },
                }).ConfigureAwait(false);

                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "thread/tokenUsage/updated",
                    ["params"] = new JsonObject
                    {
                        ["tokenUsage"] = new JsonObject
                        {
                            ["last"] = new JsonObject { ["inputTokens"] = 100, ["outputTokens"] = 35 },
                        },
                    },
                }).ConfigureAwait(false);

                await WriteAcpAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "turn/completed",
                    ["params"] = new JsonObject { ["turn"] = new JsonObject { ["id"] = "cx-turn-1", ["status"] = "completed" } },
                }).ConfigureAwait(false);
            }
        }
        return 0;
    }

    private static IEnumerable<(string, Func<Task>)> CodexCases()
    {
        yield return Case("codex.probe-model-list", async () =>
        {
            var (exe, prefix) = SelfMock("codex");
            var models = await CodexAppServerAdapter.ProbeModelsWithBinaryAsync(exe, prefix, CancellationToken.None).ConfigureAwait(false);
            Equal(1, models.Count, "non-hidden codex models");
            Equal("gpt-6.2-sol", models[0].Id, "codex model id");
            Equal("GPT-6.2-Sol", models[0].Name, "codex displayName");
            Equal("low", models[0].DefaultThinkingLevel, "codex defaultReasoningEffort");
            Check(models[0].ThinkingLevels!.SequenceEqual(["low", "high", "xhigh", "ultra"]), "codex supportedReasoningEfforts");
        });

        yield return Case("codex.app-server-stream-approval-and-usage", async () =>
        {
            var (exe, prefix) = SelfMock("codex");
            var approved = false;
            await using var session = await CodexAppServerSession.StartAsync(exe, prefix, new HarnessSessionOptions
            {
                WorkingDirectory = Path.GetTempPath(),
                ModelId = "gpt-5.4-codex",
                OnPermissionRequest = (req, _) =>
                {
                    approved = true;
                    Equal("bash", req.Tool, "tool");
                    Equal("dotnet --version", req.Arguments["command"]?.GetValue<string>(), "command");
                    return Task.FromResult(new HarnessPermissionResponse(HarnessPermissionChoice.AllowAlways));
                },
            }, CancellationToken.None).ConfigureAwait(false);

            Equal("cx-thread-1", session.ExternalSessionId, "codex thread id");
            await session.SendPromptAsync("check dotnet", CancellationToken.None).ConfigureAwait(false);

            var text = "";
            var tokens = 0.0;
            var done = false;
            while (await session.Events.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                while (session.Events.TryRead(out var ev))
                {
                    if (ev is HarnessTextDeltaEvent d) text += d.Delta;
                    if (ev is HarnessUsageEvent u) tokens = u.InputTokens + u.OutputTokens;
                    if (ev is HarnessTurnCompletedEvent c) { Equal("end_turn", c.StopReason, "stopReason"); done = true; }
                }
                if (done) break;
            }
            Check(approved, "approval requested");
            Equal("Codex (acceptForSession): check dotnet", text, "codex reply");
            Equal(135.0, tokens, "codex token usage");
        });
    }
}
