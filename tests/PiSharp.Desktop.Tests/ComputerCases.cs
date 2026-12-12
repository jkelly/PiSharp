using System.Text.Json.Nodes;
using PiSharp.Desktop.Services;
using PiSharp.Desktop.ViewModels;
using PiSharp.Desktop.ViewModels.Threads;
using PiSharp.Desktop.ViewModels.Tools;

// Decision 0021's app part (docs/desktop-host-api.md section 6): the desk client's computer routes and bodies, the thread's Tools chip
// (switch, mode, grants), Settings › Computer use (load, edits, save, the "Don't ask" confirmation), the approval cards' wording, the banner
// and the stop hotkey driven by computer events, stop, the hotkey parser, the task editor's switch, and the views' XAML.
internal static partial class Program
{
    private const string ComputerSettingsJson = """
        {"mode":"perApp","blockedApps":["pisharp.desktop","keepass"],"fullScreenApps":[],"idleSeconds":5,"stopHotkey":"ctrl+alt+escape",
         "screenshotLongEdge":1568,"screenshotAfterActions":true}
        """;

    /// <summary>The fake host's answers to the computer routes; <paramref name="active"/> is the status's active threads.</summary>
    private static (int, string) ComputerRoutes(SeenRequest request, string active = "[]")
    {
        var path = request.Path;
        if (path == "/v1/desk/computer/settings")
            return (200, request.Method == "PUT" ? request.Body!.ToJsonString() : ComputerSettingsJson);
        if (path == "/v1/desk/computer/status")
            return (200, $$"""{"available":true,"target":"local","error":null,"active":{{active}},"threads":["s-1"]}""");
        if (path == "/v1/desk/computer/stop") return (200, """{"stopped":["s-1"]}""");
        if (path.Contains("/grants/", StringComparison.Ordinal)) return (204, "");
        if (path.StartsWith("/v1/desk/computer/threads/", StringComparison.Ordinal) || path.StartsWith("/v1/desk/computer/tasks/", StringComparison.Ordinal))
        {
            if (request.Method == "PUT")
            {
                var mode = request.Body!["mode"]?.GetValue<string>();
                return (200, new JsonObject
                {
                    ["enabled"] = request.Body["enabled"]!.GetValue<bool>(), ["mode"] = mode, ["effectiveMode"] = mode ?? "perApp",
                    ["grants"] = new JsonArray("notepad", "screen"),
                }.ToJsonString());
            }
            return (200, """{"enabled":false,"mode":null,"effectiveMode":"perApp","grants":["notepad","screen"]}""");
        }
        return ToolRoutes(request);
    }

    private static async Task<(FakeHost Host, AppServices Services, NullShell Shell, RecordingComputerOverlay Overlay)> ComputerHostAsync(Func<SeenRequest, (int, string)>? respond = null)
    {
        var host = await FakeHost.StartAsync();
        host.Respond = respond ?? (request => ComputerRoutes(request));
        var shell = new NullShell();
        var overlay = new RecordingComputerOverlay();
        var connected = await host.ServicesAsync();
        return (host, new AppServices { Host = connected.Host, Ui = connected.Ui, Shell = shell, Computer = overlay }, shell, overlay);
    }

    /// <summary>A body as JSON text with '+' unescaped (System.Text.Json writes it as +).</summary>
    private static string Plain(JsonNode? body) => body?.ToJsonString().Replace("\\u002B", "+", StringComparison.Ordinal) ?? "";

    private static DeskApproval ComputerApproval(string tool, string? subject, JsonObject? arguments = null) =>
        new() { Id = "s-1." + tool, SessionId = "s-1", Tool = tool, Subject = subject, Arguments = arguments ?? new JsonObject() };

