using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using PiSharp.Desktop.Services;
using PiSharp.Desktop.ViewModels;
using PiSharp.Desktop.ViewModels.Threads;
using PiSharp.Durable.Client;

// The thread screen: AgentModel frames reduced into transcript rows, the approval, question and plan cards calling the right routes, and
// the composer's send.
internal static partial class Program
{
    private const string Session = "s-1";

    private static JsonObject Entry(long id, string kind, JsonObject message) =>
        JsonNode.Parse(new JsonObject { ["id"] = id, ["kind"] = kind, ["model"] = new JsonArray(message) }.ToJsonString())!.AsObject();

    private static JsonObject TextPart(string text) => new() { ["type"] = "text", ["text"] = text };

    private static JsonObject User(long id, string text) =>
        Entry(id, "pi.user", new JsonObject { ["role"] = "user", ["content"] = new JsonArray(TextPart(text)), ["timestamp"] = 1 });

    private static JsonObject Call(string id, string name, JsonObject args) =>
        new() { ["type"] = "toolCall", ["id"] = id, ["name"] = name, ["arguments"] = args };

    private static JsonObject Answer(long id, string text, params JsonObject[] calls)
    {
        var content = new JsonArray();
        if (text.Length > 0) content.Add(TextPart(text));
        foreach (var call in calls) content.Add(call);
        return Entry(id, "pi.assistant", new JsonObject
        {
            ["role"] = "assistant", ["content"] = content, ["provider"] = "faux", ["model"] = "echo", ["api"] = "faux-api",
            ["stopReason"] = calls.Length > 0 ? "toolUse" : "stop", ["timestamp"] = 1,
        });
    }

    private static JsonObject Result(long id, string callId, string tool, string text) =>
        Entry(id, "pi.tool-result", new JsonObject
        {
            ["role"] = "toolResult", ["toolCallId"] = callId, ["toolName"] = tool, ["content"] = new JsonArray(TextPart(text)), ["isError"] = false,
            ["timestamp"] = 1,
        });

    private static JsonObject Snapshot(IEnumerable<JsonObject> entries, IEnumerable<JsonObject>? tools = null, bool running = false, JsonObject? failure = null,
        JsonArray? inbox = null)
    {
        var snapshot = new JsonObject
        {
            ["entries"] = new JsonArray([.. entries]), ["tools"] = new JsonArray([.. tools ?? []]), ["nestedTools"] = new JsonArray(),
            ["compactions"] = new JsonArray(), ["agent"] = new JsonObject(), ["usage"] = new JsonObject(),
        };
        if (running) snapshot["run"] = new JsonObject { ["taskId"] = 9 };
        if (failure is not null) snapshot["runFailure"] = failure;
        return new JsonObject { ["type"] = "snapshot", ["snapshot"] = snapshot, ["inbox"] = inbox ?? [] };
    }

    private static JsonObject Pending(string callId, long taskId, string name, JsonObject details)
    {
        details["state"] = "pending";
        return new JsonObject { ["callId"] = callId, ["name"] = name, ["status"] = "running", ["taskId"] = taskId, ["details"] = details };
    }

    private static List<JsonObject> Explored() =>
    [
        User(1, "What does the README say?"),
        Answer(2, "Let me look.", Call("c1", "read", new JsonObject { ["path"] = "README.md" }), Call("c2", "grep", new JsonObject { ["pattern"] = "TODO", ["path"] = "src" })),
        Result(3, "c1", "read", "# demo\nline 2\nline 3"),
        Result(4, "c2", "grep", "src/a.cs:1: TODO\nsrc/b.cs:9: TODO"),
        Answer(5, "It is a **demo** project."),
    ];

    private static DeskThread Thread(string session = Session, string? project = "p1") =>
        new() { SessionId = session, AgentId = 1, ProjectId = project, Name = "Explain", Cwd = @"C:\repo" };

    private static DeskApproval Approval(string session, long task, string tool, JsonObject args, string kind = "thread") => new()
    {
        Id = $"{session}.{task}", SessionId = session, AgentId = 1, ToolTaskId = task, CallId = "call-" + task, Tool = tool, Arguments = args,
        CreatedAt = task, Source = new ApprovalSource { Kind = kind, RunId = kind == "task-run" ? "r-1" : null },
    };

