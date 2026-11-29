using System.Text.Json.Nodes;
using PiSharp.Desktop.Services;
using PiSharp.Desktop.ViewModels;
using PiSharp.Desktop.ViewModels.Tasks;
using PiSharp.Durable.Client;

// The Tasks screens (docs/desktop-host-api.md section 3): the task editor's JSON for each schedule, trigger and workspace kind, its debounced
// preview and inline errors, save (POST, then PATCH), the unsaved-changes guard, the Tasks list's routes, the Runs filter's query, the Inbox's
// inline approval, and the notifications of waiting and failed runs.
internal static partial class Program
{
    private const string TaskJson = """
        {"id":"t_1","name":"Nightly audit","enabled":true,"revision":2,"createdAt":1,"updatedAt":2,
         "target":{"kind":"prompt","prompt":"Audit the packages."},"cwd":"E:\\repo","projectId":"p1",
         "model":{"provider":"faux","modelId":"faux-1"},"thinkingLevel":"low",
         "workspace":{"mode":"worktree-per-run","baseBranch":"origin/main","branchTemplate":"task/{task}-{run}"},
         "schedule":{"kind":"cron","expression":"0 3 * * *","timeZone":"UTC"},
         "triggers":[{"kind":"git-commit","ref":"refs/remotes/origin/main","pollSeconds":60},{"kind":"webhook"}],
         "chain":null,"approvals":{"mode":"auto-allow","allow":[{"tool":"bash","prefix":"dotnet list"}]},
         "overlap":"queue","missed":"skip","timeoutMinutes":20,"budgetUsd":0.5,"nextAt":4102444800000,"lastRun":null}
        """;

    private static string RunJson(string id, string status, string? session = "s1") =>
        $$"""{"id":"{{id}}","taskId":"t_1","taskName":"Nightly audit","reason":{"kind":"cron","detail":"0 3 * * *"},"status":"{{status}}","sessionId":{{(session is null ? "null" : $"\"{session}\"")}},"queuedAt":1000,"startedAt":2000,"error":"429 rate limited"}""";

    private static AgentTaskInfo SampleTask() => DurableWire.Read<AgentTaskInfo>(JsonNode.Parse(TaskJson))!;

    /// <summary>The main window's part the task screens use.</summary>
    private sealed class FakeNavigation : ITaskNavigation
    {
        public List<string> Opened { get; } = [];
        public List<string?> Edited { get; } = [];
        public List<string?> RunsShown { get; } = [];
        public int TasksShown { get; private set; }
        public void OpenThread(string sessionId) => Opened.Add(sessionId);
        public void EditTask(string? taskId) => Edited.Add(taskId);
        public void ShowTasks() => TasksShown++;
        public void ShowRuns(string? taskId) => RunsShown.Add(taskId);
        public IReadOnlyList<DeskProject> Projects { get; set; } = [new DeskProject { Id = "p1", Name = "repo", Path = @"E:\repo", IsGitRepository = true, Branch = "main" }];
        public IReadOnlyList<DeskThread> Threads { get; set; } = [];
        public IReadOnlyList<DeskApproval> Approvals { get; set; } = [];
        public DeskModelCatalog Catalog { get; set; } = new()
        {
            Providers = [new DeskProvider { Id = "faux", Name = "Faux", Connected = true, Models = [new DeskModel { Id = "faux-1", Name = "Faux One" }] }],
        };
    }

    private static TaskEditorViewModel Editor(AppServices services, FakeNavigation navigation, AgentTaskInfo? task = null) =>
        new(services, navigation, task, task is null ? [] : [task, SampleTask() with { Id = "t_2", Name = "Upstream" }]) { PreviewDelay = TimeSpan.FromMilliseconds(40) };

