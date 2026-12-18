// PiSharp-only (Decision 0019, P5): a client of a device's Agent Tasks (docs/desktop-host-api.md section 3): `/v1/tasks` and `/v1/task-runs`.
// The records are the contract's JSON; every call needs the administrative device credential, except TriggerAsync, which also works with a
// trigger credential restricted to the task. Changes are announced on `/v1/events` as `tasks` frames ({taskId?, runId?}).
using System.Globalization;
using System.Text.Json.Nodes;

namespace PiSharp.Durable.Client;

/// <summary>What a task runs: <c>{kind: "prompt", prompt}</c> or <c>{kind: "job", jobId, input}</c>.</summary>
public sealed record TaskTargetInfo(string Kind, string? Prompt = null, string? JobId = null, JsonObject? Input = null);

/// <summary>Where a task's runs work: <c>in-place</c>, <c>worktree-per-run</c> (baseBranch, branchTemplate) or <c>reuse-worktree</c> (branch).</summary>
public sealed record TaskWorkspaceInfo(string Mode, string? BaseBranch = null, string? BranchTemplate = null, string? Branch = null);

/// <summary>A schedule: <c>cron</c> (expression, timeZone), <c>once</c> (at) or <c>interval</c> (everyMinutes, anchorAt).</summary>
public sealed record TaskScheduleInfo(string Kind, string? Expression = null, string? TimeZone = null, long? At = null, int? EveryMinutes = null,
    long? AnchorAt = null);

/// <summary>A trigger: <c>file-change</c> (globs, debounceSeconds), <c>git-commit</c> (ref, pollSeconds) or <c>webhook</c>.</summary>
public sealed record TaskTriggerInfo(string Kind, IReadOnlyList<string>? Globs = null, int? DebounceSeconds = null, string? Ref = null, int? PollSeconds = null);

/// <summary>Runs after <see cref="AfterTaskId"/>'s run: <c>success</c>, <c>failure</c> or <c>finished</c>.</summary>
public sealed record TaskChainInfo(string AfterTaskId, string On);

/// <summary>An approval rule: a tool and, for <c>bash</c>, the command prefix it allows.</summary>
public sealed record TaskToolRuleInfo(string Tool, string? Prefix = null)
{
    /// <summary>Security review 2026-12-17 (L1): <see cref="Prefix"/> is the whole command, nothing after it (an "Always" answer's rule).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Exact { get; init; }
}

/// <summary>A task's approval policy: <c>auto-allow</c>, <c>ask</c> or <c>deny</c>, and its rules.</summary>
public sealed record TaskApprovalsInfo(string Mode, IReadOnlyList<TaskToolRuleInfo>? Allow = null);

/// <summary>Why a run started, and its detail (changed files, a commit, the upstream run).</summary>
public sealed record TaskRunReasonInfo(string Kind, string? Detail = null);

/// <summary>An Agent Task. For a create, leave <see cref="Id"/>, <see cref="Revision"/>, the timestamps, <see cref="NextAt"/> and
/// <see cref="LastRun"/> unset.</summary>
public sealed record AgentTaskInfo
{
    public string? Id { get; init; }
    public required string Name { get; init; }
    public bool Enabled { get; init; } = true;
    public int? Revision { get; init; }
    public long? CreatedAt { get; init; }
    public long? UpdatedAt { get; init; }
    public required TaskTargetInfo Target { get; init; }
    public string? Cwd { get; init; }
    public string? ProjectId { get; init; }
    public WireModelRef? Model { get; init; }
    public string? ThinkingLevel { get; init; }
    public TaskWorkspaceInfo? Workspace { get; init; }
    public TaskScheduleInfo? Schedule { get; init; }
    public IReadOnlyList<TaskTriggerInfo>? Triggers { get; init; }
    public TaskChainInfo? Chain { get; init; }
    public TaskApprovalsInfo? Approvals { get; init; }
    /// <summary><c>skip</c>, <c>queue</c> or <c>parallel</c>.</summary>
    public string? Overlap { get; init; }
    /// <summary><c>run-once</c> or <c>skip</c>.</summary>
    public string? Missed { get; init; }
    /// <summary>Unset on a create is 60; no limit is null in a <see cref="TaskClient.UpdateAsync"/> patch.</summary>
    public int? TimeoutMinutes { get; init; }
    public double? BudgetUsd { get; init; }
    public long? NextAt { get; init; }
    public AgentTaskRunInfo? LastRun { get; init; }
}