    private static async Task<(FakeHost Host, ThreadViewModel Thread)> OpenThreadAsync()
    {
        var host = await FakeHost.StartAsync();
        var services = await host.ServicesAsync();
        return (host, new ThreadViewModel(services, Thread(), null, new DeskModelCatalog()));
    }

    private static IEnumerable<(string, Func<Task>)> ThreadCases() =>
    [
        Case("thread.transcript-rows-from-frames", () =>
        {
            var model = new AgentModel();
            Check(model.Apply(Snapshot(Explored())), "a snapshot is an agent frame");
            var rows = TranscriptProjection.Rows(model.Items);
            Equal("UserRow,MarkdownRow,ToolGroupRow,MarkdownRow", string.Join(",", rows.Select(row => row.GetType().Name)), "the row kinds");
            var group = (ToolGroupRow)rows[2];
            Equal("Explored 1 file, 1 search", group.Summary, "the group summary");
            Equal("cc1-group", group.Key, "keyed by its first call");
            Equal("read,grep", string.Join(",", group.Tools.Select(tool => tool.Name)), "the grouped calls");
            Equal("3 lines", group.Tools[0].Stat, "a read's line count");
            Equal("2 matches", group.Tools[1].Stat, "a grep's match count");
            Equal("\"TODO\" src", group.Tools[1].Argument, "a grep's pattern and path");
            var answer = (MarkdownRow)rows[3];
            Equal("It is a **demo** project.", answer.Text, "the answer's markdown");
            Equal("echo", answer.Footer, "the model under a finished answer");
            Check(!answer.Streaming, "finished");
        }),

        Case("thread.transcript-write-card-and-single-tool", () =>
        {
            var model = new AgentModel();
            model.Apply(Snapshot(
            [
                User(1, "Add a file"),
                Answer(2, "", Call("w1", "write", new JsonObject { ["path"] = "a.txt", ["content"] = "one\ntwo" })),
                Result(3, "w1", "write", "Wrote a.txt"),
                Answer(4, "", Call("b1", "bash", new JsonObject { ["command"] = "dotnet build" })),
                Result(5, "b1", "bash", "Build succeeded."),
            ]));
            var tools = TranscriptProjection.Rows(model.Items).OfType<ToolRow>().ToList();
            Equal(2, tools.Count, "two cards, not grouped");
            Equal("+2", tools[0].Stat, "a write counts its lines");
            Equal("add", tools[0].StatTone, "in the add tone");
            Equal("+one\n+two", tools[0].Body, "added lines");
            Check(tools[0].IsExpanded && tools[0].BodyIsAdded, "a write opens with its added lines");
            Equal("dotnet build", tools[1].Argument, "the command");
            Check(!tools[1].IsExpanded, "a finished command is collapsed");
        }),

        Case("thread.tool-card-shows-screenshots", () =>
        {
            const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";
            var shot = Entry(3, "pi.tool-result", new JsonObject
            {
                ["role"] = "toolResult", ["toolCallId"] = "c1", ["toolName"] = "computer_screenshot", ["isError"] = false, ["timestamp"] = 1,
                ["content"] = new JsonArray(TextPart("Screenshot of display 0"), new JsonObject { ["type"] = "image", ["data"] = Png, ["mimeType"] = "image/png" }),
            });
            var model = new AgentModel();
            model.Apply(Snapshot([User(1, "Look"), Answer(2, "", Call("c1", "computer_screenshot", new JsonObject())), shot]));
            var target = new ObservableCollection<TranscriptRow>();
            TranscriptProjection.Reconcile(target, TranscriptProjection.Rows(model.Items));
            var card = target.OfType<ToolRow>().Single();
            Check(card.HasImages, "the card has the screenshot");
            Equal("image/png", card.Images.Single().MimeType, "its type");
            var bitmap = PiSharp.Desktop.Controls.TranscriptImageConverter.Decode(card.Images[0]) as System.Windows.Media.Imaging.BitmapSource;
            Equal(1, bitmap?.PixelWidth ?? 0, "it decodes (a small image isn't scaled up)");
            Check(ReferenceEquals(bitmap, PiSharp.Desktop.Controls.TranscriptImageConverter.Decode(card.Images[0])), "decoded once");
            Check(PiSharp.Desktop.Controls.TranscriptImageConverter.Decode(new("image/png", "bm90IGFuIGltYWdl")) is null, "bad data shows nothing");
            card.ToggleImagesCommand.Execute(null);
            Check(card.ImagesLarge, "a click shows it full size");
            TranscriptProjection.Reconcile(target, TranscriptProjection.Rows(model.Items));
            Check(ReferenceEquals(card, target.OfType<ToolRow>().Single()) && card.ImagesLarge, "the same card keeps its size on refresh");
        }),

        Case("thread.reconcile-keeps-rows", () =>
        {
            var target = new ObservableCollection<TranscriptRow>();
            var model = new AgentModel();
            model.Apply(Snapshot(Explored().Take(1)));
            TranscriptProjection.Reconcile(target, TranscriptProjection.Rows(model.Items));
            var first = target[0];
            model.Apply(Snapshot(Explored()));
            TranscriptProjection.Reconcile(target, TranscriptProjection.Rows(model.Items));
            Equal(4, target.Count, "rows added");
            Check(ReferenceEquals(first, target[0]), "the unchanged user row is the same instance");
            model.Apply(Snapshot(Explored().Take(1)));
            TranscriptProjection.Reconcile(target, TranscriptProjection.Rows(model.Items));
            Equal(1, target.Count, "rows removed");
            Check(ReferenceEquals(first, target[0]), "still the same instance");
        }),

        Case("thread.rows-add-cards-for-this-thread", async () =>
        {
            var (host, thread) = await OpenThreadAsync();
            await using var _ = host;
            thread.ApplyFrame(Snapshot([User(1, "Go")],
            [
                Pending("q1", 7, "ask_user_question", new JsonObject
                {
                    ["kind"] = "pisharp.questions",
                    ["questions"] = new JsonArray(new JsonObject
                    {
                        ["question"] = "Which database?", ["header"] = "DB", ["multiSelect"] = false,
                        ["options"] = new JsonArray(new JsonObject { ["label"] = "SQLite" }, new JsonObject { ["label"] = "SQL Server" }),
                    }),
                }),
                Pending("p1", 8, "exit_plan_mode", new JsonObject { ["kind"] = "pisharp.plan-approval", ["plan"] = "1. Do it", ["planFile"] = "plan.md" }),
            ], running: true));
            thread.UpdateApprovals([Approval(Session, 11, "bash", new JsonObject { ["command"] = "dotnet add package Foo" }), Approval("other", 12, "bash", new JsonObject())]);
            var kinds = thread.Rows.Select(row => row.GetType().Name).ToList();
            Equal(1, kinds.Count(kind => kind == nameof(ApprovalRow)), "only this thread's approval");
            Check(kinds.Contains(nameof(QuestionRow)) && kinds.Contains(nameof(PlanReviewRow)), "a question and a plan review: " + string.Join(",", kinds));
            var approval = thread.Rows.OfType<ApprovalRow>().Single();
            Equal("Allow this command?", approval.Title, "a command's title");
            Equal("dotnet add package Foo", approval.Detail, "the command");
            Equal("Always allow dotnet add … exactly here", approval.AlwaysLabel, "the always label (an exact command, security review 2026-12-17 L1)");
            var plan = thread.Rows.OfType<PlanReviewRow>().Single();
            Equal("1. Do it", plan.Plan, "the plan");
            Equal("plan.md", plan.PlanFile, "the plan file");

            thread.ApplyFrame(Snapshot([User(1, "Go")], failure: new JsonObject { ["taskId"] = 4, ["inputs"] = new JsonArray(2), ["reason"] = "model_error", ["detail"] = "429" }));
            Check(thread.Rows.OfType<FailedRow>().Single().Detail == "429", "a failed run's card");
            thread.ApplyFrame(Snapshot([User(1, "Go")], failure: new JsonObject { ["taskId"] = 4, ["inputs"] = new JsonArray(2), ["reason"] = "aborted" }));
            Check(!thread.Rows.OfType<FailedRow>().Any(), "no card for a stopped run");
        }),

        Case("thread.approval-card-commands-call-the-desk-route", async () =>
        {
            var (host, thread) = await OpenThreadAsync();
            await using var _ = host;
            var once = new ApprovalRow(Approval(Session, 21, "bash", new JsonObject { ["command"] = "ls" }), thread);
            await once.AllowOnceCommand.ExecuteAsync(null);
            var deny = new ApprovalRow(Approval(Session, 22, "write", new JsonObject { ["path"] = "a.txt" }), thread) { Reason = "Not that file" };
            await deny.DenyCommand.ExecuteAsync(null);
            var always = new ApprovalRow(Approval(Session, 23, "edit", new JsonObject { ["path"] = "b.txt" }, kind: "task-run"), thread);
            Equal("Always allow edit for this task", always.AlwaysLabel, "a task run's always label");
            await always.AllowAlwaysCommand.ExecuteAsync(null);

            var calls = host.Calls;
            Equal(3, calls.Count, "three decisions");
            Equal("POST /v1/desk/approvals/s-1.21", calls[0].Method + " " + calls[0].Path, "allow once's route");
            Equal("""{"choice":"allow-once"}""", calls[0].Body?.ToJsonString(), "allow once's body");
            Equal("""{"choice":"deny","reason":"Not that file"}""", calls[1].Body?.ToJsonString(), "deny with a reason");
            Equal("""{"choice":"always"}""", calls[2].Body?.ToJsonString(), "always");
            Check(once.Resolved?.StartsWith("Allowed once", StringComparison.Ordinal) == true, "the card says what was decided");
            Check(deny.Resolved?.StartsWith("Denied", StringComparison.Ordinal) == true, "denied");

            host.Respond = _ => (409, """{"error":{"code":"conflict","message":"Already decided."}}""");
            var late = new ApprovalRow(Approval(Session, 24, "bash", new JsonObject { ["command"] = "ls" }), thread);
            await late.AllowOnceCommand.ExecuteAsync(null);
            Check(late.Resolved is null, "not resolved");
            Check(late.Error?.Contains("Already decided", StringComparison.Ordinal) == true, "the host's message on the card: " + late.Error);
        }),

        // Security review 2026-12-17 (L2, H3): the card marks hidden and direction-changing characters and offers no "Always" on a call that
        // asks every time.
        Case("thread.approval-card-marks-hidden-characters-and-every-time", () =>
        {
            var tricky = new ApprovalRow(Approval(Session, 31, "bash", new JsonObject { ["command"] = "echo safe\u202E;txt.exe\u200B\rrm -rf x" }), null!);
            Equal("echo safe[U+202E];txt.exe[U+200B][U+000D]rm -rf x", tricky.Detail, "bidi, zero-width and a lone carriage return are marked");
            Check(tricky.HasHiddenCharacters, "the card says so");
            Equal("a\r\nb\tc", VisibleText.Of("a\r\nb\tc"), "line breaks and tabs stay");
            Equal("x[U+E0041]", VisibleText.Of("x\U000E0041"), "a tag character is marked whole");
            var plain = new ApprovalRow(Approval(Session, 32, "bash", new JsonObject { ["command"] = "ls -la" }), null!);
            Check(!plain.HasHiddenCharacters && plain.CanAlways && plain.Notice is null, "a plain call");
            var guarded = new ApprovalRow(Approval(Session, 33, "write", new JsonObject { ["path"] = "C:\\Users\\x\\AppData\\Local\\PiSharpDesktop\\token" }) with
            {
                EveryTime = true, Notice = "This call reaches PiSharp Desktop's data folder",
            }, null!);
            Check(!guarded.CanAlways && guarded.IsAlwaysAsk, "no Always for a call that asks every time");
            Equal("This call reaches PiSharp Desktop's data folder", guarded.Notice, "the host's notice");
            return Task.CompletedTask;
        }),

        Case("thread.question-and-plan-answers-call-interactions", async () =>
        {
            var (host, thread) = await OpenThreadAsync();
            await using var _ = host;
            var details = new JsonObject
            {
                ["kind"] = "pisharp.questions",
                ["questions"] = new JsonArray(
                    new JsonObject { ["question"] = "Which?", ["multiSelect"] = false, ["options"] = new JsonArray(new JsonObject { ["label"] = "A" }, new JsonObject { ["label"] = "B" }) },
                    new JsonObject { ["question"] = "Also?", ["multiSelect"] = true, ["options"] = new JsonArray(new JsonObject { ["label"] = "X" }, new JsonObject { ["label"] = "Y" }) },
                    new JsonObject { ["question"] = "Name?", ["multiSelect"] = false, ["options"] = new JsonArray(new JsonObject { ["label"] = "Default" }) }),
            };
            var question = new QuestionRow(new PendingCall(7, "q1", "ask_user_question", details), thread);
            question.Questions[0].PickCommand.Execute(question.Questions[0].Options[1]);
            question.Questions[1].PickCommand.Execute(question.Questions[1].Options[0]);
            question.Questions[1].PickCommand.Execute(question.Questions[1].Options[1]);
            question.Questions[2].Other = "  custom  ";
            await question.AnswerCommand.ExecuteAsync(null);
            await question.DeclineCommand.ExecuteAsync(null);

            var plan = new PlanReviewRow(new PendingCall(8, "p1", "exit_plan_mode", new JsonObject { ["kind"] = "pisharp.plan-approval", ["plan"] = "Steps" }), thread);
            await plan.ApproveCommand.ExecuteAsync(null);
            plan.Feedback = " Add tests first ";
            await plan.KeepPlanningCommand.ExecuteAsync(null);

            var calls = host.Calls;
            Equal("/v1/sessions/s-1/agents/1/interactions/7", calls[0].Path, "the question's route");
            Equal("""{"answers":[{"selected":["B"]},{"selected":["X","Y"]},{"selected":[],"other":"custom"}]}""", calls[0].Body?.ToJsonString(), "the answers");
            Equal("""{"decline":true}""", calls[1].Body?.ToJsonString(), "decline");
            Equal("/v1/sessions/s-1/agents/1/interactions/8", calls[2].Path, "the plan's route");
            Equal("""{"approved":true}""", calls[2].Body?.ToJsonString(), "approve");
            Equal("""{"approved":false,"feedback":"Add tests first"}""", calls[3].Body?.ToJsonString(), "keep planning with feedback");
        }),

        Case("thread.composer-sends-follow-up-or-steer", async () =>
        {
            var (host, thread) = await OpenThreadAsync();
            await using var _ = host;
            thread.ApplyFrame(Snapshot([User(1, "Go")]));
            Check(!thread.Composer.SendCommand.CanExecute(null), "nothing to send");
            thread.Composer.Text = "  Fix the build  ";
            Check(thread.Composer.SendCommand.CanExecute(null), "text to send");
            await thread.Composer.SendCommand.ExecuteAsync(null);
            Equal("", thread.Composer.Text, "the box is cleared");

            thread.ApplyFrame(Snapshot([User(1, "Go")], running: true));
            thread.Composer.Text = "Use SQLite";
            await thread.Composer.SendCommand.ExecuteAsync(null);
            thread.Composer.Text = "Then run the tests";
            await thread.Composer.QueueMessageCommand.ExecuteAsync(null);
            thread.Composer.Attachments.Add(@"C:\repo\a.cs");
            thread.Composer.Text = "Look";
            await thread.Composer.QueueMessageCommand.ExecuteAsync(null);

            var calls = host.Calls;
            Equal(4, calls.Count, "four messages");
            Check(calls.All(call => call.Method == "POST" && call.Path == "/v1/sessions/s-1/agents/1/messages"), "POST .../messages");
            Equal("Fix the build|followUp", $"{calls[0].Body?["content"]}|{calls[0].Body?["whenBusy"]}", "idle: follow up, trimmed");
            Equal("Use SQLite|steer", $"{calls[1].Body?["content"]}|{calls[1].Body?["whenBusy"]}", "running: steer");
            Equal("Then run the tests|followUp", $"{calls[2].Body?["content"]}|{calls[2].Body?["whenBusy"]}", "Alt+Enter queues");
            Equal("Look\n\n@C:\\repo\\a.cs", calls[3].Body?["content"]?.GetValue<string>(), "attachments as @path lines");
            Check(calls[0].Body?["requestId"]?.GetValue<string>() is { Length: > 0 }, "a request id");
            Equal(0, thread.Composer.Attachments.Count, "attachments cleared");

            host.Respond = _ => (409, """{"error":{"code":"conflict","message":"Busy."}}""");
            thread.Composer.Text = "Keep me";
            await thread.Composer.SendCommand.ExecuteAsync(null);
            Equal("Keep me", thread.Composer.Text, "a failed send keeps the text");
            Check(thread.Error is { Length: > 0 }, "and shows the error");
        }),

        Case("thread.composer-stop-and-queue-chips", async () =>
        {
            var (host, thread) = await OpenThreadAsync();
            await using var _ = host;
            thread.ApplyFrame(Snapshot([User(1, "Go")], running: true,
                inbox: [new JsonObject { ["id"] = 31, ["content"] = "after this", ["mode"] = "followUp" }]));
            Equal(1, thread.Composer.Queue.Count, "a queued message chip");
            await thread.Composer.RemoveQueuedCommand.ExecuteAsync(thread.Composer.Queue[0]);
            await thread.Composer.StopCommand.ExecuteAsync(null);
            var calls = host.Calls;
            Equal("DELETE /v1/sessions/s-1/agents/1/inbox/31", calls[0].Method + " " + calls[0].Path, "removing a queued message");
            Equal("POST /v1/sessions/s-1/agents/1/abort", calls[1].Method + " " + calls[1].Path, "stop");
        }),

        Case("thread.thinking-levels-follow-selected-model-and-clamp", async () =>
        {
            Equal("off,minimal,low,medium,high,xhigh,max", string.Join(",", Choices.Thinking.Select(c => c.Value)), "all 7 canonical thinking levels");
            Equal("Off,Minimal,Low,Medium,High,Extra high,Max", string.Join(",", Choices.Thinking.Select(c => c.Label)), "all 7 thinking labels");
            Equal("medium", Choices.ThinkingOf(null).Value, "default thinking is medium");
            Equal("xhigh", Choices.ThinkingOf("xhigh").Value, "recognizes xhigh");
            Equal("max", Choices.ThinkingOf("max").Value, "recognizes max");
            Equal("minimal", Choices.ThinkingOf("minimal").Value, "recognizes minimal");

            var opus = new DeskModel { Id = "claude-opus-5-5", Name = "Claude Opus 5.5", Reasoning = true, ThinkingLevels = ["low", "medium", "high", "xhigh", "max"] };
            var gpt54 = new DeskModel { Id = "gpt-5.4", Name = "GPT-5.4", Reasoning = true, ThinkingLevels = ["off", "low", "medium", "high", "xhigh"] };
            var gemma = new DeskModel { Id = "gemma-4", Name = "Gemma 4", Reasoning = true, ThinkingLevels = ["minimal", "high"] };
            var plain = new DeskModel { Id = "gpt-4o", Name = "GPT-4o", Reasoning = false, ThinkingLevels = ["off"] };
            var legacy = new DeskModel { Id = "old-host", Name = "Old Host", Reasoning = true, ThinkingLevels = null };

            Equal("low,medium,high,xhigh,max", string.Join(",", Choices.ThinkingFor(opus).Select(c => c.Value)), "opus levels");
            Equal("off,low,medium,high,xhigh", string.Join(",", Choices.ThinkingFor(gpt54).Select(c => c.Value)), "gpt-5.4 levels");
            Equal("minimal,high", string.Join(",", Choices.ThinkingFor(gemma).Select(c => c.Value)), "gemma-4 levels");
            Equal("off", string.Join(",", Choices.ThinkingFor(plain).Select(c => c.Value)), "non-reasoning levels");
            Equal("off,minimal,low,medium,high,xhigh,max", string.Join(",", Choices.ThinkingFor(legacy).Select(c => c.Value)), "legacy host fallback");

            var catalog = new DeskModelCatalog
            {
                Providers =
                [
                    new DeskProvider { Id = "anthropic", Name = "Anthropic", Connected = true, Models = [opus] },
                    new DeskProvider { Id = "openai", Name = "OpenAI", Connected = true, Models = [gpt54, plain] },
                    new DeskProvider { Id = "google", Name = "Google", Connected = true, Models = [gemma] },
                ],
                Default = new ModelRef("anthropic", "claude-opus-5-5"),
            };

            await using var host = await FakeHost.StartAsync();
            var services = await host.ServicesAsync();
            var threadRecord = new DeskThread { SessionId = Session, AgentId = 1, ProjectId = "p1", Name = "Effort", Cwd = @"C:\repo", Model = new ModelRef("anthropic", "claude-opus-5-5") };
            var thread = new ThreadViewModel(services, threadRecord, null, catalog);
            Equal("low,medium,high,xhigh,max", string.Join(",", thread.Composer.ThinkingChoices.Select(c => c.Value)), "composer loads opus levels");

            // Agent SSE reports "max": composer reflects it without patching.
            var snap = Snapshot([User(1, "Hi")]);
            snap["snapshot"]!["agent"]!["thinkingLevel"] = "max";
            thread.ApplyFrame(snap);
            Equal("max", thread.Composer.Thinking.Value, "composer reads max from agent state");
            Equal("Effort: max", thread.Composer.ThinkingLabel, "chip label");
            Equal(0, host.Calls.Count, "snapshot update does not send PATCH");

            // Picking xhigh patches thinkingLevel.
            thread.Composer.PickThinkingCommand.Execute(Choices.ThinkingOf("xhigh"));
            await WaitUntilAsync(() => Task.FromResult(host.Calls.Count == 1), "xhigh patch sent", TimeSpan.FromSeconds(5));
            Equal("xhigh", host.Calls[0].Body?["thinkingLevel"]?.GetValue<string>(), "patched xhigh");

            // Pick max, then switch to GPT-5.4 (supports up to xhigh) -> clamps to xhigh in one atomic PATCH.
            thread.Composer.PickThinkingCommand.Execute(Choices.ThinkingOf("max"));
            await WaitUntilAsync(() => Task.FromResult(host.Calls.Count == 2), "max patch sent", TimeSpan.FromSeconds(5));
            thread.Composer.Picker.Pick(catalog.Providers[1], gpt54);
            await WaitUntilAsync(() => Task.FromResult(host.Calls.Count == 3), "model switch patch sent", TimeSpan.FromSeconds(5));
            Equal("off,low,medium,high,xhigh", string.Join(",", thread.Composer.ThinkingChoices.Select(c => c.Value)), "composer updated to gpt-5.4 levels");
            Equal("xhigh", thread.Composer.Thinking.Value, "max clamped to xhigh on gpt-5.4");
            Equal("gpt-5.4", host.Calls[2].Body?["model"]?["modelId"]?.GetValue<string>(), "patched model");
            Equal("xhigh", host.Calls[2].Body?["thinkingLevel"]?.GetValue<string>(), "patched clamped thinkingLevel alongside model");

            // Switch to non-reasoning model -> clamps to off.
            thread.Composer.Picker.Pick(catalog.Providers[1], plain);
            await WaitUntilAsync(() => Task.FromResult(host.Calls.Count == 4), "plain model switch patch sent", TimeSpan.FromSeconds(5));
            Equal("off", string.Join(",", thread.Composer.ThinkingChoices.Select(c => c.Value)), "plain model only offers off");
            Equal("off", thread.Composer.Thinking.Value, "clamped to off");
            Equal("off", host.Calls[3].Body?["thinkingLevel"]?.GetValue<string>(), "patched off");

            // NewThreadViewModel remembers preferred max across model switches.
            services.Preferences.DefaultProvider = "anthropic";
            services.Preferences.DefaultModel = "claude-opus-5-5";
            services.Preferences.DefaultThinking = "max";
            var dialog = new NewThreadViewModel(services, [new DeskProject { Id = "p1", Name = "Repo", Path = @"C:\repo" }], catalog, null, _ => { });
            Equal("low,medium,high,xhigh,max", string.Join(",", dialog.ThinkingChoices.Select(c => c.Value)), "new thread dialog opus levels");
            Equal("max", dialog.Thinking.Value, "new thread dialog starts at max");
            dialog.Picker.Pick(catalog.Providers[1], plain);
            Equal("off", dialog.Thinking.Value, "new thread dialog clamps to off on plain model");
            dialog.Picker.Pick(catalog.Providers[0], opus);
            Equal("max", dialog.Thinking.Value, "new thread dialog restores preferred max on opus");
            Equal("max", dialog.Request().ThinkingLevel, "request sends max");

            // SettingsViewModel dynamically tracks DefaultPicker.Model levels.
            var settings = new SettingsViewModel(services, catalog, _ => { });
            Equal("low,medium,high,xhigh,max", string.Join(",", settings.ThinkingChoices.Select(c => c.Value)), "settings opus levels");
            Equal("max", settings.DefaultThinking.Value, "settings starts at max");
            settings.DefaultPicker.Pick(catalog.Providers[2], gemma);
            Equal("minimal,high", string.Join(",", settings.ThinkingChoices.Select(c => c.Value)), "settings gemma levels");
            Equal("high", settings.DefaultThinking.Value, "settings clamps max to high on gemma");
            Equal("high", services.Preferences.DefaultThinking, "settings persisted clamped preference");
        }),
    ];
}
