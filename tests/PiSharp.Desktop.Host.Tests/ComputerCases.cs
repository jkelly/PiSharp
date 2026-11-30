using System.Text.Json.Nodes;

// Decision 0021 (docs/desktop-host-api.md, section 6): computer use on faux models against the host's FakeComputerTarget
// (PISHARP_DESKTOP_COMPUTER_FAKE): nothing here touches the real screen, mouse or keyboard. Each case writes the fake screen's JSON file,
// starts a host with it, and reads the actions the host sent from <file>.log. Covered: off by default and the live switch; the screenshot
// image and the coordinate scale; perApp (the screen grant, one grant per app, a new app asks again, deny); everyAction (always asks, and
// "always" grants nothing); the guards (the person's recent input, a blocked app, a full-screen app and allowing it, an administrator
// window); stop; and the settings' checks.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> ComputerCases()
    {
        yield return Case("computer.off-by-default-then-on", async () =>
        {
            await using var screen = FakeScreen.Create("computer-off");
            await using var app = await HostApp.StartAsync("computer-off", environment: screen.Environment);
            var sessionId = await ComputerThreadAsync(app, "auto");
            Equal(false, (bool)(await app.Expect(200, HttpMethod.Get, $"/v1/desk/computer/threads/{sessionId}"))["enabled"]!, "off by default");
            await SendAsync(app, sessionId, "tool: computer_screenshot {}", "off-1");
            Check(!(await TranscriptAsync(app, sessionId)).Contains("Screenshot of", StringComparison.Ordinal), "no screenshot while off");
            Check(screen.Actions().Count == 0, "the screen was never read");

            await app.Expect(200, HttpMethod.Put, $"/v1/desk/computer/threads/{sessionId}", new JsonObject { ["enabled"] = true, ["mode"] = "auto" });
            await WaitUntilAsync(async () =>
            {
                await SendAsync(app, sessionId, "tool: computer_screenshot {}", "on-" + Guid.NewGuid().ToString("N"));
                return (await TranscriptAsync(app, sessionId)).Contains("Screenshot of display 0, 1568x882 pixels", StringComparison.Ordinal);
            }, "the tools are installed in the running thread", TimeSpan.FromSeconds(30));
            var transcript = await TranscriptAsync(app, sessionId);
            Check(transcript.Contains("in front: notepad (notes.txt - Notepad)", StringComparison.Ordinal), "the caption names the app in front: " + transcript);
            Check(screen.Actions().Any(action => (string?)action["action"] == "capture" && (int?)action["width"] == 3840), "the whole display was captured");
            var messages = (await app.Get($"/v1/sessions/{sessionId}/agents/1/entries")).Text;
            Check(messages.Contains("\"type\":\"image\"", StringComparison.Ordinal) && messages.Contains("image/png", StringComparison.Ordinal), "the model got the image");

            await app.Expect(200, HttpMethod.Put, $"/v1/desk/computer/threads/{sessionId}", new JsonObject { ["enabled"] = false });
            await WaitUntilAsync(async () =>
            {
                var before = screen.Actions().Count;
                await SendAsync(app, sessionId, "tool: computer_screenshot {}", "off-" + Guid.NewGuid().ToString("N"));
                return screen.Actions().Count == before;
            }, "the tools are removed again", TimeSpan.FromSeconds(30));
        });

        yield return Case("computer.per-app-asks-once-per-app", async () =>
        {
            await using var screen = FakeScreen.Create("computer-per-app");
            await using var app = await HostApp.StartAsync("computer-per-app", environment: screen.Environment);
            var sessionId = await ComputerThreadAsync(app, "auto", enabled: true);

            // The first look asks for the screen; "always" grants it to the thread.
            await PostAsync(app, sessionId, "tool: computer_screenshot {}", "look-1");
            var look = await ApprovalAsync(app, "the first screenshot asks");
            Equal("computer_screenshot", (string)look["tool"]!, "the tool");
            Equal("screen", (string?)look["subject"], "it asks for the screen");
            await AnswerAsync(app, look, "always");
            await WaitTranscriptAsync(app, sessionId, "Screenshot of display 0");
            await SendAsync(app, sessionId, "tool: computer_screenshot {}", "look-2");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "the second look doesn't ask");

            // The first click in Notepad asks for Notepad; "always" grants Notepad, and the click lands where the screenshot said.
            await PostAsync(app, sessionId, "tool: computer_click {\"x\":784,\"y\":441}", "click-1");
            var click = await ApprovalAsync(app, "the first click asks");
            Equal("notepad", (string?)click["subject"], "it asks for the app in front");
            await AnswerAsync(app, click, "always");
            await WaitUntilAsync(() => Task.FromResult(screen.Actions().Any(action => (string?)action["action"] == "click")), "the click is sent");
            var sent = screen.Actions().First(action => (string?)action["action"] == "click");
            Equal(1921, (int)sent["x"]!, "x in screen pixels (784 of 1568 on a 3840 wide display)");
            Equal(1081, (int)sent["y"]!, "y in screen pixels");
            await SendAsync(app, sessionId, "tool: computer_type {\"text\":\"hello\"}", "type-1");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "typing in Notepad doesn't ask again");
            Check(screen.Actions().Any(action => (string?)action["action"] == "type" && (string?)action["text"] == "hello"), "the text is typed");
            var grants = (await app.Expect(200, HttpMethod.Get, $"/v1/desk/computer/threads/{sessionId}"))["grants"]!.AsArray().Select(node => (string)node!).ToList();
            Check(grants.SequenceEqual(["notepad", "screen"]), "the thread's grants: " + string.Join(", ", grants));

            // Another app in front asks again; a denial sends nothing.
            screen.Foreground("chrome");
            var before = screen.Actions().Count(action => (string?)action["action"] == "click");
            await PostAsync(app, sessionId, "tool: computer_click {\"x\":10,\"y\":10}", "click-2");
            var chrome = await ApprovalAsync(app, "a click in another app asks");
            Equal("chrome", (string?)chrome["subject"], "it asks for Chrome");
            await AnswerAsync(app, chrome, "deny");
            await WaitTranscriptAsync(app, sessionId, "denied");
            Equal(before, screen.Actions().Count(action => (string?)action["action"] == "click"), "no click after the denial");

            // A blocked app in front is refused without asking: a grant for it could never be used.
            screen.Foreground("pisharp.desktop");
            await SendAsync(app, sessionId, "tool: computer_key {\"keys\":\"ctrl+s\"}", "blocked-1");
            Check((await TranscriptAsync(app, sessionId)).Contains("pisharp.desktop is blocked in Settings", StringComparison.Ordinal), "a blocked app refuses");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "a blocked app doesn't ask");

            // A point outside the last screenshot is refused.
            screen.Foreground("notepad");
            await SendAsync(app, sessionId, "tool: computer_click {\"x\":5000,\"y\":10}", "click-3");
            Check((await TranscriptAsync(app, sessionId)).Contains("is outside the last screenshot", StringComparison.Ordinal), "a point outside is refused");
        });

        yield return Case("computer.every-action-always-asks", async () =>
        {
            await using var screen = FakeScreen.Create("computer-every");
            await using var app = await HostApp.StartAsync("computer-every", environment: screen.Environment);
            var sessionId = await ComputerThreadAsync(app, "auto", enabled: true, mode: "everyAction");
            for (var round = 1; round <= 2; round++)
            {
                await PostAsync(app, sessionId, "tool: computer_screenshot {}", $"every-{round}");
                var asked = await ApprovalAsync(app, $"screenshot {round} asks");
                await AnswerAsync(app, asked, "always");
                await WaitUntilAsync(async () => (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count == 0 &&
                    screen.Actions().Count(action => (string?)action["action"] == "capture") == round, $"screenshot {round} is taken");
            }
            Equal(0, (await app.Expect(200, HttpMethod.Get, $"/v1/desk/computer/threads/{sessionId}"))["grants"]!.AsArray().Count, "\"always\" grants nothing");
        });

        yield return Case("computer.guards-hold-in-auto-mode", async () =>
        {
            await using var screen = FakeScreen.Create("computer-guards");
            await using var app = await HostApp.StartAsync("computer-guards", environment: screen.Environment);
            await app.Expect(200, HttpMethod.Put, "/v1/desk/computer/settings", new JsonObject { ["mode"] = "auto" });
            var sessionId = await ComputerThreadAsync(app, "auto", enabled: true);
            await SendAsync(app, sessionId, "tool: computer_screenshot {}", "g-look");

            screen.Set(lastInputMsAgo: 500);
            await SendAsync(app, sessionId, "tool: computer_click {\"x\":10,\"y\":10}", "g-busy");
            Check((await TranscriptAsync(app, sessionId)).Contains("The person is using the computer", StringComparison.Ordinal), "recent input refuses");
            screen.Set(lastInputMsAgo: 60_000);

            screen.Foreground("keepass");
            await SendAsync(app, sessionId, "tool: computer_key {\"keys\":\"ctrl+c\"}", "g-blocked");
            Check((await TranscriptAsync(app, sessionId)).Contains("keepass is blocked in Settings", StringComparison.Ordinal), "a blocked app refuses");

            screen.Foreground("game", fullScreen: true);
            await SendAsync(app, sessionId, "tool: computer_click {\"x\":10,\"y\":10}", "g-full");
            Check((await TranscriptAsync(app, sessionId)).Contains("game is full-screen", StringComparison.Ordinal), "a full-screen app refuses");
            await app.Expect(200, HttpMethod.Put, "/v1/desk/computer/settings", new JsonObject { ["fullScreenApps"] = new JsonArray("Game.exe") });
            await SendAsync(app, sessionId, "tool: computer_click {\"x\":10,\"y\":10}", "g-full-ok");
            Check(screen.Actions().Any(action => (string?)action["action"] == "click"), "an allowed full-screen app works");

            screen.Foreground("regedit", elevated: true);
            await SendAsync(app, sessionId, "tool: computer_type {\"text\":\"x\"}", "g-admin");
            Check((await TranscriptAsync(app, sessionId)).Contains("regedit runs as administrator", StringComparison.Ordinal), "an administrator window refuses");
            Check(!screen.Actions().Any(action => (string?)action["action"] == "type"), "nothing typed by a refused call");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "auto mode never asked");
        });

        yield return Case("computer.stop-turns-it-off", async () =>
        {
            await using var screen = FakeScreen.Create("computer-stop");
            await using var app = await HostApp.StartAsync("computer-stop", environment: screen.Environment);
            await app.Expect(200, HttpMethod.Put, "/v1/desk/computer/settings", new JsonObject { ["mode"] = "auto" });
            var sessionId = await ComputerThreadAsync(app, "auto", enabled: true);
            await SendAsync(app, sessionId, "tool: computer_click {\"x\":1,\"y\":1}", "s-no-look");
            Check((await TranscriptAsync(app, sessionId)).Contains("Take a screenshot first", StringComparison.Ordinal), "acting needs a screenshot first");
            await SendAsync(app, sessionId, "tool: computer_screenshot {}", "s-look");
            var status = (await app.Expect(200, HttpMethod.Get, "/v1/desk/computer/status")).AsObject();
            Equal(true, (bool)status["available"]!, "the target is available");
            Equal("fake", (string?)status["target"], "the fake target");
            await SendAsync(app, sessionId, "tool: computer_move {\"x\":5,\"y\":5}", "s-move");
            status = (await app.Expect(200, HttpMethod.Get, "/v1/desk/computer/status")).AsObject();
            Check(status["active"]!.AsArray().Any(item => (string?)item!["sessionId"] == sessionId), "the thread used the computer: " + status.ToJsonString());

            var stopped = (await app.Expect(200, HttpMethod.Post, "/v1/desk/computer/stop")).AsObject();
            Check(stopped["stopped"]!.AsArray().Any(node => (string?)node == sessionId), "stop names the thread: " + stopped.ToJsonString());
            Equal(false, (bool)(await app.Expect(200, HttpMethod.Get, $"/v1/desk/computer/threads/{sessionId}"))["enabled"]!, "computer use is off after stop");
            await WaitUntilAsync(async () =>
            {
                var before = screen.Actions().Count;
                await SendAsync(app, sessionId, "tool: computer_screenshot {}", "s-after-" + Guid.NewGuid().ToString("N"));
                return screen.Actions().Count == before;
            }, "the tools are gone after stop", TimeSpan.FromSeconds(30));
        });

        yield return Case("computer.settings-are-checked", async () =>
        {
            await using var screen = FakeScreen.Create("computer-settings");
            await using var app = await HostApp.StartAsync("computer-settings", environment: screen.Environment);
            var settings = (await app.Expect(200, HttpMethod.Get, "/v1/desk/computer/settings")).AsObject();
            Equal("perApp", (string)settings["mode"]!, "perApp by default");
            Check(settings["blockedApps"]!.AsArray().Any(node => (string?)node == "pisharp.desktop"), "the app itself is blocked by default");
            Equal(400, (await app.SendAsync(HttpMethod.Put, "/v1/desk/computer/settings", new JsonObject { ["mode"] = "yolo" })).Status, "a bad mode");
            Equal(400, (await app.SendAsync(HttpMethod.Put, "/v1/desk/computer/settings", new JsonObject { ["stopHotkey"] = "ctrl+nope" })).Status, "a bad hotkey");
            Equal(400, (await app.SendAsync(HttpMethod.Put, "/v1/desk/computer/settings", new JsonObject { ["idleSeconds"] = 9999 })).Status, "a bad idle time");
            var saved = (await app.Expect(200, HttpMethod.Put, "/v1/desk/computer/settings", new JsonObject
            {
                ["mode"] = "everyAction", ["blockedApps"] = new JsonArray("Steam.EXE", " "), ["idleSeconds"] = 0,
            })).AsObject();
            Equal("everyAction", (string)saved["mode"]!, "the mode");
            Equal("steam", (string)saved["blockedApps"]!.AsArray().Single()!, "app names are normalised");
            Equal(404, (await app.SendAsync(HttpMethod.Get, "/v1/desk/computer/threads/nope")).Status, "an unknown thread");
            Equal(400, (await app.SendAsync(HttpMethod.Put, $"/v1/desk/computer/threads/{await ComputerThreadAsync(app, "auto")}", new JsonObject { ["mode"] = "x" })).Status,
                "a bad thread mode");
        });
    }

    private static async Task<string> ComputerThreadAsync(HostApp app, string accessMode, bool enabled = false, string? mode = null)
    {
        var project = await app.ProjectAsync();
        var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
        {
            ["projectId"] = (string)project["id"]!, ["model"] = Echo.DeepClone(), ["accessMode"] = accessMode,
        })).AsObject();
        var sessionId = (string)thread["sessionId"]!;
        if (enabled || mode is not null)
            await app.Expect(200, HttpMethod.Put, $"/v1/desk/computer/threads/{sessionId}", new JsonObject { ["enabled"] = enabled, ["mode"] = mode });
        return sessionId;
    }

    private static Task SendAsync(HostApp app, string sessionId, string content, string requestId) =>
        app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject { ["content"] = content, ["requestId"] = requestId, ["waitMs"] = 20000 });

    private static Task PostAsync(HostApp app, string sessionId, string content, string requestId) =>
        app.Expect(202, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject { ["content"] = content, ["requestId"] = requestId });

    private static async Task<string> TranscriptAsync(HostApp app, string sessionId) => (await app.Get($"/v1/sessions/{sessionId}/agents/1/transcript")).Text;

    private static async Task<JsonObject> ApprovalAsync(HostApp app, string what)
    {
        JsonObject? approval = null;
        await WaitUntilAsync(async () =>
        {
            approval = (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().FirstOrDefault()?.AsObject();
            return approval is not null;
        }, what);
        return approval!;
    }

    private static async Task AnswerAsync(HostApp app, JsonObject approval, string choice) =>
        Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)approval["id"]!, new JsonObject { ["choice"] = choice })).Status, choice);

    /// <summary>The fake screen's file: one 3840x2160 display, Notepad in front, and no input from the person for an hour.</summary>
    private sealed class FakeScreen : IAsyncDisposable
    {
        private readonly string folder;
        private JsonObject state;

        private FakeScreen(string folder)
        {
            this.folder = folder;
            File = Path.Join(folder, "screen.json");
            state = new JsonObject
            {
                ["displays"] = new JsonArray(new JsonObject { ["x"] = 0, ["y"] = 0, ["width"] = 3840, ["height"] = 2160 }),
                ["lastInputMsAgo"] = 3_600_000,
            };
            Foreground("notepad");
        }

        public string File { get; }

        public IReadOnlyDictionary<string, string> Environment => new Dictionary<string, string> { ["PISHARP_DESKTOP_COMPUTER_FAKE"] = File };

        public static FakeScreen Create(string name)
        {
            var folder = Path.Join(Path.GetTempPath(), "pisharp-computer-" + name + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(folder);
            return new FakeScreen(folder);
        }

        public void Foreground(string app, bool fullScreen = false, bool elevated = false)
        {
            var title = app == "notepad" ? "notes.txt - Notepad" : app + " window";
            state["windows"] = new JsonArray(
                new JsonObject { ["handle"] = 1, ["app"] = app, ["title"] = title, ["x"] = 100, ["y"] = 100, ["width"] = 1600, ["height"] = 900,
                    ["foreground"] = true, ["fullScreen"] = fullScreen, ["elevated"] = elevated },
                new JsonObject { ["handle"] = 2, ["app"] = "explorer", ["title"] = "Downloads", ["x"] = 0, ["y"] = 0, ["width"] = 800, ["height"] = 600 });
            Save();
        }

        public void Set(int lastInputMsAgo)
        {
            state["lastInputMsAgo"] = lastInputMsAgo;
            Save();
        }

        public List<JsonObject> Actions()
        {
            var log = File + ".log";
            if (!System.IO.File.Exists(log)) return [];
            using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return [.. reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonNode.Parse(line)!.AsObject())];
        }

        private void Save()
        {
            var temporary = File + ".tmp";
            System.IO.File.WriteAllText(temporary, state.ToJsonString());
            System.IO.File.Move(temporary, File, overwrite: true);
        }

        public ValueTask DisposeAsync()
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* A held log; temp cleans it. */ }
            return ValueTask.CompletedTask;
        }
    }
}
