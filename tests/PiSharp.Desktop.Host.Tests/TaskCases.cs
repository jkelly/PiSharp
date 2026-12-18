using System.Text.Json.Nodes;

// Decision 0019 (docs/desktop-host-api.md, section 3): Agent Tasks in the host on faux models: a prompt task run now and its thread, a
// one-off schedule that fires, a worktree per run, the approval policies (ask waits and its approval names the run, deny refuses, "always"
// adds the rule to the task), a chain with {{previous.summary}}, a webhook with a task-scoped credential, a thread's access mode, and a
// run stopped by its budget (--faux-metered).
internal static partial class Program
{
    private static readonly JsonObject Echo = new() { ["provider"] = "faux", ["modelId"] = "echo" };

    private static IEnumerable<(string, Func<Task>)> TaskCases()
    {
        yield return Case("tasks.prompt-run-now", async () =>
        {
            await using var app = await HostApp.StartAsync("task-run-now");
            var project = await app.ProjectAsync();
            var task = await NewTaskAsync(app, project, "Say hello", "hello from {{task.name}}");
            Equal("ask", (string)task["approvals"]!["mode"]!, "the default approval policy");
            var run = (await app.Expect(200, HttpMethod.Post, $"/v1/tasks/{(string)task["id"]!}/run")).AsObject();
            Equal("manual", (string)run["reason"]!["kind"]!, "a manual run");
            var done = await RunEndsAsync(app, (string)run["id"]!);
            Equal("succeeded", (string)done["status"]!, "the run succeeded: " + done.ToJsonString());
            Check(((string?)done["summary"] ?? "").Contains("hello from Say hello", StringComparison.Ordinal), "the summary is the answer: " + done["summary"]);
            var thread = (await app.Expect(200, HttpMethod.Get, "/v1/desk/threads")).AsArray().Select(item => item!.AsObject())
                .Single(item => (string?)item["taskRunId"] == (string)run["id"]!);
            Equal((string)task["id"]!, (string?)thread["agentTaskId"], "the thread names its task");
            Equal((string)done["sessionId"]!, (string)thread["sessionId"]!, "the run's session is the thread");
            Equal((string)project["id"]!, (string?)thread["projectId"], "the thread is in the task's project");
            // Pause all (the tray's "pause all") shows in status.
            Equal(false, (bool)(await app.Expect(200, HttpMethod.Get, "/v1/desk/status"))["tasksPaused"]!, "not paused");
            Equal(true, (bool)(await app.Expect(200, HttpMethod.Post, "/v1/tasks/pause-all", new JsonObject()))["paused"]!, "pause-all");
            Equal(true, (bool)(await app.Expect(200, HttpMethod.Get, "/v1/desk/status"))["tasksPaused"]!, "status.tasksPaused");
            await app.Expect(200, HttpMethod.Post, "/v1/tasks/resume-all", new JsonObject());
            Equal(false, (bool)(await app.Expect(200, HttpMethod.Get, "/v1/desk/status"))["tasksPaused"]!, "resumed");
        });

        yield return Case("tasks.once-fires", async () =>
        {
            await using var app = await HostApp.StartAsync("task-once", environment: new Dictionary<string, string> { ["PISHARP_DESKTOP_TASK_POLL_MS"] = "200" });
            var project = await app.ProjectAsync();
            var at = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeMilliseconds();
            var task = await NewTaskAsync(app, project, "Once", "once", extra: new JsonObject { ["schedule"] = new JsonObject { ["kind"] = "once", ["at"] = at } });
            Equal(at, (long?)task["nextAt"], "nextAt is the one-off time");
            JsonObject? run = null;
            await WaitUntilAsync(async () =>
            {
                run = (await app.Expect(200, HttpMethod.Get, $"/v1/tasks/{(string)task["id"]!}/runs")).AsArray().FirstOrDefault()?.AsObject();
                return run is not null && (string)run["status"]! == "succeeded";
            }, "the one-off run fires and succeeds", TimeSpan.FromSeconds(30));
            Equal("once", (string)run!["reason"]!["kind"]!, "its reason");
            Check((long)run["startedAt"]! >= at, "it did not start early");
        });

        yield return Case("tasks.worktree-per-run", async () =>
        {
            await using var app = await HostApp.StartAsync("task-worktree");
            var repo = await GitRepositoryAsync(app.Root);
            var project = await app.ProjectAsync(repo);
            var task = await NewTaskAsync(app, project, "Write in a worktree", "tool: write {\"path\":\"made.txt\",\"content\":\"made by the run\\n\"}", extra: new JsonObject
            {
                ["workspace"] = new JsonObject { ["mode"] = "worktree-per-run", ["baseBranch"] = "main" },
                ["approvals"] = new JsonObject { ["mode"] = "auto-allow", ["allow"] = new JsonArray(new JsonObject { ["tool"] = "write" }) },
            });
            var run = (await app.Expect(200, HttpMethod.Post, $"/v1/tasks/{(string)task["id"]!}/run")).AsObject();
            var done = await RunEndsAsync(app, (string)run["id"]!);
            Equal("succeeded", (string)done["status"]!, "the run succeeded: " + done.ToJsonString());
            var cwd = (string)done["cwd"]!;
            Equal(Path.GetFullPath(Path.Join(app.Data, "worktrees", "run-" + (string)run["id"]!)), Path.GetFullPath(cwd), "a new worktree per run");
            Equal($"task/{(string)task["id"]!}-{(string)run["id"]!}", (string?)done["branch"], "the default branch template");
            Equal("made by the run\n", (await File.ReadAllTextAsync(Path.Join(cwd, "made.txt"))).Replace("\r\n", "\n", StringComparison.Ordinal), "written in the worktree");
            Check(!File.Exists(Path.Join(repo, "made.txt")), "not in the repository's own folder");
            var files = done["files"]!.AsArray().Select(file => (string)file!).ToList();
            Check(files.Contains("made.txt"), "the run's files: " + string.Join(", ", files));
            Check(((string?)done["diff"] ?? "").Contains("+made by the run", StringComparison.Ordinal), "the run's diff: " + done["diff"]);
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "the allow rule let the write through");
        });