    private static IEnumerable<(string, Func<Task>)> TaskCases() =>
    [
        Case("tasks.editor-builds-schedule-json", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            var editor = Editor(await host.ServicesAsync(), new FakeNavigation());
            editor.Name = "Audit";
            editor.Prompt = "Check {{task.name}}";
            var json = editor.Json();
            Equal("prompt", json["target"]?["kind"]?.GetValue<string>(), "a prompt target");
            Equal(@"E:\repo", json["cwd"]?.GetValue<string>(), "the first project's folder");
            Equal("p1", json["projectId"]?.GetValue<string>(), "the project");
            Equal("faux-1", json["model"]?["modelId"]?.GetValue<string>(), "the picked model");
            Equal("""{"kind":"cron","expression":"0 3 * * *","timeZone":"local"}""", json["schedule"]!.ToJsonString(), "cron by default");

            editor.ScheduleKind = "once";
            editor.OnceDate = new DateTime(2030, 1, 2);
            editor.OnceTime = "09:30";
            var at = new DateTimeOffset(new DateTime(2030, 1, 2, 9, 30, 0, DateTimeKind.Local)).ToUnixTimeMilliseconds();
            Equal($$"""{"kind":"once","at":{{at}}}""", editor.Json()["schedule"]!.ToJsonString(), "once, at local 09:30");
            editor.OnceTime = "9h";
            Check(editor.Validate().Any(problem => problem.Contains("HH:mm", StringComparison.Ordinal)), "a bad time is reported");

            editor.ScheduleKind = "interval";
            editor.IntervalEvery = "6";
            editor.IntervalUnit = editor.IntervalUnits[1];
            Equal("""{"kind":"interval","everyMinutes":360}""", editor.Json()["schedule"]!.ToJsonString(), "every 6 hours");
            editor.IntervalUnit = editor.IntervalUnits[2];
            editor.IntervalEvery = "2";
            Equal(2880, editor.Json()["schedule"]?["everyMinutes"]?.GetValue<int>(), "every 2 days");

            editor.ScheduleKind = "none";
            Check(editor.Json()["schedule"] is null, "no clock is a null schedule");
            Equal(0, editor.Validate().Count, "a valid form: " + string.Join("; ", editor.Validate()));

            editor.ApplyPresetCommand.Execute(editor.CronPresets[1]);
            Equal("cron", editor.ScheduleKind, "a preset switches to cron");
            Equal("0 9 * * 1-5", editor.CronExpression, "the preset's expression");
        }),

