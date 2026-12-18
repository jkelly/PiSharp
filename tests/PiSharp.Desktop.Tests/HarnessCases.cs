// Decision 0022's app part (docs/desktop-host-api.md section 7): DeskClient harness routes, ThreadViewModel external routing,
// NewThreadViewModel harness picker, and Settings › Harnesses view model.
using System.Text.Json.Nodes;
using PiSharp.Desktop.Services;
using PiSharp.Desktop.ViewModels;
using PiSharp.Desktop.ViewModels.Threads;

internal static partial class Program
{
    private const string HarnessesListJson = """
        [
          {"id":"antigravity","name":"Antigravity","protocol":"ACP","available":true,"binaryPath":"C:\\bin\\agy.exe","version":"1.2.0",
           "statusNote":"Official ACP runtime ready","signInHint":"Run agy","capabilities":{"models":true,"planMode":true,"resume":true,"approvals":true,"mcpServers":true},
           "models":[{"id":"gemini-4-neon","name":"Gemini 4 Neon","reasoning":true,"contextWindow":200000,"thinkingLevels":["low","medium","high","xhigh"],"defaultThinkingLevel":"high"},
                     {"id":"orchestrator","name":"Orchestrator","reasoning":false,"contextWindow":200000,"thinkingLevels":[]}],
           "settings":{"enabled":true,"binaryPath":null,"extraArgs":[],"passDeskMcp":false}},
          {"id":"codex","name":"Codex","protocol":"JSON-RPC","available":false,"binaryPath":null,"version":null,
           "statusNote":"Install codex CLI","signInHint":"Run codex login","capabilities":{"models":true,"planMode":false,"resume":true,"approvals":true,"mcpServers":false},
           "models":[],"settings":{"enabled":true,"binaryPath":null,"extraArgs":[],"passDeskMcp":false}}
        ]
        """;

    private static (int, string) HarnessRoutes(SeenRequest request)
    {
        var path = request.Path;
        if (path == "/v1/desk/harnesses") return (200, HarnessesListJson);
        if (path == "/v1/desk/harnesses/antigravity/probe")
            return (200, """{"id":"antigravity","name":"Antigravity","protocol":"ACP","available":true,"binaryPath":"C:\\bin\\agy.exe","version":"1.2.1","statusNote":"Ready","signInHint":"Run agy","capabilities":{"models":true,"planMode":true,"resume":true,"approvals":true,"mcpServers":true},"models":[],"settings":{"enabled":true,"extraArgs":[],"passDeskMcp":false}}""");
        if (path == "/v1/desk/settings/harnesses")
            return (200, request.Method == "PUT" ? request.Body!.ToJsonString() : """{"harnesses":{}}""");
        if (path.EndsWith("/messages", StringComparison.Ordinal) || path.EndsWith("/abort", StringComparison.Ordinal) || path.EndsWith("/config", StringComparison.Ordinal))
            return (200, """{"ok":true}""");
        if (path.EndsWith("/plan-mode", StringComparison.Ordinal))
            return (200, """{"enabled":true}""");
        return (200, "{}");
    }

    private static IEnumerable<(string, Func<Task>)> HarnessCases() =>
    [
        Case("harnesses.client-and-settings-page", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            host.Respond = HarnessRoutes;
            var services = await host.ServicesAsync();

            var settings = new SettingsViewModel(services, new DeskModelCatalog(), _ => { });
            Check(settings.Sections.Contains(SettingsViewModel.HarnessesSection), "Settings has Harnesses section");
            await settings.HarnessesPage.LoadAsync();
            Equal(2, settings.HarnessesPage.Harnesses.Count, "two harnesses loaded");
            var agy = settings.HarnessesPage.Harnesses[0];
            Equal("Antigravity", agy.Name, "harness name");
            Equal("Ready", agy.StatusLabel, "status label");

            await agy.ProbeCommand.ExecuteAsync(null);
            Equal("1.2.1", agy.Version, "probe updated version");

            agy.CustomBinaryPath = @"C:\custom\agy.exe";
            agy.PassDeskMcp = true;
            await settings.HarnessesPage.SaveAsync();
            var put = host.Seen.Last(r => r.Method == "PUT" && r.Path == "/v1/desk/settings/harnesses");
            Equal(@"C:\custom\agy.exe", put.Body?["harnesses"]?["antigravity"]?["binaryPath"]?.GetValue<string>(), "saved binaryPath");
            Equal(true, put.Body?["harnesses"]?["antigravity"]?["passDeskMcp"]?.GetValue<bool>(), "saved passDeskMcp");
        }),

