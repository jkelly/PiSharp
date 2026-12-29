// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): v1.9.0 model rank/label and Google AI Ultra OAuth catalog/metadata.
using System.Collections.Immutable;
using System.Text.Json.Nodes;
using PiSharp.AI.Authentication.OAuth;
using PiSharp.AI.Catalogs;
using PiSharp.Cli.Authentication;
using PiSharp.Cli.Models;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> Sync190Cases() =>
    [
        ("sync190.google-ai-ultra-oauth-and-catalog", Sync(Sync190GoogleAiUltra)),
        ("sync190.model-rank-and-label-resolver-and-listing", Sync190RankAndLabel),
        ("reviewed.gpt-6.3-astra-catalog-additions", Sync(ReviewedGpt63Astra)),
    ];

    private static void Sync190GoogleAiUltra()
    {
        Check(!BuiltinProviders.All.Any(p => p.Id == "google-ai-ultra"), "google-ai-ultra excluded from BuiltinProviders.All");
        Equal("google-interactions", BuiltinProviders.GoogleAiUltra.Apis.Single(), "google-ai-ultra api");
        var entry = ProviderAuthCatalog.Find("google-ai-ultra");
        Check(entry is not null && entry.OAuth is not null, "ProviderAuthCatalog registers google-ai-ultra");
        Equal("Google AI Ultra plan", entry!.OAuth!.Name, "oauth name");
        Equal("Sign in with Google (AI Ultra — not approved by Google)", entry.OAuth.LoginLabel, "login label");
        Equal("not approved by Google", entry.OAuth.UnavailableReason, "unavailable reason");
        Equal("Google AI Ultra plan connected", entry.OAuth.SignedInLabel, "signedIn label");
        Equal("https://www.googleapis.com/auth/generative-language.peruserquota", GoogleAiUltraOAuth.QuotaScope, "quota scope");
        Equal("openid email profile " + GoogleAiUltraOAuth.QuotaScope, GoogleAiUltraOAuth.Scopes, "scopes");

        var option = ProviderAuthCatalog.LoginOptions("oauth").Single(opt => opt.Provider.Id == "google-ai-ultra");
        Equal("not approved by Google", option.UnavailableReason, "login option unavailable reason");

        using var http = new HttpClient();
        // Blocked unconditionally even when env vars or an explicit client are supplied.
        var fromCatalog = entry.OAuth.Create(new(http,
            name => name.Contains("GOOGLE_AI_ULTRA", StringComparison.Ordinal) ? "supplied" : null,
            null, null, 0, null, new("explicit-id", "explicit-secret")));
        var cred = new OAuthCredentialSnapshot("access-123", "refresh-456", 0, ImmutableDictionary<string, string>.Empty);

        var refreshErr = Throws<InvalidOperationException>(() => fromCatalog.RefreshAsync("google-ai-ultra", cred, CancellationToken.None).GetAwaiter().GetResult(),
            "blocked Google AI Ultra refresh");
        Equal(GoogleAiUltraOAuth.NotApprovedByGoogleMessage, refreshErr.Message, "refresh blocked message");

        var authErr = Throws<InvalidOperationException>(() => fromCatalog.ToAuth(cred), "blocked Google AI Ultra ToAuth");
        Equal(GoogleAiUltraOAuth.NotApprovedByGoogleMessage, authErr.Message, "toAuth blocked message");

        var loginErr = Throws<InvalidOperationException>(() => fromCatalog.LoginAsync(new NoOpInteraction(), null, CancellationToken.None).GetAwaiter().GetResult(),
            "blocked Google AI Ultra login");
        Equal(GoogleAiUltraOAuth.NotApprovedByGoogleMessage, loginErr.Message, "login blocked message");

        var direct = new GoogleAiUltraOAuth(http, new("client-id", "client-secret"));
        Equal("Sign in with Google (AI Ultra — not approved by Google)", direct.LoginLabel, "oauth LoginLabel");
        Equal(GoogleAiUltraOAuth.NotApprovedByGoogleMessage,
            Throws<InvalidOperationException>(() => direct.LoginAsync(new NoOpInteraction(), null, CancellationToken.None).GetAwaiter().GetResult(), "direct login").Message,
            "direct login blocked");

        var registry = ModelRegistry.Create(new());
        Equal("Google AI Ultra plan", registry.GetProviderDisplayName("google-ai-ultra"), "display name");
        var resolved = ModelResolver.ResolveModelReference(new("google-ai-ultra/gemini-4-hydrogen", null, ThinkingSuffixMode.None, true), registry.GetAll(), _ => true);
        Equal(ModelReferenceStatus.Resolved, resolved.Status, "default model resolved");
        Equal("gemini-4-hydrogen", resolved.Model!.Id, "gemini-4-hydrogen id");
    }

    private sealed class NoOpInteraction : IProviderAuthInteraction
    {
        public Task<string> PromptAsync(AuthPrompt prompt, CancellationToken cancellationToken) => throw new InvalidOperationException("Should not prompt");
        public void Notify(AuthEvent authEvent) => throw new InvalidOperationException("Should not notify");
    }

    private static async Task Sync190RankAndLabel()
    {
        static RegistryModel RankedModel(string provider, string id, double? rank, string? label)
        {
            var json = new JsonObject
            {
                ["id"] = id, ["name"] = id, ["api"] = "openai-completions", ["provider"] = provider,
                ["baseUrl"] = "https://example.invalid", ["reasoning"] = false,
                ["input"] = new JsonArray("text"), ["cost"] = new JsonObject { ["input"] = 0, ["output"] = 0, ["cacheRead"] = 0, ["cacheWrite"] = 0 },
                ["contextWindow"] = 32768, ["maxTokens"] = 4096,
            };
            if (rank is { } r) json["rank"] = r;
            if (label is not null) json["label"] = label;
            return RegistryModel.FromJson(json);
        }

        // BestFuzzyMatch: lowest rank wins even against an id that sorts higher or is an alias.
        var cacheDraft = RankedModel("llama.cpp", "qwen3.8-draft", rank: 3, label: "hf cache · draft for qwen3.8");
        var preset = RankedModel("llama.cpp", "qwen3.8-preset", rank: 0, label: "preset");
        var fuzzy = ModelResolver.ResolveModelReference(new("qwen3.8", null, ThinkingSuffixMode.None, true), [cacheDraft, preset], _ => true);
        Equal(ModelReferenceStatus.Resolved, fuzzy.Status, "ranked fuzzy resolved");
        Equal("qwen3.8-preset", fuzzy.Model!.Id, "lowest rank wins BestFuzzyMatch");

        await WithTemp("sync190-listing", async root =>
        {
            var modelsPath = Path.Combine(root, "models.json");
            await File.WriteAllTextAsync(modelsPath, """
                {"providers":{"demo":{"baseUrl":"https://demo.invalid/v1","apiKey":"k","api":"openai-completions","models":[
                  {"id":"zeta-cache","rank":2,"label":"hf cache · draft","contextWindow":32000,"maxTokens":4000},
                  {"id":"alpha-preset","rank":0,"label":"preset","contextWindow":32000,"maxTokens":4000}
                ]}}}
                """);
            Registry(out var registry, modelsPath: modelsPath);
            using var output = new StringWriter(); using var error = new StringWriter();
            await ModelListing.ListAsync(registry, "preset", output, error, "/docs");
            Check(output.ToString().Contains("alpha-preset", StringComparison.Ordinal) && !output.ToString().Contains("zeta-cache", StringComparison.Ordinal),
                "listing fuzzy filter matches label: " + output);

            using var allOut = new StringWriter(); using var allErr = new StringWriter();
            await ModelListing.ListAsync(registry, "demo", allOut, allErr, "/docs");
            var lines = allOut.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Check(lines[1].Contains("alpha-preset", StringComparison.Ordinal) && lines[2].Contains("zeta-cache", StringComparison.Ordinal),
                "listing sorts by rank before id: " + allOut);
        });
    }

    private static void ReviewedGpt63Astra()
    {
        // ReleasedModelCatalog.Pi170 stays byte-pinned to @earendil-works/pi-ai@1.7.0; CurrentModelCatalog (1.12.0) ships GPT-6.3 Astra natively.
        Check(!ReleasedModelCatalog.Pi170.Get("openai")!.Models.Any(m => m.Id == "gpt-6.3-astra"), "1.7.0 pinned shard stays immutable");
        var registry = ModelRegistry.Create(new());
        var expected = new (string Provider, string Id, string Api, int Context)[]
        {
            ("openai", "gpt-6.3-astra", "openai-responses", 272000),
            ("openai-codex", "gpt-6.3-astra", "openai-codex-responses", 272000),
            ("azure", "gpt-6.3-astra", "azure-openai-responses", 272000),
            ("openrouter", "openai/gpt-6.3-astra", "openai-completions", 1050000),
            ("github-copilot", "gpt-6.3-astra", "openai-responses", 1050000),
            ("cloudflare-ai-gateway", "gpt-6.3-astra", "openai-responses", 1050000),
            ("opencode", "gpt-6.3-astra", "openai-responses", 1050000),
            ("amazon-bedrock", "global.openai.gpt-6.3-astra", "bedrock-converse-stream", 1050000),
            ("amazon-bedrock", "openai.gpt-6.3-astra", "bedrock-converse-stream", 1050000),
            ("amazon-bedrock", "us.openai.gpt-6.3-astra", "bedrock-converse-stream", 1050000),
            ("vercel-ai-gateway", "openai/gpt-6.3-astra", "anthropic-messages", 1050000),
        };
        foreach (var (provider, id, api, context) in expected)
        {
            var model = registry.Find(provider, id);
            Check(model is not null, $"missing {provider}/{id}");
            Equal(api, model!.Api, $"{provider}/{id} api");
            Equal(context, model.ContextWindow, $"{provider}/{id} contextWindow");
            Equal(128000, model.MaxTokens, $"{provider}/{id} maxTokens");
            Check(model.Reasoning, $"{provider}/{id} reasoning");
        }
        var openai = registry.Find("openai", "gpt-6.3-astra")!;
        Equal("GPT-6.3 Astra", openai.Name, "openai display name");
        var cost = openai.Pinned!.Raw.Value.GetProperty("cost");
        Equal(8m, cost.GetProperty("input").GetDecimal(), "openai input cost");
        Equal(40m, cost.GetProperty("output").GetDecimal(), "openai output cost");
        Equal(0.4m, cost.GetProperty("cacheRead").GetDecimal(), "openai cacheRead cost");
        Equal(10m, cost.GetProperty("cacheWrite").GetDecimal(), "openai cacheWrite cost");
        Equal(272000, cost.GetProperty("tiers")[0].GetProperty("inputTokensAbove").GetInt32(), "openai long-context tier threshold");
        Check(CopilotCatalog.Contains("gpt-6.3-astra"), "CopilotCatalog contains gpt-6.3-astra");
    }
}
