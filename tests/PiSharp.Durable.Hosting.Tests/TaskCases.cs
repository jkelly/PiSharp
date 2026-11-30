// PiSharp-only (Decision 0019): Agent Tasks on the device host, on a clock the cases move by hand. The host does not run its own scheduler
// here (RunTasks is off); each case calls TickTasksAsync, so every pass is deterministic. Runs use the faux echo model ("Echo: <prompt>").
using System.Text.Json.Nodes;
using PiSharp.Durable.Hosting;

internal static partial class Program
{
    /// <summary>A clock that only moves when a case moves it.</summary>
    private sealed class TaskClock(DateTimeOffset start) : TimeProvider
    {
        private long milliseconds = start.ToUnixTimeMilliseconds();

        public TaskClock() : this(DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000)) { }

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Read(ref milliseconds));
        public long Now => Interlocked.Read(ref milliseconds);
        public void Advance(TimeSpan by) => Interlocked.Add(ref milliseconds, (long)by.TotalMilliseconds);
        public void Set(DateTimeOffset at) => Interlocked.Exchange(ref milliseconds, at.ToUnixTimeMilliseconds());
    }

    private static JsonObject PromptTask(TestDevice device, string name, string prompt, JsonObject? extra = null)
    {
        var task = new JsonObject
        {
            ["name"] = name,
            ["cwd"] = device.Work,
            ["target"] = new JsonObject { ["kind"] = "prompt", ["prompt"] = prompt },
        };
        foreach (var (key, value) in extra ?? []) task[key] = value?.DeepClone();
        return task;
    }

    private static JsonObject Interval(int minutes) => new() { ["kind"] = "interval", ["everyMinutes"] = minutes };

    /// <summary>Passes until the run ends.</summary>
    private static async Task<AgentTaskRun> SettleAsync(DurableDeviceHost host, string runId)
    {
        AgentTaskRun? run = null;
        await WaitUntilAsync(async () =>
        {
            await host.TickTasksAsync();
            run = host.TaskRun(runId);
            return run?.IsTerminal == true;
        }, "run " + runId + " ends");
        return run!;
    }

    private static IReadOnlyList<AgentTaskRun> RunsOf(DurableDeviceHost host, string taskId) =>
        host.TaskRuns(new TaskRunQuery(Limit: 500, TaskId: taskId));

    internal static IEnumerable<(string, Func<Task>)> TaskCases()
    {
        yield return Case("tasks.cron-follows-new-york-across-dst", async () =>
        {
            var zone = "America/New_York";
            // Spring forward (2027-03-14): 02:30 does not exist, so the run comes at 03:00 EDT; the next day is 02:30 EDT again.
            var spring = TaskSchedules.Preview(TaskSchedule.Cron("30 2 * * *", zone), DateTimeOffset.Parse("2027-03-13T12:00:00Z").ToUnixTimeMilliseconds(), 3);
            Equal("2027-03-14T07:00:00Z|2027-03-15T06:30:00Z|2027-03-16T06:30:00Z",
                string.Join('|', spring.Times.Select(time => DateTimeOffset.FromUnixTimeMilliseconds(time).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"))), "spring forward");
            // Fall back (2027-11-07): 01:30 happens twice and runs once.
            var fall = TaskSchedules.Preview(TaskSchedule.Cron("30 1 * * *", zone), DateTimeOffset.Parse("2027-11-07T04:00:00Z").ToUnixTimeMilliseconds(), 2);
            Equal("2027-11-07T05:30:00Z|2027-11-08T06:30:00Z",
                string.Join('|', fall.Times.Select(time => DateTimeOffset.FromUnixTimeMilliseconds(time).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"))), "fall back");
            Check(spring.Description.Contains("02:30", StringComparison.Ordinal) && spring.Description.Contains(zone, StringComparison.Ordinal), "described: " + spring.Description);

            var time = new TaskClock(DateTimeOffset.Parse("2027-03-14T06:00:00Z"));
            await using var device = await TestDevice.OpenAsync("task-cron-dst", new DeviceSetup { Time = time });
            var task = await device.Host.CreateTaskAsync(PromptTask(device, "Nightly", "nightly check",
                new() { ["schedule"] = new JsonObject { ["kind"] = "cron", ["expression"] = "30 2 * * *", ["timeZone"] = zone } }));
            Equal<long?>(DateTimeOffset.Parse("2027-03-14T07:00:00Z").ToUnixTimeMilliseconds(), task.NextAt, "next run at 03:00 EDT");
            time.Set(DateTimeOffset.Parse("2027-03-14T06:59:00Z"));
            await device.Host.TickTasksAsync();
            Equal(0, RunsOf(device.Host, task.Id).Count, "not due yet");
            time.Set(DateTimeOffset.Parse("2027-03-14T07:00:20Z"));
            await device.Host.TickTasksAsync();
            var run = RunsOf(device.Host, task.Id).Single();
            Equal("cron", run.Reason.Kind, "a cron run");
            Equal(DateTimeOffset.Parse("2027-03-14T07:00:00Z").ToUnixTimeMilliseconds(), run.Slot, "its slot");
            var done = await SettleAsync(device.Host, run.Id);
            Equal(AgentTaskRunStatus.Succeeded, done.Status, "the run succeeds");
            Equal("Echo: nightly check", done.Summary, "its answer is the summary");
            Equal<long?>(DateTimeOffset.Parse("2027-03-15T06:30:00Z").ToUnixTimeMilliseconds(), device.Host.AgentTask(task.Id)!.NextAt, "then 02:30 EDT");
        });

        yield return Case("tasks.once-and-interval", async () =>
        {
            var time = new TaskClock();
            await using var device = await TestDevice.OpenAsync("task-once-interval", new DeviceSetup { Time = time });
            await ThrowsAsync<HostInvalidException>(() => device.Host.CreateTaskAsync(PromptTask(device, "Past", "x",
                new() { ["schedule"] = new JsonObject { ["kind"] = "once", ["at"] = time.Now - 1 } })), "a one-off time in the past");
            var once = await device.Host.CreateTaskAsync(PromptTask(device, "Once", "one time",
                new() { ["schedule"] = new JsonObject { ["kind"] = "once", ["at"] = time.Now + 600_000 } }));
            var every = await device.Host.CreateTaskAsync(PromptTask(device, "Every", "again", new() { ["schedule"] = Interval(15) }));
            Equal<long?>(time.Now + 900_000, every.NextAt, "an interval counts from its creation");
            await device.Host.TickTasksAsync();
            Equal(0, device.Host.TaskRuns().Count, "nothing is due");
            time.Advance(TimeSpan.FromMinutes(10));
            await device.Host.TickTasksAsync();
            var first = RunsOf(device.Host, once.Id).Single();
            Equal("once", first.Reason.Kind, "the one-off run");
            Equal(AgentTaskRunStatus.Succeeded, (await SettleAsync(device.Host, first.Id)).Status, "it succeeds");
            Equal<long?>(null, device.Host.AgentTask(once.Id)!.NextAt, "a one-off task has no next run");
            time.Advance(TimeSpan.FromMinutes(5));
            await device.Host.TickTasksAsync();
            Equal(1, RunsOf(device.Host, once.Id).Count, "a one-off task runs once");
            var interval = RunsOf(device.Host, every.Id).Single();
            Equal("interval", interval.Reason.Kind, "the interval run");
            await SettleAsync(device.Host, interval.Id);
            time.Advance(TimeSpan.FromMinutes(15));
            await device.Host.TickTasksAsync();
            await device.Host.TickTasksAsync();
            Equal(2, RunsOf(device.Host, every.Id).Count, "one run per interval");
            Equal(first.Id, device.Host.AgentTask(once.Id)!.LastRun!.Id, "the last run is shown");
            Equal(first.Id, device.Host.TaskRunForSession(device.Host.TaskRun(first.Id)!.SessionId!)!.Id, "a run is found by its thread");
        });

        yield return Case("tasks.missed-slots-run-once-or-skip", async () =>
        {
            var time = new TaskClock();
            await using var device = await TestDevice.OpenAsync("task-missed", new DeviceSetup { Time = time });
            var runOnce = await device.Host.CreateTaskAsync(PromptTask(device, "Catch up", "catch up", new() { ["schedule"] = Interval(10) }));
            var skip = await device.Host.CreateTaskAsync(PromptTask(device, "Skip", "skip", new() { ["schedule"] = Interval(10), ["missed"] = "skip" }));
            time.Advance(TimeSpan.FromMinutes(35));
            await device.Host.TickTasksAsync();
            var caught = RunsOf(device.Host, runOnce.Id);
            Equal(1, caught.Count, "three missed slots merge into one run");
            Equal(time.Now - 300_000, caught[0].Slot, "the newest missed slot");
            Check(caught[0].Status != AgentTaskRunStatus.Skipped, "run-once runs it");
            var skipped = RunsOf(device.Host, skip.Id).Single();
            Equal(AgentTaskRunStatus.Skipped, skipped.Status, "skip records a skipped run");
            Check(skipped.Error!.Contains("missed", StringComparison.Ordinal), "and says why");
            await SettleAsync(device.Host, caught[0].Id);
            // A slot reached on time is not missed.
            time.Advance(TimeSpan.FromMinutes(5));
            await device.Host.TickTasksAsync();
            var onTime = RunsOf(device.Host, skip.Id);
            Equal(2, onTime.Count, "the next slot is admitted");
            Check(onTime[0].Status != AgentTaskRunStatus.Skipped, "and runs");
        });

        yield return Case("tasks.overlap-skip-queue-parallel", async () =>
        {
            var time = new TaskClock();
            await using var device = await TestDevice.OpenAsync("task-overlap", new DeviceSetup { Time = time });
            var skip = await device.Host.CreateTaskAsync(PromptTask(device, "Skip", "s"));
            var queue = await device.Host.CreateTaskAsync(PromptTask(device, "Queue", "q", new() { ["overlap"] = "queue" }));
            var parallel = await device.Host.CreateTaskAsync(PromptTask(device, "Parallel", "p", new() { ["overlap"] = "parallel" }));

            var s1 = await device.Host.RunTaskNowAsync(skip.Id);
            var s2 = await device.Host.RunTaskNowAsync(skip.Id);
            Equal(AgentTaskRunStatus.Queued, s1.Status, "the first run waits for the pass");
            Equal(AgentTaskRunStatus.Skipped, s2.Status, "skip: an active run skips the next");

            var q1 = await device.Host.RunTaskNowAsync(queue.Id);
            var q2 = await device.Host.RunTaskNowAsync(queue.Id);
            var q3 = await device.Host.RunTaskNowAsync(queue.Id);
            Equal(AgentTaskRunStatus.Queued, q2.Status, "queue: one more waits");
            Equal(AgentTaskRunStatus.Skipped, q3.Status, "queue: a third is skipped");

            var p = new[] { await device.Host.RunTaskNowAsync(parallel.Id), await device.Host.RunTaskNowAsync(parallel.Id), await device.Host.RunTaskNowAsync(parallel.Id) };
            Check(p.All(run => run.Status == AgentTaskRunStatus.Queued), "parallel: every run is admitted");

            await device.Host.TickTasksAsync();
            Check(device.Host.TaskRun(q1.Id)!.Status != AgentTaskRunStatus.Queued, "the first queued run starts");
            Equal(AgentTaskRunStatus.Queued, device.Host.TaskRun(q2.Id)!.Status, "the second waits for it");
            Check(p.All(run => device.Host.TaskRun(run.Id)!.Status != AgentTaskRunStatus.Queued), "parallel runs start together");
            Equal(AgentTaskRunStatus.Skipped, (await device.Host.RunTaskNowAsync(skip.Id)).Status, "skip: a running run skips the next");

            var firstQueued = await SettleAsync(device.Host, q1.Id);
            var secondQueued = await SettleAsync(device.Host, q2.Id);
            Equal(AgentTaskRunStatus.Succeeded, secondQueued.Status, "the queued run ran after");
            Check(secondQueued.StartedAt >= firstQueued.EndedAt, "and only after the first ended");
            foreach (var run in p) Equal(AgentTaskRunStatus.Succeeded, (await SettleAsync(device.Host, run.Id)).Status, "parallel run succeeds");
            Equal(AgentTaskRunStatus.Succeeded, (await SettleAsync(device.Host, s1.Id)).Status, "skip run succeeds");
            Equal(3, device.Host.TaskRuns(new TaskRunQuery(Status: AgentTaskRunStatus.Skipped)).Count, "skipped runs are kept in the history");
        });

        yield return Case("tasks.restart-does-not-fire-twice", async () =>
        {
            var time = new TaskClock();
            var setup = new DeviceSetup { Time = time };
            await using var device = await TestDevice.OpenAsync("task-restart", setup);
            var task = await device.Host.CreateTaskAsync(PromptTask(device, "Hourly", "tick", new() { ["schedule"] = Interval(60) }));
            var queued = await device.Host.RunTaskNowAsync(task.Id);
            time.Advance(TimeSpan.FromMinutes(60));
            await device.Host.TickTasksAsync();
            var slotRun = RunsOf(device.Host, task.Id).Single(run => run.Reason.Kind == "interval");
            Equal(AgentTaskRunStatus.Skipped, slotRun.Status, "the slot found the manual run active");
            await device.ReopenAsync(setup);
            Check(device.Host.TaskRun(queued.Id)!.Status != AgentTaskRunStatus.Queued, "a run started before the restart is still started");
            Equal(AgentTaskRunStatus.Succeeded, (await SettleAsync(device.Host, queued.Id)).Status, "and is watched after it");
            await device.Host.TickTasksAsync();
            Equal(2, RunsOf(device.Host, task.Id).Count, "the slot is not admitted again after a restart");
            // A lost scheduler state (the slot's acknowledgement) still finds the slot's receipt.
            await device.Host.DisposeAsync();
            CatalogSql(device, $"UPDATE agent_tasks SET state = json_set(state, '$.lastSlotAt', {time.Now - 60_000});");
            await device.ReopenAsync(setup);
            await device.Host.TickTasksAsync();
            Equal(2, RunsOf(device.Host, task.Id).Count, "the receipt keeps the slot to one run");
            Equal(1, device.Host.Sessions.Count, "one thread");
            time.Advance(TimeSpan.FromMinutes(60));
            await device.Host.TickTasksAsync();
            var next = RunsOf(device.Host, task.Id)[0];
            Equal("interval", next.Reason.Kind, "the next slot runs");
            Equal(AgentTaskRunStatus.Succeeded, (await SettleAsync(device.Host, next.Id)).Status, "and succeeds");
        });

        yield return Case("tasks.chain-variables-workspace-and-changes", async () =>
        {
            var time = new TaskClock();
            var changes = new List<string>();
            var setup = new DeviceSetup
            {
                Time = time,
                Configure = options => options with
                {
                    PrepareTaskWorkspace = (task, run, _) =>
                    {
                        var directory = Directory.CreateDirectory(Path.Join(options.StartDirectories[0], "wt", run.Id)).FullName;
                        return Task.FromResult(new TaskWorkspace(directory, "task/" + run.Id));
                    },
                    CollectTaskRunChanges = (_, run, _) => Task.FromResult<TaskRunChanges?>(new TaskRunChanges(["a.txt", "b.txt"], "diff of " + run.Id)),
                    OnTaskRunChanged = run => { lock (changes) changes.Add(run.TaskName + ":" + run.Status); },
                },
            };
            await using var device = await TestDevice.OpenAsync("task-chain", setup);
            var alpha = await device.Host.CreateTaskAsync(PromptTask(device, "Alpha", "alpha",
                new() { ["workspace"] = new JsonObject { ["mode"] = "worktree-per-run", ["baseBranch"] = "main" } }));
            var beta = await device.Host.CreateTaskAsync(PromptTask(device, "Beta",
                "{{previous.status}}|{{previous.summary}}|{{previous.files}}|{{task.name}}|{{run.id}}|{{unknown.thing}}",
                new() { ["chain"] = new JsonObject { ["afterTaskId"] = alpha.Id, ["on"] = "success" } }));
            var onFailure = await device.Host.CreateTaskAsync(PromptTask(device, "Gamma", "only on failure",
                new() { ["chain"] = new JsonObject { ["afterTaskId"] = alpha.Id, ["on"] = "failure" } }));
            await ThrowsAsync<HostInvalidException>(() => device.Host.UpdateTaskAsync(alpha.Id,
                new JsonObject { ["chain"] = new JsonObject { ["afterTaskId"] = beta.Id, ["on"] = "finished" } }), "a chain loop is refused");

            var first = await SettleAsync(device.Host, (await device.Host.RunTaskNowAsync(alpha.Id)).Id);
            Equal(AgentTaskRunStatus.Succeeded, first.Status, "alpha succeeds");
            Equal("task/" + first.Id, first.Branch, "the workspace hook's branch");
            Equal(Path.Join(device.Work, "wt", first.Id), first.Cwd, "and directory");
            Equal(first.Cwd, device.Host.ResolveSession(first.SessionId!).Cwd, "the thread runs there");
            Equal("a.txt|b.txt", string.Join('|', first.Files ?? []), "the changed files are kept");
            Equal("diff of " + first.Id, first.Diff, "and the diff");

            var chained = RunsOf(device.Host, beta.Id).Single();
            Equal("chain", chained.Reason.Kind, "beta runs after alpha");
            Equal(first.Id, chained.Reason.Detail, "naming the run before it");
            Equal(0, RunsOf(device.Host, onFailure.Id).Count, "a failure chain does not run after a success");
            var second = await SettleAsync(device.Host, chained.Id);
            Equal($"Echo: succeeded|Echo: alpha|a.txt\nb.txt|Beta|{second.Id}|{{{{unknown.thing}}}}", second.Summary, "placeholders are replaced");
            lock (changes)
            {
                Check(changes.Contains("Alpha:queued") && changes.Contains("Alpha:running") && changes.Contains("Alpha:succeeded"), "run changes are announced: " +
                    string.Join(", ", changes));
            }
        });

        yield return Case("tasks.timeout-aborts-the-run", async () =>
        {
            var time = new TaskClock();
            var gate = new TestGate();
            await using var device = await TestDevice.OpenAsync("task-timeout", new DeviceSetup { Time = time, Registry = RegistryWith(gate) });
            var task = await device.Host.CreateTaskAsync(PromptTask(device, "Slow", "tool: hang {}", new() { ["timeoutMinutes"] = 1 }));
            var run = await device.Host.RunTaskNowAsync(task.Id);
            await device.Host.TickTasksAsync();
            await gate.Started.Task.WaitAsync(Answer);
            await device.Host.TickTasksAsync();
            Equal(AgentTaskRunStatus.Running, device.Host.TaskRun(run.Id)!.Status, "still running within its timeout");
            time.Advance(TimeSpan.FromMinutes(1));
            await device.Host.TickTasksAsync();
            var ended = device.Host.TaskRun(run.Id)!;
            Equal(AgentTaskRunStatus.Failed, ended.Status, "a run past its timeout fails");
            Equal("timed out", ended.Error, "and says why");
            var session = device.Host.ResolveSession(ended.SessionId!);
            await WaitUntilAsync(async () => !(await session.AgentsAsync()).Single(agent => agent.Id == 1).Busy, "the run's agent is stopped");
        });

        yield return Case("tasks.host-stop-and-cost", async () =>
        {
            var time = new TaskClock();
            var gate = new TestGate();
            var stop = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            var setup = new DeviceSetup
            {
                Time = time,
                Registry = RegistryWith(gate),
                Configure = options => options with
                {
                    TaskRunStop = run => stop.TryGetValue(run.Id, out var why) ? why : null,
                    TaskRunCost = run => run.Reason.Kind == "manual" ? 0.25 : null,
                },
            };
            await using var device = await TestDevice.OpenAsync("task-host-stop", setup);
            var task = await device.Host.CreateTaskAsync(PromptTask(device, "Stopped", "tool: hang {}"));
            var run = await device.Host.RunTaskNowAsync(task.Id);
            await device.Host.TickTasksAsync();
            await gate.Started.Task.WaitAsync(Answer);
            await device.Host.TickTasksAsync();
            Equal(AgentTaskRunStatus.Running, device.Host.TaskRun(run.Id)!.Status, "running while the host lets it");
            stop[run.Id] = "budget reached";
            await device.Host.TickTasksAsync();
            var ended = device.Host.TaskRun(run.Id)!;
            Equal(AgentTaskRunStatus.Failed, ended.Status, "the host stops the run");
            Equal("budget reached", ended.Error, "with its reason");
            Equal(0.25, ended.CostUsd, "the host's cost is recorded");
            var session = device.Host.ResolveSession(ended.SessionId!);
            await WaitUntilAsync(async () => !(await session.AgentsAsync()).Single(agent => agent.Id == 1).Busy, "the run's agent is stopped");
        });

        yield return Case("tasks.file-change-debounces-and-catches-up-after-restart", async () =>
        {
            var time = new TaskClock();
            var setup = new DeviceSetup { Time = time };
            await using var device = await TestDevice.OpenAsync("task-files", setup);
            var src = Directory.CreateDirectory(Path.Join(device.Work, "src")).FullName;
            await File.WriteAllTextAsync(Path.Join(src, "old.txt"), "old");
            var task = await device.Host.CreateTaskAsync(PromptTask(device, "Files", "files changed",
                new() { ["triggers"] = new JsonArray(new JsonObject { ["kind"] = "file-change", ["globs"] = new JsonArray("src/**/*.txt"), ["debounceSeconds"] = 5 }) }));
            await device.Host.TickTasksAsync();
            Equal(0, RunsOf(device.Host, task.Id).Count, "the first look only records the files");
            await File.WriteAllTextAsync(Path.Join(device.Work, "notes.md"), "ignored");
            await Task.Delay(300);
            // A folder's own change notice (Windows reports some late) only makes a scan due; a scan that finds nothing new starts nothing.
            time.Advance(TimeSpan.FromSeconds(5));
            await device.Host.TickTasksAsync();
            Equal(0, RunsOf(device.Host, task.Id).Count, "a file the globs do not match is ignored");
            Check(!device.Host.FileChangePending(task.Id), "nothing is due after the scan");

            await File.WriteAllTextAsync(Path.Join(src, "a.txt"), "a");
            await WaitUntilAsync(() => Task.FromResult(device.Host.FileChangePending(task.Id)), "the watcher sees the change");
            await Task.Delay(300);
            await device.Host.TickTasksAsync();
            Equal(0, RunsOf(device.Host, task.Id).Count, "the change waits for its debounce");
            time.Advance(TimeSpan.FromSeconds(5));
            await device.Host.TickTasksAsync();
            var run = RunsOf(device.Host, task.Id).Single();
            Equal("file-change", run.Reason.Kind, "a file-change run");
            Equal("src/a.txt", run.Reason.Detail, "naming the changed file");
            await SettleAsync(device.Host, run.Id);
            time.Advance(TimeSpan.FromSeconds(5));
            await device.Host.TickTasksAsync();
            Equal(1, RunsOf(device.Host, task.Id).Count, "one change, one run");

            await device.Host.DisposeAsync();
            await File.AppendAllTextAsync(Path.Join(src, "old.txt"), " and new");
            await device.ReopenAsync(setup);
            await device.Host.TickTasksAsync();
            var caught = RunsOf(device.Host, task.Id);
            Equal(2, caught.Count, "a change made while the device was off fires on start");
            Equal("src/old.txt", caught[0].Reason.Detail, "naming that file");
        });

        yield return Case("tasks.git-commit-detects-new-commits", async () =>
        {
            var time = new TaskClock();
            await using var device = await TestDevice.OpenAsync("task-git", new DeviceSetup { Time = time });
            var git = Directory.CreateDirectory(Path.Join(device.Work, ".git")).FullName;
            Directory.CreateDirectory(Path.Join(git, "refs", "heads"));
            await File.WriteAllTextAsync(Path.Join(git, "HEAD"), "ref: refs/heads/main\n");
            var head = Path.Join(git, "refs", "heads", "main");
            await File.WriteAllTextAsync(head, new string('a', 40) + "\n");
            Equal(new string('a', 40), GitRefs.Read(device.Work, "main"), "a loose ref");
            Equal(new string('a', 40), GitRefs.Read(Directory.CreateDirectory(Path.Join(device.Work, "sub")).FullName, "HEAD"), "HEAD from a folder inside");
            var task = await device.Host.CreateTaskAsync(PromptTask(device, "Commits", "review {{run.id}}",
                new() { ["triggers"] = new JsonArray(new JsonObject { ["kind"] = "git-commit", ["ref"] = "main", ["pollSeconds"] = 5 }) }));
            await device.Host.TickTasksAsync();
            Equal(0, RunsOf(device.Host, task.Id).Count, "the first look only records the commit");

            await File.WriteAllTextAsync(head, new string('b', 40) + "\n");
            await device.Host.TickTasksAsync();
            Equal(0, RunsOf(device.Host, task.Id).Count, "the ref is read every pollSeconds");
            time.Advance(TimeSpan.FromSeconds(5));
            await device.Host.TickTasksAsync();
            var run = RunsOf(device.Host, task.Id).Single();
            Equal("git-commit", run.Reason.Kind, "a git-commit run");
            Equal(new string('b', 40), run.Reason.Detail, "naming the commit");
            await SettleAsync(device.Host, run.Id);

            // Packed refs (after git gc) are read too.
            File.Delete(head);
            await File.WriteAllTextAsync(Path.Join(git, "packed-refs"), "# pack-refs with: peeled fully-peeled sorted\n" + new string('c', 40) + " refs/heads/main\n");
            time.Advance(TimeSpan.FromSeconds(5));
            await device.Host.TickTasksAsync();
            Equal(new string('c', 40), RunsOf(device.Host, task.Id)[0].Reason.Detail, "a packed ref's new commit");
            time.Advance(TimeSpan.FromSeconds(5));
            await device.Host.TickTasksAsync();
            Equal(2, RunsOf(device.Host, task.Id).Count, "the same commit does not fire again");
        });

        yield return Case("tasks.webhook-dedupes-and-task-credentials", async () =>
        {
            var time = new TaskClock();
            await using var device = await TestDevice.OpenAsync("task-webhook", new DeviceSetup { Time = time });
            var hook = await device.Host.CreateTaskAsync(PromptTask(device, "Hook", "hooked",
                new() { ["triggers"] = new JsonArray(new JsonObject { ["kind"] = "webhook" }), ["overlap"] = "parallel" }));
            var plain = await device.Host.CreateTaskAsync(PromptTask(device, "Plain", "plain"));
            var first = await device.Host.TriggerTaskAsync(hook.Id, new TaskRunReason("webhook", "build 1"), "delivery-1");
            var again = await device.Host.TriggerTaskAsync(hook.Id, new TaskRunReason("webhook", "build 1"), "delivery-1");
            Equal(first.Id, again.Id, "the same delivery answers the same run");
            var other = await device.Host.TriggerTaskAsync(hook.Id, new TaskRunReason("webhook", "build 2"), "delivery-2");
            Check(other.Id != first.Id, "another delivery is another run");
            Equal(2, RunsOf(device.Host, hook.Id).Count, "two runs");
            await ThrowsAsync<HostInvalidException>(() => device.Host.TriggerTaskAsync(plain.Id, new TaskRunReason("webhook")), "no webhook trigger");

            var issued = await device.Host.IssueTaskTriggerCredentialAsync(hook.Id, "ci");
            Equal(hook.Id, device.Host.AuthenticateTriggerCredential(issued.Token)!.TaskId, "the credential names its task");
            await ThrowsAsync<HostNotFoundException>(() => device.Host.IssueTaskTriggerCredentialAsync("t_missing", "ci"), "an unknown task");

            await device.Host.SetTaskEnabledAsync(hook.Id, false);
            await ThrowsAsync<HostConflictException>(() => device.Host.TriggerTaskAsync(hook.Id, new TaskRunReason("webhook"), "delivery-3"), "a paused task");
            Equal(AgentTaskRunStatus.Queued, (await device.Host.RunTaskNowAsync(hook.Id)).Status, "a paused task still runs by hand");
            await device.Host.SetTaskEnabledAsync(hook.Id, true);
            device.Host.PauseAllTasks(true);
            Check(device.Host.TasksPaused, "every task is paused");
            await ThrowsAsync<HostConflictException>(() => device.Host.TriggerTaskAsync(hook.Id, new TaskRunReason("webhook"), "delivery-4"), "all tasks paused");
            device.Host.PauseAllTasks(false);
            Check(!device.Host.TasksPaused, "resumed");

            await device.Host.DeleteTaskAsync(hook.Id);
            Equal<TriggerCredential?>(null, device.Host.AuthenticateTriggerCredential(issued.Token), "deleting the task revokes its credentials");
            Check(RunsOf(device.Host, hook.Id).All(run => run.Status == AgentTaskRunStatus.Cancelled), "and cancels its queued runs");
        });

        yield return Case("tasks.definitions-validate-update-and-survive-restart", async () =>
        {
            var time = new TaskClock();
            var setup = new DeviceSetup { Time = time };
            await using var device = await TestDevice.OpenAsync("task-definitions", setup);
            var created = await device.Host.CreateTaskAsync(PromptTask(device, "Stored", "x", new()
            {
                ["projectId"] = "p1",
                ["approvals"] = new JsonObject { ["mode"] = "auto-allow", ["allow"] = new JsonArray(new JsonObject { ["tool"] = "bash", ["prefix"] = "git status" }) },
                ["budgetUsd"] = 2.5,
                ["schedule"] = Interval(30),
            }));
            Equal(1L, (long)created.Revision, "revision 1");
            Equal("auto-allow", created.Approvals.Mode, "the approval policy is kept");
            Equal("git status", created.Approvals.Allow.Single().Prefix, "with its rules");
            Equal<double?>(2.5, (double?)created.BudgetUsd, "and the budget");
            await ThrowsAsync<HostInvalidException>(() => device.Host.CreateTaskAsync(PromptTask(device, "No hook", "x",
                new() { ["workspace"] = new JsonObject { ["mode"] = "worktree-per-run", ["baseBranch"] = "main" } })), "worktrees need the workspace hook");
            await ThrowsAsync<HostInvalidException>(() => device.Host.CreateTaskAsync(PromptTask(device, "Bad cron", "x",
                new() { ["schedule"] = new JsonObject { ["kind"] = "cron", ["expression"] = "not cron" } })), "an invalid cron expression");
            await ThrowsAsync<HostInvalidException>(() => device.Host.CreateTaskAsync(PromptTask(device, "Bad overlap", "x", new() { ["overlap"] = "sometimes" })), "an unknown overlap");
            var updated = await device.Host.UpdateTaskAsync(created.Id, new JsonObject { ["name"] = "Renamed", ["id"] = "ignored" }, 1);
            Equal("Renamed", updated.Name, "a patch changes the name");
            Equal(created.Id, updated.Id, "but not the id");
            Equal("auto-allow", updated.Approvals.Mode, "and keeps the other fields");
            await ThrowsAsync<HostConflictException>(() => device.Host.UpdateTaskAsync(created.Id, new JsonObject { ["name"] = "Stale" }, 1), "a stale revision");
            await device.ReopenAsync(setup);
            var reopened = device.Host.AgentTask(created.Id)!;
            Equal("Renamed", reopened.Name, "the task survives a restart");
            Equal(updated.NextAt, reopened.NextAt, "with its next run");
            Equal(1, device.Host.Tasks().Count, "one task");
        });
    }
}