        Case("harnesses.thread-viewmodel-routes-external-endpoints", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            host.Respond = HarnessRoutes;
            var services = await host.ServicesAsync();

            var thread = new DeskThread
            {
                SessionId = "ext_antigravity_1",
                AgentId = 1,
                Name = "ACP test",
                Harness = "antigravity",
                Cwd = Path.GetTempPath(),
            };
            using var vm = new ThreadViewModel(services, thread, new DeskProject { Id = "p1", Name = "Repo", Path = Path.GetTempPath() }, new DeskModelCatalog());
            Check(vm.IsExternalHarness, "marked external");
            Equal("Antigravity", vm.HarnessBadge, "badge label");

            await vm.SendAsync("hello ACP", "followUp");
            await vm.StopAsync();
            await vm.ConfigureAsync(new JsonObject { ["model"] = new JsonObject { ["provider"] = "antigravity", ["modelId"] = "gemini-4-neon" } });
            await vm.SetPlanModeAsync(true);

            Check(host.Seen.Any(r => r.Method == "POST" && r.Path == "/v1/desk/threads/ext_antigravity_1/messages"), "routed send to /v1/desk/threads/{id}/messages");
            Check(host.Seen.Any(r => r.Method == "POST" && r.Path == "/v1/desk/threads/ext_antigravity_1/abort"), "routed abort to /v1/desk/threads/{id}/abort");
            Check(host.Seen.Any(r => r.Method == "PATCH" && r.Path == "/v1/desk/threads/ext_antigravity_1/config"), "routed config to /v1/desk/threads/{id}/config");
            Check(host.Seen.Any(r => r.Method == "PATCH" && r.Path == "/v1/desk/threads/ext_antigravity_1/plan-mode"), "routed plan-mode to /v1/desk/threads/{id}/plan-mode");
            Check(!host.Seen.Any(r => r.Path.StartsWith("/v1/sessions/", StringComparison.Ordinal)), "never hit durable /v1/sessions for external thread");
        }),

        Case("harnesses.new-thread-dialog-and-connected-only-picker", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            host.Respond = HarnessRoutes;
            var services = await host.ServicesAsync();

            var rawCatalog = new DeskModelCatalog
            {
                Providers =
                [
                    new DeskProvider { Id = "openai", Name = "OpenAI", Connected = true, Models = [new DeskModel { Id = "gpt-6.2", Name = "GPT-6.2" }] },
                    new DeskProvider { Id = "anthropic", Name = "Anthropic", Connected = false, Models = [new DeskModel { Id = "claude-5.5", Name = "Claude 5.5" }] },
                ],
            };
            var harnesses = await services.Host.Desk.HarnessesAsync();
            var unified = rawCatalog.WithHarnesses(harnesses);

            // Connected-only filtering: includes Antigravity (available) + OpenAI (connected); excludes Codex (unavailable) + Anthropic (not connected).
            var picker = new ModelPicker();
            picker.Load(unified, null);
            Equal(2, picker.Providers.Count, "only connected providers and available harnesses");
            Check(picker.Providers.Any(p => p.Id == "antigravity" && p.IsExternalHarness), "antigravity included as harness provider");
            Check(picker.Providers.Any(p => p.Id == "openai" && !p.IsExternalHarness), "connected openai included");
            Check(!picker.Providers.Any(p => p.Id is "anthropic" or "codex"), "disconnected provider and unavailable harness hidden");

            // Agent Tasks exclude external harnesses.
            var taskPicker = new ModelPicker();
            taskPicker.Load(unified, null, includeExternalHarnesses: false);
            Equal(1, taskPicker.Providers.Count, "tasks only see built-in connected providers");
            Equal("openai", taskPicker.Providers[0].Id, "task provider is openai");

            // New thread dialog picks Antigravity directly from the unified Provider/Model list.
            var project = new DeskProject { Id = "p1", Name = "Repo", Path = Path.GetTempPath(), IsGitRepository = true, Branch = "main" };
            var dialog = new NewThreadViewModel(services, [project], unified, project, _ => { });
            dialog.Picker.Provider = dialog.Picker.Providers.First(p => p.Id == "antigravity");
            Check(dialog.IsExternalHarness, "antigravity recognized as external harness");
            Check(dialog.StartCommand.CanExecute(null), "available external harness can start");
            Equal("antigravity", dialog.Request().Harness, "request carries antigravity harness");
            Equal("gemini-4-neon", dialog.Request().Model?.ModelId, "selected discovered model");

            // Cross-harness pick in ComposerViewModel triggers SwitchHarnessRequested instead of PATCH /config.
            var piThread = new DeskThread { SessionId = "s-1", AgentId = 1, Name = "Pi", Harness = "pisharp", Model = new ModelRef("openai", "gpt-6.2") };
            using var vm = new ThreadViewModel(services, piThread, project, unified);
            string? switchedHarness = null;
            ModelRef? switchedModel = null;
            vm.SwitchHarnessRequested += (h, m) => { switchedHarness = h; switchedModel = m; };
            var agyProvider = vm.Composer.Picker.Providers.First(p => p.Id == "antigravity");
            vm.Composer.Picker.Pick(agyProvider, agyProvider.Models[0]);
            Equal("antigravity", switchedHarness, "cross-harness pick requested switch to antigravity");
            Equal("gemini-4-neon", switchedModel?.ModelId, "cross-harness pick preserved model");

            // Dynamic per-model effort levels: neon shows low/medium/high/xhigh, orchestrator hides effort chip, and switching clamps effort.
            var agyThread = new DeskThread { SessionId = "ext_antigravity_2", AgentId = 1, Name = "Agy", Harness = "antigravity", Model = new ModelRef("antigravity", "gemini-4-neon") };
            using var agyVm = new ThreadViewModel(services, agyThread, project, unified);
            Check(agyVm.Composer.ShowThinkingChip, "external harness with effort levels shows Effort chip");
            Check(agyVm.Composer.ThinkingChoices.Select(c => c.Value).SequenceEqual(["low", "medium", "high", "xhigh"]), "neon exact effort choices");
            Equal("high", agyVm.Composer.Thinking.Value, "default effort picked from model");
            Equal("Effort: high", agyVm.Composer.ThinkingLabel, "chip label says Effort");

            agyVm.Composer.Picker.Model = agyVm.Composer.Picker.Models.First(m => m.Id == "orchestrator");
            Check(!agyVm.Composer.ShowThinkingChip, "fixed-effort orchestrator hides Effort chip");
        }),

        // Security review 2026-12-17 (M8): before the first external harness in a folder, the app asks to trust it, naming the folder's
        // agent configuration; a "no" starts nothing. A thread the host refuses (forbidden) asks the same, then sends again.
        Case("harnesses.new-thread-asks-to-trust-the-folder-first", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            var trusted = false;
            var refusedOnce = false;
            host.Respond = request =>
            {
                if (request.Path == "/v1/desk/harnesses/trust/p1")
                {
                    if (request.Method == "PUT") trusted = request.Body?["trusted"]?.GetValue<bool>() == true;
                    return (200, new JsonObject
                    {
                        ["projectId"] = "p1", ["path"] = @"C:\repo", ["trusted"] = trusted,
                        ["warnings"] = new JsonArray(".claude/ — Claude Code settings: hooks run commands"),
                    }.ToJsonString());
                }
                if (request.Path == "/v1/desk/threads" && request.Method == "POST")
                    return (200, """{"sessionId":"ext_antigravity_9","agentId":1,"name":"Agy","harness":"antigravity","projectId":"p1"}""");
                if (request.Path == "/v1/desk/threads/ext_antigravity_7/messages" && !refusedOnce)
                {
                    refusedOnce = true;
                    return (403, """{"error":{"code":"forbidden","message":"Trust the folder first."}}""");
                }
                return HarnessRoutes(request);
            };
            var connected = await host.ServicesAsync();
            var shell = new NullShell { Confirms = false };
            var services = new AppServices { Host = connected.Host, Ui = connected.Ui, Shell = shell };
            var unified = new DeskModelCatalog().WithHarnesses(await services.Host.Desk.HarnessesAsync());
            var project = new DeskProject { Id = "p1", Name = "Repo", Path = Path.GetTempPath() };
            DeskThread? started = null;
            var dialog = new NewThreadViewModel(services, [project], unified, project, thread => started = thread);
            dialog.Picker.Provider = dialog.Picker.Providers.First(p => p.Id == "antigravity");

            await dialog.StartCommand.ExecuteAsync(null);
            Equal(HarnessTrustPrompt.Title, shell.Confirmed.SingleOrDefault(), "asked to trust the folder");
            Equal(HarnessTrustPrompt.Declined, dialog.Error, "a no starts nothing");
            Check(started is null && !host.Seen.Any(r => r.Method == "POST" && r.Path == "/v1/desk/threads"), "no thread was created");
            Check(HarnessTrustPrompt.Text(await services.Host.Desk.HarnessFolderTrustAsync("p1"), "Antigravity").Contains(".claude/", StringComparison.Ordinal),
                "the question names .claude/");

            shell.Confirms = true;
            await dialog.StartCommand.ExecuteAsync(null);
            Check(trusted, "a yes trusts the folder");
            Equal("ext_antigravity_9", started?.SessionId, "then the thread starts");
            var seen = host.Seen.ToList();
            var put = seen.FindIndex(r => r.Method == "PUT" && r.Path == "/v1/desk/harnesses/trust/p1");
            var post = seen.FindIndex(r => r.Method == "POST" && r.Path == "/v1/desk/threads");
            Check(put >= 0 && put < post, "trusted before the thread was created");

            // A thread from before folder trust: the host refuses, the app asks and sends again.
            trusted = false;
            shell.Confirmed.Clear();
            var old = new DeskThread { SessionId = "ext_antigravity_7", AgentId = 1, Name = "Old", Harness = "antigravity", ProjectId = "p1" };
            using var vm = new ThreadViewModel(services, old, project, unified);
            await vm.SendAsync("hello", "followUp");
            Equal(2, host.Seen.Count(r => r.Method == "POST" && r.Path == "/v1/desk/threads/ext_antigravity_7/messages"), "sent again after trusting");
            Equal(HarnessTrustPrompt.Title, shell.Confirmed.SingleOrDefault(), "asked once");
        }),
    ];
}
