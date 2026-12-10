// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): v1.9.0 interactive UI & utility parity cases:
// Fuzzy.Filter penalty, ModelSearch label/penalty, ModelSelector & ScopedModelsSelector label rendering and rank penalty,
// AppKeybindings malformed JSON error + reload, and LlamaModelKindHelper classification/rank/label/compare.
using System.Collections.Immutable;
using System.Text.Json.Nodes;
using PiSharp.Cli.Interactive.Mode;
using PiSharp.Cli.Interactive.Mode.Components;
using PiSharp.Cli.Llama;
using PiSharp.Tui.Pi;
using static Expect;

internal static class Sync190Cases
{
    private sealed class FakeModelRuntime(IReadOnlyList<JsonObject> models) : IModelSelectorRuntime
    {
        public IReadOnlyList<JsonObject> GetAvailableSnapshot() => models;
        public JsonObject? GetModel(string provider, string modelId) =>
            models.FirstOrDefault(model => (string?)model["provider"] == provider && (string?)model["id"] == modelId);
        public string? GetError() => null;
        public Task<ModelsRefreshResult> RefreshAsync(CancellationToken cancellationToken) => Task.FromResult(new ModelsRefreshResult(false, []));
    }

    private static JsonObject RankedModel(string id, string? label = null, double? rank = null)
    {
        var json = new JsonObject
        {
            ["id"] = id, ["name"] = id, ["provider"] = "llama.cpp", ["api"] = "openai-completions",
            ["reasoning"] = false, ["input"] = new JsonArray("text"), ["contextWindow"] = 32768, ["maxTokens"] = 4096,
        };
        if (label is not null) json["label"] = label;
        if (rank is { } r) json["rank"] = r;
        return json;
    }

