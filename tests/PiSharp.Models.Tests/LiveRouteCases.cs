using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using PiSharp.AI;
using PiSharp.AI.Catalogs;
using PiSharp.Cli.Commands;
using PiSharp.Cli.Models;
using PiSharp.Cli.Settings;
using PiSharp.Contracts;

// The CLI live route (SettingsModelSelection → LiveSessionSelection → LiveSessionConnection → NativeProviderFactory) for one model of
// every built-in provider, against a fake HTTP endpoint: models.ts createProvider sends each API to the model's baseUrl with the
// provider's environment key. Expectations are authored from the upstream API clients' base-URL handling.
internal static partial class Program
{
    internal static readonly List<string> LiveRoutes = [];
    private sealed record Seen(string Url, IReadOnlyDictionary<string, string> Headers, string? Body);

    private sealed class LiveEndpoint(Func<Seen, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private readonly List<Seen> requests = [];
        internal Seen[] Snapshot() { lock (requests) return [.. requests]; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(pair => pair.Key, pair => string.Join(",", pair.Value), StringComparer.OrdinalIgnoreCase);
            var seen = new Seen(request.RequestUri!.ToString(), headers, request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            lock (requests) requests.Add(seen);
            return respond(seen);
        }
    }

    private const string CompletionsSse = "data: {\"id\":\"c\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
    private const string ResponsesSse = "data: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"type\":\"message\",\"id\":\"m\",\"content\":[]}}\n\n" +
        "data: {\"type\":\"response.output_text.delta\",\"output_index\":0,\"item_id\":\"m\",\"delta\":\"ok\"}\n\n" +
        "data: {\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{\"type\":\"message\",\"id\":\"m\",\"content\":[{\"type\":\"output_text\",\"text\":\"ok\"}]}}\n\n" +
        "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"r\",\"status\":\"completed\",\"output\":[],\"usage\":{\"input_tokens\":5,\"output_tokens\":3,\"total_tokens\":8}}}\n\n";
    private static string MessagesSse(string model)
    {
        static string Frame(string type, object value) => "event: " + type + "\ndata: " + JsonSerializer.Serialize(value) + "\n\n";
        return Frame("message_start", new { type = "message_start", message = new { id = "m", role = "assistant", model, content = Array.Empty<object>(), usage = new { input_tokens = 2, output_tokens = 0 } } })
            + Frame("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } })
            + Frame("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = "ok" } })
            + Frame("content_block_stop", new { type = "content_block_stop", index = 0 })
            + Frame("message_delta", new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 1 } })
            + Frame("message_stop", new { type = "message_stop" });
    }

    private static HttpResponseMessage Respond(Seen seen, string model)
    {
        string? body = seen.Url.Contains("/chat/completions", StringComparison.Ordinal) ? CompletionsSse :
            seen.Url.Contains("/responses", StringComparison.Ordinal) ? ResponsesSse :
            seen.Url.Contains("/v1/messages", StringComparison.Ordinal) ? MessagesSse(model) : null;
        return body is null
            ? new(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":{\"message\":\"authored fake endpoint\"}}", Encoding.UTF8, "application/json") }
            : new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };
    }

    private static IEnumerable<(string, Func<Task>)> LiveRouteCases() =>
    [
        ("live.one-model-per-provider-against-fake-http", LiveEveryProvider),
        ("live.provider-api-routes-are-available-before-any-request", LiveUnsupported),
        ("live.models-json-custom-provider-headers-and-auth-header", LiveCustomProvider),
        ("live.models-json-unset-max-tokens-omits-output-cap", LiveUnsetMaxTokens),
        ("live.models-json-custom-azure-and-apikey-header", LiveCustomAzureAndApiKeyHeader),
        ("live.models-json-key-and-headers-for-anthropic-azure-and-mistral", LiveConfiguredHeaders),
        ("live.cli-patterns-fallback-thinking-and-ambiguity", LivePatterns),
        ("live.scoped-models-and-settings-defaults", LiveScoped),
        ("live.legacy-pinned-parse-still-exact", Sync(LiveLegacyParse)),
    ];

    private static ChatRequest Request(ModelDescriptor model) =>
        new(model, [new("user", JsonData.Parse("""{"role":"user","content":"hello","timestamp":1}"""))], 1);

    private static async Task<StreamEvent?> Drive(IChatTransport transport, ModelDescriptor model)
    {
        StreamEvent? last = null;
        try { await foreach (var frame in transport.StreamAsync(Request(model))) last = frame; }
        catch (Exception error) when (error is not OperationCanceledException) { }
        return last;
    }

    private static string? LiveModelFor(string provider)
    {
        var chat = ReviewedModelCatalog.Apply(provider, BuiltinModelCatalog.Has(provider) ? BuiltinModelCatalog.Get(provider) : null)!.Models.Where(model => model.Type == CatalogModelType.Chat &&
            LiveSessionSelection.SupportedApi(provider, model.DeclaredApi)).ToList();
        if (chat.Count == 0) return null;
        return chat.FirstOrDefault(model => model.Id == ModelResolver.DefaultModelFor(provider))?.Id ?? chat[0].Id;
    }

    private static async Task LiveEveryProvider()
    {
        var routed = new List<string>();
        foreach (var provider in BuiltinProviders.All)
        {
            // IMPL-A1's provider APIs (AWS, OAuth and Cloudflare/Vertex routes) are pinned by PiSharp.ProviderApis.Tests.
            if (ProviderApiRoutes.Contains(provider.Id) || LiveModelFor(provider.Id) is not { } id) continue;
            var variable = ProviderEnvironmentKeys.GetApiKeyVariables(provider.Id)![^1];
            var key = "test-key-" + provider.Id;
            var endpoint = new LiveEndpoint(seen => Respond(seen, id));
            var runtime = new LiveSessionRuntime(Env((variable, key), ("AZURE_OPENAI_BASE_URL", "https://pisharp-res.openai.azure.com/openai/v1")), () => endpoint);
            var selection = await new SettingsModelSelection(null, provider.Id + "/" + id, null).ResolveAsync(null, runtime, null, false, CancellationToken.None);
            Equal(provider.Id, selection.Model.Provider, provider.Id + " provider"); Equal(id, selection.Model.Id, provider.Id + " model");
            if (provider.Id == "anthropic") { routed.Add("anthropic: resolved Anthropic route (AnthropicAuthSync/CliSync)"); continue; }
            var api = selection.Model.Api;
            using var connection = selection.Connect(runtime);
            var last = await Drive(connection.CreateTransport(), selection.Model);
            var seen = endpoint.Snapshot();
            Check(seen.Length >= 1, provider.Id + " sent no request");
            var request = seen[0];
            var baseUrl = provider.Id == "azure" ? "https://pisharp-res.openai.azure.com/openai/v1" : selection.Definition.BaseUrl.TrimEnd('/');
            var expected = api switch
            {
                "openai-completions" when provider.Id != "azure" => baseUrl + "/chat/completions", "openai-responses" => baseUrl + "/responses",
                "anthropic-messages" => baseUrl + "/v1/messages?beta=true", _ => null
            };
            if (expected is not null) Equal(expected, request.Url, provider.Id + " endpoint");
            else Check(request.Url.StartsWith(baseUrl, StringComparison.Ordinal), $"{provider.Id} endpoint {request.Url} outside {baseUrl}");
            Check(request.Headers.Values.Any(value => value.Contains(key, StringComparison.Ordinal)), provider.Id + " key not sent");
            Check(api == "google-generative-ai" ? request.Url.Contains(Uri.EscapeDataString(id).Replace("%2F", "/"), StringComparison.Ordinal) || request.Url.Contains(id, StringComparison.Ordinal)
                : request.Body!.Contains(JsonSerializer.Serialize(id), StringComparison.Ordinal) || provider.Id == "azure", provider.Id + " model not sent");
            if (api is "openai-completions" or "openai-responses" or "anthropic-messages" && provider.Id != "azure")
                Check(last is StreamDone, $"{provider.Id} {api} stream did not complete: {last?.GetType().Name}");
            routed.Add($"{provider.Id}: {api} {request.Url}");
        }
        Equal(36, routed.Count, "providers with a live route: " + string.Join("; ", routed));
        LiveRoutes.AddRange(routed);
    }

    private static readonly string[] ProviderApiRoutes = ["amazon-bedrock", "openai-codex", "github-copilot", "cloudflare-workers-ai", "cloudflare-ai-gateway", "google-vertex"];

    /// <summary>The APIs IMPL-A1 added are no longer refused with LiveApiUnavailable; selection itself sends nothing.</summary>
    private static async Task LiveUnsupported()
    {
        foreach (var (provider, variable) in new[] { ("amazon-bedrock", "AWS_PROFILE"), ("openai-codex", "OPENAI_API_KEY"), ("github-copilot", "COPILOT_GITHUB_TOKEN"),
            ("cloudflare-workers-ai", "CLOUDFLARE_API_KEY"), ("cloudflare-ai-gateway", "CLOUDFLARE_API_KEY"), ("google-vertex", "GOOGLE_CLOUD_API_KEY") })
        {
            var id = ModelResolver.DefaultModelFor(provider)!;
            var endpoint = new LiveEndpoint(seen => Respond(seen, id));
            var runtime = new LiveSessionRuntime(Env((variable, "k")), () => endpoint);
            try { await new SettingsModelSelection(null, provider + "/" + id, null).ResolveAsync(null, runtime, null, false, CancellationToken.None); }
            catch (LiveSessionException error) { Check(error.Code != "LiveApiUnavailable", provider + " still has no live route: " + error.Message); }
            Equal(0, endpoint.Snapshot().Length, provider + " requests");
        }
        // resolveCliModel knows providers from chat models only: a classifier-only provider is unknown to --provider.
        var classifier = await ThrowsAsync<LiveSessionException>(() => new SettingsModelSelection("typesafe", "anything", null)
            .ResolveAsync(null, new LiveSessionRuntime(Env(), () => null), null, false, CancellationToken.None), "classifier-only");
        Check(classifier.Code == "UnknownLiveModel" && classifier.Message == "Unknown provider \"typesafe\". Use --list-models to see available providers/models.", classifier.Message);
    }

    // provider-composer composeApiKeyAuth and model-runtime getAuth: a models.json apiKey authenticates a provider with nothing stored
    // (anthropic included), and the configured provider and model headers reach every request (anthropic, azure and mistral included).
    private static Task LiveConfiguredHeaders() => WithTemp("live-configured", async root =>
    {
        var models = Path.Combine(root, "models.json");
        await File.WriteAllTextAsync(models, """
            {"providers":{"anthropic":{"apiKey":"cfg-anthropic-key","headers":{"X-Proxy":"p1"}},"azure":{"headers":{"X-Az":"a1"}},"mistral":{"headers":{"X-Mi":"m1"}}}}
            """);
        var endpoint = new LiveEndpoint(_ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":{"message":"refused"}}""") });
        var runtime = new LiveSessionRuntime(Env(("AZURE_OPENAI_API_KEY", "az-key"), ("AZURE_OPENAI_BASE_URL", "https://az.invalid/openai/v1"), ("MISTRAL_API_KEY", "mi-key")),
            () => endpoint, ModelsPath: models);
        var anthropic = await new SettingsModelSelection("anthropic", LiveModelFor("anthropic"), null).ResolveAsync(null, runtime, null, false, CancellationToken.None);
        var (authentication, handler, reresolve, retention) = await anthropic.ResolveAnthropicAsync(runtime, CancellationToken.None);
        await using (var connection = await anthropic.ConnectResolvedAnthropicAsync(authentication, handler, CancellationToken.None, reresolve, retention))
            await Drive(connection.CreateTransport(), anthropic.Model);
        var sent = endpoint.Snapshot()[^1];
        Equal("cfg-anthropic-key", sent.Headers["x-api-key"], "models.json apiKey for anthropic"); Equal("p1", sent.Headers["X-Proxy"], "anthropic provider header");
        foreach (var (provider, header, value) in new[] { ("azure", "X-Az", "a1"), ("mistral", "X-Mi", "m1") })
        {
            var selection = await new SettingsModelSelection(provider, LiveModelFor(provider), null).ResolveAsync(null, runtime, null, false, CancellationToken.None);
            using (var connection = selection.Connect(runtime)) await Drive(connection.CreateTransport(), selection.Model);
            Equal(value, endpoint.Snapshot()[^1].Headers.GetValueOrDefault(header), provider + " configured header");
        }
    });

    private static Task LiveCustomProvider() => WithTemp("live-custom", async root =>
    {
        var models = Path.Combine(root, "models.json");
        await File.WriteAllTextAsync(models, """
            {"providers":{"lab":{"name":"Lab","baseUrl":"http://127.0.0.1:8123/v1","apiKey":"${LAB_KEY}","api":"openai-completions","authHeader":true,
              "headers":{"X-Team":"$TEAM"},"compat":{"supportsDeveloperRole":false,"maxTokensField":"max_tokens"},
              "models":[{"id":"lab-coder","reasoning":false,"input":["text"],"contextWindow":32768,"maxTokens":4096,"headers":{"X-Model":"coder"}}]},
              "groq":{"baseUrl":"https://groq-proxy.invalid/openai/v1"}}}
            """);
        var endpoint = new LiveEndpoint(seen => Respond(seen, "lab-coder"));
        var runtime = new LiveSessionRuntime(Env(("LAB_KEY", "lab-secret"), ("TEAM", "red"), ("GROQ_API_KEY", "gk")), () => endpoint, ModelsPath: models);
        var selection = await new SettingsModelSelection(null, "lab-coder", null).ResolveAsync(null, runtime, null, false, CancellationToken.None);
        Equal(new ModelDescriptor("lab-coder", "openai-completions", "lab"), selection.Model, "bare id resolves the custom model");
        using (var connection = selection.Connect(runtime))
            Check(await Drive(connection.CreateTransport(), selection.Model) is StreamDone, "custom stream completes");
        var request = endpoint.Snapshot().Single();
        Equal("http://127.0.0.1:8123/v1/chat/completions", request.Url, "custom endpoint");
        Equal("Bearer lab-secret", request.Headers["Authorization"], "authHeader bearer");
        Equal("red", request.Headers["X-Team"], "provider header"); Equal("coder", request.Headers["X-Model"], "model header");
        using (var body = JsonDocument.Parse(request.Body!))
        {
            Equal("lab-coder", body.RootElement.GetProperty("model").GetString(), "body model");
            Check(body.RootElement.TryGetProperty("max_tokens", out _) && !body.RootElement.TryGetProperty("max_completion_tokens", out _), "compat maxTokensField");
        }
        // A built-in provider with a models.json baseUrl override leaves its fixed route and keeps its environment key.
        var groq = await new SettingsModelSelection("groq", "gpt-oss-120b", null).ResolveAsync(null, runtime, null, false, CancellationToken.None);
        using (var connection = groq.Connect(runtime)) await Drive(connection.CreateTransport(), groq.Model);
        var proxied = endpoint.Snapshot()[^1];
        Equal("https://groq-proxy.invalid/openai/v1/chat/completions", proxied.Url, "overridden base URL");
        Equal("Bearer gk", proxied.Headers["Authorization"], "groq key");
        // A missing key refuses the session before any request.
        var refused = await new SettingsModelSelection(null, "lab/lab-coder", null).ResolveAsync(null,
            new LiveSessionRuntime(Env(), () => endpoint, ModelsPath: models), null, false, CancellationToken.None);
        var missing = Throws<LiveSessionException>(() => refused.Connect(new LiveSessionRuntime(Env(), () => endpoint, ModelsPath: models)), "missing key");
        Equal("MissingLiveApiKey", missing.Code, "missing key code");
        Equal("Failed to resolve API key for provider \"lab\" from environment variable: LAB_KEY", missing.Message, "missing key message");
    });

    private static Task LiveUnsetMaxTokens() => WithTemp("live-unset-max-tokens", async root =>
    {
        var models = Path.Combine(root, "models.json");
        await File.WriteAllTextAsync(models, """
            {"providers":{
              "local":{
                "baseUrl":"http://127.0.0.1:8124/v1","apiKey":"local-key","api":"openai-completions",
                "models":[
                  {"id":"uncapped","reasoning":true,"input":["text"],"contextWindow":187648},
                  {"id":"explicit-cap","reasoning":false,"input":["text"],"contextWindow":32768,"maxTokens":4096},
                  {"id":"disabled-cap","reasoning":false,"input":["text"],"contextWindow":32768,"maxTokens":4096,"compat":{"supportsMaxOutputTokens":false}},
                  {"id":"forced-default","reasoning":false,"input":["text"],"contextWindow":32768,"compat":{"supportsMaxOutputTokens":true}},
                  {"id":"overridden-cap","reasoning":false,"input":["text"],"contextWindow":32768}
                ],
                "modelOverrides":{"overridden-cap":{"maxTokens":2048}}
              },
              "local-resp":{
                "baseUrl":"http://127.0.0.1:8124/v1","apiKey":"local-key","api":"openai-responses",
                "models":[{"id":"resp-uncapped","reasoning":false,"input":["text"],"contextWindow":128000}]
              }
            }}
            """);
        var endpoint = new LiveEndpoint(seen => Respond(seen, "m"));
        var runtime = new LiveSessionRuntime(Env(), () => endpoint, ModelsPath: models);

        async Task<JsonElement> SendBodyAsync(string provider, string id, bool useModelMaximum = true)
        {
            var selection = await new SettingsModelSelection(provider, id, null) { UseModelMaximumTokens = useModelMaximum }
                .ResolveAsync(null, runtime, null, false, CancellationToken.None);
            using var connection = selection.Connect(runtime);
            Check(await Drive(connection.CreateTransport(), selection.Model) is StreamDone, $"{provider}/{id} completed");
            return JsonDocument.Parse(endpoint.Snapshot()[^1].Body!).RootElement.Clone();
        }

        var uncapped = await SendBodyAsync("local", "uncapped");
        Check(!uncapped.TryGetProperty("max_completion_tokens", out _) && !uncapped.TryGetProperty("max_tokens", out _),
            "unset maxTokens omits max_completion_tokens and max_tokens: " + uncapped);

        var uncappedLowBudget = await SendBodyAsync("local", "uncapped", useModelMaximum: false);
        Check(!uncappedLowBudget.TryGetProperty("max_completion_tokens", out _) && !uncappedLowBudget.TryGetProperty("max_tokens", out _),
            "unset maxTokens omits output cap even when useModelMaximum is false: " + uncappedLowBudget);

        var explicitCap = await SendBodyAsync("local", "explicit-cap");
        Equal(4096, explicitCap.GetProperty("max_completion_tokens").GetInt32(), "explicit maxTokens still sends cap");

        var disabledCap = await SendBodyAsync("local", "disabled-cap");
        Check(!disabledCap.TryGetProperty("max_completion_tokens", out _) && !disabledCap.TryGetProperty("max_tokens", out _),
            "compat.supportsMaxOutputTokens: false omits cap even when maxTokens is set: " + disabledCap);

        var forcedDefault = await SendBodyAsync("local", "forced-default");
        Equal(16384, forcedDefault.GetProperty("max_completion_tokens").GetInt32(), "compat.supportsMaxOutputTokens: true keeps default 16384");

        var overriddenCap = await SendBodyAsync("local", "overridden-cap");
        Equal(2048, overriddenCap.GetProperty("max_completion_tokens").GetInt32(), "modelOverrides maxTokens re-enables output cap");

        var respUncapped = await SendBodyAsync("local-resp", "resp-uncapped");
        Check(!respUncapped.TryGetProperty("max_output_tokens", out _), "unset maxTokens on openai-responses omits max_output_tokens: " + respUncapped);
    });

    private static Task LiveCustomAzureAndApiKeyHeader() => WithTemp("live-custom-azure", async root =>
    {
        var models = Path.Combine(root, "models.json");
        await File.WriteAllTextAsync(models, """
            {"providers":{
              "my-azure-resp":{
                "baseUrl":"https://myres.openai.azure.com/openai/v1",
                "apiKey":"$AZ_RESP_KEY",
                "api":"azure-openai-responses",
                "compat":{"azureApiVersion":"2025-04-01-preview"},
                "models":[
                  {"id":"gpt-5-dep","reasoning":true,"input":["text","image"],"contextWindow":200000},
                  {"id":"gpt-5-capped","reasoning":false,"input":["text"],"contextWindow":200000,"maxTokens":4096}
                ]
              },
              "my-azure-chat":{
                "baseUrl":"https://myres.openai.azure.com/openai/deployments/gpt4-dep?api-version=2024-10-21",
                "apiKey":"$AZ_CHAT_KEY",
                "api":"openai-completions",
                "compat":{"apiKeyHeader":"api-key"},
                "models":[{"id":"gpt4-dep","reasoning":false,"input":["text"],"contextWindow":128000}]
              },
              "my-apim-resp":{
                "baseUrl":"https://gateway.example.test/openai/v1",
                "apiKey":"$APIM_KEY",
                "api":"openai-responses",
                "compat":{"apiKeyHeader":"Ocp-Apim-Subscription-Key"},
                "models":[{"id":"gpt-5","reasoning":false,"input":["text"],"contextWindow":128000,"maxTokens":2048}]
              }
            }}
            """);
        var endpoint = new LiveEndpoint(seen => Respond(seen, "m"));
        var runtime = new LiveSessionRuntime(Env(("AZ_RESP_KEY", "az-resp-secret"), ("AZ_CHAT_KEY", "az-chat-secret"), ("APIM_KEY", "apim-secret")),
            () => endpoint, ModelsPath: models);

        async Task<Seen> SendAsync(string provider, string id)
        {
            var selection = await new SettingsModelSelection(provider, id, null) { UseModelMaximumTokens = true }
                .ResolveAsync(null, runtime, null, false, CancellationToken.None);
            using var connection = selection.Connect(runtime);
            Check(await Drive(connection.CreateTransport(), selection.Model) is StreamDone, $"{provider}/{id} completed");
            return endpoint.Snapshot()[^1];
        }

        var azUncapped = await SendAsync("my-azure-resp", "gpt-5-dep");
        Equal("https://myres.openai.azure.com/openai/v1/responses?api-version=2025-04-01-preview", azUncapped.Url, "custom azure-openai-responses URL");
        Equal("az-resp-secret", azUncapped.Headers["api-key"], "custom azure-openai-responses api-key header");
        Check(!azUncapped.Headers.ContainsKey("authorization"), "custom azure-openai-responses omits Authorization");
        var azUncappedBody = JsonDocument.Parse(azUncapped.Body!).RootElement;
        Check(!azUncappedBody.TryGetProperty("max_output_tokens", out _), "omitted maxTokens on custom azure-openai-responses omits max_output_tokens");

        var azCapped = await SendAsync("my-azure-resp", "gpt-5-capped");
        var azCappedBody = JsonDocument.Parse(azCapped.Body!).RootElement;
        Equal(4096, azCappedBody.GetProperty("max_output_tokens").GetInt32(), "explicit maxTokens on custom azure-openai-responses sends max_output_tokens");

        var azChat = await SendAsync("my-azure-chat", "gpt4-dep");
        Equal("https://myres.openai.azure.com/openai/deployments/gpt4-dep/chat/completions?api-version=2024-10-21", azChat.Url, "deployment URL preserves api-version query");
        Equal("az-chat-secret", azChat.Headers["api-key"], "compat.apiKeyHeader sends api-key on openai-completions");
        Check(!azChat.Headers.ContainsKey("authorization"), "compat.apiKeyHeader omits Authorization on openai-completions");

        var apimResp = await SendAsync("my-apim-resp", "gpt-5");
        Equal("https://gateway.example.test/openai/v1/responses", apimResp.Url, "APIM openai-responses URL");
        Equal("apim-secret", apimResp.Headers["Ocp-Apim-Subscription-Key"], "compat.apiKeyHeader sends custom header on openai-responses");
        Check(!apimResp.Headers.ContainsKey("authorization"), "compat.apiKeyHeader omits Authorization on openai-responses");
    });

    private static async Task LivePatterns()
    {
        var endpoint = new LiveEndpoint(seen => Respond(seen, "x"));
        var runtime = new LiveSessionRuntime(Env(("OPENAI_API_KEY", "ok"), ("GROQ_API_KEY", "gk")), () => endpoint);
        async Task<(LiveSessionSelection Selection, string Diagnostics)> Select(SettingsModelSelection request, LiveSessionRuntime? custom = null)
        {
            using var diagnostics = new StringWriter();
            var selection = await request.ResolveAsync(null, custom ?? runtime, diagnostics, false, CancellationToken.None);
            return (selection, diagnostics.ToString());
        }
        // gpt-4o-2024-11-20 exists for azure and openai; only openai is authenticated.
        Equal("openai/gpt-4o-2024-11-20", (await Select(new(null, "gpt-4o-2024-11-20", null))).Selection.Model.Provider + "/gpt-4o-2024-11-20", "sole authenticated provider");
        var ambiguous = await ThrowsAsync<LiveSessionException>(() => Select(new(null, "gpt-4o-2024-11-20", null), new LiveSessionRuntime(Env(), () => endpoint)), "ambiguous");
        Equal("Model \"gpt-4o-2024-11-20\" is ambiguous across providers: azure/gpt-4o-2024-11-20, openai/gpt-4o-2024-11-20. No matching provider is authenticated. Use --provider or provider/model.", ambiguous.Message, "ambiguous");
        var thinking = await Select(new(null, "groq/gpt-oss-120b:high", null));
        Check(thinking.Selection.Model.Id == "openai/gpt-oss-120b" && thinking.Selection.PatternThinkingLevel == "high", "fuzzy id with :high");
        var explicitThinking = await Select(new(null, "groq/gpt-oss-120b:high", null) { CliThinking = "low" });
        Equal<string?>(null, explicitThinking.Selection.PatternThinkingLevel, "--thinking takes precedence");
        var fallback = await Select(new("groq", "brand-new-model", "2048"));
        Equal("brand-new-model", fallback.Selection.Model.Id, "custom id on a known provider");
        Equal(2048, fallback.Selection.MaximumOutputTokens, "max output tokens");
        Equal("{\"type\":\"model_diagnostic\",\"level\":\"warning\",\"message\":\"Model \\u0022brand-new-model\\u0022 not found for provider \\u0022groq\\u0022. Using custom model id.\"}\n"
            .Replace("\n", Environment.NewLine), fallback.Diagnostics, "warning diagnostic");
        using (var connection = fallback.Selection.Connect(runtime)) await Drive(connection.CreateTransport(), fallback.Selection.Model);
        using (var body = JsonDocument.Parse(endpoint.Snapshot()[^1].Body!)) Equal("brand-new-model", body.RootElement.GetProperty("model").GetString(), "custom id sent");
        // Azure resolves a custom deployment id the same way (buildFallbackModel), not only exact catalog ids.
        var azureRuntime = new LiveSessionRuntime(Env(("AZURE_OPENAI_API_KEY", "az"), ("AZURE_OPENAI_BASE_URL", "https://pisharp-res.openai.azure.com/openai/v1")), () => endpoint);
        var azureFallback = await Select(new("azure", "my-deployment", null), azureRuntime);
        Equal("my-deployment", azureFallback.Selection.Model.Id, "custom id on azure");
        Check(azureFallback.Diagnostics.Contains("Model \\u0022my-deployment\\u0022 not found for provider \\u0022azure\\u0022. Using custom model id.", StringComparison.Ordinal), azureFallback.Diagnostics);
        using (var connection = azureFallback.Selection.Connect(azureRuntime)) await Drive(connection.CreateTransport(), azureFallback.Selection.Model);
        Check(endpoint.Snapshot()[^1].Body!.Contains("\"my-deployment\"", StringComparison.Ordinal), "azure custom id sent: " + endpoint.Snapshot()[^1].Body);
        var unknown = await ThrowsAsync<LiveSessionException>(() => Select(new(null, "no-such-model-anywhere", null)), "unknown");
        Check(unknown.Code == "UnknownLiveModel" && unknown.Message == "Model \"no-such-model-anywhere\" not found. Use --list-models to see available models.", unknown.Message);
        Equal("LiveOutputLimit", (await ThrowsAsync<LiveSessionException>(() => Select(new("huggingface", "meta-llama/Llama-3.1-70B-Instruct", "8192")), "limit")).Code, "output limit");
    }

    private static async Task LiveScoped()
    {
        var runtime = new LiveSessionRuntime(Env(("OPENAI_API_KEY", "ok"), ("GROQ_API_KEY", "gk")), () => null);
        var settings = new PiSharp.CodingAgent.Configuration.StartupSettingsSnapshot(JsonData.Parse(
            """{"defaultProvider":"groq","defaultModel":"openai/gpt-oss-20b","enabledModels":["groq/openai/gpt-oss-*:low","openai/gpt-4.1"]}"""),
            PiSharp.Agent.AgentPendingInputMode.OneAtATime, PiSharp.Agent.AgentPendingInputMode.OneAtATime, []);
        var inScope = await new SettingsModelSelection(null, null, null).ResolveAsync(settings, runtime, null, false, CancellationToken.None);
        Equal("groq/openai/gpt-oss-20b", inScope.Model.Provider + "/" + inScope.Model.Id, "saved default inside the scope");
        Equal("low", inScope.PatternThinkingLevel, "scoped thinking level");
        Equal(4, inScope.ScopedModels.Length, "scope size");
        var patterns = await new SettingsModelSelection(null, null, null) { ModelPatterns = ["gpt-4.1", "missing-x"] }
            .ResolveAsync(settings, runtime, null, false, CancellationToken.None);
        Equal("openai/gpt-4.1", patterns.Model.Provider + "/" + patterns.Model.Id, "--models overrides enabledModels; first scoped");
        Equal("No models match pattern \"missing-x\"", patterns.Warnings.Single(), "scope warning");
        var continuing = await new SettingsModelSelection(null, null, null).ResolveAsync(settings, runtime, null, true, CancellationToken.None);
        Equal("openai/gpt-oss-20b", continuing.Model.Id, "continuing sessions use the saved default");
        var initial = await new SettingsModelSelection(null, null, null).ResolveAsync(null, runtime, null, false, CancellationToken.None);
        Equal("openai/gpt-6.2-sol", initial.Model.Provider + "/" + initial.Model.Id, "first available provider default (Pi 1.6.0)");
        // findInitialModel: a saved default that does not exist, or whose provider has no configured auth, falls back to the first
        // available model instead of being refused.
        foreach (var (provider, id, what) in new[] { ("openai", "no-such-model", "unknown default"), ("anthropic", "claude-sonnet-4-5", "default without auth") })
        {
            var saved = new PiSharp.CodingAgent.Configuration.StartupSettingsSnapshot(JsonData.Parse(JsonSerializer.Serialize(new { defaultProvider = provider, defaultModel = id })),
                PiSharp.Agent.AgentPendingInputMode.OneAtATime, PiSharp.Agent.AgentPendingInputMode.OneAtATime, []);
            var fallen = await new SettingsModelSelection(null, null, null).ResolveAsync(saved, runtime, null, false, CancellationToken.None);
            Equal("openai/gpt-6.2-sol", fallen.Model.Provider + "/" + fallen.Model.Id, what);
        }
        var none = await ThrowsAsync<LiveSessionException>(() => new SettingsModelSelection(null, null, null)
            .ResolveAsync(null, new LiveSessionRuntime(Env(), () => null), null, false, CancellationToken.None), "nothing available");
        Check(none.Code == "NoLiveModel" && none.Message.StartsWith("No models available. Use /login", StringComparison.Ordinal), none.Message);
    }

    private static void LiveLegacyParse()
    {
        var parsed = LiveSessionSelection.Parse("deepseek", "deepseek-v4-pro", null);
        Check(parsed.Model == new ModelDescriptor("deepseek-v4-pro", "openai-completions", "deepseek") && parsed.Entry is null, "pinned parse for a new provider");
        Equal("UnknownLiveModel", Throws<LiveSessionException>(() => LiveSessionSelection.Parse("openai", "gpt-4o-mini-missing", null), "exact only").Code, "exact");
        Throws<SessionCommandException>(() => LiveSessionSelection.Parse("not-a-provider", "x", null), "unknown provider");
        Equal("google-vertex", LiveSessionSelection.Parse("google-vertex", "gemini-3.1-pro-preview", null).Model.Api, "vertex route (IMPL-A1)");
    }
}
