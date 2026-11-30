// PiSharp-only (Decision 0019, P5): the Agent Task routes of docs/desktop-host-api.md section 3 (`/v1/tasks`, `/v1/task-runs`). Bodies are the
// contract's camelCase JSON, read and checked by PiSharp.Durable.Hosting's task records. The webhook route also accepts a trigger credential
// restricted to its task (the auth filter checks the TaskTriggerEndpoint marker), and an Idempotency-Key makes a webhook start one run.
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using PiSharp.Durable.Hosting;

namespace PiSharp.Durable.Server;

public static partial class DurableDeviceApi
{
    private sealed class TaskTriggerEndpoint;

    private static void MapTasks(RouteGroupBuilder v1, DurableDeviceHost host, DurableDeviceServerOptions options)
    {
        static JsonArray Runs(IEnumerable<AgentTaskRun> runs) => new([.. runs.Select(run => (JsonNode)run.ToJson())]);
        static JsonObject Preview(TaskSchedulePreview preview) => new()
        {
            ["times"] = new JsonArray([.. preview.Times.Select(time => (JsonNode)time)]),
            ["description"] = preview.Description,
        };
        AgentTaskDefinition Find(string id) => host.AgentTask(id) ?? throw new HostNotFoundException($"No task {id}.");

        v1.MapGet("/tasks", () => Json(new JsonArray([.. host.Tasks().Select(task => (JsonNode)task.ToJson())])));
        v1.MapPost("/tasks", H(async http =>
        {
            var body = await BodyAsync(http, options).ConfigureAwait(false);
            return Json((await host.CreateTaskAsync(body, http.RequestAborted).ConfigureAwait(false)).ToJson(), 201);
        }));
        v1.MapPost("/tasks/preview", H(async http =>
        {
            var body = await BodyAsync(http, options).ConfigureAwait(false);
            var schedule = TaskSchedule.FromJson(body["schedule"]) ?? throw new HostInvalidException("schedule is required.");
            return Json(Preview(host.PreviewSchedule(schedule, (int)(Integer(body, "count", 1, 100) ?? 5))));
        }));
        v1.MapPost("/tasks/pause-all", () => { host.PauseAllTasks(true); return Json(new JsonObject { ["paused"] = true }); });
        v1.MapPost("/tasks/resume-all", () => { host.PauseAllTasks(false); return Json(new JsonObject { ["paused"] = false }); });
        v1.MapGet("/tasks/{id}", (string id) => Json(Find(id).ToJson()));
        v1.MapPatch("/tasks/{id}", async (HttpContext http, string id) =>
        {
            var body = await BodyAsync(http, options).ConfigureAwait(false);
            return Json((await host.UpdateTaskAsync(id, body, null, http.RequestAborted).ConfigureAwait(false)).ToJson());
        });
        v1.MapDelete("/tasks/{id}", async (HttpContext http, string id) =>
        {
            await host.DeleteTaskAsync(id, http.RequestAborted).ConfigureAwait(false);
            return Json(new JsonObject { ["ok"] = true });
        });
        v1.MapPost("/tasks/{id}/run", async (HttpContext http, string id) =>
            Json((await host.RunTaskNowAsync(id, http.RequestAborted).ConfigureAwait(false)).ToJson()));
        v1.MapPost("/tasks/{id}/pause", async (HttpContext http, string id) =>
            Json((await host.SetTaskEnabledAsync(id, false, http.RequestAborted).ConfigureAwait(false)).ToJson()));
        v1.MapPost("/tasks/{id}/resume", async (HttpContext http, string id) =>
            Json((await host.SetTaskEnabledAsync(id, true, http.RequestAborted).ConfigureAwait(false)).ToJson()));
        v1.MapGet("/tasks/{id}/preview", (HttpContext http, string id) =>
        {
            var count = (int)QueryInteger(http, "count", 1, 100, 5);
            return Json(Find(id).Schedule is { } schedule ? Preview(host.PreviewSchedule(schedule, count))
                : new JsonObject { ["times"] = new JsonArray(), ["description"] = "No schedule" });
        });
        v1.MapGet("/tasks/{id}/runs", (HttpContext http, string id) =>
            Json(Runs(host.TaskRuns(new TaskRunQuery((int)QueryInteger(http, "limit", 1, 500, 50), TaskId: Find(id).Id)))));
        v1.MapPost("/tasks/{id}/trigger", async (HttpContext http, string id) =>
        {
            var body = await BodyAsync(http, options).ConfigureAwait(false);
            var key = IdempotencyKey(http);
            var run = await host.TriggerTaskAsync(id, new TaskRunReason("webhook", String(body, "detail")), key, http.RequestAborted).ConfigureAwait(false);
            return Json(run.ToJson(), 202);
        }).WithMetadata(new TaskTriggerEndpoint());

        v1.MapGet("/task-runs", (HttpContext http) =>
        {
            var query = http.Request.Query;
            return Json(Runs(host.TaskRuns(new TaskRunQuery((int)QueryInteger(http, "limit", 1, 500, 50),
                query["status"].ToString() is { Length: > 0 } status ? status : null,
                query["taskId"].ToString() is { Length: > 0 } task ? task : null,
                query["before"].ToString() is { Length: > 0 } ? QueryInteger(http, "before", 0, 253_402_300_799_000, 0) : null))));
        });
        v1.MapGet("/task-runs/{id}", (string id) => Json((host.TaskRun(id) ?? throw new HostNotFoundException($"No task run {id}.")).ToJson()));
        v1.MapPost("/task-runs/{id}/cancel", async (HttpContext http, string id) =>
            Json((await host.CancelTaskRunAsync(id, http.RequestAborted).ConfigureAwait(false)).ToJson()));
    }

    private static long QueryInteger(HttpContext http, string key, long minimum, long maximum, long fallback) =>
        http.Request.Query[key].ToString() is not { Length: > 0 } text ? fallback
            : long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= minimum && value <= maximum ? value
            : throw new HostInvalidException($"{key} must be an integer from {minimum} to {maximum}.");
}
