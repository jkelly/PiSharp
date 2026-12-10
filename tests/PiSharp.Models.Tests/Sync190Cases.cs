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
    ];

    private static void Sync190GoogleAiUltra()
    {
        Check(!BuiltinProviders.All.Any(p => p.Id == "google-ai-ultra"), "google-ai-ultra excluded from BuiltinProviders.All");
        Equal("google-interactions", BuiltinProviders.GoogleAiUltra.Apis.Single(), "google-ai-ultra api");
        var entry = ProviderAuthCatalog.Find("google-ai-ultra");
        Check(entry is not null && entry.OAuth is not null, "ProviderAuthCatalog registers google-ai-ultra");
        Equal("Google AI Ultra plan", entry!.OAuth!.Name, "oauth name");
        Equal("Sign in with Google (AI Ultra)", entry.OAuth.LoginLabel, "login label");
        Equal("Google AI Ultra plan connected", entry.OAuth.SignedInLabel, "signedIn label");
        Equal("https://www.googleapis.com/auth/generative-language.peruserquota", GoogleAiUltraOAuth.QuotaScope, "quota scope");
        Equal("openid email profile " + GoogleAiUltraOAuth.QuotaScope, GoogleAiUltraOAuth.Scopes, "scopes");

        var option = ProviderAuthCatalog.LoginOptions("oauth").Single(opt => opt.Provider.Id == "google-ai-ultra");
        Equal("Google AI Ultra plan connected", option.SignedInLabel, "login option signedInLabel");

        using var http = new HttpClient();
        var missingClient = entry.OAuth.Create(new(http, _ => null, null, null, 0, null));
        Equal("Google AI Ultra plan connected", missingClient.SignedInLabel, "lazy wrapper signedInLabel");
        var authHeaders = missingClient.ToAuth(new("access-123", "refresh-456", 0, ImmutableDictionary<string, string>.Empty));
        Equal("Bearer access-123", authHeaders.Headers!["Authorization"], "bearer header");
        var err = Throws<InvalidOperationException>(() => missingClient.RefreshAsync("google-ai-ultra", new("a", "r", 0, ImmutableDictionary<string, string>.Empty), CancellationToken.None).GetAwaiter().GetResult(),
            "missing Google AI Ultra OAuth client");
        Check(err.Message.Contains("PISHARP_GOOGLE_AI_ULTRA_CLIENT_ID", StringComparison.Ordinal) &&
              err.Message.Contains("PISHARP_GOOGLE_AI_ULTRA_CLIENT_SECRET", StringComparison.Ordinal), "client env hint: " + err.Message);

        var oauth = new GoogleAiUltraOAuth(http, new("client-id", "client-secret"));
        Equal("Sign in with Google (AI Ultra)", oauth.LoginLabel, "oauth LoginLabel");
        Equal("Google AI Ultra plan connected", oauth.SignedInLabel, "oauth SignedInLabel");

        var registry = ModelRegistry.Create(new());
        Equal("Google AI Ultra plan", registry.GetProviderDisplayName("google-ai-ultra"), "display name");
        var resolved = ModelResolver.ResolveModelReference(new("google-ai-ultra/gemini-4-hydrogen", null, ThinkingSuffixMode.None, true), registry.GetAll(), _ => true);
        Equal(ModelReferenceStatus.Resolved, resolved.Status, "default model resolved");
        Equal("gemini-4-hydrogen", resolved.Model!.Id, "gemini-4-hydrogen id");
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
}
