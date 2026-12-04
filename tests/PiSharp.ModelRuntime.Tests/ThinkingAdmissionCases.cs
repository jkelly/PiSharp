using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.AI;
using PiSharp.Cli.Commands;
using PiSharp.Cli.Models;
using PiSharp.Contracts;

// Issue #83 regressions: custom openai-completions models with unsupported thinking control or conflicting thinkingLevelMap
// metadata must clamp/degrade smoothly across eager, lazy, deferred, and summary transports instead of crashing the host.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> ThinkingAdmissionCases() =>
    [
        Case("thinking.completions-no-effort-with-off-null-degrades-without-crashing", CompletionsNoEffortWithOffNull),
        Case("thinking.lazy-and-deferred-transports-clamp-constrained-levels", LazyAndDeferredClamp),
        Case("thinking.all-null-map-falls-back-to-off-on-lazy-and-deferred", AllNullMapFallback),
    ];

    private static HttpResponseMessage ValidCompletionsSse(string modelId, string text) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $"data: {{\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"{modelId}\",\"choices\":[{{\"index\":0,\"delta\":{{\"role\":\"assistant\",\"content\":\"{text}\"}},\"finish_reason\":null}}]}}\n\n" +
                $"data: {{\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"{modelId}\",\"choices\":[{{\"index\":0,\"delta\":{{}},\"finish_reason\":\"stop\"}}],\"usage\":{{\"prompt_tokens\":3,\"completion_tokens\":2,\"total_tokens\":5}}}}\n\n" +
                "data: [DONE]\n\n",
                Encoding.UTF8, "text/event-stream")
        };

    private static (ModelRegistry Registry, RegistryModel Entry, FakeEndpoint Endpoint, LiveRouteRuntime Runtime) LocalCompletionsFixture(
        bool supportsReasoningEffort, JsonObject? thinkingLevelMap)
    {
        var model = new JsonObject
        {
            ["id"] = "Qwen4-35B-A3B",
            ["name"] = "Qwen4 35B-A3B (Local R9700)",
            ["api"] = "openai-completions",
            ["reasoning"] = true,
            ["input"] = new JsonArray("text"),
            ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0 },
            ["contextWindow"] = 32768,
            ["maxTokens"] = 8192,
            ["compat"] = new JsonObject { ["supportsReasoningEffort"] = supportsReasoningEffort }
        };
        if (thinkingLevelMap is not null) model["thinkingLevelMap"] = thinkingLevelMap;
        var modelsJson = new JsonObject
        {
            ["providers"] = new JsonObject
            {
                ["llama-local"] = new JsonObject
                {
                    ["baseUrl"] = "http://127.0.0.1:8080/v1",
                    ["apiKey"] = "local-key",
                    ["api"] = "openai-completions",
                    ["models"] = new JsonArray(model)
                }
            }
        }.ToJsonString();
        var root = Path.Combine(Path.GetTempPath(), "pisharp-thinking-admission-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var modelsPath = Path.Combine(root, "models.json");
        File.WriteAllText(modelsPath, modelsJson, new UTF8Encoding(false));
        var endpoint = new FakeEndpoint(_ => ValidCompletionsSse("Qwen4-35B-A3B", "local ok"));
        var runtime = new LiveRouteRuntime(Env(), () => endpoint, ModelsPath: modelsPath)
        { HomeDirectory = root };
        var registry = runtime.CreateModelRegistryAsync(CancellationToken.None).GetAwaiter().GetResult();
        var entry = registry.Find("llama-local", "Qwen4-35B-A3B") ?? throw new InvalidOperationException("Custom local model missing.");
        return (registry, entry, endpoint, runtime);
    }

    private static async Task<StreamTerminalEvent> RunTurn(IChatTransport transport, ModelDescriptor model, string? thinkingLevel)
    {
        var request = new ChatRequest(model, [new TranscriptEntry("user", JsonData.Parse("{\"role\":\"user\",\"content\":\"hello\",\"timestamp\":1}"))])
        { ThinkingLevel = thinkingLevel };
        StreamTerminalEvent? terminal = null;
        await foreach (var frame in transport.StreamAsync(request))
            if (frame is StreamTerminalEvent done) terminal = done;
        return terminal ?? throw new InvalidOperationException("Stream produced no terminal event.");
    }

    private static async Task CompletionsNoEffortWithOffNull()
    {
        var (registry, entry, endpoint, runtime) = LocalCompletionsFixture(
            supportsReasoningEffort: false,
            thinkingLevelMap: new JsonObject { ["off"] = null });
        var selection = LiveSessionSelection.FromEntry(entry, registry, null, useModelMaximum: true);
        await using var connection = selection.ConnectRoute(runtime);
        var main = connection.CreateTransport();
        Check(ThinkingLevels.GetSupported(main, selection.Model).SequenceEqual(["off"]), "Conflicting metadata should degrade to off-only control.");
        var mainTerminal = await RunTurn(main, selection.Model, "off");
        Equal(StopReason.Stop, mainTerminal.Reason, "main turn succeeded");

        var summary = connection.CreateSummaryTransport(2048, "medium");
        var summaryTerminal = await RunTurn(summary, selection.Model, "medium");
        Equal(StopReason.Stop, summaryTerminal.Reason, "thinking summary clamped and succeeded");

        var plainSummary = connection.CreateTransport(2048, summary: true, thinking: false);
        var plainTerminal = await RunTurn(plainSummary, selection.Model, "off");
        Equal(StopReason.Stop, plainTerminal.Reason, "plain summary degraded without AdmitNativeThinkingOff crash");

        var seen = endpoint.Snapshot();
        Equal(3, seen.Length, "all three requests reached the endpoint");
        foreach (var request in seen)
        {
            using var body = JsonDocument.Parse(request.Body!);
            Check(!body.RootElement.TryGetProperty("reasoning_effort", out _), "supportsReasoningEffort=false must not emit reasoning_effort.");
        }
    }

    private static async Task LazyAndDeferredClamp()
    {
        var (registry, entry, endpoint, runtime) = LocalCompletionsFixture(
            supportsReasoningEffort: false,
            thinkingLevelMap: null);
        var selection = LiveSessionSelection.FromEntry(entry, registry, null, useModelMaximum: true);

        await using (var lazy = new LazyModelTransport(entry, selection.Model, () => registry, runtime))
        {
            Check(lazy.GetSupportedThinkingLevels(selection.Model).Contains("medium"), "Lazy catalog advertises model reasoning levels before connecting.");
            var terminal = await RunTurn(lazy, selection.Model, "medium");
            Equal(StopReason.Stop, terminal.Reason, "lazy transport clamped medium to constrained off");
        }

        await using (var deferred = LiveSessionConnection.Deferred(selection, VirtualModels.SupportedThinkingLevels(entry),
            _ => ValueTask.FromResult(selection.ConnectRoute(runtime))))
        {
            var transport = deferred.CreateTransport();
            var terminal = await RunTurn(transport, selection.Model, "medium");
            Equal(StopReason.Stop, terminal.Reason, "deferred transport clamped medium to constrained off");
        }

        var seen = endpoint.Snapshot();
        Equal(2, seen.Length, "both lazy and deferred requests succeeded");
        foreach (var request in seen)
        {
            using var body = JsonDocument.Parse(request.Body!);
            Check(!body.RootElement.TryGetProperty("reasoning_effort", out _), "Clamped request must not emit reasoning_effort.");
        }
    }

    private static async Task AllNullMapFallback()
    {
        var (registry, entry, _, runtime) = LocalCompletionsFixture(
            supportsReasoningEffort: false,
            thinkingLevelMap: new JsonObject { ["off"] = null, ["minimal"] = null, ["low"] = null, ["medium"] = null, ["high"] = null });
        var selection = LiveSessionSelection.FromEntry(entry, registry, null, useModelMaximum: true);
        await using var lazy = new LazyModelTransport(entry, selection.Model, () => registry, runtime);
        Check(lazy.GetSupportedThinkingLevels(selection.Model).SequenceEqual(["off"]), "All-null map should fall back to off on lazy transport.");
        await using var deferred = LiveSessionConnection.Deferred(selection, ImmutableArray<string>.Empty,
            _ => ValueTask.FromResult(selection.ConnectRoute(runtime)));
        Check(ThinkingLevels.GetSupported(deferred.CreateTransport(), selection.Model).SequenceEqual(["off"]),
            "Empty deferred levels should fall back to off.");
    }
}
