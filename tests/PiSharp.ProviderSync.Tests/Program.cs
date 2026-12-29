using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using PiSharp.AI;
using PiSharp.AI.Authentication;
using PiSharp.AI.Catalogs;
using PiSharp.AI.Protocols.AnthropicMessages;
using PiSharp.AI.Protocols.AzureResponses;
using PiSharp.AI.Protocols.GoogleGenerativeAI;
using PiSharp.AI.Protocols.MistralConversations;
using PiSharp.AI.Protocols.OpenAICompletions;
using PiSharp.AI.Protocols.OpenAIResponses;
using PiSharp.AI.Providers;
using PiSharp.CodingAgent;
using PiSharp.CodingAgent.Configuration;
using PiSharp.Contracts;

// Authored expectations derived by reading Pi v1.2.0 source text, synced to Pi v1.5.0 under decision 0013 (the report's sourceSha;
// v1.5.0 replaced utils/pi-user-agent.ts with utils/identity.ts and the shards are pi-ai@1.5.0's):
// api/anthropic-messages.ts, api/constrained-sampling.ts, api/simple-options.ts, api/openai-completions.ts,
// api/openai-responses.ts, api/azure-openai-responses.ts, providers/azure.ts, env-api-keys.ts, utils/retry.ts,
// utils/provider-retry.ts, utils/overflow.ts, api/mistral-conversations.ts, utils/estimate.ts, utils/pi-user-agent.ts,
// api/openai-responses-shared.ts, utils/transcript.ts, models.ts and the @earendil-works/pi-ai@1.2.0 catalog shards (expectations first read at v1.1.0 and re-verified). Nothing here executes upstream code or is an upstream capture;
// no network, provider or credential is used.
internal static partial class Program
{
    private const string SourceSha = "f9a26365568127461c47a07a37dcb42c140a3ac5";
    private const string Key = "inert-provider-sync-key";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static int bodyComparisons;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length != 0 && (args.Length != 2 || args[0] != "--report")) throw new ArgumentException("Use [--report <fresh path>].");
        var cases = new (string Id, Func<Task> Run)[]
        {
            ("anthropic.inline-tools-full-requests-across-add-redefine-remove", AnthropicInlineTools),
            ("anthropic.strict-rejected-keywords-send-non-strict", AnthropicStrictKeywords),
            ("anthropic.strict-tool-limit-rejection-retries-preferred-tools-non-strict", AnthropicStrictFallbackRetries),
            ("anthropic.strict-tool-fallback-native-and-resolved-routes-and-inline-additions", AnthropicStrictFallbackRoutes),
            ("anthropic.strict-tool-fallback-refusals-second-rejection-hooks-cancellation-and-sse-errors", AnthropicStrictFallbackRefusals),
            ("anthropic.strict-tool-fallback-every-prepared-request-variant", AnthropicStrictFallbackPreparedVariants),
            ("strict-session.bounded-insertion-order-cleanup-and-concurrency", StrictSessionCachePolicy),
            ("strict-session.key-authenticated-and-prepared-requests-persist", StrictSessionPersistence),
            ("strict-session.failed-fallback-still-persists", StrictSessionFailedRetryPersists),
            ("strict-session.anthropic-bedrock-share-state", StrictSessionSharedWithBedrock),
            ("strict-session.refusals-hooks-and-cancellation-do-not-persist", StrictSessionRefusalsDoNotPersist),
            ("cache.provider-route-retention-and-summary-override", ProviderRouteCacheRetention),
            ("anthropic.catalog-released-fable-wire-capabilities", AnthropicReleasedCatalogBindings),
            ("anthropic.catalog-explicit-overrides-and-raw-defaults", AnthropicCatalogOverridesAndDefaults),
            ("anthropic.catalog-other-provider-isolation", AnthropicCatalogGatewayIsolation),
            ("anthropic.catalog-optional-flags-and-affinity", AnthropicCatalogOptionalCapabilities),
            ("anthropic.mid-effort-catalog-models-construct-on-key-and-resolved-routes", MidEffortModelsConstruct),
            ("anthropic.mid-effort-sonnet-5-5-every-level-full-requests-oauth-and-simple", MidEffortSonnetEveryLevel),
            ("anthropic.mid-effort-multi-turn-replay-preserves-per-turn-effort", MidEffortReplay),
            ("anthropic.mid-effort-input-transformations-diagnostic", MidEffortInputTransformations),
            ("anthropic.input-transformations-unchecked-entries-and-completion-clock", AnthropicInputTransformationsUnchecked),
            ("anthropic.unmanaged-fable-5-and-budget-sonnet-4-5-unchanged", UnmanagedAnthropicModelsUnchanged),
            ("sync1100.anthropic-oauth-claude-code-tool-names-opt-out", Sync1100OAuthClaudeCodeToolNames),
            ("tiers.names-and-mappings", ServiceTierNames),
            ("tiers.completions-service-tier-per-request-and-configured", ServiceTierCompletions),
            ("tiers.responses-service-tier-per-request", ServiceTierResponses),
            ("tiers.anthropic-service-tier-and-fast-mode", ServiceTierAnthropic),
            ("tiers.google-service-tier", ServiceTierGoogle),
            ("sampling.completions-model-level-request-precedence", CompletionsSampling),
            ("sampling.responses-model-level-request-precedence-and-metadata-binding", ResponsesSampling),
            ("sampling.azure-responses-level-precedence", AzureSampling),
            ("azure.provider-rename-environment-and-legacy-provider-id", AzureRename),
            ("azure.foundry-chat-completions-endpoint-deployment-auth-and-full-bodies", AzureFoundryCompletions),
            ("retry.busy-capacity-and-stream-cancel-classification", RetryClassification),
            ("retry.zai-cn-overflow-classification", OverflowClassification),
            ("retry.mistral-finish-reason-error-is-retryable", MistralFinishError),
            ("retry.completions-unusable-delays-backoff-and-no-retry-statuses", CompletionsBackoff),
            ("retry.google-unusable-delays-backoff-and-no-retry-statuses", GoogleBackoff),
            ("estimate.request-estimators-use-three-and-a-half-chars-per-token", TokenEstimates),
            ("google.user-agent-retained-with-header-precedence", GoogleUserAgent),
            ("catalog.pi-ai-1.1.0-shards-hashes-and-additions", Catalog),
            ("responses.ctc-replay-same-provider-and-streamed-grammar-call", ResponsesCtcSameProvider),
            ("responses.ctc-replay-cross-provider", ResponsesCtcCrossProvider),
            ("responses.ctc-replay-grammar-then-function-call-and-support-switch", ResponsesCtcMixed),
            ("pricing.prompt-length-tier-anthropic-haiku-5-5-catalog-boundaries", AnthropicPromptLengthPricing),
            ("pricing.prompt-length-tier-completions-responses-google-mistral-boundaries", SharedPromptLengthPricing),
            ("errors.status-error-texts-completions-responses-anthropic-google", ProviderStatusErrorTexts),
            ("errors.in-stream-error-texts-completions-anthropic", ProviderStreamErrorTexts),
            ("errors.pi-messages-diagnostic-body-truncation-ellipsis", PiMessagesDiagnosticBodyTruncation),
            ("tool-arguments.parse-streaming-json-matches-pi-ai-goldens", StreamingJsonGoldens),
            ("tool-arguments.anthropic-finalizes-with-parse-streaming-json", AnthropicFinalArguments),
            ("tool-arguments.completions-finalizes-with-parse-streaming-json", CompletionsFinalArguments),
            ("tool-arguments.responses-finalizes-item-or-partial-arguments", ResponsesFinalArguments),
            ("tool-arguments.mistral-fragments-and-non-string-arguments", MistralFinalArguments),
            ("tool-arguments.google-args-of-any-json-kind", GoogleFinalArguments),
            ("tool-arguments.pi-messages-object-assign-of-any-arguments", PiMessagesFinalArguments),
            ("tool-identity.anthropic-empty-id-and-name-kept", AnthropicNamelessToolCalls),
            ("tool-identity.completions-id-less-and-nameless-calls-kept", CompletionsNamelessToolCalls),
            ("tool-identity.responses-template-id-and-empty-name-kept", ResponsesNamelessToolCalls),
            ("tool-identity.google-and-vertex-nameless-calls-pushed", GoogleNamelessToolCalls),
            ("tool-identity.mistral-empty-name-kept-and-id-derived", MistralNamelessToolCalls),
            ("tool-identity.pi-messages-empty-identities-kept", PiMessagesNamelessToolCalls),
            ("tool-identity.nameless-calls-and-results-replayed-per-api", NamelessToolCallReplays),
            ("errors.in-stream-error-texts-google-and-vertex", GoogleStreamErrorTexts),
            ("google.wire-body-matches-genai-for-gemini-and-vertex", GoogleWireBodies)
        };
        cases = [.. cases, .. Sync150Cases];
        cases = [.. cases, .. Sync150StreamCases()];
        cases = [.. cases, .. Sync150CatalogCases()];
        cases = [.. cases, .. Sync160ProviderCases];
        cases = [.. cases, .. Sync190ProviderCases()];
        cases = [.. cases, .. TransportRetryClassificationCases, .. Sync1120ProviderCases];
        var results = new List<object>(); var failures = 0;
        foreach (var test in cases)
        {
            try { await test.Run().WaitAsync(TimeSpan.FromSeconds(60)); results.Add(new { test.Id, status = "PASS_AUTHORED_NATIVE_ONLY" }); }
            catch (Exception error) { failures++; results.Add(new { test.Id, status = "FAIL", failure = error.ToString() }); }
        }
        var report = new { suite = "provider-sync-1.1.0", sourceSha = SourceSha, status = "AUTHORED NATIVE; NOT UPSTREAM CAPTURES", failures,
            bodyComparisons, genuineSourceCasesCaptured = 0, results };
        if (args.Length == 2)
        {
            await using var file = new FileStream(args[1], FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            await JsonSerializer.SerializeAsync(file, report, new JsonSerializerOptions { WriteIndented = true });
        }
        else Console.WriteLine(JsonSerializer.Serialize(report));
        return failures == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- 1. Anthropic inline tools and strict keywords

    private static readonly ModelDescriptor Haiku = new("fixture-haiku", "anthropic-messages", "anthropic");
    private const string Cache = ""","cache_control":{"type":"ephemeral"}""";
    private const string Placeholder = """{"name":"__pi_deferred_placeholder__","description":"Reserved placeholder. Never available. Never call this.","input_schema":{"type":"object","properties":{},"required":[]},"defer_loading":true}""";

    private static async Task AnthropicInlineTools()
    {
        var sys0 = Entry("""{"role":"system","content":"Base","toolsAdded":[{"name":"read","description":"Read a file","parameters":{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}}],"timestamp":0}""");
        var u1 = Entry("""{"role":"user","content":"one","timestamp":1}""");
        var a1 = AnthropicAssistant(StopReason.ToolUse, new ToolCallContent("call-1", "read", JsonData.Parse("""{"path":"a.txt"}""")));
        var r1 = Entry("""{"role":"toolResult","toolCallId":"call-1","toolName":"read","content":[{"type":"text","text":"done"}],"isError":false,"timestamp":3}""");
        var s1 = Entry("""{"role":"system","toolsAdded":[{"name":"write","description":"Write a file","parameters":{"type":"object","properties":{"path":{"type":"string"},"text":{"type":"string"}},"required":["path","text"]}}],"timestamp":4}""");
        var u2 = Entry("""{"role":"user","content":"two","timestamp":5}""");
        var a2 = AnthropicAssistant(StopReason.Stop, new TextContent("ok"));
        var s2 = Entry("""{"role":"system","toolsRemoved":[{"name":"write"}],"toolsAdded":[{"name":"write","description":"Write a file (v2)","parameters":{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}}],"timestamp":7}""");
        var u3 = Entry("""{"role":"user","content":"three","timestamp":8}""");
        var a3 = AnthropicAssistant(StopReason.Stop, new TextContent("ok2"));
        var s3 = Entry("""{"role":"system","toolsRemoved":[{"name":"write"}],"timestamp":10}""");
        var u4 = Entry("""{"role":"user","content":"four","timestamp":11}""");

        const string tools = "\"tools\":[" + """{"name":"read","description":"Read a file","input_schema":{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]},"eager_input_streaming":true""" + Cache + "}," + Placeholder + "]";
        const string system = "\"system\":[{\"type\":\"text\",\"text\":\"Base\"" + Cache + "}]";
        const string writeV1 = """{"name":"write","description":"Write a file","input_schema":{"type":"object","properties":{"path":{"type":"string"},"text":{"type":"string"}},"required":["path","text"]},"eager_input_streaming":true}""";
        const string writeV2 = """{"name":"write","description":"Write a file (v2)","input_schema":{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]},"eager_input_streaming":true}""";
        static string Addition(string definition, bool cached) => """{"type":"tool_addition","tool":{"type":"tool_definition","definition":""" + definition + "}" + (cached ? Cache : "") + "}";
        static string Body(params string[] messages) => """{"model":"fixture-haiku","messages":[""" + string.Join(",", messages) + """],"max_tokens":256,"stream":true,""" + system + "," + tools + "}";
        const string mu1 = """{"role":"user","content":"one"}""";
        const string ma1 = """{"role":"assistant","content":[{"type":"tool_use","id":"call-1","name":"read","input":{"path":"a.txt"}}]}""";
        const string mr1 = """{"role":"user","content":[{"type":"tool_result","tool_use_id":"call-1","content":"done","is_error":false}]}""";
        const string mu2 = """{"role":"user","content":"two"}""";
        const string ma2 = """{"role":"assistant","content":[{"type":"text","text":"ok"}]}""";
        const string mu3 = """{"role":"user","content":"three"}""";
        const string ma3 = """{"role":"assistant","content":[{"type":"text","text":"ok2"}]}""";
        const string mu4 = """{"role":"user","content":"four"}""";
        static string System(string blocks) => """{"role":"system","content":[""" + blocks + "]}";

        var turns = new (TranscriptEntry[] Messages, string Expected)[]
        {
            ([sys0, u1], Body("{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"one\"" + Cache + "}]}")),
            // Addition: the later tool is defined by value; the request-level tool list does not change.
            ([sys0, u1, a1, r1, s1, u2], Body(mu1, ma1, mr1, mu2, System(Addition(writeV1, true)))),
            // Redefinition under the same name: no tool_removal and no fallback to a resent tool list.
            ([sys0, u1, a1, r1, s1, u2, a2, s2, u3], Body(mu1, ma1, mr1, mu2, System(Addition(writeV1, false)), ma2, mu3, System(Addition(writeV2, true)))),
            // Removal stays a tool_reference.
            ([sys0, u1, a1, r1, s1, u2, a2, s2, u3, a3, s3, u4], Body(mu1, ma1, mr1, mu2, System(Addition(writeV1, false)), ma2, mu3, System(Addition(writeV2, false)), ma3, mu4,
                System("""{"type":"tool_removal","tool":{"type":"tool_reference","name":"write"}""" + Cache + "}")))
        };
        var options = new AnthropicMessagesRequestOptions(256, SupportsMidConversationSystemMessages: true, SupportsMidConversationToolChanges: true);
        var factory = new AnthropicMessagesKeyAuthRequestFactory(new("https://anthropic.invalid"), Haiku, options);
        foreach (var (messages, expected) in turns)
        {
            using var request = factory.Create(new(Haiku, messages.ToImmutableArray(), 1), Key);
            BodyEqual(expected, await request.Content!.ReadAsStringAsync());
            Equal("inline-tools-2026-09-15", request.Headers.GetValues("anthropic-beta").Single());
        }
        // Without the tool-change capability the same redefinition history is sent as the current static list (Pi fallback).
        var fallback = new AnthropicMessagesRequestProjector(options with { SupportsMidConversationToolChanges = false })
            .Project(new(Haiku, turns[2].Messages.ToImmutableArray(), 1)).Value;
        Equal("""[{"name":"read","description":"Read a file","input_schema":{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]},"eager_input_streaming":true},{"name":"write","description":"Write a file (v2)","input_schema":{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]},"eager_input_streaming":true,"cache_control":{"type":"ephemeral"}}]""",
            fallback.GetProperty("tools").GetRawText());
        Check(!fallback.TryGetProperty("betas", out _), "Fallback enabled the inline tools beta.");
    }

    private static Task AnthropicStrictKeywords()
    {
        var projector = new AnthropicMessagesRequestProjector(new(128, SupportsStrictTools: true, CacheRetention: AnthropicCacheRetention.None));
        string Tool(string name, string parameters, string strict = "prefer") => projector.Project(new(Haiku, [Entry(
            "{\"role\":\"system\",\"content\":\"\",\"toolsAdded\":[{\"name\":\"" + name + "\",\"description\":\"D\",\"parameters\":" + parameters +
            ",\"constrainedSampling\":{\"type\":\"json_schema\",\"strict\":\"" + strict + "\"}}]}")], 1)).Value.GetProperty("tools")[0].GetRawText();
        string Legacy(string name, string properties, string required = "[]") =>
            "{\"name\":\"" + name + "\",\"description\":\"D\",\"input_schema\":{\"type\":\"object\",\"properties\":" + properties + ",\"required\":" + required + "},\"eager_input_streaming\":true}";
        // Rejected keyword values: prefer falls back to non-strict, require fails before any request exists.
        const string minimum = """{"type":"object","properties":{"n":{"type":"integer","minimum":1}},"required":["n"]}""";
        BodyEqual(Legacy("a", """{"n":{"type":"integer","minimum":1}}""", """["n"]"""), Tool("a", minimum));
        ThrowsAnthropic(AnthropicRequestFailure.UnsupportedStrictSchema, () => Tool("a", minimum, "require"));
        const string nestedMaximum = """{"type":"object","properties":{"m":{"type":"array","items":{"type":"object","properties":{"k":{"type":"integer","maximum":3}},"required":["k"]}}},"required":["m"]}""";
        BodyEqual(Legacy("b", """{"m":{"type":"array","items":{"type":"object","properties":{"k":{"type":"integer","maximum":3}},"required":["k"]}}}""", """["m"]"""), Tool("b", nestedMaximum));
        BodyEqual(Legacy("c", """{"v":{"anyOf":[{"type":"string","format":"regex"},{"type":"null"}]}}"""),
            Tool("c", """{"type":"object","properties":{"v":{"anyOf":[{"type":"string","format":"regex"},{"type":"null"}]}}}"""));
        BodyEqual(Legacy("d", """{"list":{"type":"array","items":{"type":"integer"},"minItems":2}}""", """["list"]"""),
            Tool("d", """{"type":"object","properties":{"list":{"type":"array","items":{"type":"integer"},"minItems":2}},"required":["list"]}"""));
        // Accepted values stay strict: minItems 0/1, listed formats, and property names that merely spell a keyword.
        BodyEqual("""{"name":"e","description":"D","input_schema":{"type":"object","properties":{"tags":{"type":"array","items":{"type":"string","format":"email"},"minItems":1}},"required":["tags"],"additionalProperties":false},"eager_input_streaming":true,"strict":true}""",
            Tool("e", """{"type":"object","properties":{"tags":{"type":"array","items":{"type":"string","format":"email"},"minItems":1}},"required":["tags"]}""", "require"));
        BodyEqual("""{"name":"f","description":"D","input_schema":{"type":"object","properties":{"minimum":{"type":"number"},"format":{"anyOf":[{"type":"string"},{"type":"null"}]}},"required":["minimum","format"],"additionalProperties":false},"eager_input_streaming":true,"strict":true}""",
            Tool("f", """{"type":"object","properties":{"minimum":{"type":"number"},"format":{"type":"string"}},"required":["minimum"]}"""));
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- 2. samplingParamsByThinkingLevel

    private const string ByLevel = ""","samplingParams":{"temperature":0.7,"top_p":0.9},"samplingParamsByThinkingLevel":{"off":{"temperature":0.2},"high":{"temperature":1,"top_k":40},"minimal":null}""";
    private static TranscriptEntry Ask => Entry("""{"role":"user","content":"ask","timestamp":1}""");

    private static async Task CompletionsSampling()
    {
        var model = new ModelDescriptor("sampling-model", "openai-completions", "fixture");
        var endpoint = new Uri("https://completions.invalid/v1/chat/completions");
        string Metadata(bool reasoning, string levels = ByLevel) => """{"id":"sampling-model","name":"Sampling","api":"openai-completions","provider":"fixture","baseUrl":"https://completions.invalid/v1","reasoning":""" +
            (reasoning ? "true" : "false") + ""","input":["text"],"cost":{"input":0,"output":0,"cacheRead":0,"cacheWrite":0},"contextWindow":1000,"maxTokens":100""" + levels + "}";
        async Task<string> Body(string? effort, string? request = null, bool reasoning = true)
        {
            var factory = new CompletionsKeyAuthRequestFactory(endpoint, model, null, new CompletionsKeyAuthRequestOptions(ReasoningEffort: effort)
            { ModelMetadata = JsonData.Parse(Metadata(reasoning)), SamplingParams = request is null ? null : JsonData.Parse(request) });
            using var http = factory.Create(new(model, [Ask], 1), Key);
            return await http.Content!.ReadAsStringAsync();
        }
        const string prefix = """{"model":"sampling-model","messages":[{"role":"user","content":"ask"}],"stream":true,"stream_options":{"include_usage":true},"store":false""";
        BodyEqual(prefix + ""","reasoning_effort":"high","temperature":1,"top_p":0.9,"top_k":40}""", await Body("high"));
        BodyEqual(prefix + ""","temperature":0.2,"top_p":0.9}""", await Body(null));
        BodyEqual(prefix + ""","reasoning_effort":"high","temperature":1,"top_p":0.5,"top_k":40,"seed":1}""", await Body("high", """{"top_p":0.5,"seed":1}"""));
        // xhigh is unsupported without a thinkingLevelMap entry and clamps to high for sampling; the effort itself is not clamped here.
        BodyEqual(prefix + ""","reasoning_effort":"xhigh","temperature":1,"top_p":0.9,"top_k":40}""", await Body("xhigh"));
        // A null level entry adds nothing over the model defaults.
        BodyEqual(prefix + ""","reasoning_effort":"minimal","temperature":0.7,"top_p":0.9}""", await Body("minimal"));
        // A non-reasoning model clamps every level to off.
        BodyEqual(prefix + ""","temperature":0.2,"top_p":0.9}""", await Body("high", reasoning: false));
        var rejected = false;
        try { _ = new CompletionsKeyAuthRequestFactory(endpoint, model, null, new() { ModelMetadata = JsonData.Parse(Metadata(true, ""","samplingParamsByThinkingLevel":{"high":[1]}""")) }); }
        catch (CompletionsRequestException error) when (error.Failure == CompletionsRequestFailure.InvalidConfiguration) { rejected = true; }
        Check(rejected, "Malformed samplingParamsByThinkingLevel was admitted.");
    }

    private static async Task ResponsesSampling()
    {
        var model = new ModelDescriptor("responses-model", "openai-responses", "openai");
        var levels = JsonData.Parse("""{"off":{"temperature":0.2},"high":{"temperature":1,"top_k":40},"minimal":null}""");
        async Task<string> Body(ResponsesKeyAuthRequestOptions options)
        {
            var factory = new ResponsesKeyAuthRequestFactory(new("https://responses.invalid/v1/responses"), model, new(true), options with
            { ModelSamplingParams = JsonData.Parse("""{"temperature":0.7,"top_p":0.9}"""), ModelSamplingParamsByThinkingLevel = levels });
            using var http = factory.Create(new(model, [Ask], 1), Key);
            return await http.Content!.ReadAsStringAsync();
        }
        const string prefix = """{"model":"responses-model","input":[{"role":"user","content":[{"type":"input_text","text":"ask"}]}],"stream":true,"store":false""";
        const string reasoning = ""","reasoning":{"effort":"high","summary":"auto"},"include":["reasoning.encrypted_content"]""";
        BodyEqual(prefix + reasoning + ""","temperature":1,"top_p":0.9,"top_k":40}""", await Body(new(ReasoningEffort: "high")));
        BodyEqual(prefix + reasoning + ""","temperature":1,"top_p":0.5,"top_k":40,"seed":1}""", await Body(new(ReasoningEffort: "high") { SamplingParams = JsonData.Parse("""{"top_p":0.5,"seed":1}""") }));
        BodyEqual(prefix + ""","reasoning":{"effort":"none"},"temperature":0.2,"top_p":0.9}""", await Body(new()));
        // A summary without an effort requests medium, which has no entry.
        BodyEqual(prefix + ""","reasoning":{"effort":"medium","summary":"concise"},"include":["reasoning.encrypted_content"],"temperature":0.7,"top_p":0.9}""",
            await Body(new(ReasoningSummary: "concise")));
        var rejected = false;
        try { _ = new ResponsesKeyAuthRequestFactory(new("https://responses.invalid/v1/responses"), model, new(true), new() { ModelSamplingParamsByThinkingLevel = JsonData.Parse("""{"high":true}""") }); }
        catch (ResponsesKeyAuthRequestException error) when (error.Failure == ResponsesKeyAuthRequestFailure.InvalidConfiguration) { rejected = true; }
        Check(rejected, "Malformed samplingParamsByThinkingLevel was admitted.");

        // Native provider composition binds the catalog metadata field and the per-request thinking level.
        var bodies = new List<string>();
        using var handler = new Handler(async request =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync());
            return Sse("""{"type":"response.completed","response":{"id":"r","status":"completed","output":[],"usage":{"input_tokens":1,"output_tokens":1,"total_tokens":2}}}""");
        });
        var metadata = JsonData.Parse("""{"id":"responses-model","name":"Responses","api":"openai-responses","provider":"openai","baseUrl":"https://api.openai.com/v1","reasoning":true,"input":["text"],"cost":{"input":0,"output":0,"cacheRead":0,"cacheWrite":0},"contextWindow":1000,"maxTokens":100""" + ByLevel + "}");
        using var provider = NativeProviderFactory.CreateResponses(model, new("https://api.openai.com/v1/responses"), Key, new(true), null, handler, metadata);
        _ = await new ChatClient(provider).CompleteAsync(new ChatRequest(model, [Ask], 1) { ThinkingLevel = "high" }).WaitAsync(Deadline);
        _ = await new ChatClient(provider).CompleteAsync(new ChatRequest(model, [Ask], 1) { ThinkingLevel = "off" }).WaitAsync(Deadline);
        Equal(2, bodies.Count);
        BodyEqual(prefix + reasoning + ""","temperature":1,"top_p":0.9,"top_k":40}""", bodies[0]);
        BodyEqual(prefix + ""","reasoning":{"effort":"none"},"temperature":0.2,"top_p":0.9}""", bodies[1]);
    }

    private static Task AzureSampling()
    {
        var model = new ModelDescriptor("azure-model", "azure-openai-responses", "azure");
        var metadata = JsonData.Parse("""{"id":"azure-model","api":"azure-openai-responses","provider":"azure","baseUrl":"https://r.openai.azure.com/openai/v1","reasoning":true""" + ByLevel + "}");
        string Body(string? effort) => new AzureResponsesRequestFactory(model, new AzureResponsesOptions(metadata, new(true)) { ReasoningEffort = effort })
            .ProjectPayload(new(model, [Ask], 1)).ToString();
        const string prefix = """{"model":"azure-model","input":[{"role":"user","content":[{"type":"input_text","text":"ask"}]}],"stream":true,"store":false""";
        BodyEqual(prefix + ""","reasoning":{"effort":"high","summary":"auto"},"include":["reasoning.encrypted_content"],"temperature":1,"top_p":0.9,"top_k":40}""", Body("high"));
        BodyEqual(prefix + ""","reasoning":{"effort":"none"},"temperature":0.2,"top_p":0.9}""", Body(null));
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- 3. Azure provider rename

    private static Task AzureRename()
    {
        var environment = new ProviderEnvironmentSnapshot(new Dictionary<string, string?> { ["AZURE_OPENAI_API_KEY"] = Key });
        Check(InjectedAuthenticationResolver.FindEnvKeys("azure", environment).SequenceEqual(["AZURE_OPENAI_API_KEY"]), "azure lost AZURE_OPENAI_API_KEY.");
        var resolved = InjectedAuthenticationResolver.GetEnvApiKey("azure", environment);
        Check(resolved.Diagnostic == AuthenticationDiagnostic.Resolved && resolved.Authentication?.Secret == Key &&
            resolved.Authentication.EnvironmentName == "AZURE_OPENAI_API_KEY", "azure did not resolve its unchanged variable.");
        // Upstream drops the old id from the env map without an alias: it is an unknown provider for key discovery.
        Check(InjectedAuthenticationResolver.FindEnvKeys("azure-openai-responses", environment).IsEmpty, "Legacy provider id still finds Azure keys.");
        Equal(AuthenticationDiagnostic.UnknownProvider, InjectedAuthenticationResolver.GetEnvApiKey("azure-openai-responses", environment).Diagnostic);
        // The api id is unchanged. A model that keeps the legacy provider id still projects, but foreign Responses call ids are no
        // longer paired for it (AZURE_TOOL_CALL_PROVIDERS now names "azure"): "azure" keeps the call id and a hashed foreign
        // fc_ item id (openai-responses-shared.ts buildForeignResponsesItemId), the legacy id flattens "call|item" into one call id.
        var foreign = new AssistantMessage("openai-responses", "openai", "foreign-model", 2,
            [new ToolCallContent("call-prev|fc_prev", "inspect", JsonData.Parse("{\"x\":1}"))], TokenUsage.Zero, StopReason.ToolUse);
        string Body(string provider)
        {
            var model = new ModelDescriptor("azure-model", "azure-openai-responses", provider);
            var metadata = JsonData.Parse("{\"id\":\"azure-model\",\"api\":\"azure-openai-responses\",\"provider\":\"" + provider + "\",\"baseUrl\":\"https://r.openai.azure.com/openai/v1\",\"reasoning\":false}");
            return new AzureResponsesRequestFactory(model, new AzureResponsesOptions(metadata, new(false))).ProjectPayload(new(model, [new("assistant", PiWireJson.WriteMessage(foreign)),
                Entry("""{"role":"toolResult","toolCallId":"call-prev|fc_prev","toolName":"inspect","content":[{"type":"text","text":"done"}],"isError":false,"timestamp":3}""")], 1)).ToString();
        }
        const string template = """{"model":"azure-model","input":[{"type":"function_call","call_id":"CALL","name":"inspect","arguments":"{\"x\":1}"ITEM,"status":"completed"},{"type":"function_call_output","call_id":"CALL","output":"done"}],"stream":true,"store":false}""";
        BodyEqual(template.Replace("CALL", "call-prev", StringComparison.Ordinal).Replace("ITEM", ",\"id\":\"fc_n1cvm3dhq11\"", StringComparison.Ordinal), Body("azure"));
        BodyEqual(template.Replace("CALL", "call-prev_fc_prev", StringComparison.Ordinal).Replace("ITEM", "", StringComparison.Ordinal), Body("azure-openai-responses"));
        return Task.CompletedTask;
    }

    // providers/azure.ts (1.0.3): openai-completions under provider azure. The catalog entry is the @earendil-works/pi-ai@1.1.0
    // azure.json chat:deepseek-v4-pro shard entry byte-for-byte; azure-openai-config.ts resolves the endpoint and deployment, and
    // openai-completions.ts createClient sends the OpenAI client's Bearer key (no api-key header, no api-version query).
    private const string DeepSeekV4Pro = """{"id":"deepseek-v4-pro","name":"DeepSeek V4 Pro","api":"openai-completions","baseUrl":"","provider":"azure","reasoning":true,"input":["text"],"cost":{"input":1.925,"output":3.828,"cacheRead":0.165,"cacheWrite":0},"contextWindow":1000000,"maxTokens":384000,"compat":{"supportsStrictMode":true,"requiresReasoningContentOnAssistantMessages":true,"thinkingFormat":"openai","supportsDeveloperRole":false,"supportsMidConvoSystemMessages":true,"supportsLongCacheRetention":false},"thinkingLevelMap":{"minimal":null,"low":"low","medium":"medium","high":"high","xhigh":null,"max":null},"type":"chat"}""";

    private static async Task AzureFoundryCompletions()
    {
        var seen = new List<(string Url, string Headers, string Body)>();
        using var handler = new Handler(async request =>
        {
            seen.Add((request.RequestUri!.AbsoluteUri, string.Join("|", request.Headers.Concat(request.Content!.Headers)
                .Select(header => header.Key.ToLowerInvariant() + "=" + string.Join(UserAgentSeparator(header.Key, ","), header.Value)).Order(StringComparer.Ordinal)),
                await request.Content.ReadAsStringAsync()));
            return Sse("""{"id":"c","object":"chat.completion.chunk","created":0,"model":"m","choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":"stop"}]}""");
        });
        var environment = new ProviderEnvironmentSnapshot(new Dictionary<string, string?>
        {
            ["AZURE_OPENAI_API_KEY"] = Key, ["AZURE_OPENAI_RESOURCE_NAME"] = "pisharp-fixture",
            ["AZURE_OPENAI_DEPLOYMENT_NAME_MAP"] = " other=x , deepseek-v4-pro=ds-v4-deployment=ignored,", ["AZURE_OPENAI_API_VERSION"] = "2025-04-01-preview"
        });
        var key = InjectedAuthenticationResolver.GetEnvApiKey("azure", environment).Authentication!.Secret;
        var model = new ModelDescriptor("deepseek-v4-pro", "openai-completions", "azure");
        var system = Entry("""{"role":"system","content":"Base","timestamp":0}""");
        async Task<(string Url, string Headers, string Body)> Send(AzureEndpointOptions azure, CompletionsKeyAuthRequestOptions options, JsonData? metadata, ModelDescriptor? selected = null)
        {
            selected ??= model;
            using var provider = NativeProviderFactory.CreateAzureCompletions(selected, key, azure, requestOptions: options, handler: handler, modelMetadata: metadata);
            await foreach (var _ in provider.Transport.StreamAsync(new(selected, [system, Ask], 1))) { }
            return seen[^1];
        }
        var headers = "accept=application/json|authorization=Bearer inert-provider-sync-key|content-type=application/json|user-agent=" + ClientIdentities.FormatUserAgent(new() { Client = "" }) + "|x-stainless-retry-count=0";
        var metadata = JsonData.Parse(DeepSeekV4Pro);
        // Resource name + deployment map; the model's compat sends the system prompt as "system" and reasoning_effort for openai thinking.
        var catalog = await Send(new() { Environment = environment }, new(MaxTokens: 4096, ReasoningEffort: "high") { ModelMetadata = metadata }, metadata);
        Equal("https://pisharp-fixture.openai.azure.com/openai/v1/chat/completions", catalog.Url);
        Equal(headers, catalog.Headers);
        BodyEqual("""{"model":"ds-v4-deployment","messages":[{"role":"system","content":"Base"},{"role":"user","content":"ask"}],"stream":true,"stream_options":{"include_usage":true},"store":false,"max_completion_tokens":4096,"reasoning_effort":"high"}""", catalog.Body);
        // An explicit deployment and base URL win; an Azure host with /openai normalizes to /openai/v1. No effort and no "off" mapping sends no reasoning_effort.
        var explicitBase = await Send(new() { AzureBaseUrl = " https://foundry.services.ai.azure.com/openai/ ", AzureDeploymentName = "explicit-deployment", Environment = environment },
            new() { ModelMetadata = metadata }, metadata);
        Equal("https://foundry.services.ai.azure.com/openai/v1/chat/completions", explicitBase.Url);
        BodyEqual("""{"model":"explicit-deployment","messages":[{"role":"system","content":"Base"},{"role":"user","content":"ask"}],"stream":true,"stream_options":{"include_usage":true},"store":false}""", explicitBase.Body);
        // A user model (models.json, api openai-completions under azure) without catalog metadata keeps its id and its own base URL path.
        var user = new ModelDescriptor("user-model", "openai-completions", "azure");
        var userMetadata = JsonData.Parse("""{"id":"user-model","api":"openai-completions","provider":"azure","baseUrl":"https://proxy.fixture.invalid/v1/","reasoning":false,"input":["text"],"cost":{"input":0,"output":0,"cacheRead":0,"cacheWrite":0}}""");
        var custom = await Send(new(), new() { ModelMetadata = userMetadata }, null, user);
        Equal("https://proxy.fixture.invalid/v1/chat/completions", custom.Url);
        Equal(headers, custom.Headers);
        BodyEqual("""{"model":"user-model","messages":[{"role":"system","content":"Base"},{"role":"user","content":"ask"}],"stream":true,"stream_options":{"include_usage":true},"store":false}""", custom.Body);
        // Without any endpoint the composition fails before a client exists, with upstream's message and no configured value.
        var missing = false;
        try { using var _ = NativeProviderFactory.CreateAzureCompletions(model, key, new(), handler: handler, modelMetadata: metadata); }
        catch (ArgumentException error) when (error.Message.StartsWith("Azure OpenAI base URL is required.", StringComparison.Ordinal)) { missing = true; }
        Check(missing && seen.Count == 3, "An unconfigured Azure endpoint was admitted.");
        foreach (var rejected in new AzureEndpointOptions[] { new() { AzureResourceName = "bad host" }, new() { AzureBaseUrl = "https://proxy.fixture.invalid/v1?x=1" } })
        {
            var refused = false;
            try { using var _ = NativeProviderFactory.CreateAzureCompletions(model, key, rejected, handler: handler, modelMetadata: metadata); }
            catch (ArgumentException) { refused = true; }
            Check(refused, "A malformed Azure endpoint was admitted.");
        }
        // Owner decision 14: any resource name goes into https://{name}.openai.azure.com/openai/v1 and Node's URL decides what it
        // means. Expected values are Pi's normalizeAzureBaseUrl(buildDefaultBaseUrl(name)) under Node 22.
        var mismatches = new List<string>();
        foreach (var (name, expected) in new (string, string)[]
        {
            ("my.res", "https://my.res.openai.azure.com/openai/v1"), ("My_Res", "https://my_res.openai.azure.com/openai/v1"),
            ("MY-RES", "https://my-res.openai.azure.com/openai/v1"), ("-lead", "https://-lead.openai.azure.com/openai/v1"),
            ("trail-", "https://trail-.openai.azure.com/openai/v1"), ("my_res", "https://my_res.openai.azure.com/openai/v1"),
            ("a.b.c.d", "https://a.b.c.d.openai.azure.com/openai/v1"), ("_", "https://_.openai.azure.com/openai/v1"),
            (new string('x', 70), "https://" + new string('x', 70) + ".openai.azure.com/openai/v1"),
            ("resource/path", "https://resource/path.openai.azure.com/openai/v1"), ("bad.host/x", "https://bad.host/x.openai.azure.com/openai/v1"),
            ("a\\b", "https://a/b.openai.azure.com/openai/v1"), ("a/../b", "https://a/b.openai.azure.com/openai/v1"),
            ("re\tsource", "https://resource.openai.azure.com/openai/v1"), ("r%41", "https://ra.openai.azure.com/openai/v1"),
            ("résumé", "https://xn--rsum-bpad.openai.azure.com/openai/v1"), ("exämple", "https://xn--exmple-cua.openai.azure.com/openai/v1"),
            ("FULLWIDTHＡ", "https://fullwidtha.openai.azure.com/openai/v1"),
            ("r.ai.azure.com", "https://r.ai.azure.com.openai.azure.com/openai/v1"),
            ("r.openai.azure.com:443/x", "https://r.openai.azure.com/x.openai.azure.com/openai/v1"),
            ("127.0.0.1", "https://127.0.0.1.openai.azure.com/openai/v1"), ("1.2.3", "https://1.2.3.openai.azure.com/openai/v1")
        })
        {
            string Resolve(AzureEndpointOptions options, string? modelBaseUrl = null)
            {
                try { return AzureOpenAIConfiguration.ResolveBaseUrl(modelBaseUrl, options); }
                catch (ArgumentException error) { return "resource name " + name + ": " + error.Message; }
            }
            foreach (var actual in new[] { Resolve(new() { AzureResourceName = name }),
                Resolve(new() { Environment = new([KeyValuePair.Create<string, string?>(AzureOpenAIConfiguration.ResourceNameVariable, name)]) }, "https://ignored.fixture.invalid/v1") })
                if (actual != expected) mismatches.Add(expected + " <> " + actual);
        }
        Check(mismatches.Count == 0, "Azure resource names resolve differently from Pi: " + string.Join(" | ", mismatches));
        // Names Node's URL refuses fail with Pi's message (without the value). Refused where Pi only fails on the request: a URL with
        // credentials, a fragment or a query in front of the request path (as the same base URL is), and a host System.Uri cannot
        // hold (sub-delimiters, empty labels) that no resolver answers.
        foreach (var name in new[] { "a b", " a", "a ", "a:8080", "a<b", "a^b", "a|b", "a[b]", "a%2Fb", "[::1]", "a\u0000b", "a\u007Fb",
            "user@r", "r?x", "r#x", "a/b?c#d", "a..b", "a$b", "a+b", "a~b", "a=b", "a{b}" })
        {
            var refused = false;
            try { _ = AzureOpenAIConfiguration.ResolveBaseUrl(null, new() { AzureResourceName = name }); }
            catch (ArgumentException error) when (error.Message.StartsWith("Invalid Azure OpenAI base URL", StringComparison.Ordinal) ||
                error.Message.StartsWith("Unsupported Azure OpenAI base URL query", StringComparison.Ordinal)) { refused = true; }
            Check(refused, "An Azure resource name Pi's URL refuses was admitted: " + name);
        }
        // An empty AZURE_OPENAI_RESOURCE_NAME is falsy, so model.baseUrl applies; a base URL wins over any resource name.
        Equal("https://model.fixture.invalid/v1", AzureOpenAIConfiguration.ResolveBaseUrl("https://model.fixture.invalid/v1/",
            new() { Environment = new([KeyValuePair.Create<string, string?>(AzureOpenAIConfiguration.ResourceNameVariable, "")]) }));
        Equal("https://base.fixture.invalid/v1", AzureOpenAIConfiguration.ResolveBaseUrl(null, new() { AzureBaseUrl = "https://base.fixture.invalid/v1", AzureResourceName = "a b" }));
        // The request goes to the resolved host.
        var dotted = await Send(new() { AzureResourceName = "PiSharp.Fixture", Environment = environment }, new() { ModelMetadata = metadata }, metadata);
        Equal("https://pisharp.fixture.openai.azure.com/openai/v1/chat/completions", dotted.Url);
        Equal("deepseek-v4-pro", AzureOpenAIConfiguration.ResolveDeploymentName("deepseek-v4-pro", new() { Environment = new([KeyValuePair.Create<string, string?>("AZURE_OPENAI_DEPLOYMENT_NAME_MAP", "deepseek-v4-pro=")]) }));
    }

    // ---------------------------------------------------------------- 4. Retry and overflow classification

    private static Task RetryClassification()
    {
        foreach (var message in new[]
        {
            """{"type":"error","error":{"type":"server_busy","message":"Please slow down"}}""",
            "Our servers are currently busy. Please wait.",
            "Selected model is at capacity. Please try a different model.",
            "The pending stream has been canceled (caused by: ERR_HTTP2_STREAM_CANCEL)",
            "Provider stopped with: error",
            // Pi 1.2.0 (#10842): gateway wording with an article is transient too, next to OpenRouter's "Provider returned error".
            "The upstream provider returned an error",
            "Provider returned error",
            "provider_returned_an_error"
        })
            Check(AgentRetryPolicy.IsRetryableError(StopReason.Error, message), "Not retried: " + message);
        // Permanent limits still win, unrelated text and non-errors stay terminal, and the pre-1.1.0 Mistral text was not retryable.
        foreach (var (reason, message) in new[] { (StopReason.Error, "server_busy: insufficient_quota"), (StopReason.Error, "Provider stopped with: policy"),
            (StopReason.Error, "Invalid request body"), (StopReason.Stop, "server_busy"),
            // The 1.2.0 pattern admits only an optional "an" between "returned" and "error".
            (StopReason.Error, "The provider returned another error") })
            Check(!AgentRetryPolicy.IsRetryableError(reason, message), "Unexpectedly retried: " + message);
        return Task.CompletedTask;
    }

    private static Task OverflowClassification()
    {
        AssistantMessage Failed(string text) => new("openai-completions", "zai-coding-cn", "glm", 1, [], TokenUsage.Zero, StopReason.Error,
            JsonFields.Empty.Set("errorMessage", JsonData.Parse(JsonSerializer.Serialize(text))));
        Check(SessionRecoveryClassifier.IsContextOverflow(Failed("""400 {"error":{"code":"1261","message":"Prompt exceeds max length"}}""")), "Z.AI CN overflow missed.");
        Check(SessionRecoveryClassifier.IsContextOverflow(Failed("""{"code":"1261","message":"Prompt too long"}""")), "Z.AI overflow missed.");
        Check(!SessionRecoveryClassifier.IsContextOverflow(Failed("Prompt exceeds rate limit")), "Rate limit classified as overflow.");
        Check(!AgentRetryPolicy.IsRetryableError(StopReason.Error, "Prompt exceeds max length"), "Overflow classified as transient.");
        return Task.CompletedTask;
    }

    private static async Task MistralFinishError()
    {
        var model = new ModelDescriptor("mistral-fixture", "mistral-conversations", "mistral");
        var endpoint = new Uri("https://api.mistral.ai/");
        foreach (var (finish, expected, retryable) in new[] { ("error", "Provider stopped with: error", true), ("content_filter", "Provider stopped with: content_filter", false) })
        {
            using var handler = new Handler(_ => Task.FromResult(Sse("{\"id\":\"m\",\"choices\":[{\"delta\":{\"content\":\"partial\"},\"finish_reason\":\"" + finish + "\"}]}")));
            using var provider = NativeProviderFactory.CreateMistral(model, endpoint, Key, new MistralTextOptions(endpoint, true, new(0, 0, 0, 0), "offline-fixture"), handler);
            var result = await new ChatClient(provider).CompleteAsync(new(model, [Ask], 1)).WaitAsync(Deadline);
            Equal(StopReason.Error, result.Message.StopReason);
            var error = result.Message.ExtraProperties!.TryGet("errorMessage", out var value) ? value!.Value.GetString() : null;
            Equal(expected, error);
            Equal(retryable, AgentRetryPolicy.IsRetryableError(result.Message.StopReason, error));
        }
    }

    private static async Task CompletionsBackoff()
    {
        var model = new ModelDescriptor("retry-model", "openai-completions", "fixture");
        var factory = new CompletionsKeyAuthRequestFactory(new("https://retry.invalid/v1/chat/completions"), model);
        const string success = "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
        foreach (var (statuses, headers, noRetry, expected) in new (int[], (string, string)[], int[], double?[])[]
        {
            // Pi 0.99.2: unparseable dates and non-finite values fall back to exponential backoff (null = 375..500 ms jitter window).
            ([429, 200], [("retry-after", "invalid-date")], [], [null]),
            ([429, 200], [("retry-after-ms", "Infinity")], [], [null]),
            ([429, 200], [("retry-after-ms", "-Infinity")], [], [null]),
            ([429, 200], [("retry-after", "Infinity")], [], [null]),
            // Finite server delays still apply: a parseable date and a millisecond prefix.
            ([429, 200], [("retry-after", "Sat, 03 Oct 2026 00:00:01 GMT")], [], [1000]),
            ([500, 200], [("retry-after-ms", "5")], [503], [5]),
            // noRetryStatuses fails at once, even when x-should-retry asks for a retry.
            ([503], [("x-should-retry", "true"), ("retry-after-ms", "5")], [503], []),
        })
        {
            var clock = new Clock(); var decisions = new List<CompletionsRetryObservation>(); var sends = 0;
            using var handler = new Handler(_ =>
            {
                var status = statuses[sends++];
                var response = status == 200 ? Sse(null, success) : new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("{\"error\":{\"message\":\"busy\"}}") };
                if (status != 200) foreach (var (name, value) in headers) response.Headers.TryAddWithoutValidation(name, value);
                return Task.FromResult(response);
            });
            using var client = new HttpClient(handler);
            var transport = CompletionsHttpSseTransport.FromAsyncRequestFactory(client, (request, token) => ValueTask.FromResult(factory.Create(request, Key, token)),
                new CompletionsHttpSseOptions { Retry = new CompletionsRetryOptions(1) { TimeProvider = clock, OnRetry = decisions.Add, NoRetryStatuses = [.. noRetry] } });
            var pending = new ChatClient(transport).CompleteAsync(new(model, [Ask], 1));
            var timers = new List<TimeSpan>();
            foreach (var _ in expected) timers.Add(await clock.FireNextAsync());
            var result = await pending.WaitAsync(Deadline);
            Equal(expected.Length == 0 ? StopReason.Error : StopReason.Stop, result.Message.StopReason);
            Equal(statuses.Length, sends); Equal(expected.Length, decisions.Count);
            for (var index = 0; index < expected.Length; index++)
            {
                var delay = decisions[index].Delay.TotalMilliseconds;
                Check(expected[index] is { } exact ? delay == exact : delay is >= 375 and <= 500, "Unexpected backoff " + delay);
                Timer(decisions[index].Delay, timers[index]);
            }
        }
    }

    private static readonly ModelDescriptor Gemini = new("gemini-3-flash-preview", "google-generative-ai", "google");
    private static JsonData GoogleMetadata(double window = 100000, double maximum = 1000, string headers = "") => JsonData.Parse(
        """{"type":"chat","id":"gemini-3-flash-preview","api":"google-generative-ai","provider":"google","name":"authored","baseUrl":"https://google.invalid/v1beta","reasoning":false,"input":["text","image"],"contextWindow":""" +
        window.ToString(System.Globalization.CultureInfo.InvariantCulture) + ""","maxTokens":""" + maximum.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        ""","cost":{"input":2,"output":3,"cacheRead":0.5,"cacheWrite":0}""" + headers + "}");

    private static async Task GoogleBackoff()
    {
        const string success = """{"candidates":[{"content":{"parts":[{"text":"owned"}]},"finishReason":"STOP"}]}""";
        foreach (var (statuses, headers, noRetry, expected) in new (int[], (string, string)[], int[], double[])[]
        {
            // Jitter sample 0.5: 500 ms * (1 - 0.5 * 0.25) = 437.5 ms.
            ([429, 200], [("retry-after", "invalid-date")], [], [437.5]),
            ([429, 200], [("retry-after", "Infinity")], [], [437.5]),
            ([429, 200], [("retry-after-ms", "Infinity")], [], [437.5]),
            // google-shared.ts retryGoogleRequest sets headers = undefined on the @google/genai ApiError, so no retry header is read
            // (captured: installed pi-ai 1.1.0 + @google/genai 2.21.0 retried after ~400 ms despite retry-after: 3 / x-should-retry: false).
            ([429, 200], [("retry-after", "2")], [503], [437.5]),
            ([429, 200], [("retry-after-ms", "2500")], [], [437.5]),
            ([429, 200], [("retry-after", "999")], [], [437.5]),
            ([429, 200], [("x-should-retry", "false")], [], [437.5]),
            ([400], [("x-should-retry", "true")], [], []),
            ([429], [("x-should-retry", "true")], [429], []),
        })
        {
            var clock = new Clock(); var decisions = new List<GoogleRetryObservation>(); var sends = 0;
            using var handler = new Handler(_ =>
            {
                var status = statuses[sends++];
                var response = status == 200 ? Sse(null, "data: " + success + "\n\n") : new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("{\"error\":{\"message\":\"busy\"}}") };
                if (status != 200) foreach (var (name, value) in headers) response.Headers.TryAddWithoutValidation(name, value);
                return Task.FromResult(response);
            });
            using var client = new HttpClient(handler);
            var transport = new GoogleGenerativeAIHttpTransport(client, Gemini, new GoogleGenerativeAIOptions(GoogleMetadata(), Key)
            { MaxRetries = 1, RetryTimeProvider = clock, RetryJitterSample = () => 0.5, NoRetryStatuses = [.. noRetry], Hooks = new() { OnRetry = decisions.Add } });
            var pending = new ChatClient(transport).CompleteAsync(new(Gemini, [Ask], 1));
            var timers = new List<TimeSpan>();
            foreach (var _ in expected) timers.Add(await clock.FireNextAsync());
            var result = await pending.WaitAsync(Deadline);
            Equal(expected.Length == 0 ? StopReason.Error : StopReason.Stop, result.Message.StopReason);
            Equal(statuses.Length, sends); Equal(expected.Length, decisions.Count);
            for (var index = 0; index < expected.Length; index++) { Equal(expected[index], decisions[index].Delay.TotalMilliseconds); Timer(decisions[index].Delay, timers[index]); }
        }
    }

    // ---------------------------------------------------------------- 5. Token estimate

    private static Task TokenEstimates()
    {
        // 36 text characters: ceil(36 / 3.5) = 11 (was 9 at four characters per token).
        // Text plus image: ceil((8 + 4800) / 3.5) = 1374 (was 1202).
        // Tool call: ceil((4 + 12) / 3.5) = 5 (was 4). Total 1390; 10000 - 1390 - 4096 = 4514 output tokens.
        var call = new AssistantMessage("fixture", "fixture", "other", 2, [new ToolCallContent("c", "read", JsonData.Parse("""{"path":"a"}"""))], TokenUsage.Zero, StopReason.ToolUse);
        ImmutableArray<TranscriptEntry> Messages() => [Entry("{\"role\":\"user\",\"content\":\"" + new string('x', 36) + "\",\"timestamp\":1}"),
            Entry("""{"role":"user","content":[{"type":"text","text":"abcdefgh"},{"type":"image","mimeType":"image/png","data":"AA=="}],"timestamp":2}"""),
            new("assistant", PiWireJson.WriteMessage(call))];
        using var client = new HttpClient(new Handler(_ => throw new InvalidOperationException("No HTTP in resolution fixture.")));

        var anthropicMetadata = JsonData.Parse("""{"id":"fixture-haiku","api":"anthropic-messages","provider":"anthropic","contextWindow":10000,"maxTokens":8000,"reasoning":false}""");
        var anthropic = new AnthropicMessagesSimpleRequestFactory(client, new("https://anthropic.invalid"), Haiku, new(anthropicMetadata, new(8000)) { ApiKey = Key })
            .Resolve(new(Haiku, Messages(), 3));
        Equal(1390, anthropic.ContextEstimate.Tokens); Equal(4514, anthropic.MaxTokens);

        var google = new GoogleSimpleRequestFactory(client, Gemini, new(new GoogleGenerativeAIOptions(GoogleMetadata(10000, 8000), Key))).Resolve(new(Gemini, Messages(), 3));
        Equal(1390d, google.ContextEstimate.Tokens); Equal(4514d, google.MaxTokens);

        var mistralModel = new ModelDescriptor("mistral-fixture", "mistral-conversations", "mistral");
        var mistralMetadata = JsonData.Parse("""{"id":"mistral-fixture","api":"mistral-conversations","provider":"mistral","contextWindow":10000,"maxTokens":8000,"reasoning":false}""");
        var mistral = new MistralSimpleHttpSseTransport(client, mistralModel, mistralMetadata,
            new MistralTextOptions(new("https://api.mistral.ai/"), true, new(0, 0, 0, 0), "offline-fixture") { ApiKey = Key }).Resolve(new(mistralModel, Messages(), 3));
        Equal(new MistralSimpleResolution(1390, 4514), mistral);
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- 6. Google user agent

    private static async Task GoogleUserAgent()
    {
        // Pi 1.5.0 google.ts: getIdentityHeaders' detailed user agent, pi/1.5.0 (<platform>; dotnet/<version>; <arch>) with the runtime
        // naming .NET (decision 0013); model and caller headers override it.
        async Task<string> Agent(JsonData metadata, string? headers = null)
        {
            var options = new GoogleGenerativeAIOptions(metadata, Key) { Headers = headers is null ? null : JsonData.Parse(headers) };
            using var request = await new GoogleKeyAuthRequestFactory(Gemini, options).CreateAsync(new(Gemini, [Ask], 1));
            return string.Join(" ", request.Headers.GetValues("User-Agent"));
        }
        Equal(ClientIdentities.FormatUserAgent(new() { Client = "" }), await Agent(GoogleMetadata()));
        Equal("model-agent", await Agent(GoogleMetadata(headers: ""","headers":{"User-Agent":"model-agent"}""")));
        Equal("caller-agent", await Agent(GoogleMetadata(headers: ""","headers":{"User-Agent":"model-agent"}"""), """{"user-agent":"caller-agent"}"""));
    }

    // ---------------------------------------------------------------- 7. Catalog shards

    private static Task Catalog()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PiSharp.slnx"))) root = root.Parent;
        if (root is null) throw new InvalidOperationException("Repository root (PiSharp.slnx) not found.");
        FrozenModelCatalog Shard(string provider, string sha256)
        {
            var bytes = File.ReadAllBytes(Path.Combine(root.FullName, "src", "PiSharp.Cli", "Models", provider + ".json"));
            Equal(sha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            var catalog = FrozenModelCatalog.ReadProviderJson(provider, bytes);
            Check(catalog.Models.All(model => model.Provider == provider), "Shard contains a foreign provider identity.");
            return catalog;
        }
        // Byte-for-byte package/dist/providers/data shards of @earendil-works/pi-ai@1.5.0 (tarball SHA256 e320fe7b...ea5c); the 1.1.0 additions below are still present.
        var anthropic = Shard("anthropic", "e462beb2e6d227b4dd1a8df22152cdebc9f3768d5dcf0939e1bf35e359129753");
        var openai = Shard("openai", "df2fe1f312051bbe29801ef903ab370c701a74a680f1370e96eb465eacd1d82d");
        var openrouter = Shard("openrouter", "ea1220ec52009a91d78b8e5ffae261ece94bafa4a03e8d75f1fd98e2b9351322");
        var mistral = Shard("mistral", "013b34618e8f9a3968e0442e7e1339cc2a1bbad467f04bab0b8589a9c451b780");
        Check(anthropic.TryGetModel(CatalogModelType.Chat, "claude-haiku-5-5", out var haiku), "Claude Haiku 5.5 missing.");
        Equal("anthropic-messages", haiku!.DeclaredApi);
        Equal("""[{"inputTokensAbove":100000,"input":0.5,"output":2.5,"cacheRead":0.05,"cacheWrite":0.625}]""", haiku.Cost.Value.GetProperty("tiers").GetRawText());
        Check(haiku.Raw.Value.GetProperty("compat").GetProperty("supportsMidConvoToolChanges").GetBoolean(), "Haiku 5.5 lost native tool changes.");
        Check(openai.TryGetModel(CatalogModelType.Classifier, "gpt-6-luna", out var luna), "GPT-6 Luna classifier missing.");
        Equal("openai-decisions", luna!.DeclaredApi);
        Check(openrouter.TryGetModel(CatalogModelType.Chat, "anthropic/claude-haiku-5.5", out _), "OpenRouter Haiku 5.5 missing.");
        Check(anthropic.TryGetModel(CatalogModelType.Chat, "claude-opus-4-5", out _) && openai.TryGetModel(CatalogModelType.Chat, "gpt-4o", out _),
            "Models used by existing CLI selections disappeared.");
        // mistral.json replaced its v0.99.1 source-catalog copy (10f33bff...): 32 -> 40 chat rows, none removed. The
        // @earendil-works/pi-ai@1.5.0 shard has 34: it drops nine older rows, open-mistral-7b among them, and adds three.
        Equal(34, mistral.Models.Length);
        foreach (var added in new[] { "codestral-2508", "glm-5-2", "labs-leanstral-1-5-1", "ministral-14b-2512", "ministral-3b-2512", "ministral-8b-2512", "mistral-large-4", "voxtral-small-2507" })
            Check(mistral.TryGetModel(CatalogModelType.Chat, added, out var row) && row!.DeclaredApi == "mistral-conversations", "Mistral 1.1.0 addition missing: " + added);
        Check(mistral.TryGetModel(CatalogModelType.Chat, "magistral-medium-latest", out var magistral) && magistral!.DeclaresImageInput, "Magistral Medium lost image input.");
        Equal("""{"off":"none","minimal":null,"low":null,"medium":null,"high":"high","xhigh":null,"max":null}""", magistral!.Raw.Value.GetProperty("thinkingLevelMap").GetRawText());
        Check(mistral.TryGetModel(CatalogModelType.Chat, "open-mistral-nemo", out _) && mistral.TryGetModel(CatalogModelType.Chat, "codestral-latest", out _),
            "Mistral models used by existing CLI selections disappeared.");
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- 8. Grammar tool replay ids (ctc_), Pi 1.0.0

    // openai-responses-shared.ts convertResponsesMessages: an item id survives only for the same model and only when it matches
    // the replayed item type (function_call fc_*, custom_tool_call ctc_*); foreign ids are first normalized to fc_<shortHash>.
    // The expected input and tools arrays equal Pi v1.1.0 convertResponsesMessages/convertResponsesTools output for the same
    // transcripts as JSON values; PiSharp keeps its existing key order for function_call items (id last).
    private static readonly ModelDescriptor GrammarModel = new("gpt-5-fixture", "openai-responses", "openai");
    private const string Codemode = """{"name":"codemode","description":"Run code","parameters":{"type":"object","properties":{"code":{"type":"string"}},"required":["code"]},"constrainedSampling":{"type":"grammar","variants":{"openai_lark":"start: /.+/"}}}""";
    private const string ReadTool = """{"name":"read","description":"Read a file","parameters":{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}}""";
    private static TranscriptEntry GrammarSystem => Entry("""{"role":"system","content":"Base","toolsAdded":[""" + Codemode + "," + ReadTool + """],"timestamp":0}""");
    private const string CustomTool = """{"type":"custom","name":"codemode","description":"Run code","format":{"type":"grammar","syntax":"lark","definition":"start: /.+/"}}""";
    private const string ReadFunction = """{"type":"function","name":"read","description":"Read a file","parameters":{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}}""";
    private const string CodemodeFunction = """{"type":"function","name":"codemode","description":"Run code","parameters":{"type":"object","properties":{"code":{"type":"string"}},"required":["code"]}}""";
    private static TranscriptEntry User(string text, int timestamp) => Entry("{\"role\":\"user\",\"content\":\"" + text + "\",\"timestamp\":" + timestamp + "}");
    private static TranscriptEntry Calls(string provider, string api, string model, int timestamp, params (string Id, string Name, string Arguments)[] calls) =>
        new("assistant", PiWireJson.WriteMessage(new(api, provider, model, timestamp,
            [.. calls.Select(call => (AssistantContent)new ToolCallContent(call.Id, call.Name, JsonData.Parse(call.Arguments)))], TokenUsage.Zero, StopReason.ToolUse)));
    private static TranscriptEntry Result(string id, string name, string text, int timestamp) => Entry("{\"role\":\"toolResult\",\"toolCallId\":\"" + id +
        "\",\"toolName\":\"" + name + "\",\"content\":[{\"type\":\"text\",\"text\":\"" + text + "\"}],\"isError\":false,\"timestamp\":" + timestamp + "}");
    private static string GrammarBody(string input, string tools) =>
        """{"model":"gpt-5-fixture","input":[{"role":"system","content":"Base"},{"role":"user","content":[{"type":"input_text","text":"go"}]},""" + input + """],"stream":true,"store":false,"tools":[""" + tools + "]}";
    private const string Completed = """{"type":"response.completed","response":{"id":"r","status":"completed","output":[],"usage":{"input_tokens":1,"output_tokens":1,"total_tokens":2}}}""";

    private static JsonData GrammarMetadata(bool grammar) => JsonData.Parse("""{"id":"gpt-5-fixture","name":"Grammar","api":"openai-responses","provider":"openai","baseUrl":"https://api.openai.com/v1","reasoning":false,"input":["text"],"cost":{"input":0,"output":0,"cacheRead":0,"cacheWrite":0},"contextWindow":1000,"maxTokens":100,"compat":{"supportsOpenAIGrammarTools":""" +
        (grammar ? "true" : "false") + "}}");

    // Native composition binds compat.supportsOpenAIGrammarTools; each request body is captured from the fake handler.
    private static async Task<(List<string> Bodies, List<ChatResult> Results)> GrammarExchange(bool grammar, params (TranscriptEntry[] Messages, string Response)[] turns)
    {
        var bodies = new List<string>(); var results = new List<ChatResult>(); var turn = 0;
        using var handler = new Handler(async request => { bodies.Add(await request.Content!.ReadAsStringAsync()); return Sse(null, turns[turn - 1].Response); });
        using var provider = NativeProviderFactory.CreateResponses(GrammarModel, new("https://api.openai.com/v1/responses"), Key, new(false), null, handler, GrammarMetadata(grammar));
        foreach (var (messages, _) in turns)
        {
            turn++;
            results.Add(await new ChatClient(provider).CompleteAsync(new ChatRequest(GrammarModel, [.. messages], 1)).WaitAsync(Deadline));
        }
        return (bodies, results);
    }
    private static string Frames(params string[] events) => string.Concat(events.Select(value => "data: " + value + "\n\n")) + "data: [DONE]\n\n";

    private static async Task ResponsesCtcSameProvider()
    {
        // A custom_tool_call streamed by this model: its input becomes {"code":...} through grammar-input JSON deltas.
        const string item = """{"type":"custom_tool_call","id":"ctc_s","call_id":"call_s","name":"codemode","input":"print(\"hi\")\n"}""";
        var stream = Frames("""{"type":"response.created","response":{"id":"r1"}}""",
            """{"type":"response.output_item.added","output_index":0,"item":{"type":"custom_tool_call","id":"ctc_s","call_id":"call_s","name":"codemode","input":""}}""",
            """{"type":"response.custom_tool_call_input.delta","output_index":0,"item_id":"ctc_s","delta":"print(\"hi\")"}""",
            """{"type":"response.custom_tool_call_input.delta","output_index":0,"item_id":"ctc_s","delta":"\n"}""",
            """{"type":"response.custom_tool_call_input.done","output_index":0,"item_id":"ctc_s","input":"print(\"hi\")\n"}""",
            """{"type":"response.output_item.done","output_index":0,"item":""" + item + "}",
            """{"type":"response.completed","response":{"id":"r1","status":"completed","output":[""" + item + """],"usage":{"input_tokens":5,"output_tokens":3,"total_tokens":8}}}""");
        var deltas = new List<string>(); AssistantMessage? streamed = null;
        using (var handler = new Handler(_ => Task.FromResult(Sse(null, stream))))
        using (var provider = NativeProviderFactory.CreateResponses(GrammarModel, new("https://api.openai.com/v1/responses"), Key, new(false), null, handler, GrammarMetadata(true)))
            await foreach (var progress in provider.Transport.StreamAsync(new(GrammarModel, [GrammarSystem, User("go", 1)], 1)).WithCancellation(CancellationToken.None))
                if (progress is ToolCallDelta delta) deltas.Add(delta.Delta);
                else if (progress is StreamDone done) streamed = done.Message;
        // appendGrammarToolInputJsonDelta: the opening key, each escaped input delta, and the closing quote on done; output_item.done adds nothing.
        Equal("""{"code":"print(\"hi\")|\n|"}""", string.Join("|", deltas));
        Check(streamed is { StopReason: StopReason.ToolUse } && streamed.Content.Single() is ToolCallContent { Id: "call_s|ctc_s", Name: "codemode" } call &&
            call.Arguments.ToString() == """{"code":"print(\"hi\")\n"}""", "Streamed grammar call was not mapped.");

        // Same model: the streamed ctc_ id is replayed with the custom_tool_call and its custom output.
        var (bodies, _) = await GrammarExchange(true,
            ([GrammarSystem, User("go", 1), new("assistant", PiWireJson.WriteMessage(streamed!)), Result("call_s|ctc_s", "codemode", "hi", 3)], Frames(Completed)),
            ([GrammarSystem, User("go", 1), Calls("openai", "openai-responses", "gpt-5-other", 2, ("call_g1|ctc_g1", "codemode", """{"code":"print(1)"}""")),
                Result("call_g1|ctc_g1", "codemode", "1", 3), User("next", 4)], Frames(Completed)));
        BodyEqual(GrammarBody("""{"type":"custom_tool_call","id":"ctc_s","call_id":"call_s","name":"codemode","input":"print(\"hi\")\n","status":"completed"},{"type":"custom_tool_call_output","call_id":"call_s","output":"hi"}""",
            CustomTool + "," + ReadFunction), bodies[0]);
        // Same provider and api, different model: the id is dropped to avoid reasoning-item pairing validation.
        BodyEqual(GrammarBody("""{"type":"custom_tool_call","call_id":"call_g1","name":"codemode","input":"print(1)","status":"completed"},{"type":"custom_tool_call_output","call_id":"call_g1","output":"1"},{"role":"user","content":[{"type":"input_text","text":"next"}]}""",
            CustomTool + "," + ReadFunction), bodies[1]);
    }

    private static async Task ResponsesCtcCrossProvider()
    {
        // A gateway Responses provider: ctc_g2 is normalized to fc_<shortHash("ctc_g2")>, which a custom_tool_call cannot carry (the
        // 1.0.0 "Expected an ID that begins with 'ctc'" fix), while its function call keeps fc_<shortHash("fc_r2")>. An Anthropic id has no item id.
        var (bodies, _) = await GrammarExchange(true, ([GrammarSystem, User("go", 1),
            Calls("radius", "openai-responses", "gpt-5-fixture", 2, ("call_g2|ctc_g2", "codemode", """{"code":"print(2)"}"""), ("call_r2|fc_r2", "read", """{"path":"a.txt"}""")),
            Result("call_g2|ctc_g2", "codemode", "2", 3), Result("call_r2|fc_r2", "read", "A", 4), User("again", 5),
            Calls("anthropic", "anthropic-messages", "claude-haiku-5-5", 6, ("toolu_01", "codemode", """{"code":"print(3)"}""")), Result("toolu_01", "codemode", "3", 7), User("done", 8)], Frames(Completed)));
        BodyEqual(GrammarBody("""{"type":"custom_tool_call","call_id":"call_g2","name":"codemode","input":"print(2)","status":"completed"},{"type":"function_call","call_id":"call_r2","name":"read","arguments":"{\"path\":\"a.txt\"}","id":"fc_axkwo3n4q33o","status":"completed"},""" +
            """{"type":"custom_tool_call_output","call_id":"call_g2","output":"2"},{"type":"function_call_output","call_id":"call_r2","output":"A"},{"role":"user","content":[{"type":"input_text","text":"again"}]},""" +
            """{"type":"custom_tool_call","call_id":"toolu_01","name":"codemode","input":"print(3)","status":"completed"},{"type":"custom_tool_call_output","call_id":"toolu_01","output":"3"},{"role":"user","content":[{"type":"input_text","text":"done"}]}""",
            CustomTool + "," + ReadFunction), bodies[0]);
    }

    private static async Task ResponsesCtcMixed()
    {
        TranscriptEntry[] messages = [GrammarSystem, User("go", 1),
            Calls("openai", "openai-responses", "gpt-5-fixture", 2, ("call_g3|ctc_g3", "codemode", """{"code":"print(4)"}"""), ("call_r3|fc_r3", "read", """{"path":"b.txt"}""")),
            Result("call_g3|ctc_g3", "codemode", "4", 3), Result("call_r3|fc_r3", "read", "B", 4), User("more", 5),
            Calls("openai", "openai-responses", "gpt-5-fixture", 6, ("call_g4|fc_g4", "codemode", """{"code":"print(5)"}""")), Result("call_g4|fc_g4", "codemode", "5", 7), User("end", 8)];
        // Grammar call then function call in one turn keep ctc_ and fc_; an fc_ id recorded while grammar was unsupported is dropped.
        var (grammar, _) = await GrammarExchange(true, (messages, Frames(Completed)));
        BodyEqual(GrammarBody("""{"type":"custom_tool_call","id":"ctc_g3","call_id":"call_g3","name":"codemode","input":"print(4)","status":"completed"},{"type":"function_call","call_id":"call_r3","name":"read","arguments":"{\"path\":\"b.txt\"}","id":"fc_r3","status":"completed"},""" +
            """{"type":"custom_tool_call_output","call_id":"call_g3","output":"4"},{"type":"function_call_output","call_id":"call_r3","output":"B"},{"role":"user","content":[{"type":"input_text","text":"more"}]},""" +
            """{"type":"custom_tool_call","call_id":"call_g4","name":"codemode","input":"print(5)","status":"completed"},{"type":"custom_tool_call_output","call_id":"call_g4","output":"5"},{"role":"user","content":[{"type":"input_text","text":"end"}]}""",
            CustomTool + "," + ReadFunction), grammar[0]);
        // Without grammar support the same history replays as function calls: ctc_g3 is dropped and fc_g4 is kept.
        var (plain, _) = await GrammarExchange(false, (messages, Frames(Completed)));
        BodyEqual(GrammarBody("""{"type":"function_call","call_id":"call_g3","name":"codemode","arguments":"{\"code\":\"print(4)\"}","status":"completed"},{"type":"function_call","call_id":"call_r3","name":"read","arguments":"{\"path\":\"b.txt\"}","id":"fc_r3","status":"completed"},""" +
            """{"type":"function_call_output","call_id":"call_g3","output":"4"},{"type":"function_call_output","call_id":"call_r3","output":"B"},{"role":"user","content":[{"type":"input_text","text":"more"}]},""" +
            """{"type":"function_call","call_id":"call_g4","name":"codemode","arguments":"{\"code\":\"print(5)\"}","id":"fc_g4","status":"completed"},{"type":"function_call_output","call_id":"call_g4","output":"5"},{"role":"user","content":[{"type":"input_text","text":"end"}]}""",
            CodemodeFunction + "," + ReadFunction), plain[0]);
    }

    // ---------------------------------------------------------------- 9. Prompt-length pricing tiers, Pi 1.1.0

    // models.ts calculateCost: inputTokens = input + cacheRead + cacheWrite; a tier applies only strictly above inputTokensAbove,
    // the greatest matching threshold prices the whole request (first of equal thresholds), and 1h cache writes cost 2x the
    // selected input rate. Every path equals Pi v1.1.0 calculateCost's binary64 Number results.
    private static string RepositoryFile(params string[] parts)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PiSharp.slnx"))) root = root.Parent;
        return Path.Combine([root?.FullName ?? throw new InvalidOperationException("Repository root (PiSharp.slnx) not found."), .. parts]);
    }
    private static JsonData CatalogRow(string provider, string id) =>
        FrozenModelCatalog.ReadProviderJson(provider, File.ReadAllBytes(RepositoryFile("src", "PiSharp.Cli", "Models", provider + ".json")))
            .TryGetModel(CatalogModelType.Chat, id, out var row) ? row!.Raw : throw new InvalidOperationException(id + " missing.");
    private static void Cost(TokenUsage usage, decimal input, decimal output, decimal cacheRead, decimal cacheWrite, decimal total) =>
        Equal((input, output, cacheRead, cacheWrite, total), (usage.Cost.Input, usage.Cost.Output, usage.Cost.CacheRead, usage.Cost.CacheWrite, usage.Cost.Total));

    private static async Task AnthropicPromptLengthPricing()
    {
        var haiku = CatalogRow("anthropic", "claude-haiku-5-5");
        Equal("""{"input":0.1,"output":0.5,"cacheRead":0.01,"cacheWrite":0.125,"tiers":[{"inputTokensAbove":100000,"input":0.5,"output":2.5,"cacheRead":0.05,"cacheWrite":0.625}]}""",
            haiku.Value.GetProperty("cost").GetRawText());
        async Task<AssistantMessage> Usage(JsonData metadata, string responseModel, object startUsage, int output)
        {
            static string Frame(string type, object value) => "event: " + type + "\ndata: " + JsonSerializer.Serialize(value) + "\n\n";
            var stream = Frame("message_start", new { type = "message_start", message = new { id = "authored", role = "assistant", model = responseModel, content = Array.Empty<object>(), usage = startUsage } })
                + Frame("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } })
                + Frame("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = "ok" } })
                + Frame("content_block_stop", new { type = "content_block_stop", index = 0 })
                + Frame("message_delta", new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = output } })
                + Frame("message_stop", new { type = "message_stop" });
            var model = new ModelDescriptor(metadata.Value.GetProperty("id").GetString()!, "anthropic-messages", "anthropic");
            using var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(stream, Encoding.UTF8, "text/event-stream") }));
            // Native composition: the catalog row binds rates and fallback costs (Haiku 5.5's managed effort included).
            using var provider = NativeProviderFactory.CreateAnthropic(model, new("https://api.anthropic.com/"), Key,
                new(MaximumTokens: 4096, ModelReasoning: true, ThinkingEnabled: false), null, handler, metadata);
            var result = await new ChatClient(provider).CompleteAsync(new(model, [Ask], 1)).WaitAsync(Deadline);
            Equal(StopReason.Stop, result.Message.StopReason);
            return result.Message;
        }
        // Exactly 100000 input tokens, cache reads included: base rates.
        Cost((await Usage(haiku, "claude-haiku-5-5", new { input_tokens = 99000, cache_read_input_tokens = 1000, output_tokens = 0 }, 1000)).Usage,
            0.0099m, 0.0005m, 0.00001m, 0m, 0.01041m);
        // One cache read more: the tier prices the whole request.
        Cost((await Usage(haiku, "claude-haiku-5-5", new { input_tokens = 99000, cache_read_input_tokens = 1001, output_tokens = 0 }, 1000)).Usage,
            0.049499999999999995m, 0.0025m, 0.000050050000000000004m, 0m, 0.05205005m);
        // Cache writes count too; 1h writes cost twice the selected input rate (6000 x 0.125 + 4000 x 0.2 at base).
        Cost((await Usage(haiku, "claude-haiku-5-5", new { input_tokens = 90000, cache_creation_input_tokens = 10000, cache_creation = new { ephemeral_1h_input_tokens = 4000 }, output_tokens = 0 }, 500)).Usage,
            0.009000000000000001m, 0.00025m, 0m, 0.00155m, 0.0108m);
        // One write more: 6001 x 0.625 + 4000 x 1.0 per million.
        Cost((await Usage(haiku, "claude-haiku-5-5", new { input_tokens = 90000, cache_creation_input_tokens = 10001, cache_creation = new { ephemeral_1h_input_tokens = 4000 }, output_tokens = 0 }, 500)).Usage,
            0.045m, 0.00125m, 0m, 0.007750625m, 0.054000625m);
        // compat.allowedFallbackModels: an answer from the listed fallback model is priced with that entry's cost.
        var fable = CatalogRow("anthropic", "claude-fable-5");
        var fallback = await Usage(fable, "claude-opus-4-8", new { input_tokens = 1000, output_tokens = 0 }, 100);
        Equal("claude-opus-4-8", fallback.ExtraProperties!.TryGet("responseModel", out var answered) ? answered!.Value.GetString() : null);
        Cost(fallback.Usage, 0.005m, 0.0025m, 0m, 0m, 0.0075m);
        Cost((await Usage(fable, "claude-fable-5", new { input_tokens = 1000, output_tokens = 0 }, 100)).Usage, 0.01m, 0.005m, 0m, 0m, 0.015m);
    }

    private static async Task SharedPromptLengthPricing()
    {
        // Completions (binary64): the OpenRouter catalog row carries the Haiku tier. At pi-ai 1.5.0 ~anthropic/claude-haiku-latest is
        // an anthropic-messages row; the batch Haiku 5.5 row keeps the 100000 threshold at half the rates.
        var latest = CatalogRow("openrouter", "anthropic/claude-haiku-5.5:batch");
        var router = new ModelDescriptor("anthropic/claude-haiku-5.5:batch", "openai-completions", "openrouter");
        async Task<TokenUsage> Completions(int prompt, int cached, int written)
        {
            var usage = "{\"choices\":[],\"usage\":{\"prompt_tokens\":" + prompt + ",\"completion_tokens\":1000,\"prompt_tokens_details\":{\"cached_tokens\":" + cached + ",\"cache_write_tokens\":" + written + "}}}";
            using var handler = new Handler(_ => Task.FromResult(Sse(null, "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: " + usage + "\n\ndata: [DONE]\n\n")));
            using var provider = NativeProviderFactory.CreateCompletions(router, new("https://openrouter.ai/api/v1/chat/completions"), Key, new(Reasoning: true, SupportsDeveloperRole: false),
                new(MaxTokensField: "max_tokens", SupportsStore: false, SupportsLongCacheRetention: false) { ModelMetadata = latest }, handler, latest);
            return (await new ChatClient(provider).CompleteAsync(new(router, [Ask], 1)).WaitAsync(Deadline)).Message.Usage;
        }
        Cost(await Completions(100000, 1000, 0), 0.00495m, 0.00025m, 0.000005m, 0m, 0.005205m);
        Cost(await Completions(100001, 1001, 0), 0.024749999999999998m, 0.00125m, 0.000025025000000000002m, 0m, 0.026025025m);
        Cost(await Completions(100001, 0, 10001), 0.0225m, 0.00125m, 0m, 0.0031253125m, 0.0268753125m);

        // Responses (binary64): GPT-5.4 at its 272000 threshold, cached tokens included in input_tokens.
        var gpt = CatalogRow("openai", "gpt-5.4");
        var gptModel = new ModelDescriptor("gpt-5.4", "openai-responses", "openai");
        async Task<TokenUsage> Responses(int input, int cached)
        {
            var completed = "{\"type\":\"response.completed\",\"response\":{\"id\":\"r\",\"status\":\"completed\",\"output\":[],\"usage\":{\"input_tokens\":" + input +
                ",\"input_tokens_details\":{\"cached_tokens\":" + cached + "},\"output_tokens\":1000,\"total_tokens\":" + (input + 1000) + "}}}";
            using var handler = new Handler(_ => Task.FromResult(Sse(completed)));
            using var provider = NativeProviderFactory.CreateResponses(gptModel, new("https://api.openai.com/v1/responses"), Key, new(true), null, handler, gpt);
            return (await new ChatClient(provider).CompleteAsync(new(gptModel, [Ask], 1)).WaitAsync(Deadline)).Message.Usage;
        }
        Cost(await Responses(272000, 2000), 0.675m, 0.015000000000000001m, 0.0005m, 0m, 0.6905m);
        Cost(await Responses(272001, 2001), 1.35m, 0.022500000000000003m, 0.0010004999999999999m, 0m, 1.3735005m);

        // Authored tiers in source order [1000, 500, 1000]: exactly 1000 selects 500, 1001 selects the first 1000 tier, 501 selects 500.
        const string tiers = """[{"inputTokensAbove":1000,"input":4,"output":6,"cacheRead":1,"cacheWrite":0},{"inputTokensAbove":500,"input":9,"output":9,"cacheRead":9,"cacheWrite":0},{"inputTokensAbove":1000,"input":7,"output":7,"cacheRead":7,"cacheWrite":0}]""";
        // Google (binary64): input = promptTokenCount - cachedContentTokenCount; no cache writes.
        var google = JsonData.Parse(GoogleMetadata().ToString().Replace("\"cacheWrite\":0}", "\"cacheWrite\":0,\"tiers\":" + tiers + "}", StringComparison.Ordinal));
        async Task<TokenUsage> Google(int prompt, int cached)
        {
            var chunk = "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"ok\"}]},\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":" + prompt +
                ",\"cachedContentTokenCount\":" + cached + ",\"candidatesTokenCount\":10,\"totalTokenCount\":" + (prompt + 10) + "}}";
            using var handler = new Handler(_ => Task.FromResult(Sse(null, "data: " + chunk + "\n\n")));
            using var client = new HttpClient(handler);
            var transport = new GoogleGenerativeAIHttpTransport(client, Gemini, new GoogleGenerativeAIOptions(google, Key));
            return (await new ChatClient(transport).CompleteAsync(new(Gemini, [Ask], 1)).WaitAsync(Deadline)).Message.Usage;
        }
        Cost(await Google(1000, 200), 0.0072m, 0.00009m, 0.0018m, 0m, 0.009089999999999999m);
        Cost(await Google(1001, 201), 0.0031999999999999997m, 0.00006m, 0.00020099999999999998m, 0m, 0.0034609999999999997m);
        Cost(await Google(501, 1), 0.0045000000000000005m, 0.00009m, 0.000009m, 0m, 0.004599000000000001m);

        // Mistral (binary64): input = prompt_tokens - cached tokens.
        var mistralModel = new ModelDescriptor("mistral-fixture", "mistral-conversations", "mistral");
        var endpoint = new Uri("https://api.mistral.ai/");
        async Task<TokenUsage> Mistral(int prompt, int cached)
        {
            var usage = "{\"choices\":[],\"usage\":{\"prompt_tokens\":" + prompt + ",\"completion_tokens\":10,\"prompt_tokens_details\":{\"cached_tokens\":" + cached + "},\"total_tokens\":" + (prompt + 10) + "}}";
            using var handler = new Handler(_ => Task.FromResult(Sse(null, "data: {\"id\":\"m\",\"choices\":[{\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: " + usage + "\n\ndata: [DONE]\n\n")));
            var costs = new MistralTokenCosts(2, 3, 0.5, 0) { Tiers = [new(1000, 4, 6, 1, 0), new(500, 9, 9, 9, 0), new(1000, 7, 7, 7, 0)] };
            using var provider = NativeProviderFactory.CreateMistral(mistralModel, endpoint, Key, new MistralTextOptions(endpoint, true, costs, "offline-fixture"), handler);
            return (await new ChatClient(provider).CompleteAsync(new(mistralModel, [Ask], 1)).WaitAsync(Deadline)).Message.Usage;
        }
        Cost(await Mistral(1000, 200), 0.0072m, 0.00009m, 0.0018m, 0m, 0.009089999999999999m);
        Cost(await Mistral(1001, 201), 0.0031999999999999997m, 0.00006m, 0.00020099999999999998m, 0m, 0.0034609999999999997m);
        Cost(await Mistral(501, 1), 0.0045000000000000005m, 0.00009m, 0.000009m, 0m, 0.004599000000000001m);
    }

    // ---------------------------------------------------------------- helpers

    private static TranscriptEntry Entry(string json) { var owned = JsonData.Parse(json); return new(owned.Value.GetProperty("role").GetString()!, owned); }
    private static TranscriptEntry AnthropicAssistant(StopReason reason, params AssistantContent[] content) =>
        new("assistant", PiWireJson.WriteMessage(new("anthropic-messages", "anthropic", "fixture-haiku", 2, content.ToImmutableArray(), TokenUsage.Zero, reason)));
    private static HttpResponseMessage Sse(string? dto, string? raw = null) => new(HttpStatusCode.OK)
    { Content = new StringContent(raw ?? "data: " + dto + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
    private static void BodyEqual(string expected, string actual) { bodyComparisons++; Equal(expected, actual); }
    private static void Equal<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"Expected {expected}{Environment.NewLine}Actual   {actual}"); }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    // The owned timer receives the backoff at whole-millisecond resolution.
    private static void Timer(TimeSpan decided, TimeSpan due) => Check(due <= decided && decided - due < TimeSpan.FromMilliseconds(1), $"Timer {due} differs from backoff {decided}.");
    private static void ThrowsAnthropic(AnthropicRequestFailure failure, Action action)
    {
        try { action(); } catch (AnthropicRequestException error) when (error.Failure == failure) { return; }
        throw new InvalidOperationException("Expected " + failure);
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request);
    }

    /// <summary>Controlled clock: timers wait until the test fires them and report their requested delay.</summary>
    private sealed class Clock : TimeProvider
    {
        private readonly Channel<(ManualTimer Timer, TimeSpan Due)> _pending = Channel.CreateUnbounded<(ManualTimer, TimeSpan)>();
        public override DateTimeOffset GetUtcNow() => new(2026, 10, 3, 0, 0, 0, TimeSpan.Zero);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        { var timer = new ManualTimer(callback, state); _pending.Writer.TryWrite((timer, dueTime)); return timer; }
        public async Task<TimeSpan> FireNextAsync()
        { var (timer, due) = await _pending.Reader.ReadAsync().AsTask().WaitAsync(Deadline); timer.Fire(); return due; }
        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            private int _disposed;
            public void Fire() { if (Volatile.Read(ref _disposed) == 0) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