/// <summary>One run of an Agent Task.</summary>
public sealed record AgentTaskRunInfo
{
    public required string Id { get; init; }
    public required string TaskId { get; init; }
    public int TaskRevision { get; init; }
    public string TaskName { get; init; } = "";
    public required TaskRunReasonInfo Reason { get; init; }
    public long Slot { get; init; }
    /// <summary><c>queued</c>, <c>running</c>, <c>waiting</c>, <c>succeeded</c>, <c>failed</c>, <c>cancelled</c> or <c>skipped</c>.</summary>
    public required string Status { get; init; }
    public string? SessionId { get; init; }
    public long? AgentId { get; init; }
    public long? SubmissionId { get; init; }
    public long? JobTaskId { get; init; }
    public string? Cwd { get; init; }
    public string? Branch { get; init; }
    public long QueuedAt { get; init; }
    public long? StartedAt { get; init; }
    public long? EndedAt { get; init; }
    public string? Summary { get; init; }
    public string? Error { get; init; }
    public double? CostUsd { get; init; }
    public IReadOnlyList<string>? Files { get; init; }
    public string? Diff { get; init; }
}

/// <summary>A schedule's next fire times (Unix milliseconds) and its description.</summary>
public sealed record TaskSchedulePreviewInfo(IReadOnlyList<long> Times, string Description);

/// <summary>The Agent Task routes of one device (<see cref="DurableDeviceClient.Tasks"/>).</summary>
public sealed class TaskClient
{
    private readonly DurableDeviceClient client;

    internal TaskClient(DurableDeviceClient client) => this.client = client;

