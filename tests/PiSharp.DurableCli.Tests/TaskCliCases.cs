// PiSharp-only (Decision 0019): `pisharp durable tasks list|create|show|run|pause|resume|runs|cancel|delete|preview` against a device on
// loopback with the faux model. The device does not run its scheduler, so a run made here stays queued until it is cancelled.
using System.Text.Json.Nodes;
using PiSharp.Cli.Durable;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> TaskCliCases() =>
    [
        Case("remote.tasks-commands-create-run-preview-and-delete", async () =>
        {
            await using var device = await RemoteDevice.StartAsync("remote-tasks");
            var home = Temp("remote-tasks-home");
            var env = new Dictionary<string, string> { ["PISHARP_DEVICE_TOKEN"] = device.Token };
            var url = device.Url.ToString();

            var created = await CliAsync(home, env, "tasks", "create", "--name", "Nightly", "--prompt", "check {{task.name}}", "--cwd", device.Work,
                "--cron", "0 3 * * *", "--tz", "UTC", "--overlap", "queue", "--timeout", "30", "--webhook", "--json", "--device", url);
            Equal(0, created.Exit, "create: " + created.Err);
            var task = JsonNode.Parse(created.Out)!;
            var id = task["id"]!.GetValue<string>();
            Equal("cron", task["schedule"]!["kind"]!.GetValue<string>(), "a cron schedule");
            Equal("UTC", task["schedule"]!["timeZone"]!.GetValue<string>(), "in its zone");
            Equal("queue", task["overlap"]!.GetValue<string>(), "the overlap policy");
            Equal(30, task["timeoutMinutes"]!.GetValue<int>(), "the timeout");
            Equal("webhook", task["triggers"]![0]!["kind"]!.GetValue<string>(), "a webhook trigger");

            var spec = Path.Combine(home, "task.json");
            File.WriteAllText(spec, $$"""{"name":"From file","cwd":{{JsonValue.Create(device.Work).ToJsonString()}},"target":{"kind":"prompt","prompt":"x"},"missed":"skip"}""");
            var fromFile = await CliAsync(home, env, "tasks", "create", "--file", spec, "--every", "15", "--paused", "--json", "--device", url);
            Equal(0, fromFile.Exit, "create from a file: " + fromFile.Err);
            var second = JsonNode.Parse(fromFile.Out)!;
            Equal("skip", second["missed"]!.GetValue<string>(), "the file's fields");
            Equal(15, second["schedule"]!["everyMinutes"]!.GetValue<int>(), "an option adds the schedule");
            Equal(false, second["enabled"]!.GetValue<bool>(), "created paused");

            Equal(DurableExit.Usage, (await CliAsync(home, env, "tasks", "create", "--prompt", "x", "--device", url)).Exit, "a name is required");
            Equal(DurableExit.Usage, (await CliAsync(home, env, "tasks", "create", "--name", "x", "--prompt", "x", "--cron", "* * * * *", "--every", "5",
                "--device", url)).Exit, "one schedule");
            Equal(DurableExit.Invalid, (await CliAsync(home, env, "tasks", "create", "--name", "x", "--prompt", "x", "--cron", "not cron", "--device", url)).Exit,
                "the device refuses a bad cron expression");

            var listed = await CliAsync(home, env, "tasks", "list", "--device", url);
            Check(listed.Out.StartsWith("ID", StringComparison.Ordinal) && listed.Out.Contains("Nightly", StringComparison.Ordinal) &&
                listed.Out.Contains("From file", StringComparison.Ordinal), "a text table: " + listed.Out);
            var shown = await CliAsync(home, env, "tasks", "show", id, "--json", "--device", url);
            Check(JsonNode.Parse(shown.Out)!["nextAt"]!.GetValue<long>() > 0, "show has the next run");

            var preview = await CliAsync(home, env, "tasks", "preview", id, "--count", "2", "--device", url);
            Equal(0, preview.Exit, "preview: " + preview.Err);
            Check(preview.Out.StartsWith("At 03:00 every day (UTC)", StringComparison.Ordinal) && preview.Out.Split('\n').Length == 3, "preview text: " + preview.Out);
            var draft = await CliAsync(home, env, "tasks", "preview", "--every", "90", "--json", "--device", url);
            Equal(5, JsonNode.Parse(draft.Out)!["times"]!.AsArray().Count, "a draft schedule's next five times");
            Equal(DurableExit.Usage, (await CliAsync(home, env, "tasks", "preview", "--device", url)).Exit, "a preview needs a schedule");

            var run = await CliAsync(home, env, "tasks", "run", id, "--json", "--device", url);
            Equal(0, run.Exit, "run: " + run.Err);
            var runId = JsonNode.Parse(run.Out)!["id"]!.GetValue<string>();
            Equal("queued", JsonNode.Parse(run.Out)!["status"]!.GetValue<string>(), "the run is queued");
            var runs = await CliAsync(home, env, "tasks", "runs", id, "--status", "queued", "--json", "--device", url);
            Equal(runId, JsonNode.Parse(runs.Out)!.AsArray().Single()!["id"]!.GetValue<string>(), "the task's queued runs");
            var allRuns = await CliAsync(home, env, "tasks", "runs", "--device", url);
            Check(allRuns.Out.Contains(runId, StringComparison.Ordinal) && allRuns.Out.Contains("manual", StringComparison.Ordinal), "every run: " + allRuns.Out);
            var cancelled = await CliAsync(home, env, "tasks", "cancel", runId, "--json", "--device", url);
            Equal("cancelled", JsonNode.Parse(cancelled.Out)!["status"]!.GetValue<string>(), "the run is cancelled");

            Equal(false, JsonNode.Parse((await CliAsync(home, env, "tasks", "pause", id, "--json", "--device", url)).Out)!["enabled"]!.GetValue<bool>(), "paused");
            Equal(true, JsonNode.Parse((await CliAsync(home, env, "tasks", "resume", id, "--json", "--device", url)).Out)!["enabled"]!.GetValue<bool>(), "resumed");
            Equal(0, (await CliAsync(home, env, "tasks", "delete", id, "--device", url)).Exit, "deleted");
            Equal(DurableExit.NotFound, (await CliAsync(home, env, "tasks", "show", id, "--device", url)).Exit, "gone");
        }),
    ];
}