        yield return Case("tasks.ask-waits-for-approval", async () =>
        {
            await using var app = await HostApp.StartAsync("task-ask");
            var project = await app.ProjectAsync();
            var task = await NewTaskAsync(app, project, "Ask first", "tool: write {\"path\":\"asked.txt\",\"content\":\"yes\"}", extra: new JsonObject
            {
                // ask uses no allow list: even a listed tool asks.
                ["approvals"] = new JsonObject { ["mode"] = "ask", ["allow"] = new JsonArray(new JsonObject { ["tool"] = "write" }) },
            });
            var run = (await app.Expect(200, HttpMethod.Post, $"/v1/tasks/{(string)task["id"]!}/run")).AsObject();
            var runId = (string)run["id"]!;
            await WaitUntilAsync(async () => (string)(await app.Expect(200, HttpMethod.Get, "/v1/task-runs/" + runId))["status"]! == "waiting",
                "the run waits for its approval");
            var approval = (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Single()!.AsObject();
            Equal("task-run", (string)approval["source"]!["kind"]!, "source kind");
            Equal((string)task["id"]!, (string?)approval["source"]!["agentTaskId"], "source task");
            Equal(runId, (string?)approval["source"]!["runId"], "source run");
            Equal("write", (string)approval["tool"]!, "tool");
            Check(!File.Exists(Path.Join((string)project["path"]!, "asked.txt")), "nothing written before the answer");
            var thread = (await app.Expect(200, HttpMethod.Get, "/v1/desk/threads")).AsArray().Single(item => (string?)item!["taskRunId"] == runId)!;
            Equal(true, (bool)thread["waiting"]!, "the run's thread waits");
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)approval["id"]!, new JsonObject { ["choice"] = "allow-once" })).Status, "allow once");
            var done = await RunEndsAsync(app, runId);
            Equal("succeeded", (string)done["status"]!, "the run finished: " + done.ToJsonString());
            Equal("yes", await File.ReadAllTextAsync(Path.Join((string)project["path"]!, "asked.txt")), "the write ran");
        });

        yield return Case("tasks.deny-refuses", async () =>
        {
            await using var app = await HostApp.StartAsync("task-deny");
            var project = await app.ProjectAsync();
            var task = await NewTaskAsync(app, project, "Never write", "tool: write {\"path\":\"denied.txt\",\"content\":\"no\"}", extra: new JsonObject
            {
                ["approvals"] = new JsonObject { ["mode"] = "deny", ["allow"] = new JsonArray(new JsonObject { ["tool"] = "edit" }) },
            });
            var run = (await app.Expect(200, HttpMethod.Post, $"/v1/tasks/{(string)task["id"]!}/run")).AsObject();
            var done = await RunEndsAsync(app, (string)run["id"]!);
            Equal("succeeded", (string)done["status"]!, "the run answers after the refusal: " + done.ToJsonString());
            Check(!File.Exists(Path.Join((string)project["path"]!, "denied.txt")), "the refused write did not run");
            Check(((string?)done["summary"] ?? "").Contains("Tool finished: write", StringComparison.Ordinal), "the model got the refusal: " + done["summary"]);
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "nothing waits");
        });

        yield return Case("tasks.always-adds-rule", async () =>
        {
            await using var app = await HostApp.StartAsync("task-always");
            var project = await app.ProjectAsync();
            var task = await NewTaskAsync(app, project, "Learn a rule", "tool: write {\"path\":\"always.txt\",\"content\":\"ok\"}", extra: new JsonObject
            {
                ["approvals"] = new JsonObject { ["mode"] = "auto-allow", ["allow"] = new JsonArray() },
            });
            var taskId = (string)task["id"]!;
            var first = (string)(await app.Expect(200, HttpMethod.Post, $"/v1/tasks/{taskId}/run"))["id"]!;
            JsonObject? approval = null;
            await WaitUntilAsync(async () =>
            {
                approval = (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().FirstOrDefault()?.AsObject();
                return approval is not null;
            }, "the write asks");
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)approval!["id"]!, new JsonObject { ["choice"] = "always" })).Status, "always");
            var changed = (await app.Expect(200, HttpMethod.Get, "/v1/tasks/" + taskId)).AsObject();
            var allow = changed["approvals"]!["allow"]!.AsArray();
            Equal(1, allow.Count, "one rule: " + allow.ToJsonString());
            Equal("write", (string)allow[0]!["tool"]!, "the rule's tool");
            Check(allow[0]!["prefix"] is null, "a whole-tool rule");
            Check((int)changed["revision"]! > (int)task["revision"]!, "the task was changed");
            Equal("succeeded", (string)(await RunEndsAsync(app, first))["status"]!, "the first run finished");
            File.Delete(Path.Join((string)project["path"]!, "always.txt"));
            var second = (string)(await app.Expect(200, HttpMethod.Post, $"/v1/tasks/{taskId}/run"))["id"]!;
            Equal("succeeded", (string)(await RunEndsAsync(app, second))["status"]!, "the next run needs no approval");
            Check(File.Exists(Path.Join((string)project["path"]!, "always.txt")), "it wrote");
        });

        // Security review 2026-12-17 (L1): "Always" on a command stores that exact command, not a prefix that allows anything after it.
        yield return Case("tasks.always-command-rule-is-exact", async () =>
        {
            await using var app = await HostApp.StartAsync("task-always-exact");
            var project = await app.ProjectAsync();
            var task = await NewTaskAsync(app, project, "Learn a command", "tool: bash {\"command\":\"echo exact-rule\"}", extra: new JsonObject
            {
                ["approvals"] = new JsonObject { ["mode"] = "auto-allow", ["allow"] = new JsonArray() },
            });
            var taskId = (string)task["id"]!;
            var first = (string)(await app.Expect(200, HttpMethod.Post, $"/v1/tasks/{taskId}/run"))["id"]!;
            JsonObject? approval = null;
            await WaitUntilAsync(async () =>
                (approval = (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().FirstOrDefault()?.AsObject()) is not null, "the command asks");
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)approval!["id"]!, new JsonObject { ["choice"] = "always" })).Status, "always");
            var allow = (await app.Expect(200, HttpMethod.Get, "/v1/tasks/" + taskId))["approvals"]!["allow"]!.AsArray();
            Equal(1, allow.Count, "one rule: " + allow.ToJsonString());
            Equal("bash", (string)allow[0]!["tool"]!, "the rule's tool");
            Equal("echo exact-rule", (string)allow[0]!["prefix"]!, "the rule's command");
            Equal(true, (bool?)allow[0]!["exact"], "the rule is exact: " + allow.ToJsonString());
            await RunEndsAsync(app, first);

            // The same rule on a task whose command adds arguments: it is not covered, so the call asks.
            var longer = await NewTaskAsync(app, project, "Longer command", "tool: bash {\"command\":\"echo exact-rule and-more\"}", extra: new JsonObject
            {
                ["approvals"] = new JsonObject { ["mode"] = "auto-allow", ["allow"] = allow.DeepClone() },
            });
            Equal(true, (bool?)longer["approvals"]!["allow"]![0]!["exact"], "exact is kept when a task is written");
            var second = (string)(await app.Expect(200, HttpMethod.Post, $"/v1/tasks/{(string)longer["id"]!}/run"))["id"]!;
            approval = null;
            await WaitUntilAsync(async () =>
                (approval = (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().FirstOrDefault()?.AsObject()) is not null,
                "a longer command than the exact rule asks");
            Equal("echo exact-rule and-more", (string)approval!["arguments"]!["command"]!, "the asking call");
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)approval["id"]!, new JsonObject { ["choice"] = "deny" })).Status, "deny");
            await RunEndsAsync(app, second);
        });

        yield return Case("tasks.chain-previous-summary", async () =>
        {
            await using var app = await HostApp.StartAsync("task-chain");
            var project = await app.ProjectAsync();
            var a = await NewTaskAsync(app, project, "First", "alpha");
            var b = await NewTaskAsync(app, project, "Second", "after [{{previous.summary}}] {{previous.status}}", extra: new JsonObject
            {
                ["chain"] = new JsonObject { ["afterTaskId"] = (string)a["id"]!, ["on"] = "success" },
            });
            var runA = (string)(await app.Expect(200, HttpMethod.Post, $"/v1/tasks/{(string)a["id"]!}/run"))["id"]!;
            Equal("succeeded", (string)(await RunEndsAsync(app, runA))["status"]!, "A succeeded");
            JsonObject? runB = null;
            await WaitUntilAsync(async () =>
            {
                runB = (await app.Expect(200, HttpMethod.Get, $"/v1/tasks/{(string)b["id"]!}/runs")).AsArray().FirstOrDefault()?.AsObject();
                return runB is not null && (string)runB["status"]! is "succeeded" or "failed";
            }, "B runs after A", TimeSpan.FromSeconds(30));
            Equal("chain", (string)runB!["reason"]!["kind"]!, "B's reason");
            Equal(runA, (string?)runB["reason"]!["detail"], "B names A's run");
            Check(((string?)runB["summary"] ?? "").Contains("after [Echo: alpha] succeeded", StringComparison.Ordinal), "A's summary in B's prompt: " + runB["summary"]);
        });

        yield return Case("tasks.webhook-task-credential", async () =>
        {
            await using var app = await HostApp.StartAsync("task-webhook");
            var project = await app.ProjectAsync();
            var hook = await NewTaskAsync(app, project, "Hooked", "webhook {{run.id}}", extra: new JsonObject { ["triggers"] = new JsonArray(new JsonObject { ["kind"] = "webhook" }) });
            var other = await NewTaskAsync(app, project, "Other", "other", extra: new JsonObject { ["triggers"] = new JsonArray(new JsonObject { ["kind"] = "webhook" }) });
            var issued = (await app.Expect(201, HttpMethod.Post, "/v1/trigger-credentials", new JsonObject { ["label"] = "ci", ["taskId"] = (string)hook["id"]! })).AsObject();
            var token = (string)issued["token"]!;
            var headers = new Dictionary<string, string> { ["Idempotency-Key"] = "delivery-1" };
            var first = await app.SendAsync(HttpMethod.Post, $"/v1/tasks/{(string)hook["id"]!}/trigger", new JsonObject { ["detail"] = "push" }, auth: false, token: token, headers: headers);
            Equal(202, first.Status, "the credential triggers its task: " + first.Text);
            Equal("webhook", (string)first.Body!["reason"]!["kind"]!, "a webhook run");
            var again = await app.SendAsync(HttpMethod.Post, $"/v1/tasks/{(string)hook["id"]!}/trigger", new JsonObject(), auth: false, token: token, headers: headers);
            Equal(202, again.Status, "a repeated delivery");
            Equal((string)first.Body!["id"]!, (string)again.Body!["id"]!, "the same delivery answers the same run");
            var elsewhere = await app.SendAsync(HttpMethod.Post, $"/v1/tasks/{(string)other["id"]!}/trigger", new JsonObject(), auth: false, token: token);
            Check(elsewhere.Status is 401 or 403, "the credential cannot trigger another task: " + elsewhere.Status);
            Check((await app.SendAsync(HttpMethod.Get, "/v1/tasks", auth: false, token: token)).Status is 401 or 403, "nor read tasks");
            Equal("succeeded", (string)(await RunEndsAsync(app, (string)first.Body!["id"]!))["status"]!, "the webhook run finished");
        });

        yield return Case("desk.thread-access-mode-patch", async () =>
        {
            await using var app = await HostApp.StartAsync("access-mode");
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = (string)project["id"]!, ["model"] = Echo.DeepClone() })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            Check(thread["accessMode"] is null, "Settings › Tools at first");
            Equal(400, (await app.SendAsync(HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["accessMode"] = "sometimes" })).Status, "a bad mode");
            var patched = (await app.Expect(200, HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["accessMode"] = "auto", ["name"] = "Auto" })).AsObject();
            Equal("auto", (string?)patched["accessMode"], "the new mode");
            Equal("Auto", (string)patched["name"]!, "renamed in the same call");
            var desk = JsonNode.Parse(await File.ReadAllTextAsync(Path.Join(app.Data, "desk.json")))!;
            Equal("auto", (string?)desk["threads"]![sessionId]!["accessMode"], "kept in desk.json");
            await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: write {\"path\":\"auto.txt\",\"content\":\"auto\"}", ["requestId"] = "auto-1", ["waitMs"] = 20000,
            });
            Equal("auto", await File.ReadAllTextAsync(Path.Join((string)project["path"]!, "auto.txt")), "auto writes without asking");
            var cleared = (await app.Expect(200, HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["accessMode"] = null })).AsObject();
            Check(cleared["accessMode"] is null, "null goes back to Settings › Tools");
            await app.Expect(202, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: write {\"path\":\"asks.txt\",\"content\":\"x\"}", ["requestId"] = "ask-1",
            });
            await WaitUntilAsync(async () => (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count == 1, "Settings › Tools asks again");
        });

        yield return Case("tasks.budget-stops-run", async () =>
        {
            await using var app = await HostApp.StartAsync("task-budget", ["--faux-metered"]);
            var project = await app.ProjectAsync();
            var task = await NewTaskAsync(app, project, "Tiny budget", "tool: write {\"path\":\"b.txt\",\"content\":\"b\"}", extra: new JsonObject
            {
                ["approvals"] = new JsonObject { ["mode"] = "auto-allow", ["allow"] = new JsonArray(new JsonObject { ["tool"] = "write" }) },
                ["budgetUsd"] = 0.000001,
            });
            var run = (await app.Expect(200, HttpMethod.Post, $"/v1/tasks/{(string)task["id"]!}/run")).AsObject();
            var done = await RunEndsAsync(app, (string)run["id"]!);
            Equal("failed", (string)done["status"]!, "the run stopped: " + done.ToJsonString());
            Equal("budget reached", (string?)done["error"], "its error");
            Check((double?)done["costUsd"] is > 0, "its cost: " + done["costUsd"]);
            // Without a budget the same task finishes, and its cost is recorded.
            await app.Expect(200, HttpMethod.Patch, "/v1/tasks/" + (string)task["id"]!, new JsonObject { ["budgetUsd"] = null });
            var free = await RunEndsAsync(app, (string)(await app.Expect(200, HttpMethod.Post, $"/v1/tasks/{(string)task["id"]!}/run"))["id"]!);
            Equal("succeeded", (string)free["status"]!, "no budget, no stop: " + free.ToJsonString());
            Check((double?)free["costUsd"] is > 0, "the free run's cost");
        });
    }

    private static async Task<JsonObject> NewTaskAsync(HostApp app, JsonObject project, string name, string prompt, JsonObject? extra = null)
    {
        var body = new JsonObject
        {
            ["name"] = name,
            ["target"] = new JsonObject { ["kind"] = "prompt", ["prompt"] = prompt },
            ["cwd"] = (string)project["path"]!,
            ["projectId"] = (string)project["id"]!,
            ["model"] = Echo.DeepClone(),
        };
        foreach (var (key, value) in extra ?? []) body[key] = value?.DeepClone();
        return (await app.Expect(201, HttpMethod.Post, "/v1/tasks", body)).AsObject();
    }

    private static async Task<JsonObject> RunEndsAsync(HostApp app, string runId)
    {
        JsonObject run = [];
        await WaitUntilAsync(async () =>
        {
            run = (await app.Expect(200, HttpMethod.Get, "/v1/task-runs/" + runId)).AsObject();
            return (string)run["status"]! is "succeeded" or "failed" or "cancelled" or "skipped";
        }, "run " + runId + " ends", TimeSpan.FromSeconds(60));
        return run;
    }
}
