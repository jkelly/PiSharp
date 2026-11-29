// PiSharp-only (Decision 0019): the Agent Task routes, their `tasks` frames on /v1/events and the task-scoped trigger credential, through
// TaskClient against a device that runs its own scheduler (RunTasks) with the faux echo model.
using System.Text.Json.Nodes;
using PiSharp.Durable.Client;
using PiSharp.Durable.Hosting;

internal static partial class Program
{
    private static Func<DurableDeviceOptions, DurableDeviceOptions> RunningTasks =>
        options => options with { RunTasks = true, TaskPollInterval = TimeSpan.FromMilliseconds(100) };

    private static async Task<AgentTaskRunInfo> EndedAsync(DurableDeviceClient client, string runId)
    {
        AgentTaskRunInfo? run = null;
        await WaitUntilAsync(async () =>
        {
            run = await client.Tasks.TaskRunAsync(runId);
            return run.Status is "succeeded" or "failed" or "cancelled" or "skipped";
        }, "run " + runId + " ends");
        return run!;
    }

    internal static IEnumerable<(string, Func<Task>)> TaskApiCases() =>
    [
        Case("tasks-api.create-run-change-and-delete", async () =>
        {
            await using var server = await TestServer.StartAsync("tasks-api", configure: RunningTasks);
            await using var events = new FrameLog(server.Client, "/v1/events");
            var created = await server.Client.Tasks.CreateAsync(new AgentTaskInfo
            {
                Name = "Morning",
                Target = new TaskTargetInfo("prompt", "good {{task.name}}"),
                Cwd = server.Work,
                Schedule = new TaskScheduleInfo("cron", "0 7 * * 1-5", "UTC"),
                Approvals = new TaskApprovalsInfo("auto-allow", [new TaskToolRuleInfo("bash", "git status")]),
                BudgetUsd = 1.5,
            });
            Check(created.Id!.StartsWith("t_", StringComparison.Ordinal), "a task id");
            Equal(1, created.Revision, "revision 1");
            Check(created.NextAt is > 0, "a next run time");
            Equal("git status", created.Approvals!.Allow!.Single().Prefix, "the approval rule round-trips");
            Equal<double?>(1.5, created.BudgetUsd, "and the budget");
            Equal(created.Id, (await server.Client.Tasks.ListAsync()).Single().Id, "listed");

            var preview = await server.Client.Tasks.PreviewAsync(created.Id, 3);
            Equal(3, preview.Times.Count, "three fire times");
            Check(preview.Times.All(time => DateTimeOffset.FromUnixTimeMilliseconds(time).UtcDateTime is { Hour: 7, Minute: 0 } at &&
                at.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)), "on weekday mornings");
            var draft = await server.Client.Tasks.PreviewScheduleAsync(new TaskScheduleInfo("interval", EveryMinutes: 15), 2);
            Equal("Every 15 minutes", draft.Description, "a draft schedule is described");

            var run = await server.Client.Tasks.RunAsync(created.Id);
            Equal("manual", run.Reason.Kind, "a manual run");
            var ended = await EndedAsync(server.Client, run.Id);
            Equal("succeeded", ended.Status, "it succeeds");
            Equal("Echo: good Morning", ended.Summary, "with the answer as its summary");
            Check(ended.SessionId is not null && ended.Cwd == server.Work, "in a thread of its own, in the task's folder");
            Equal(run.Id, (await server.Client.Tasks.RunsAsync(created.Id)).Single().Id, "the task's runs");
            Equal(run.Id, (await server.Client.Tasks.TaskRunsAsync(status: "succeeded")).Single().Id, "runs by status");
            await WaitUntilAsync(() => events.Any(frame => Type(frame) == "tasks" && frame["runId"]?.GetValue<string>() == run.Id), "a tasks frame names the run");
            Check(events.Any(frame => Type(frame) == "tasks" && frame["taskId"]?.GetValue<string>() == created.Id && frame["runId"] is null),
                "a tasks frame names the created task");

            var renamed = await server.Client.Tasks.UpdateAsync(created.Id, new JsonObject { ["name"] = "Mornings" });
            Equal("Mornings", renamed.Name, "a patch renames");
            Equal(2, renamed.Revision, "and bumps the revision");
            Check(!(await server.Client.Tasks.PauseAsync(created.Id)).Enabled, "paused");
            Equal<long?>(null, (await server.Client.Tasks.GetAsync(created.Id)).NextAt, "a paused task has no next run");
            Check((await server.Client.Tasks.ResumeAsync(created.Id)).Enabled, "resumed");
            Check(await server.Client.Tasks.PauseAllAsync(), "every task paused");
            Check(!await server.Client.Tasks.PauseAllAsync(false), "every task resumed");

            await FailsAsync(() => server.Client.Tasks.CreateAsync(new JsonObject { ["name"] = "Bad", ["cwd"] = server.Work,
                ["target"] = new JsonObject { ["kind"] = "prompt", ["prompt"] = "x" }, ["schedule"] = new JsonObject { ["kind"] = "cron", ["expression"] = "61 * * * *" } }),
                DurableErrorCodes.Invalid, "an invalid cron expression");
            await FailsAsync(() => server.Client.Tasks.CreateAsync(new JsonObject { ["name"] = "Missing", ["cwd"] = Path.Join(server.Work, "no-such-folder"),
                ["target"] = new JsonObject { ["kind"] = "prompt", ["prompt"] = "x" } }), DurableErrorCodes.Invalid, "a folder that does not exist");
            await FailsAsync(() => server.Client.Tasks.GetAsync("t_missing"), DurableErrorCodes.NotFound, "an unknown task");
            await FailsAsync(() => server.Client.Tasks.TaskRunAsync("r_missing"), DurableErrorCodes.NotFound, "an unknown run");
            await server.Client.Tasks.DeleteAsync(created.Id);
            Equal(0, (await server.Client.Tasks.ListAsync()).Count, "deleted");
            Equal("succeeded", (await server.Client.Tasks.TaskRunAsync(run.Id)).Status, "its runs stay in the history");
        }),
        Case("tasks-api.webhook-credential-is-scoped-to-its-task", async () =>
        {
            await using var server = await TestServer.StartAsync("tasks-webhook", configure: RunningTasks);
            AgentTaskInfo Hooked(string name) => new()
            {
                Name = name, Target = new TaskTargetInfo("prompt", "built"), Cwd = server.Work, Triggers = [new TaskTriggerInfo("webhook")], Overlap = "parallel",
            };
            var hook = await server.Client.Tasks.CreateAsync(Hooked("Hook"));
            var other = await server.Client.Tasks.CreateAsync(Hooked("Other"));
            var plain = await server.Client.Tasks.CreateAsync(new AgentTaskInfo { Name = "Plain", Target = new TaskTargetInfo("prompt", "x"), Cwd = server.Work });
            var issued = await server.Post("/v1/trigger-credentials", new JsonObject { ["label"] = "CI", ["taskId"] = hook.Id });
            Equal(hook.Id, issued!["credential"]!["taskId"]!.GetValue<string>(), "the credential names its task");
            Equal("task:trigger", issued["credential"]!["scopes"]![0]!.GetValue<string>(), "and its scope");
            await FailsAsync(() => server.Post("/v1/trigger-credentials", new JsonObject { ["taskId"] = hook.Id, ["scheduleId"] = "s_x" }),
                DurableErrorCodes.Invalid, "a schedule and a task");
            await FailsAsync(() => server.Post("/v1/trigger-credentials", new JsonObject { ["taskId"] = "t_missing" }), DurableErrorCodes.NotFound, "an unknown task");

            using var ci = new DurableDeviceClient(server.Base, issued["token"]!.GetValue<string>());
            var first = await ci.Tasks.TriggerAsync(hook.Id!, "build 41", "delivery-41");
            Equal("webhook", first.Reason.Kind, "a webhook run");
            Equal("build 41", first.Reason.Detail, "with its detail");
            Equal(first.Id, (await ci.Tasks.TriggerAsync(hook.Id!, "build 41", "delivery-41")).Id, "a repeated delivery is the same run");
            var (status, _) = await server.RawAsync(HttpMethod.Post, $"/v1/tasks/{hook.Id}/trigger", "{}");
            Equal(202, status, "a webhook is accepted");
            Equal("succeeded", (await EndedAsync(server.Client, first.Id)).Status, "the webhook run succeeds");
            foreach (var (method, path) in new[]
            {
                (HttpMethod.Post, $"/v1/tasks/{other.Id}/trigger"), (HttpMethod.Get, "/v1/tasks"), (HttpMethod.Get, $"/v1/tasks/{hook.Id}"),
                (HttpMethod.Post, $"/v1/tasks/{hook.Id}/run"), (HttpMethod.Get, "/v1/task-runs"), (HttpMethod.Get, "/v1/device"),
            })
                Equal(403, (await ThrowsAsync<DurableApiException>(() => ci.SendAsync(method, path, new JsonObject()), path)).Status, "forbidden: " + path);

            var unrestricted = await server.Post("/v1/trigger-credentials", new JsonObject { ["label"] = "Any" });
            using var any = new DurableDeviceClient(server.Base, unrestricted!["token"]!.GetValue<string>());
            Equal(403, (await ThrowsAsync<DurableApiException>(() => any.Tasks.TriggerAsync(hook.Id!), "unrestricted")).Status,
                "an unrestricted trigger credential cannot start tasks");
            await FailsAsync(() => server.Client.Tasks.TriggerAsync(plain.Id!), DurableErrorCodes.Invalid, "a task without a webhook trigger");
            await server.Client.Tasks.PauseAsync(hook.Id!);
            await FailsAsync(() => ci.Tasks.TriggerAsync(hook.Id!, null, "delivery-42"), DurableErrorCodes.Conflict, "a paused task");
            await server.Client.Tasks.DeleteAsync(hook.Id!);
            Equal(401, (await ThrowsAsync<DurableApiException>(() => ci.Tasks.TriggerAsync(hook.Id!), "revoked")).Status, "deleting the task revokes its credential");
        }),
    ];
}