    public static IEnumerable<(string Id, Func<Task> Run)> All()
    {
        yield return ("sync190.ui.fuzzy-filter-penalty-and-model-search-label", Sync(() =>
        {
            var items = new[] { ("cache", 100.0), ("preset", 0.0) };
            var sorted = Fuzzy.Filter(items, "m", item => "model " + item.Item1, item => item.Item2);
            Equal("preset,cache", string.Join(",", sorted.Select(item => item.Item1)), "lower penalty sorts earlier without hiding");

            var info = new ModelSearchItem("qwen3.8", "llama.cpp", "Qwen 3.8", Label: "preset", Rank: 2);
            Equal(10, ModelSearch.GetModelSearchPenalty(info.Rank), "penalty multiplier 5");
            Equal(0, ModelSearch.GetModelSearchPenalty(null), "null rank penalty 0");
            Contains(ModelSearch.GetModelSearchText(info), "preset", "GetModelSearchText includes label");
            Contains(ModelSearch.GetModelSelectorSearchText(info), "preset", "GetModelSelectorSearchText includes label");
        }));

        yield return ("sync190.ui.model-and-scoped-selectors-render-label-and-rank", Sync(() =>
        {
            var loop = UiLoop.CreateManual();
            var tui = new TuiMainScreen(new Sync160UiTerminal(), loop, environment: _ => null);
            var draft = RankedModel("qwen-draft", label: "hf cache · draft", rank: 3);
            var preset = RankedModel("qwen-preset", label: "preset", rank: 0);
            var selector = new ModelSelectorComponent(tui, null, new FakeModelRuntime([draft, preset]), [], _ => { }, () => { });
            foreach (var ch in "qwen") selector.HandleInput(ch.ToString());
            var rendered = Strip(selector.Render(120));
            var arrowRow = rendered.First(line => line.StartsWith('→'));
            Contains(arrowRow, "qwen-preset", "lower-rank model is highlighted first: " + arrowRow);
            Contains(arrowRow, " · preset ", "label rendered in ModelSelectorComponent: " + arrowRow);
            selector.Dispose();

            var toggled = new List<IReadOnlyList<string>?>();
            var scoped = new ScopedModelsSelectorComponent(
                new ModelsConfig([draft, preset], ["llama.cpp/qwen-draft", "llama.cpp/qwen-preset"]),
                new ModelsCallbacks(ids => toggled.Add(ids), _ => { }, () => { }));
            foreach (var ch in "qwen") scoped.HandleInput(ch.ToString());
            var scopedRendered = Strip(scoped.Render(120));
            Check(scopedRendered.Any(line => line.StartsWith('→') && line.Contains("qwen-preset", StringComparison.Ordinal) && line.Contains(" · preset ", StringComparison.Ordinal)),
                "ScopedModelsSelector ranks and renders label:\n" + string.Join("\n", scopedRendered));
            loop.RunPending();
        }));

        yield return ("sync190.ui.app-keybindings-error-and-reload", Sync(() =>
        {
            using var dir = new TempDir();
            var path = Path.Combine(dir.Path, "keybindings.json");
            var missing = AppKeybindings.Create(dir.Path);
            Equal<string?>(null, missing.GetLoadError(), "missing file has no load error");

            File.WriteAllText(path, "{ broken json");
            var malformed = AppKeybindings.Create(dir.Path);
            Check(malformed.GetLoadError() is { } err && err.Contains("Invalid keybindings file", StringComparison.Ordinal),
                "malformed JSON error: " + malformed.GetLoadError());

            File.WriteAllText(path, "[]");
            malformed.Reload();
            Check(malformed.GetLoadError() is { } arrErr && arrErr.Contains("expected a JSON object", StringComparison.Ordinal),
                "non-object JSON error: " + malformed.GetLoadError());

            File.WriteAllText(path, """{"app.session.new":"ctrl+n"}""");
            malformed.Reload();
            Equal<string?>(null, malformed.GetLoadError(), "valid reload clears error");
        }));

        yield return ("sync190.llama.model-kind-classification-and-compare", Sync(() =>
        {
            static LlamaModelInfo LlamaRow(string id, string status, string source, params string[] args)
            {
                var obj = new JsonObject
                {
                    ["id"] = id,
                    ["status"] = new JsonObject { ["value"] = status, ["args"] = new JsonArray([.. args.Select(a => (JsonNode?)a)]) },
                    ["source"] = source,
                };
                return new LlamaModelInfo(obj);
            }
            ImmutableArray<LlamaModelInfo> catalog =
            [
                LlamaRow("my-preset", "loaded", "preset", "--hf-repo", "org/main:q4", "--hf-repo-draft", "org/draft"),
                LlamaRow("org/main:Q4", "unloaded", "cache"),
                LlamaRow("org/draft:Q8", "unloaded", "cache"),
                LlamaRow("other/model:Q4", "sleeping", "cache"),
                LlamaRow("local.gguf", "unloaded", "models_dir"),
            ];
            var classified = LlamaModelKindHelper.Classify(catalog);
            Equal("preset", LlamaModelKindHelper.Label(classified[0].Kind), "preset label");
            Equal("hf cache · same repo as my-preset", LlamaModelKindHelper.Label(classified[1].Kind), "preset repo label");
            Equal("hf cache · draft for my-preset", LlamaModelKindHelper.Label(classified[2].Kind), "preset draft label");
            Equal("hf cache", LlamaModelKindHelper.Label(classified[3].Kind), "cache label");
            Equal("models-dir", LlamaModelKindHelper.Label(classified[4].Kind), "models-dir label");

            Equal(0, LlamaModelKindHelper.Rank(classified[0].Kind), "preset rank");
            Equal(2, LlamaModelKindHelper.Rank(classified[1].Kind), "preset repo rank");
            Equal(3, LlamaModelKindHelper.Rank(classified[2].Kind), "preset draft rank");
            Equal(1, LlamaModelKindHelper.Rank(classified[3].Kind), "cache rank");
            Equal(0, LlamaModelKindHelper.Rank(classified[4].Kind), "models-dir rank");

            var ordered = classified.OrderBy(e => e, Comparer<LlamaCatalogEntry>.Create(LlamaModelKindHelper.CompareEntries)).Select(e => e.Model.Id).ToArray();
            // Loaded first (my-preset), then sleeping (other/model:Q4), then unloaded sorted by rank (local.gguf [0], org/main:Q4 [2], org/draft:Q8 [3]).
            Equal("my-preset,other/model:Q4,local.gguf,org/main:Q4,org/draft:Q8", string.Join(",", ordered), "CompareEntries order");
        }));

        yield return ("sync190.ui.google-ai-ultra-marked-not-approved-by-google", Sync(() =>
        {
            var blocked = new AuthSelectorProvider("google-ai-ultra", "Google AI Ultra plan", "oauth",
                new AuthMethodInfo("Google AI Ultra plan", true, true, "Sign in with Google (AI Ultra — not approved by Google)", "not approved by Google"),
                null, true);
            var status = AuthSelectorFormatting.FormatAuthSelectorProviderStatus(blocked);
            Check(status.Contains("not approved by Google", StringComparison.Ordinal), "status marks not approved by Google: " + status);
        }));
    }
}
