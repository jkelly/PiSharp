using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Agent;
using PiSharp.Cli.Commands;
using PiSharp.Cli.Interactive.Mode;
using PiSharp.Cli.Pi;
using PiSharp.Cli.Prompts;
using PiSharp.CodingAgent.Configuration;
using PiSharp.CodingAgent.Diagnostics;

// Issue #83 regressions: custom openai-completions local models with unsupported thinking metadata must not crash the
// interactive harness, startup RpcHostFailed/host errors must flush diagnostics to stderr, and Pi-entry RpcHostFailed
// errors must persist a crash record for /bug instead of reporting Crashes: 0.
internal static class Issue83HostResilienceCases
{
    public static IEnumerable<(string Id, Func<Task> Run)> All() =>
    [
        ("issue83.custom-completions-unsupported-thinking-does-not-crash-harness", CustomCompletionsDoesNotCrashHarness),
        ("issue83.interactive-startup-failure-flushes-diagnostics-and-records-crash", StartupFailureFlushesDiagnosticsAndRecordsCrash),
    ];

    private static HttpResponseMessage CompletionsSse(string modelId, string text) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $"data: {{\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"{modelId}\",\"choices\":[{{\"index\":0,\"delta\":{{\"role\":\"assistant\",\"content\":\"{text}\"}},\"finish_reason\":null}}]}}\n\n" +
                $"data: {{\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"{modelId}\",\"choices\":[{{\"index\":0,\"delta\":{{}},\"finish_reason\":\"stop\"}}],\"usage\":{{\"prompt_tokens\":3,\"completion_tokens\":2,\"total_tokens\":5}}}}\n\n" +
                "data: [DONE]\n\n",
                Encoding.UTF8, "text/event-stream")
        };

    private static async Task CustomCompletionsDoesNotCrashHarness()
    {
        await using var harness = new InteractiveHarness("issue83-local-model");
        var modelsJson = new JsonObject
        {
            ["providers"] = new JsonObject
            {
                ["llama-local"] = new JsonObject
                {
                    ["baseUrl"] = "http://127.0.0.1:8080/v1",
                    ["apiKey"] = "local-key",
                    ["api"] = "openai-completions",
                    ["models"] = new JsonArray(new JsonObject
                    {
                        ["id"] = "Qwen4-35B-A3B",
                        ["name"] = "Qwen4 35B-A3B (Local R9700)",
                        ["api"] = "openai-completions",
                        ["reasoning"] = true,
                        ["input"] = new JsonArray("text"),
                        ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0 },
                        ["contextWindow"] = 32768,
                        ["maxTokens"] = 8192,
                        ["compat"] = new JsonObject { ["supportsReasoningEffort"] = false },
                        ["thinkingLevelMap"] = new JsonObject { ["off"] = null }
                    })
                }
            }
        }.ToJsonString();
        harness.Write(Path.Combine(harness.AgentDir, "models.json"), modelsJson);
        harness.Write(Path.Combine(harness.AgentDir, "settings.json"), "{\"defaultThinkingLevel\":\"medium\"}");
        harness.Respond = (_, _) => CompletionsSse("Qwen4-35B-A3B", "Local Qwen replied cleanly.");

        harness.Start("--provider", "llama-local", "--model", "Qwen4-35B-A3B", "--thinking", "medium");
        await harness.WaitFor("Qwen4-35B-A3B");
        await harness.Submit("hello local model");
        await harness.WaitFor("Local Qwen replied cleanly.");
        var exit = await harness.Quit();

        Expect.Equal(0, exit, "interactive harness exited cleanly");
        Expect.Equal("", harness.Stderr.ToString(), "no RpcHostFailed or error diagnostics on stderr");
        Expect.Equal(0, CrashLog.ReadCrashLog(CrashLog.CrashLogPath(harness.AgentDir)).Count, "no crash recorded");
        Expect.Equal(1, harness.Requests.Count, "one completions request was sent");
        using var payload = JsonDocument.Parse(harness.Requests[0]);
        Expect.Check(!payload.RootElement.TryGetProperty("reasoning_effort", out _), "supportsReasoningEffort=false did not emit reasoning_effort");
    }

    private static async Task StartupFailureFlushesDiagnosticsAndRecordsCrash()
    {
        using var dir = new Expect.TempDir();
        var home = Path.Combine(dir.Path, "home");
        var agentDir = Path.Combine(home, ".pi", "agent");
        var cwd = Path.Combine(dir.Path, "project");
        Directory.CreateDirectory(agentDir);
        Directory.CreateDirectory(cwd);
        var sessionPath = Path.Combine(agentDir, "sessions", "broken.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(sessionPath)!);
        // A directory at the session file path triggers an unexpected IO/UnauthorizedAccess failure during startup
        // inside RpcSessionCommand, exercising both InteractiveModeHost's early-exit stderr flush and CrashLog recording.
        Directory.CreateDirectory(sessionPath);

        var runtime = new LiveSessionRuntime(name => name == "ANTHROPIC_API_KEY" ? "sk-test-key" : null,
            () => new HttpClientHandler(), Path.Combine(agentDir, "auth.json"), ModelsPath: Path.Combine(agentDir, "models.json"));
        var startup = new InteractiveStartup(agentDir, home, cwd, Path.GetDirectoryName(sessionPath), true, new PiResources(), true, "open");
        var options = new PiEntryOptions
        {
            ToolPolicy = PiToolPolicy.Explicit,
            Settings = new StartupSettingsSnapshot(PiSharp.Contracts.JsonData.Parse("{}"), AgentPendingInputMode.OneAtATime, AgentPendingInputMode.OneAtATime, []),
            SystemPrompt = new OriginalSystemPromptAdmission { CustomPrompt = "test" },
            Selection = LiveSessionSelection.Unselected(),
            LiveRuntime = runtime,
            ExtensionMode = "tui",
            Interactive = startup
        };

        var terminal = new VirtualTerminal(80, 24);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        int exit;
        using (options.Enter())
        {
            exit = await InteractiveModeHost.RunAsync(
                ["session", "terminal", "--session", sessionPath, "--workspace", cwd, "--live", "--session-mode", "open"],
                options, null, new McpBinding(), stdout, stderr, cts.Token,
                loop => new PiSharp.Tui.Pi.ProcessTerminal(loop, terminal, _ => null));
        }

        Expect.Check(exit != 0, "startup failure exited non-zero");
        var errText = stderr.ToString();
        Expect.Check(errText.Contains("\"code\":\"RpcHostFailed\"", StringComparison.Ordinal),
            "InteractiveModeHost flushed startup RpcHostFailed diagnostic to stderr: " + errText);
        var crashes = CrashLog.ReadCrashLog(CrashLog.CrashLogPath(agentDir));
        Expect.Equal(1, crashes.Count, "RpcHostFailed recorded a crash entry for /bug");
        Expect.Equal(CrashRecord.FatalError, crashes[0].Kind, "recorded as fatal_error");
    }
}
