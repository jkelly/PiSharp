// Decision 0019 (PiSharp Desktop): a minimal client for the Agent Tasks API (docs/desktop-host-api.md section 3). PiSharp.Durable.Client has
// no TaskClient at this commit, so the app carries its own until that one lands; then this file is swapped for it. The records keep only
// what the list views show and hold the rest as JSON (schedule, triggers, target), so nothing a later editor needs is lost on a read.
using System.Globalization;
using System.Text.Json.Nodes;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.Services;

/// <summary>An Agent Task as the list views see it.</summary>
public sealed record AgentTaskInfo
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";
    public bool Enabled { get; init; }
    public int Revision { get; init; }
    public JsonObject? Target { get; init; }
    public string? Cwd { get; init; }
    public string? ProjectId { get; init; }
    public ModelRef? Model { get; init; }
    public JsonObject? Workspace { get; init; }
    public JsonObject? Schedule { get; init; }
    public JsonArray? Triggers { get; init; }
    public JsonObject? Chain { get; init; }
    public double? NextAt { get; init; }
    public AgentTaskRunInfo? LastRun { get; init; }
}

/// <summary>An Agent Task run.</summary>
public sealed record AgentTaskRunInfo
{
    public required string Id { get; init; }
    public string? TaskId { get; init; }
    public int TaskRevision { get; init; }
    public string? TaskName { get; init; }
    public RunReason? Reason { get; init; }
    /// <summary><c>queued</c>, <c>running</c>, <c>waiting</c>, <c>succeeded</c>, <c>failed</c>, <c>cancelled</c> or <c>skipped</c>.</summary>
    public string Status { get; init; } = "queued";
    public string? SessionId { get; init; }
    public long? AgentId { get; init; }
    public string? Cwd { get; init; }
    public string? Branch { get; init; }
    public double? QueuedAt { get; init; }
    public double? StartedAt { get; init; }
    public double? EndedAt { get; init; }
    public string? Summary { get; init; }
    public string? Error { get; init; }
    public double? CostUsd { get; init; }
}

/// <summary>Why a run started.</summary>
public sealed record RunReason
{
    public string Kind { get; init; } = "manual";
    public JsonNode? Detail { get; init; }
}

/// <summary>The host's <c>/v1/tasks</c> and <c>/v1/task-runs</c> routes.</summary>
public sealed class TaskApi(DurableDeviceClient device)
{
    public async Task<IReadOnlyList<AgentTaskInfo>> TasksAsync(CancellationToken cancellationToken = default) =>
        DeskJson.Read<List<AgentTaskInfo>>(await device.GetAsync("/v1/tasks", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? [];

    public async Task<AgentTaskInfo?> TaskAsync(string id, CancellationToken cancellationToken = default) =>
        DeskJson.Read<AgentTaskInfo>(await device.GetAsync("/v1/tasks/" + Uri.EscapeDataString(id), cancellationToken: cancellationToken).ConfigureAwait(false));

    /// <summary><c>PATCH /v1/tasks/{id}</c>: replaces the given top-level fields.</summary>
    public async Task<AgentTaskInfo?> UpdateAsync(string id, JsonObject change, CancellationToken cancellationToken = default) =>
        DeskJson.Read<AgentTaskInfo>(await device.SendAsync(HttpMethod.Patch, "/v1/tasks/" + Uri.EscapeDataString(id), change,
            cancellationToken: cancellationToken).ConfigureAwait(false));

    public Task<AgentTaskInfo?> SetEnabledAsync(string id, bool enabled, CancellationToken cancellationToken = default) =>
        UpdateAsync(id, new JsonObject { ["enabled"] = enabled }, cancellationToken);

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Delete, "/v1/tasks/" + Uri.EscapeDataString(id), cancellationToken: cancellationToken);

    /// <summary>A manual run (<c>POST /v1/tasks/{id}/run</c>).</summary>
    public async Task<AgentTaskRunInfo?> RunNowAsync(string id, CancellationToken cancellationToken = default) =>
        DeskJson.Read<AgentTaskRunInfo>(await device.SendAsync(HttpMethod.Post, $"/v1/tasks/{Uri.EscapeDataString(id)}/run", new JsonObject(),
            cancellationToken: cancellationToken).ConfigureAwait(false));

    /// <summary><c>POST /v1/tasks/pause-all</c> or <c>resume-all</c>; whether tasks are now paused.</summary>
    public async Task<bool> PauseAllAsync(bool pause, CancellationToken cancellationToken = default)
    {
        var answer = await device.SendAsync(HttpMethod.Post, pause ? "/v1/tasks/pause-all" : "/v1/tasks/resume-all", new JsonObject(),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return answer?["paused"] is JsonValue value && value.TryGetValue<bool>(out var paused) ? paused : pause;
    }

    /// <summary><c>GET /v1/task-runs</c>, newest first.</summary>
    public async Task<IReadOnlyList<AgentTaskRunInfo>> RunsAsync(int limit = 50, string? status = null, string? taskId = null,
        CancellationToken cancellationToken = default)
    {
        var query = "?limit=" + limit.ToString(CultureInfo.InvariantCulture);
        if (status is not null) query += "&status=" + Uri.EscapeDataString(status);
        if (taskId is not null) query += "&taskId=" + Uri.EscapeDataString(taskId);
        return DeskJson.Read<List<AgentTaskRunInfo>>(await device.GetAsync("/v1/task-runs" + query, cancellationToken: cancellationToken)
            .ConfigureAwait(false)) ?? [];
    }

    public Task CancelRunAsync(string runId, CancellationToken cancellationToken = default) =>
        device.SendAsync(HttpMethod.Post, $"/v1/task-runs/{Uri.EscapeDataString(runId)}/cancel", new JsonObject(), cancellationToken: cancellationToken);

    /// <summary>A short description of a task's schedule or triggers, for lists ("Cron 0 3 * * *", "Every 6 h", "After …").</summary>
    public static string Describe(AgentTaskInfo task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.Schedule is { } schedule)
        {
            var kind = Str(schedule["kind"]);
            switch (kind)
            {
                case "cron": return "Cron " + Str(schedule["expression"]);
                case "once": return "Once " + Time(Num(schedule["at"]));
                case "interval":
                    var minutes = Num(schedule["everyMinutes"]) ?? 0;
                    return minutes >= 60 && minutes % 60 == 0
                        ? $"Every {(minutes / 60).ToString(CultureInfo.InvariantCulture)} h"
                        : $"Every {minutes.ToString(CultureInfo.InvariantCulture)} min";
            }
        }
        if (task.Triggers is { Count: > 0 } triggers && triggers[0] is JsonObject trigger)
            return Str(trigger["kind"]) switch
            {
                "file-change" => "File change",
                "git-commit" => "Git commit " + Str(trigger["ref"]),
                "webhook" => "Webhook",
                var other => other ?? "Trigger",
            };
        if (task.Chain is { } chain) return "After " + Str(chain["afterTaskId"]);
        return "Manual";
    }

    /// <summary>A Unix-milliseconds time as local "ddd HH:mm", or an em dash.</summary>
    public static string Time(double? at) => at is { } ms && ms > 0
        ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms).ToLocalTime().ToString("ddd MMM d HH:mm", CultureInfo.CurrentCulture)
        : "—";

    private static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static double? Num(JsonNode? node) => node is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;
}