    private static IEnumerable<(string, Func<Task>)> ComputerCases() =>
    [
        Case("computer.client-sends-each-route", async () =>
        {
            var (host, services, _, _) = await ComputerHostAsync();
            await using var _host = host;
            var desk = services.Host.Desk;
            var settings = await desk.ComputerSettingsAsync();
            Equal("perApp", settings.Mode, "the mode");
            Equal("pisharp.desktop,keepass", string.Join(",", settings.BlockedApps), "blocked apps");
            await desk.SetComputerSettingsAsync(settings with { Mode = "auto", FullScreenApps = ["game"] });
            Equal("local", (await desk.ComputerStatusAsync()).Target, "the status");
            Equal("s-1", (await desk.StopComputerAsync()).Single(), "stop names the threads");
            Equal("notepad,screen", string.Join(",", (await desk.ThreadComputerAsync("s 1")).Grants), "the thread's grants");
            await desk.SetThreadComputerAsync("s 1", true, null);
            await desk.SetThreadComputerAsync("s 1", true, "everyAction");
            await desk.RevokeComputerGrantAsync("s 1", "notepad");
            await desk.TaskComputerAsync("t_1");
            await desk.SetTaskComputerAsync("t_1", false, "auto");

            string Line(SeenRequest call) => $"{call.Method} {call.Path}{call.Query} {Plain(call.Body)}".TrimEnd();
            string[] expected =
            [
                "GET /v1/desk/computer/settings",
                """PUT /v1/desk/computer/settings {"mode":"auto","blockedApps":["pisharp.desktop","keepass"],"fullScreenApps":["game"],"idleSeconds":5,"stopHotkey":"ctrl+alt+escape","screenshotLongEdge":1568,"screenshotAfterActions":true}""",
                "GET /v1/desk/computer/status",
                "POST /v1/desk/computer/stop {}",
                "GET /v1/desk/computer/threads/s%201",
                """PUT /v1/desk/computer/threads/s%201 {"enabled":true,"mode":null}""",
                """PUT /v1/desk/computer/threads/s%201 {"enabled":true,"mode":"everyAction"}""",
                "DELETE /v1/desk/computer/threads/s%201/grants/notepad",
                "GET /v1/desk/computer/tasks/t_1",
                """PUT /v1/desk/computer/tasks/t_1 {"enabled":false,"mode":"auto"}""",
            ];
            var lines = host.Calls.Select(Line).ToList();
            Equal(expected.Length, lines.Count, "one request per call: " + string.Join(" | ", lines));
            for (var i = 0; i < expected.Length; i++) Equal(expected[i], lines[i], "request " + i);
        }),

        Case("computer.thread-chip-switch-mode-and-grants", async () =>
        {
            var (host, services, _, _) = await ComputerHostAsync();
            await using var _host = host;
            var chip = new ThreadToolsViewModel(services, "s-1", "p1");
            chip.IsOpen = true;
            await Until(() => chip.ComputerModeOptions.Count == 4, "opening the popup loads computer use");
            Check(!chip.ComputerEnabled, "off by default");
            Equal("Use the default (Ask once per app)", chip.ComputerMode!.Label, "the thread follows the default");
            Equal("notepad,screen", string.Join(",", chip.ComputerGrants), "the grants");
            Equal(0, CallsTo(host, "PUT", "/v1/desk/computer/threads/").Count, "showing saves nothing");

            chip.ComputerEnabled = true;
            await Until(() => CallsTo(host, "PUT", "/v1/desk/computer/threads/s-1").Count == 1, "the switch saves");
            Equal("""{"enabled":true,"mode":null}""", CallsTo(host, "PUT", "/v1/desk/computer/threads/s-1").Single().Body!.ToJsonString(), "on, the default mode");
            Check(chip.Label.EndsWith(" · computer", StringComparison.Ordinal), "the chip says so: " + chip.Label);
            chip.ComputerMode = chip.ComputerModeOptions.First(option => option.Mode == "everyAction");
            await Until(() => CallsTo(host, "PUT", "/v1/desk/computer/threads/s-1").Count == 2, "the mode saves");
            Equal("""{"enabled":true,"mode":"everyAction"}""", CallsTo(host, "PUT", "/v1/desk/computer/threads/s-1").Last().Body!.ToJsonString(), "its own mode");

            await chip.RevokeGrant("notepad");
            Equal(1, CallsTo(host, "DELETE", "/v1/desk/computer/threads/s-1/grants/notepad").Count, "the grant is revoked");
            Equal("screen", string.Join(",", chip.ComputerGrants), "and leaves the list");
        }),

        Case("computer.settings-tab-edits-saves-and-confirms-auto", async () =>
        {
            var (host, services, shell, _) = await ComputerHostAsync();
            await using var _host = host;
            var page = new ComputerSettingsViewModel(services);
            await page.LoadAsync();
            Check(page.Loaded && page.Error is null, "loaded: " + page.Error);
            Check(!page.Dirty, "nothing edited");
            Check(page.StatusText.Contains("1 thread with computer use on", StringComparison.Ordinal), page.StatusText);

            shell.Confirms = false;
            page.Mode = page.Modes.First(option => option.Mode == "auto");
            Equal("perApp", page.Mode!.Mode, "declining the warning keeps the mode");
            Check(shell.Confirmed.Count == 1, "it asked");
            shell.Confirms = true;
            page.Mode = page.Modes.First(option => option.Mode == "auto");
            Check(page.IsAuto && page.Dirty, "accepted");

            page.BlockedApps = "steam\r\n  discord  \n\n";
            page.IdleSeconds = "ten";
            await page.SaveAsync();
            Equal("The idle wait must be a whole number.", page.Error, "a bad number");
            Equal(0, CallsTo(host, "PUT", "/v1/desk/computer/settings").Count, "nothing sent");
            page.IdleSeconds = "0";
            await page.SaveAsync();
            Equal("""{"mode":"auto","blockedApps":["steam","discord"],"fullScreenApps":[],"idleSeconds":0,"stopHotkey":"ctrl+alt+escape","screenshotLongEdge":1568,"screenshotAfterActions":true}""",
                Plain(CallsTo(host, "PUT", "/v1/desk/computer/settings").Single().Body), "the edits");
            Check(!page.Dirty && page.Notice == "Saved.", "saved");

            page.ResetBlocked();
            Check(page.BlockedApps.Contains("pisharp.desktop", StringComparison.Ordinal) && page.Dirty, "reset to the defaults");
            page.Revert();
            Equal("steam" + Environment.NewLine + "discord", page.BlockedApps, "revert");

            await page.StopAllAsync();
            Equal(1, CallsTo(host, "POST", "/v1/desk/computer/stop").Count, "stop all");
            Check(page.Notice!.StartsWith("Stopped 1 thread", StringComparison.Ordinal), page.Notice);
        }),

        Case("computer.approval-cards-name-the-app", () =>
        {
            Equal("Let the agent see your screen?", ApprovalRow.TitleOf(ComputerApproval("computer_screenshot", "screen")), "the screen");
            Equal("Let the agent control notepad?", ApprovalRow.TitleOf(ComputerApproval("computer_click", "notepad")), "an app");
            Equal("Always allow notepad here", ApprovalRow.AlwaysText(ComputerApproval("computer_click", "notepad")), "always is per app");
            Equal("Always let it see the screen here", ApprovalRow.AlwaysText(ComputerApproval("computer_screenshot", "screen")), "always for the screen");
            Equal("left click at 784, 441", ApprovalRow.Describe(ComputerApproval("computer_click", "notepad", new JsonObject { ["x"] = 784, ["y"] = 441 })), "a click");
            Equal("right click ×2 at 1, 2", ApprovalRow.Describe(ComputerApproval("computer_click", "x", new JsonObject { ["x"] = 1, ["y"] = 2, ["button"] = "right", ["count"] = 2 })), "a double right click");
            Equal("type “hello”", ApprovalRow.Describe(ComputerApproval("computer_type", "notepad", new JsonObject { ["text"] = "hello" })), "typing");
            Equal("press ctrl+s", ApprovalRow.Describe(ComputerApproval("computer_key", "notepad", new JsonObject { ["keys"] = "ctrl+s" })), "a chord");
            Equal("drag from 1, 2 to 3, 4", ApprovalRow.Describe(ComputerApproval("computer_drag", "x", new JsonObject { ["fromX"] = 1, ["fromY"] = 2, ["toX"] = 3, ["toY"] = 4 })), "a drag");
            Equal("Allow this command?", ApprovalRow.TitleOf(new DeskApproval { Id = "a", SessionId = "s", Tool = "bash" }), "a shell keeps its wording");
            Equal("Allow github__search?", ApprovalRow.TitleOf(new DeskApproval { Id = "a", SessionId = "s", Tool = "github__search" }), "other tools too");
            Equal(10, ComputerToolCatalog.Tools.Count, "ten computer tools");
            return Task.CompletedTask;
        }),

        Case("computer.events-drive-banner-hotkey-and-stop", async () =>
        {
            var active = "[]";
            var (host, services, _, overlay) = await ComputerHostAsync(request => ComputerRoutes(request, active));
            await using var _host = host;
            var main = new MainViewModel(services);
            await main.LoadComputerAsync();
            Equal("ctrl+alt+escape", overlay.Hotkey, "the stop hotkey is registered");
            Equal(null, overlay.Banner, "no banner while nothing acts");

            active = """[{"sessionId":"s-1","app":"notepad","acting":true,"since":0,"last":0}]""";
            main.Handle(new DeskEvent("computer", new JsonObject()));
            await Until(() => overlay.Banner is not null, "a computer event shows the banner");
            Equal("PiSharp agent is using your computer · a thread · Ctrl+Alt+Escape to stop", overlay.Banner, "the banner");

            overlay.OnStop!();
            await Until(() => CallsTo(host, "POST", "/v1/desk/computer/stop").Count == 1, "the hotkey stops");
            active = "[]";
            await main.LoadComputerAsync();
            Equal(null, overlay.Banner, "the banner goes");
            Check(((RecordingNotifier)services.Notifier).Shown.Any(shown => shown.Title == "Computer use stopped"), "a notification says so");

            Equal("PiSharp agent is using your computer · 2 threads", MainViewModel.BannerText(
                new ComputerStatusInfo { Active = [new ComputerUseInfo { SessionId = "a" }, new ComputerUseInfo { SessionId = "b" }] },
                [new DeskThread { SessionId = "a", Name = "One" }, new DeskThread { SessionId = "b", Name = "Two" }], null), "two threads");
            Equal("Fix", MainViewModel.BannerText(new ComputerStatusInfo { Active = [new ComputerUseInfo { SessionId = "a" }] },
                [new DeskThread { SessionId = "a", Name = "Fix" }], null)!.Split(" · ")[1], "a thread's name");
        }),

        Case("computer.hotkey-parser", () =>
        {
            Equal((0x3u, 0x1Bu), ComputerOverlay.Hotkey("ctrl+alt+escape"), "ctrl+alt+escape");
            Equal((0xCu, 0x53u), ComputerOverlay.Hotkey("Win+Shift+S"), "win+shift+s");
            Equal((0x2u, 0x7Bu), ComputerOverlay.Hotkey("ctrl+f12"), "ctrl+f12");
            foreach (var bad in new[] { "escape", "ctrl+alt", "ctrl+nope", "" })
            {
                var threw = false;
                try { _ = ComputerOverlay.Hotkey(bad); }
                catch (PiSharp.Desktop.Computer.ComputerException) { threw = true; }
                Check(threw, "refused: \"" + bad + "\"");
            }
            Equal("Ctrl+Alt+Escape", MainViewModel.PrettyChord("ctrl+alt+escape"), "shown");
            return Task.CompletedTask;
        }),

        Case("computer.task-editor-switch", async () =>
        {
            var (host, services, _, _) = await ComputerHostAsync(request => request.Path.StartsWith("/v1/tasks", StringComparison.Ordinal)
                ? (200, TaskJson) : ComputerRoutes(request));
            await using var _host = host;
            var editor = Editor(services, new FakeNavigation(), SampleTask());
            // The request can have reached the fake host before the editor applies its response.
            await editor.InitialComputerLoad.WaitAsync(TimeSpan.FromSeconds(10));
            Equal(1, CallsTo(host, "GET", "/v1/desk/computer/tasks/").Count, "an existing task's switch is read");
            Check(!editor.ComputerUse && !editor.IsDirty, "off, and the form is clean");
            editor.ComputerUse = true;
            editor.ComputerMode = editor.ComputerModeOptions.First(option => option.Mode == "auto");
            Check(editor.IsDirty, "the switch makes the form dirty");
            Check(await editor.SaveAsync(), "saved: " + editor.Error);
            Equal("""{"enabled":true,"mode":"auto"}""", CallsTo(host, "PUT", "/v1/desk/computer/tasks/").Single().Body!.ToJsonString(), "saved after the task");
            Check(!editor.IsDirty, "clean again");
            Check(await editor.SaveAsync(), "saved again");
            Equal(1, CallsTo(host, "PUT", "/v1/desk/computer/tasks/").Count, "an unchanged switch isn't sent again");
        }),

        Case("computer.views-load-their-xaml", () => OnSta(() =>
        {
            var bindings = new BindingErrors();
            System.Diagnostics.PresentationTraceSources.Refresh();
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Add(bindings);
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Switch.Level = System.Diagnostics.SourceLevels.Error;
            var app = System.Windows.Application.Current ?? new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            foreach (var source in new[] { "PiSharp.Desktop;component/Themes/Dark.xaml", "PiSharp.Desktop.Panels;component/Themes/PanelBrushes.xaml", "PiSharp.Desktop;component/Themes/Styles.xaml", "PiSharp.Desktop;component/Views/Templates.xaml" })
                app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/" + source) });
            var services = new AppServices { Host = new HostConnection(new HostConnectionOptions { DataDirectory = Temp("computer-views") }), Ui = new InlineDispatcher() };
            var page = new ToolsPageViewModel(services, [RepoProject]) { Tab = "computer" };
            page.Computer.Show(DeskJson.Read<ComputerSettingsInfo>(JsonNode.Parse(ComputerSettingsJson))!);
            var view = new PiSharp.Desktop.Views.Tools.ToolsSettingsView { DataContext = page };
            Layout(view);
            Check(Descendants<System.Windows.Controls.TextBlock>(view).Any(text => text.Text == "computer_click"), "the computer tools are listed");
            Check(Descendants<System.Windows.Controls.TextBox>(view).Any(box => box.Text.Contains("keepass", StringComparison.Ordinal)), "the blocked apps are shown");

            var thread = new ThreadViewModel(services, new DeskThread { SessionId = "s-1", AgentId = 1, ProjectId = "p1" }, RepoProject, new DeskModelCatalog());
            thread.Tools.ShowComputer(new ComputerSettingsInfo(), new ComputerChoiceInfo { Enabled = true, Grants = ["notepad"] });
            thread.UpdateApprovals([ComputerApproval("computer_click", "notepad", new JsonObject { ["x"] = 1, ["y"] = 2 })]);
            var threadView = new PiSharp.Desktop.Views.ThreadView { DataContext = thread };
            Layout(threadView);
            Check(Descendants<System.Windows.Controls.TextBlock>(threadView).Any(text => text.Text == "Let the agent control notepad?"), "the card names the app");

            var editor = Editor(services, new FakeNavigation(), null);
            Layout(new PiSharp.Desktop.Views.Tasks.TaskEditorView { DataContext = editor });
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Remove(bindings);
            // The thread view's right panel has a binding error of its own (RightPanel.IsOpen); only computer use's are checked here.
            var mine = bindings.Lines.Where(line => !line.Contains("RightPanel", StringComparison.Ordinal)).ToList();
            Check(mine.Count == 0, "no binding errors: " + string.Join(" | ", mine));
        })),
    ];
}