        Case("tasks.editor-builds-trigger-workspace-chain-and-guardrail-json", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            var navigation = new FakeNavigation();
            var editor = new TaskEditorViewModel(await host.ServicesAsync(), navigation, null, [SampleTask()]);
            editor.Name = "Docs";
            editor.TargetKind = "job";
            editor.JobId = "release-watch";
            editor.JobInput = """{"repo":"pi"}""";
            editor.FileTrigger = true;
            editor.NewGlob = @"docs\**\*.md";
            editor.AddGlobCommand.Execute(null);
            editor.DebounceSeconds = "45";
            editor.GitTrigger = true;
            editor.GitRef = "refs/heads/main";
            editor.PollSeconds = "30";
            editor.WebhookTrigger = true;
            editor.WorkspaceMode = "worktree-per-run";
            editor.BaseBranch = "origin/main";
            editor.ChainAfter = editor.ChainTasks.First(choice => choice.Value == "t_1");
            editor.ChainOn = editor.ChainOnChoices[2];
            editor.ApprovalMode = "deny";
            editor.NewRuleTool = "bash";
            editor.NewRulePrefix = "git status";
            editor.AddRuleCommand.Execute(null);
            editor.NewRuleTool = "edit";
            editor.AddRuleCommand.Execute(null);
            editor.Overlap = "parallel";
            editor.Missed = "skip";
            editor.TimeoutMinutes = "";
            editor.BudgetUsd = "$1.25";
            var json = editor.Json();
            Equal("""{"kind":"job","jobId":"release-watch","input":{"repo":"pi"}}""", json["target"]!.ToJsonString(), "a job target with its input");
            Equal("""[{"kind":"file-change","globs":["docs/**/*.md"],"debounceSeconds":45},{"kind":"git-commit","ref":"refs/heads/main","pollSeconds":30},{"kind":"webhook"}]""",
                json["triggers"]!.ToJsonString(), "the three triggers");
            Equal("""{"mode":"worktree-per-run","baseBranch":"origin/main","branchTemplate":"task/{task}-{run}"}""", json["workspace"]!.ToJsonString(), "a worktree per run");
            Equal("""{"afterTaskId":"t_1","on":"finished"}""", json["chain"]!.ToJsonString(), "the chain");
            Equal("""{"mode":"deny","allow":[{"tool":"bash","prefix":"git status"},{"tool":"edit"}]}""", json["approvals"]!.ToJsonString(), "the approvals");
            Equal("parallel", json["overlap"]?.GetValue<string>(), "overlap");
            Equal("skip", json["missed"]?.GetValue<string>(), "missed");
            Check(json["timeoutMinutes"] is null, "no timeout");
            Equal(1.25, json["budgetUsd"]?.GetValue<double>(), "the budget");

            editor.WorkspaceMode = "reuse-worktree";
            editor.ReuseBranch = "task/docs";
            editor.BaseBranch = "";
            Equal("""{"mode":"reuse-worktree","branch":"task/docs"}""", editor.Json()["workspace"]!.ToJsonString(), "one reused worktree");
            editor.WorkspaceMode = "in-place";
            Equal("""{"mode":"in-place"}""", editor.Json()["workspace"]!.ToJsonString(), "in place");

            editor.JobInput = "[1]";
            editor.Globs.Add("../outside");
            editor.GitRef = "has space";
            var problems = editor.Validate();
            Check(problems.Any(problem => problem.Contains("JSON object", StringComparison.Ordinal)), "the job input must be an object");
            Check(problems.Any(problem => problem.Contains("'..'", StringComparison.Ordinal)), "globs stay inside the project");
            Check(problems.Any(problem => problem.Contains("ref", StringComparison.Ordinal)), "a git ref without spaces");
        }),

        Case("tasks.editor-loads-a-task-and-tracks-changes", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            var services = await host.ServicesAsync();
            var editor = Editor(services, new FakeNavigation(), SampleTask());
            Equal("t_1", editor.TaskId, "the id");
            Check(!editor.IsDirty, "a loaded task is clean");
            var json = editor.Json();
            Equal("UTC", json["schedule"]?["timeZone"]?.GetValue<string>(), "the time zone is kept");
            Equal(2, json["triggers"]!.AsArray().Count, "the triggers are kept");
            Equal("dotnet list", json["approvals"]?["allow"]?[0]?["prefix"]?.GetValue<string>(), "the rules are kept");
            Equal(0.5, json["budgetUsd"]?.GetValue<double>(), "the budget is kept");
            Equal("queue", json["overlap"]?.GetValue<string>(), "overlap is kept");
            Check(editor.WebhookUrl.EndsWith("/v1/tasks/t_1/trigger", StringComparison.Ordinal), "the webhook URL: " + editor.WebhookUrl);

            var shell = (NullShell)services.Shell;
            Check(editor.ConfirmLeave() && shell.Confirmed.Count == 0, "a clean editor leaves without asking");
            editor.Prompt = "Changed";
            Check(editor.IsDirty, "an edit makes it dirty");
            shell.Confirms = false;
            Check(!editor.ConfirmLeave(), "a refused confirmation keeps the editor");
            Equal("Discard changes?", shell.Confirmed.LastOrDefault(), "it asked");
            shell.Confirms = true;
            Check(editor.ConfirmLeave(), "an accepted confirmation leaves");
        }),

        Case("tasks.editor-preview-is-debounced-and-shows-errors", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            host.Respond = request => request.Path == "/v1/tasks/preview"
                ? request.Body?["schedule"]?["expression"]?.GetValue<string>() == "61 * * * *"
                    ? (400, """{"error":{"code":"invalid","message":"schedule.expression: minute 61 is out of range."}}""")
                    : (200, """{"times":[4102444800000,4102531200000],"description":"At 03:00 every day"}""")
                : (200, "{}");
            var editor = Editor(await host.ServicesAsync(), new FakeNavigation());
            await Task.Delay(500);
            var initial = host.Calls.Count(call => call.Path == "/v1/tasks/preview");
            Equal(1, initial, "one preview when the editor opens");
            editor.CronExpression = "0 1 * * *";
            editor.CronExpression = "0 2 * * *";
            editor.CronExpression = "0 3 * * *";
            await editor.PendingPreview;
            var previews = host.Calls.Where(call => call.Path == "/v1/tasks/preview").ToList();
            Equal(initial + 1, previews.Count, "three quick edits make one call");
            Equal("0 3 * * *", previews[^1].Body?["schedule"]?["expression"]?.GetValue<string>(), "with the last expression");
            Equal(5, previews[^1].Body?["count"]?.GetValue<int>(), "for the next 5 times");
            Equal("At 03:00 every day", editor.PreviewDescription, "the description");
            Equal(2, editor.PreviewTimes.Count, "the fire times");
            Check(editor.PreviewError is null, "no error");

            editor.CronExpression = "61 * * * *";
            await editor.PendingPreview;
            Check(editor.PreviewError?.Contains("out of range", StringComparison.Ordinal) == true, "the host's 400 is shown inline: " + editor.PreviewError);
            Equal(0, editor.PreviewTimes.Count, "no times for a bad schedule");

            var before = host.Calls.Count;
            editor.CronExpression = "0 3 * *";
            await editor.PendingPreview;
            Equal(before, host.Calls.Count, "a cron without 5 fields is not sent");
            Check(editor.PreviewError?.Contains("5 fields", StringComparison.Ordinal) == true, "and is explained");
        }),

        Case("tasks.editor-saves-with-post-then-patch", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            host.Respond = request => (request.Method, request.Path) switch
            {
                ("POST", "/v1/tasks") => (201, TaskJson),
                ("PATCH", "/v1/tasks/t_1") => (200, TaskJson),
                _ => (200, """{"times":[],"description":""}"""),
            };
            var editor = Editor(await host.ServicesAsync(), new FakeNavigation());
            Check(!await editor.SaveAsync(), "an empty form does not save");
            Check(editor.Errors.Count >= 2, "and lists what is missing");
            Check(host.Calls.All(call => call.Path != "/v1/tasks"), "nothing was sent");

            editor.Name = "Nightly audit";
            editor.Prompt = "Audit the packages.";
            Check(await editor.SaveAsync(), "saved: " + editor.Error);
            var post = host.Calls.Single(call => call.Method == "POST" && call.Path == "/v1/tasks");
            Equal("Nightly audit", post.Body?["name"]?.GetValue<string>(), "POST with the name");
            Check(post.Body?["id"] is null, "a create sends no id");
            Equal("t_1", editor.TaskId, "the editor now edits the created task");
            Check(!editor.IsDirty, "and is clean");

            editor.Prompt = "Audit again.";
            Check(await editor.SaveAsync(), "saved again");
            var patch = host.Calls.Single(call => call.Method == "PATCH");
            Equal("/v1/tasks/t_1", patch.Path, "PATCH the task");
            Equal("Audit again.", patch.Body?["target"]?["prompt"]?.GetValue<string>(), "with the new prompt");
            Check(patch.Body!.AsObject().ContainsKey("schedule"), "a PATCH replaces every field, the schedule too");
        }),

        Case("tasks.editor-issues-a-task-trigger-token", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            host.Respond = request => request.Path == "/v1/trigger-credentials"
                ? (201, """{"credential":{"id":"tc_1","scope":"task:trigger"},"token":"dpi_trigger_secret"}""")
                : (200, """{"times":[],"description":""}""");
            var services = await host.ServicesAsync();
            var fresh = Editor(services, new FakeNavigation());
            await fresh.CreateTokenAsync();
            Check(fresh.TokenError?.Contains("Save the task first", StringComparison.Ordinal) == true, "a new task has no token yet");
            var editor = Editor(services, new FakeNavigation(), SampleTask());
            await editor.CreateTokenAsync();
            var issued = host.Calls.Single(call => call.Path == "/v1/trigger-credentials");
            Equal("t_1", issued.Body?["taskId"]?.GetValue<string>(), "restricted to the task");
            Equal("dpi_trigger_secret", editor.IssuedToken, "the token is shown once");
            editor.CopyTokenCommand.Execute(null);
            Equal("dpi_trigger_secret", ((NullShell)services.Shell).Copied.Single(), "copied");
            Check(editor.CurlExample.Contains("/v1/tasks/t_1/trigger", StringComparison.Ordinal) && !editor.CurlExample.Contains("dpi_trigger_secret", StringComparison.Ordinal),
                "the curl example names the URL, not the token");
        }),

        Case("tasks.list-commands-hit-the-routes", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            var paused = TaskJson.Replace("\"enabled\":true", "\"enabled\":false", StringComparison.Ordinal);
            host.Respond = request => (request.Method, request.Path) switch
            {
                ("GET", "/v1/tasks") => (200, $"[{TaskJson}]"),
                ("GET", "/v1/desk/status") => (200, """{"tasksPaused":false}"""),
                ("PATCH", "/v1/tasks/t_1") => (200, paused),
                ("POST", "/v1/tasks/t_1/run") => (200, RunJson("r_9", "queued", null)),
                ("POST", "/v1/tasks/t_1/pause") => (200, paused),
                ("POST", "/v1/tasks/t_1/resume") => (200, TaskJson),
                ("POST", "/v1/tasks/pause-all") => (200, """{"paused":true}"""),
                ("DELETE", "/v1/tasks/t_1") => (200, """{"ok":true}"""),
                _ => (404, """{"error":{"code":"not_found","message":"no"}}"""),
            };
            var services = await host.ServicesAsync();
            var navigation = new FakeNavigation();
            var tasks = new TasksViewModel(services, navigation);
            await tasks.LoadAsync();
            Equal(1, tasks.Tasks.Count, "one row");
            var row = tasks.Tasks[0];
            Equal("Faux One", row.ModelName, "the model's catalog name");
            Equal("repo · new worktree per run", row.Subtitle, "project and workspace");
            Equal("Every day at 03:00", row.WhenTitle, "the schedule title");
            Equal(1, tasks.ScheduledCount, "scheduled count");
            Equal(1, tasks.TriggerCount, "trigger count");

            row.Enabled = false;
            await Task.Delay(200);
            var patch = host.Calls.Single(call => call.Method == "PATCH");
            Equal("""{"enabled":false}""", patch.Body?.ToJsonString(), "the switch patches enabled");
            Check(tasks.Tasks[0].IsPaused, "the row shows paused");

            await row.TogglePauseCommand.ExecuteAsync(null);
            Check(host.Calls.Any(call => call.Method == "POST" && call.Path == "/v1/tasks/t_1/resume"), "resume a paused task");
            await row.TogglePauseCommand.ExecuteAsync(null);
            Check(host.Calls.Any(call => call.Method == "POST" && call.Path == "/v1/tasks/t_1/pause"), "pause it again");
            await row.RunNowCommand.ExecuteAsync(null);
            Check(host.Calls.Any(call => call.Method == "POST" && call.Path == "/v1/tasks/t_1/run"), "run now");
            await tasks.TogglePauseAllCommand.ExecuteAsync(null);
            Check(tasks.Paused, "pause all");
            row.EditCommand.Execute(null);
            row.ViewRunsCommand.Execute(null);
            Equal("t_1", navigation.Edited.Single(), "edit opens the editor");
            Equal("t_1", navigation.RunsShown.Single(), "runs of the task");

            var shell = (NullShell)services.Shell;
            shell.Confirms = false;
            await row.DeleteCommand.ExecuteAsync(null);
            Check(host.Calls.All(call => call.Method != "DELETE"), "a refused confirmation deletes nothing");
            shell.Confirms = true;
            await row.DeleteCommand.ExecuteAsync(null);
            Check(host.Calls.Any(call => call.Method == "DELETE" && call.Path == "/v1/tasks/t_1"), "delete after confirming");
            Equal(0, tasks.Tasks.Count, "the row is gone");
            Check(tasks.IsEmpty, "the empty state shows");
        }),

        Case("tasks.list-shows-chains-and-filters", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            var chained = TaskJson.Replace("\"t_1\"", "\"t_2\"", StringComparison.Ordinal).Replace("Nightly audit", "Release notes", StringComparison.Ordinal)
                .Replace("\"chain\":null", "\"chain\":{\"afterTaskId\":\"t_1\",\"on\":\"success\"}", StringComparison.Ordinal);
            host.Respond = request => request.Path == "/v1/tasks" ? (200, $"[{TaskJson},{chained}]") : (200, "{}");
            var tasks = new TasksViewModel(await host.ServicesAsync(), new FakeNavigation());
            await tasks.LoadAsync();
            Equal(1, tasks.Chains.Count, "one chain");
            Equal("Nightly audit", tasks.Chains[0].From?.Name, "from the upstream task");
            Equal("Release notes", tasks.Chains[0].To.Name, "to the chained task");
            Equal("on success", tasks.Chains[0].OnLabel, "on success");
            tasks.Filter = "chained";
            Equal("Release notes", tasks.Tasks.Single().Name, "the chained filter");
        }),

        Case("tasks.runs-filter-query-and-cancel", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            host.Respond = request => (request.Method, request.Path) switch
            {
                ("GET", "/v1/tasks") => (200, $"[{TaskJson}]"),
                ("GET", "/v1/task-runs") => (200, $"[{RunJson("r_1", "running")}]"),
                ("POST", "/v1/task-runs/r_1/cancel") => (200, RunJson("r_1", "cancelled")),
                _ => (200, "{}"),
            };
            var services = await host.ServicesAsync();
            var navigation = new FakeNavigation();
            var runs = new RunsViewModel(services, navigation);
            await runs.LoadAsync();
            Equal("?limit=100", host.Calls.Last(call => call.Path == "/v1/task-runs").Query, "all runs");
            Equal(1, runs.Runs.Count, "one row");
            Equal("Cron 0 3 * * *", runs.Runs[0].Reason, "the reason");
            Check(runs.Runs[0].CanCancel, "a running run can be cancelled");

            runs.Status = "failed";
            await runs.LoadAsync();
            Equal("?limit=100&status=failed", host.Calls.Last(call => call.Path == "/v1/task-runs").Query, "by status");
            runs.TaskFilter = runs.TaskChoices.First(choice => choice.Value == "t_1");
            await runs.LoadAsync();
            Equal("?limit=100&status=failed&taskId=t_1", host.Calls.Last(call => call.Path == "/v1/task-runs").Query, "by status and task");

            var oneTask = new RunsViewModel(services, navigation, "t_1");
            await oneTask.LoadAsync();
            Equal("?limit=100&taskId=t_1", host.Calls.Last(call => call.Path == "/v1/task-runs").Query, "the runs of one task");
            Equal("Nightly audit", oneTask.Heading, "headed by the task's name");

            await oneTask.CancelCommand.ExecuteAsync(oneTask.Runs[0]);
            Check(host.Calls.Any(call => call.Method == "POST" && call.Path == "/v1/task-runs/r_1/cancel"), "cancel");
            oneTask.OpenThreadCommand.Execute(oneTask.Runs.FirstOrDefault() ?? new RunRowViewModel(DurableWire.Read<AgentTaskRunInfo>(JsonNode.Parse(RunJson("r_1", "cancelled")))!, null, navigation, DateTimeOffset.Now));
            Equal("s1", navigation.Opened.Single(), "open the run's thread");
        }),

        Case("tasks.inbox-approves-inline", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            host.Respond = request => (request.Method, request.Path) switch
            {
                ("GET", "/v1/tasks") => (200, $"[{TaskJson}]"),
                ("GET", "/v1/task-runs/r_1") => (200, RunJson("r_1", "waiting")),
                ("GET", "/v1/task-runs") => (200, request.Query.Contains("failed", StringComparison.Ordinal) ? $"[{RunJson("r_0", "failed")}]" : "[]"),
                ("POST", "/v1/desk/approvals/s1.7") => (204, ""),
                _ => (200, "[]"),
            };
            var navigation = new FakeNavigation
            {
                Approvals =
                [
                    new DeskApproval
                    {
                        Id = "s1.7", SessionId = "s1", Tool = "bash", Arguments = new JsonObject { ["command"] = "git push origin main" }, CreatedAt = 1000,
                        Source = new ApprovalSource { Kind = "task-run", AgentTaskId = "t_1", RunId = "r_1" },
                    },
                ],
            };
            var inbox = new InboxViewModel(await host.ServicesAsync(), navigation);
            await inbox.LoadAsync();
            Equal(1, inbox.Approvals.Count, "one approval");
            var card = inbox.Approvals[0];
            Equal("in task run", card.Where, "labelled as a task run");
            Equal("Nightly audit", card.WhereName, "with the task's name");
            Equal("git push origin main", card.Detail, "the command");
            Check(card.RunLine?.Contains("cron", StringComparison.Ordinal) == true, "the run's start: " + card.RunLine);
            Equal(1, inbox.Failures.Count, "a failed run");
            Equal(1, inbox.Count, "one needs you");

            await card.AllowOnceCommand.ExecuteAsync(null);
            var decided = host.Calls.Single(call => call.Method == "POST" && call.Path == "/v1/desk/approvals/s1.7");
            Equal("allow-once", decided.Body?["choice"]?.GetValue<string>(), "allow once");
            Check(card.Resolved?.StartsWith("Allowed once", StringComparison.Ordinal) == true, "the card shows the answer");
            Equal(0, inbox.Count, "nothing needs you now");
            card.OpenCommand.Execute(null);
            Equal("s1", navigation.Opened.Single(), "open the run");
        }),

        Case("tasks.notifies-waiting-and-failed-runs", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            host.Respond = request => (request.Method, request.Path) switch
            {
                ("GET", "/v1/task-runs/r_2") => (200, RunJson("r_2", "failed", "s2")),
                ("GET", "/v1/desk/threads") => (200, """[{"sessionId":"s1","agentId":1,"name":"Nightly audit run","taskRunId":"r_1"}]"""),
                ("GET", "/v1/tasks") => (200, "[]"),
                _ => (200, "{}"),
            };
            var services = await host.ServicesAsync();
            var notifier = new RecordingNotifier();
            services.Notifier = notifier;
            var main = new MainViewModel(services);
            var waiting = DurableWire.Read<AgentTaskRunInfo>(JsonNode.Parse(RunJson("r_1", "waiting")))!;
            main.NotifyRun(waiting);
            main.NotifyRun(waiting);
            main.NotifyRun(DurableWire.Read<AgentTaskRunInfo>(JsonNode.Parse(RunJson("r_3", "running")))!);
            Equal(1, notifier.Shown.Count, "one notification per run and status, none for running");
            Equal("Task run needs you", notifier.Shown[0].Title, "waiting");

            await main.OnTasksChangedAsync(new DeskTaskChange { TaskId = "t_1", RunId = "r_2" });
            Check(host.Calls.Any(call => call.Path == "/v1/task-runs/r_2"), "the event's run is read");
            Equal(2, notifier.Shown.Count, "a failed run notifies");
            Equal("Task run failed", notifier.Shown[1].Title, "failed");
            Check(notifier.Shown[1].Text.Contains("429", StringComparison.Ordinal), "with its error");

            notifier.Clicks[0]!.Invoke();
            await Task.Delay(300);
            Check(host.Calls.Any(call => call.Path == "/v1/desk/threads"), "a thread the app has not seen is loaded");
            Equal("s1", main.CurrentThread?.SessionId, "clicking opens the run's thread");
            main.Dispose();
        }),
    ];
}