    /// <summary>Every task, oldest first.</summary>
    public async Task<IReadOnlyList<AgentTaskInfo>> ListAsync(CancellationToken cancellationToken = default) =>
        Read<List<AgentTaskInfo>>(await client.GetAsync("/v1/tasks", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? [];

    /// <summary>One task.</summary>
    public async Task<AgentTaskInfo> GetAsync(string id, CancellationToken cancellationToken = default) =>
        Read<AgentTaskInfo>(await client.GetAsync(TaskPath(id), cancellationToken: cancellationToken).ConfigureAwait(false))!;

    /// <summary>Creates a task.</summary>
    public Task<AgentTaskInfo> CreateAsync(AgentTaskInfo task, CancellationToken cancellationToken = default) =>
        CreateAsync((JsonObject)DurableWire.ToNode(task with { Id = null, Revision = null, CreatedAt = null, UpdatedAt = null, NextAt = null, LastRun = null })!,
            cancellationToken);

    /// <summary>Creates a task from its JSON.</summary>
    public async Task<AgentTaskInfo> CreateAsync(JsonObject task, CancellationToken cancellationToken = default) =>
        Read<AgentTaskInfo>(await client.SendAsync(HttpMethod.Post, "/v1/tasks", task, cancellationToken: cancellationToken).ConfigureAwait(false))!;

    /// <summary>Replaces the given top-level fields of a task (<c>PATCH</c>); its revision is bumped.</summary>
    public async Task<AgentTaskInfo> UpdateAsync(string id, JsonObject patch, CancellationToken cancellationToken = default) =>
        Read<AgentTaskInfo>(await client.SendAsync(HttpMethod.Patch, TaskPath(id), patch, cancellationToken: cancellationToken).ConfigureAwait(false))!;

    /// <summary>Deletes a task; its runs stay in the history.</summary>
    public Task DeleteAsync(string id, CancellationToken cancellationToken = default) =>
        client.SendAsync(HttpMethod.Delete, TaskPath(id), cancellationToken: cancellationToken);

    /// <summary>Starts a run by hand; the task's overlap policy applies.</summary>
    public async Task<AgentTaskRunInfo> RunAsync(string id, CancellationToken cancellationToken = default) =>
        Read<AgentTaskRunInfo>(await client.SendAsync(HttpMethod.Post, TaskPath(id) + "/run", new JsonObject(), cancellationToken: cancellationToken).ConfigureAwait(false))!;

    /// <summary>Pauses a task's schedule and triggers.</summary>
    public async Task<AgentTaskInfo> PauseAsync(string id, CancellationToken cancellationToken = default) =>
        Read<AgentTaskInfo>(await client.SendAsync(HttpMethod.Post, TaskPath(id) + "/pause", new JsonObject(), cancellationToken: cancellationToken).ConfigureAwait(false))!;

    /// <summary>Resumes a paused task; its schedule counts from now.</summary>
    public async Task<AgentTaskInfo> ResumeAsync(string id, CancellationToken cancellationToken = default) =>
        Read<AgentTaskInfo>(await client.SendAsync(HttpMethod.Post, TaskPath(id) + "/resume", new JsonObject(), cancellationToken: cancellationToken).ConfigureAwait(false))!;

    /// <summary>The next fire times of a task's schedule.</summary>
    public async Task<TaskSchedulePreviewInfo> PreviewAsync(string id, int count = 5, CancellationToken cancellationToken = default) =>
        Read<TaskSchedulePreviewInfo>(await client.GetAsync($"{TaskPath(id)}/preview?count={Number(count)}", cancellationToken: cancellationToken).ConfigureAwait(false))!;

    /// <summary>Checks an unsaved schedule: its next fire times and its description. A bad schedule is <see cref="DurableErrorCodes.Invalid"/>.</summary>
    public async Task<TaskSchedulePreviewInfo> PreviewScheduleAsync(TaskScheduleInfo schedule, int count = 5, CancellationToken cancellationToken = default) =>
        Read<TaskSchedulePreviewInfo>(await client.SendAsync(HttpMethod.Post, "/v1/tasks/preview",
            new JsonObject { ["schedule"] = DurableWire.ToNode(schedule), ["count"] = count }, cancellationToken: cancellationToken).ConfigureAwait(false))!;

    /// <summary>A task's runs, newest first.</summary>
    public async Task<IReadOnlyList<AgentTaskRunInfo>> RunsAsync(string id, int limit = 50, CancellationToken cancellationToken = default) =>
        Read<List<AgentTaskRunInfo>>(await client.GetAsync($"{TaskPath(id)}/runs?limit={Number(limit)}", cancellationToken: cancellationToken).ConfigureAwait(false)) ?? [];

    /// <summary>Every task's runs, newest first, filtered.</summary>
    public async Task<IReadOnlyList<AgentTaskRunInfo>> TaskRunsAsync(int limit = 50, string? status = null, string? taskId = null, long? before = null,
        CancellationToken cancellationToken = default)
    {
        var query = new List<string> { "limit=" + Number(limit) };
        if (status is not null) query.Add("status=" + Uri.EscapeDataString(status));
        if (taskId is not null) query.Add("taskId=" + Uri.EscapeDataString(taskId));
        if (before is { } at) query.Add("before=" + at.ToString(CultureInfo.InvariantCulture));
        return Read<List<AgentTaskRunInfo>>(await client.GetAsync("/v1/task-runs?" + string.Join('&', query), cancellationToken: cancellationToken).ConfigureAwait(false)) ?? [];
    }

    /// <summary>One run.</summary>
    public async Task<AgentTaskRunInfo> TaskRunAsync(string runId, CancellationToken cancellationToken = default) =>
        Read<AgentTaskRunInfo>(await client.GetAsync(RunPath(runId), cancellationToken: cancellationToken).ConfigureAwait(false))!;

    /// <summary>Cancels a run: a queued one never starts, a running one is aborted.</summary>
    public async Task<AgentTaskRunInfo> CancelRunAsync(string runId, CancellationToken cancellationToken = default) =>
        Read<AgentTaskRunInfo>(await client.SendAsync(HttpMethod.Post, RunPath(runId) + "/cancel", new JsonObject(), cancellationToken: cancellationToken).ConfigureAwait(false))!;

    /// <summary>Calls a task's webhook. The same <paramref name="idempotencyKey"/> always answers the first run.</summary>
    public async Task<AgentTaskRunInfo> TriggerAsync(string id, string? detail = null, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject();
        if (detail is not null) body["detail"] = detail;
        return Read<AgentTaskRunInfo>(await client.SendAsync(HttpMethod.Post, TaskPath(id) + "/trigger", body, idempotencyKey, cancellationToken: cancellationToken)
            .ConfigureAwait(false))!;
    }

    /// <summary>Pauses (or resumes) every task's schedule, triggers and chains; answers whether they are paused.</summary>
    public async Task<bool> PauseAllAsync(bool paused = true, CancellationToken cancellationToken = default) =>
        (await client.SendAsync(HttpMethod.Post, paused ? "/v1/tasks/pause-all" : "/v1/tasks/resume-all", new JsonObject(), cancellationToken: cancellationToken)
            .ConfigureAwait(false))?["paused"]?.GetValue<bool>() ?? paused;

    private static string TaskPath(string id) => "/v1/tasks/" + Uri.EscapeDataString(id);

    private static string RunPath(string id) => "/v1/task-runs/" + Uri.EscapeDataString(id);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static T? Read<T>(JsonNode? node) => DurableWire.Read<T>(node);
}

public sealed partial class DurableDeviceClient
{
    private TaskClient? tasks;

    /// <summary>The device's Agent Tasks (Decision 0019).</summary>
    public TaskClient Tasks => tasks ??= new TaskClient(this);
}
