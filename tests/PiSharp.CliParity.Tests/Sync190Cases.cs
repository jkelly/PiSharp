// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): v1.9.0 llama.cpp env var fallback, model kind rank/label,
// and PackageManager skipping redundant updates for autoload delta project overrides.
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Cli.Llama;
using PiSharp.Cli.Packages;
using PiSharp.Cli.Pi;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> Sync190Cases() =>
    [
        ("sync190.llama-env-fallback-and-model-kind-rank-label", Sync190LlamaEnvAndKinds),
        ("sync190.package-update-skips-autoload-delta-override", Sync190PackageAutoloadDeltaSkip),
        ("sync190.google-ai-ultra-auth-blocked-not-approved", Sync190GoogleAiUltraAuthBlocked),
    ];

    private static async Task Sync190LlamaEnvAndKinds()
    {
        var auths = new List<string?>();
        using var server = new LlamaServer(request =>
        {
            auths.Add(request.Header("authorization"));
            return request.Path switch
            {
                "/models" => LlamaServer.Json("""
                    {"data":[
                        {"id":"my-preset","status":{"value":"loaded","args":["--hf-repo","org/qwen:Q4","--hf-repo-draft","org/draft"]},"meta":{"n_ctx":8192},"source":"preset"},
                        {"id":"org/qwen:Q4","status":{"value":"unloaded"},"meta":{"n_ctx":8192},"source":"cache"},
                        {"id":"org/draft:Q8","status":{"value":"unloaded"},"meta":{"n_ctx":8192},"source":"cache"}
                    ]}
                    """),
                "/props" => LlamaServer.Json("""{"chat_template":"ok","models_autoload":true}"""),
                _ => LlamaServer.NotFound()
            };
        });
        using var sandbox = new Sandbox("sync190-llama-env");
        // No auth.json entry for llama.cpp: falls back to LLAMA_BASE_URL and LLAMA_API_KEY from environment.
        sandbox.Vars["LLAMA_BASE_URL"] = server.Url;
        sandbox.Vars["LLAMA_API_KEY"] = "env-llama-secret";

        var registry = await sandbox.Runtime().CreateModelRegistryAsync(CancellationToken.None);
        var errors = await registry.RefreshAsync(allowNetwork: true, force: null, providers: ["llama.cpp"], CancellationToken.None);
        Equal(0, errors.Count, "env-backed refresh succeeded: " + string.Join(",", errors.Select(p => p.Key + ": " + p.Value.Message)));
        Check(auths.Count >= 1 && auths.All(h => h == "Bearer env-llama-secret"), "sent LLAMA_API_KEY bearer auth");

        var stored = JsonNode.Parse(File.ReadAllText(Path.Combine(sandbox.AgentDir, "models-store.json")))!["llama.cpp"]!["models"]!.AsArray()
            .OfType<JsonObject>().Where(m => (string?)m["type"] is null or "chat").ToList();
        Equal(3, stored.Count, "3 chat models");
        Equal("my-preset", (string?)stored[0]["id"], "preset ordered first");
        Equal(0, (int?)stored[0]["rank"], "preset rank 0");
        Equal("preset", (string?)stored[0]["label"], "preset label");
        Equal("org/qwen:Q4", (string?)stored[1]["id"], "same-repo cache second");
        Equal(2, (int?)stored[1]["rank"], "same-repo rank 2");
        Equal("hf cache · same repo as my-preset", (string?)stored[1]["label"], "same-repo label");
        Equal("org/draft:Q8", (string?)stored[2]["id"], "draft third");
        Equal(3, (int?)stored[2]["rank"], "draft rank 3");
        Equal("hf cache · draft for my-preset", (string?)stored[2]["label"], "draft label");
    }

    private static async Task Sync190PackageAutoloadDeltaSkip()
    {
        using var sandbox = new Sandbox("sync190-pkg-delta", trusted: true);
        sandbox.Write(Path.Combine(sandbox.AgentDir, "settings.json"), """{"packages":["npm:demo-tools"]}""");
        sandbox.Write(Path.Combine(sandbox.Cwd, ".pi", "settings.json"), """{"packages":[{"source":"npm:demo-tools","autoload":false,"extensions":["!disabled.ts"]}]}""");
        var settings = PiSettings.Load(sandbox.Cwd, sandbox.AgentDir, true);
        var manager = new PiPackageManager(sandbox.Cwd, sandbox.AgentDir, sandbox.Home, settings,
            name => name == "PI_OFFLINE" ? "1" : null);

        var summary = await manager.UpdateAsync();
        Equal(true, summary.Offline, "offline summary");
        Equal(1, summary.Packages.Length, "project autoload delta skipped during full update: " + summary.Packages.Length);
        Equal("user", summary.Packages[0].Scope, "only user package updated");

        var targeted = await manager.UpdateAsync("npm:demo-tools");
        Equal(1, targeted.Packages.Length, "project autoload delta skipped during targeted update");
        Equal("user", targeted.Packages[0].Scope, "targeted update targets user package");
    }

    private static async Task Sync190GoogleAiUltraAuthBlocked()
    {
        using var sandbox = new Sandbox("sync190-ultra-blocked");
        var run = await sandbox.Run("auth", "login", "google-ai-ultra");
        Equal(1, run.Code, "auth login google-ai-ultra exits 1");
        Check(run.Err.Contains("not approved by Google", StringComparison.Ordinal), "stderr explains not approved by Google: " + run.Err);
    }
}
