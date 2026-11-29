// PiSharp-only (Decision 0019, P3): Agent Tasks on the device host, the Hosting API of docs/desktop-host-api.md section 3. JobSchedules' rules
// carry over: a slot is admitted once (its run id is derived from it, and the run row is its receipt), slots missed while the device was off
// merge into one run (or one skipped record), and a slot due while a run is active follows the task's overlap policy. One lock serializes the
// scheduler pass, admissions and run changes; change notices (OnTaskRunChanged and the device change feed) are delivered after it is
// released. The pass runs every TaskPollInterval and whenever a running run's session commits.
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Chord = PiSharp.Durable.Chord;

namespace PiSharp.Durable.Hosting;

public sealed partial class DurableDeviceHost
{
    private static readonly HashSet<string> ReadOnlyTaskFields = new(StringComparer.Ordinal) { "id", "revision", "createdAt", "updatedAt", "nextAt", "lastRun" };

    private readonly SemaphoreSlim taskLock = new(1, 1);
    private readonly CancellationTokenSource taskStop = new();
    private readonly ConcurrentQueue<Action> taskNotices = new();
    private readonly ConcurrentDictionary<string, string> taskRunSessions = new(StringComparer.Ordinal);
    private TaskCompletionSource taskWake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task taskLoop = Task.CompletedTask;
    private IDisposable? taskWakeSubscription;
    private TaskTriggerWatchers? taskWatchers;

    /// <summary>Whether every task's schedule, triggers and chains are paused (<see cref="PauseAllTasks"/>). Runs by hand still start.</summary>
    public bool TasksPaused { get { ThrowIfDisposed(); return Catalog.TasksPaused(); } }

    /// <summary>Every Agent Task, oldest first, with its next fire time and newest run.</summary>
    public IReadOnlyList<AgentTaskDefinition> Tasks()
    {
        ThrowIfDisposed();
        return [.. Catalog.AgentTasks().Select(row => Present(row.Task, row.State))];
    }

    /// <summary>One Agent Task, or null.</summary>
    public AgentTaskDefinition? AgentTask(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        ThrowIfDisposed();
        return Catalog.AgentTask(id.Trim()) is { } row ? Present(row.Task, row.State) : null;
    }

    /// <summary>Creates a task from its wire JSON (an AgentTask without id, revision, timestamps or nextAt).</summary>
    /// <exception cref="HostInvalidException">A field is invalid: an unknown model, job or chain target, a missing directory, a worktree
    /// workspace without <see cref="DurableDeviceOptions.PrepareTaskWorkspace"/>, or a one-off time in the past.</exception>
    public Task<AgentTaskDefinition> CreateTaskAsync(JsonObject definition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return CreateTaskAsync(AgentTaskDefinition.FromJson(definition), cancellationToken);
    }

    /// <summary>Creates a task; the draft's id, revision and timestamps are replaced. Its schedule counts from now, so nothing already past
    /// fires, and its triggers take their first look without firing.</summary>
    public async Task<AgentTaskDefinition> CreateTaskAsync(AgentTaskDefinition draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        await EnterTasksAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = Now();
            // An interval without an anchor counts from its creation.
            var schedule = draft.Schedule is { Kind: "interval", AnchorAt: null } interval ? interval with { AnchorAt = now } : draft.Schedule;
            var task = Checked(draft with
            {
                Id = "t_" + Guid.NewGuid().ToString("N")[..12], Revision = 1, CreatedAt = now, UpdatedAt = now, Schedule = schedule, NextAt = null, LastRun = null,
            }, null, now);
            var state = new JsonObject { ["lastSlotAt"] = now };
            Catalog.SaveAgentTask(task, state);
            NoticeTask(task.Id);
            return Present(task, state);
        }
        finally { ExitTasks(); }
    }

    /// <summary>Changes a task: the given top-level fields of <paramref name="patch"/> replace its own (<c>PATCH /v1/tasks/{id}</c>) and its
    /// revision is bumped. A changed schedule, and resuming a paused task, count from now; changed triggers take a new first look.</summary>
    /// <exception cref="HostNotFoundException">No such task.</exception>
    /// <exception cref="HostConflictException"><paramref name="expectedRevision"/> is not the task's revision.</exception>
    public async Task<AgentTaskDefinition> UpdateTaskAsync(string id, JsonObject patch, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(patch);
        await EnterTasksAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = RequireTask(id);
            if (expectedRevision is { } expected && expected != current.Task.Revision)
                throw new HostConflictException($"Task {current.Task.Id} is at revision {current.Task.Revision}, not {expected}.");
            var merged = current.Task.StoredJson();
            foreach (var (key, value) in patch)
                if (!ReadOnlyTaskFields.Contains(key)) merged[key] = value?.DeepClone();
            return SaveChanged(current, AgentTaskDefinition.FromJson(merged));
        }
        finally { ExitTasks(); }
    }

    /// <summary>Replaces every field of the task <paramref name="changed"/> names (its id); its revision and timestamps are the device's.</summary>
    /// <exception cref="HostNotFoundException">No such task.</exception>
    public async Task<AgentTaskDefinition> UpdateTaskAsync(AgentTaskDefinition changed, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changed);
        await EnterTasksAsync(cancellationToken).ConfigureAwait(false);
        try { return SaveChanged(RequireTask(changed.Id), changed); }
        finally { ExitTasks(); }
    }

    /// <summary>Pauses (<paramref name="enabled"/> false) or resumes a task's schedule and triggers.</summary>
    public Task<AgentTaskDefinition> SetTaskEnabledAsync(string id, bool enabled, CancellationToken cancellationToken = default) =>
        UpdateTaskAsync(id, new JsonObject { ["enabled"] = enabled }, null, cancellationToken);

    /// <summary>Deletes a task and revokes the trigger credentials restricted to it. Its queued runs are cancelled; running ones finish and
    /// stay in the history with the rest.</summary>
    /// <exception cref="HostNotFoundException">No such task.</exception>
    public async Task DeleteTaskAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        await EnterTasksAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var task = RequireTask(id).Task;
            foreach (var run in Catalog.OpenTaskRuns(task.Id).Where(run => run.Status == AgentTaskRunStatus.Queued))
                SaveRun(run with { Status = AgentTaskRunStatus.Cancelled, EndedAt = Now(), Error = "The task was deleted." });
            Catalog.DeleteAgentTask(task.Id);
            NoticeTask(task.Id);
        }
        finally { ExitTasks(); }
    }

    /// <summary>Starts a run by hand (reason <c>manual</c>), also of a paused task. The overlap policy applies: the run may come back
    /// <c>skipped</c> or <c>queued</c>. With <see cref="DurableDeviceOptions.RunTasks"/> a startable run is started before this returns.</summary>
    /// <exception cref="HostNotFoundException">No such task.</exception>
    public Task<AgentTaskRun> RunTaskNowAsync(string id, CancellationToken cancellationToken = default) =>
        TriggerTaskAsync(id, new TaskRunReason("manual"), null, cancellationToken);

    /// <summary>
    /// Starts a run for a trigger: <paramref name="reason"/> says why (a <c>webhook</c> reason needs a webhook trigger on the task). With a
    /// <paramref name="dedupeKey"/>, the run's id is derived from it, so the same key always answers the first run. The overlap policy applies.
    /// </summary>
    /// <exception cref="HostNotFoundException">No such task.</exception>
    /// <exception cref="HostInvalidException">A webhook reason for a task without a webhook trigger, or an unknown reason.</exception>
    /// <exception cref="HostConflictException">The task (or every task) is paused; only <c>manual</c> runs start then.</exception>
    public async Task<AgentTaskRun> TriggerTaskAsync(string id, TaskRunReason reason, string? dedupeKey = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(reason);
        if (!TaskRunReason.Kinds.Contains(reason.Kind, StringComparer.Ordinal)) throw new HostInvalidException($"Unknown run reason {reason.Kind}.");
        if (dedupeKey is { Length: 0 or > 500 }) throw new HostInvalidException("A dedupe key must have 1 to 500 characters.");
        if (reason.Detail is { Length: > 10_000 }) reason = reason with { Detail = reason.Detail[..10_000] };
        await EnterTasksAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var task = RequireTask(id).Task;
            if (reason.Kind == "webhook" && !task.HasTrigger("webhook")) throw new HostInvalidException($"Task {task.Name} has no webhook trigger.");
            if (reason.Kind != "manual" && (!task.Enabled || Catalog.TasksPaused())) throw new HostConflictException($"Task {task.Name} is paused.");
            var runId = dedupeKey is null ? "r_" + Guid.NewGuid().ToString("N")[..24] : DerivedRunId(task.Id, reason.Kind + ":" + dedupeKey);
            var run = Admit(task, reason, 0, runId);
            if (Options.RunTasks && run.Status == AgentTaskRunStatus.Queued && CanStart(task, run))
                run = await LaunchAsync(task, run, cancellationToken).ConfigureAwait(false);
            else WakeTasks();
            return run;
        }
        finally { ExitTasks(); }
    }

    /// <summary>Runs newest first, filtered by <paramref name="query"/>.</summary>
    /// <exception cref="HostInvalidException">A limit outside 1 to 500, or an unknown status.</exception>
    public IReadOnlyList<AgentTaskRun> TaskRuns(TaskRunQuery? query = null)
    {
        ThrowIfDisposed();
        query ??= new TaskRunQuery();
        if (query.Limit is < 1 or > 500) throw new HostInvalidException("limit must be 1 to 500.");
        if (query.Status is { } status && !AgentTaskRunStatus.All.Contains(status, StringComparer.Ordinal))
            throw new HostInvalidException($"status must be one of {string.Join(", ", AgentTaskRunStatus.All)}.");
        return Catalog.TaskRuns(query);
    }

    /// <summary>One run, or null.</summary>
    public AgentTaskRun? TaskRun(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        ThrowIfDisposed();
        return Catalog.TaskRun(id.Trim());
    }

    /// <summary>The run whose session (thread) this is, or null; its task's approval policy is <see cref="AgentTask"/>(run.TaskId).Approvals.</summary>
    public AgentTaskRun? TaskRunForSession(string sessionId)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        ThrowIfDisposed();
        return Catalog.TaskRunForSession(sessionId);
    }

    /// <summary>Cancels a run: a queued run never starts; a running one is aborted (background work too). An ended run is returned as it
    /// is.</summary>
    /// <exception cref="HostNotFoundException">No such run.</exception>
    public async Task<AgentTaskRun> CancelTaskRunAsync(string runId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runId);
        await EnterTasksAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var run = Catalog.TaskRun(runId.Trim()) ?? throw new HostNotFoundException($"No task run {runId}.");
            if (run.IsTerminal) return run;
            if (run.Status != AgentTaskRunStatus.Queued) await StopRunAsync(run, cancellationToken).ConfigureAwait(false);
            return await FinishRunAsync(Catalog.AgentTask(run.TaskId)?.Task, run, AgentTaskRunStatus.Cancelled, null, "Cancelled.", cancellationToken).ConfigureAwait(false);
        }
        finally { ExitTasks(); }
    }

    /// <summary>The next <paramref name="count"/> fire times of <paramref name="schedule"/> from now, and what it means in words.</summary>
    /// <exception cref="HostInvalidException">The schedule cannot run.</exception>
    public TaskSchedulePreview PreviewSchedule(TaskSchedule schedule, int count = 5)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return TaskSchedules.Preview(schedule, Now(), count);
    }

    /// <summary>Pauses (or resumes) every task's schedule, triggers and chains. Slots that pass while paused follow each task's missed-run
    /// policy on resume, as if the device had been off.</summary>
    public void PauseAllTasks(bool paused)
    {
        ThrowIfDisposed();
        Catalog.SetTasksPaused(paused);
        Notify(new DeviceChange(DeviceChangeKind.Tasks, null));
        if (!paused) WakeTasks();
    }

    /// <summary>One scheduler pass: admits due slots and triggered runs, checks running runs (answers, waits, timeouts, chains) and starts
    /// queued runs. The host runs it every <see cref="DurableDeviceOptions.TaskPollInterval"/> when <see cref="DurableDeviceOptions.RunTasks"/>
    /// is set; a host without it calls this itself.</summary>
    public async Task TickTasksAsync(CancellationToken cancellationToken = default)
    {
        await EnterTasksAsync(cancellationToken).ConfigureAwait(false);
        try { await TickCoreAsync(cancellationToken).ConfigureAwait(false); }
        finally { ExitTasks(); }
    }

    // ─── The pass ───────────────────────────────────────────────────────────

    private async Task TickCoreAsync(CancellationToken cancellationToken)
    {
        var paused = Catalog.TasksPaused();
        var tasks = Catalog.AgentTasks();
        taskWatchers ??= new TaskTriggerWatchers(Now, report: error => Options.OnReport?.Invoke(null, error));
        taskWatchers.Reconcile(tasks.Where(row => row.Task.Enabled && !paused).Select(row => row.Task).ToList());
        if (!paused)
        {
            foreach (var (task, state) in tasks.Where(row => row.Task.Enabled))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var changed = AdmitSlot(task, state, Now());
                    changed |= AdmitTriggers(task, state, Now());
                    if (changed) Catalog.SaveAgentTaskState(task.Id, state);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    Options.OnReport?.Invoke(null, new InvalidOperationException($"Task {task.Name} ({task.Id}): {error.Message}", error));
                }
            }
        }
        foreach (var run in Catalog.OpenTaskRuns().Where(run => run.Status != AgentTaskRunStatus.Queued))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { await MonitorRunAsync(run, cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Options.OnReport?.Invoke(run.SessionId, error);
            }
        }
        await LaunchQueuedAsync(cancellationToken).ConfigureAwait(false);
    }

    // Admits the newest due slot of the task's schedule, once.
    private bool AdmitSlot(AgentTaskDefinition task, JsonObject state, long now)
    {
        if (task.Schedule is not { } schedule) return false;
        var last = state["lastSlotAt"]?.GetValue<long>() ?? task.CreatedAt;
        if (TaskSchedules.Latest(schedule, now) is not { } slot || slot <= last) return false;
        // Missed: more than one slot passed since the last one admitted, or this one passed longer ago than a pass could explain.
        var grace = (long)Math.Max(2 * Options.TaskPollInterval.TotalMilliseconds, 60_000);
        var missed = TaskSchedules.Next(schedule, last) is { } first && first < slot || now - slot > grace;
        var reason = new TaskRunReason(schedule.Kind, schedule.Kind == "cron" ? schedule.Expression : null);
        var runId = DerivedRunId(task.Id, $"slot:{task.Revision}:{slot}");
        if (missed && task.Missed == "skip")
            Admit(task, reason, slot, runId, AgentTaskRunStatus.Skipped, "The device was off or paused at this time; missed runs are skipped.");
        else Admit(task, reason, slot, runId);
        state["lastSlotAt"] = slot;
        return true;
    }

    // Records a run unless its id exists, with the task's overlap policy deciding whether it may run.
    private AgentTaskRun Admit(AgentTaskDefinition task, TaskRunReason reason, long slot, string runId, string? status = null, string? error = null)
    {
        if (Catalog.TaskRun(runId) is { } existing) return existing;
        if (status is null)
        {
            var open = Catalog.OpenTaskRuns(task.Id);
            var active = open.Any(run => run.Status != AgentTaskRunStatus.Queued);
            var queued = open.Count(run => run.Status == AgentTaskRunStatus.Queued);
            (status, error) = task.Overlap switch
            {
                "parallel" => (AgentTaskRunStatus.Queued, null),
                // One run runs and one waits: a queued run with nothing active is about to start.
                "queue" => queued < (active ? 1 : 2) ? (AgentTaskRunStatus.Queued, null) : (AgentTaskRunStatus.Skipped, "A run is already active and another waits."),
                _ => open.Count == 0 ? (AgentTaskRunStatus.Queued, (string?)null) : (AgentTaskRunStatus.Skipped, "The previous run is still active."),
            };
        }
        var now = Now();
        var (stored, added) = Catalog.AddTaskRun(new AgentTaskRun
        {
            Id = runId, TaskId = task.Id, TaskRevision = task.Revision, TaskName = task.Name, Reason = reason, Slot = slot, Status = status,
            QueuedAt = now, EndedAt = AgentTaskRunStatus.IsTerminal(status) ? now : null, Error = error,
        });
        if (added) NoticeRun(stored);
        return stored;
    }

    // Starts queued runs that their task's overlap policy lets start, oldest first.
    private async Task LaunchQueuedAsync(CancellationToken cancellationToken)
    {
        var open = Catalog.OpenTaskRuns();
        var started = new HashSet<string>(StringComparer.Ordinal);
        foreach (var run in open.Where(run => run.Status == AgentTaskRunStatus.Queued))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var task = Catalog.AgentTask(run.TaskId)?.Task;
            if (task is null)
            {
                SaveRun(run with { Status = AgentTaskRunStatus.Cancelled, EndedAt = Now(), Error = "The task was deleted." });
                continue;
            }
            if (task.Overlap != "parallel" && (started.Contains(task.Id) || !CanStart(task, run))) continue;
            started.Add(task.Id);
            try { await LaunchAsync(task, run, cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Options.OnReport?.Invoke(null, error);
            }
        }
    }

    // Whether a queued run may start now: always under parallel; otherwise when no other run of its task is active.
    private bool CanStart(AgentTaskDefinition task, AgentTaskRun run) => task.Overlap == "parallel" ||
        !Catalog.OpenTaskRuns(task.Id).Any(other => other.Id != run.Id && other.Status != AgentTaskRunStatus.Queued);

    // ─── Changing tasks ─────────────────────────────────────────────────────

    private AgentTaskDefinition SaveChanged((AgentTaskDefinition Task, JsonObject State) current, AgentTaskDefinition next)
    {
        var now = Now();
        var (old, state) = current;
        var schedule = next.Schedule is { Kind: "interval", AnchorAt: null } interval
            ? interval with { AnchorAt = old.Schedule is { Kind: "interval" } before && before.EveryMinutes == interval.EveryMinutes ? before.AnchorAt : now }
            : next.Schedule;
        var scheduleChanged = old.Schedule?.ToJson().ToJsonString() != schedule?.ToJson().ToJsonString();
        var task = Checked(next with
        {
            Id = old.Id, Revision = checked(old.Revision + 1), CreatedAt = old.CreatedAt, UpdatedAt = now, Schedule = schedule, NextAt = null, LastRun = null,
        }, old, now, scheduleChanged);
        var resumed = task.Enabled && !old.Enabled;
        if (scheduleChanged || resumed) state["lastSlotAt"] = now;
        var triggersBefore = new JsonArray([.. old.Triggers.Select(trigger => (JsonNode)trigger.ToJson())]).ToJsonString() + old.Cwd;
        var triggersAfter = new JsonArray([.. task.Triggers.Select(trigger => (JsonNode)trigger.ToJson())]).ToJsonString() + task.Cwd;
        if (triggersBefore != triggersAfter || resumed) state.Remove("triggers");
        Catalog.SaveAgentTask(task, state);
        NoticeTask(task.Id);
        WakeTasks();
        return Present(task, state);
    }

    // Checks a task against the device: its directory, model, job, workspace hook, schedule and chain.
    private AgentTaskDefinition Checked(AgentTaskDefinition task, AgentTaskDefinition? old, long now, bool scheduleChanged = true)
    {
        var name = task.Name?.Trim() ?? "";
        if (name.Length is 0 or > HostNames.MaxLength || name.Any(char.IsControl)) throw new HostInvalidException($"name must have 1 to {HostNames.MaxLength} characters.");
        var cwd = ResolveDirectory(task.Cwd);
        if (task.Model is { } model) RequireModel(model);
        if (task.ThinkingLevel is { } thinking) HostNames.Thinking(thinking);
        switch (task.Target.Kind)
        {
            case "prompt":
                if (string.IsNullOrWhiteSpace(task.Target.Prompt) || task.Target.Prompt.Length > HostedSession.MaxMessageLength)
                    throw new HostInvalidException($"target.prompt must have 1 to {HostedSession.MaxMessageLength} characters.");
                break;
            case "job":
                var job = AllJobs.FirstOrDefault(item => item.Id == task.Target.JobId) ?? throw new HostInvalidException($"target.jobId: no job {task.Target.JobId} on {Info.Name}.");
                Hosting.Jobs.Normalize(job, ChordInput(task.Target.Input));
                break;
            default:
                throw new HostInvalidException("target.kind must be prompt or job.");
        }
        if (task.Workspace.Mode != "in-place" && Options.PrepareTaskWorkspace is null)
            throw new HostInvalidException($"{Info.Name} cannot make worktrees for tasks: use workspace mode in-place.");
        if (task.Schedule is { } schedule)
        {
            TaskSchedules.Check(schedule);
            if (scheduleChanged && schedule.Kind == "once" && schedule.At <= now) throw new HostInvalidException("schedule.at must be in the future.");
        }
        if (task.Overlap is not ("skip" or "queue" or "parallel")) throw new HostInvalidException("overlap must be one of skip, queue, parallel.");
        if (task.Missed is not ("run-once" or "skip")) throw new HostInvalidException("missed must be one of run-once, skip.");
        if (task.TimeoutMinutes is < 1 or > 10_080) throw new HostInvalidException("timeoutMinutes must be 1 to 10080, or null.");
        if (task.Chain is { } chain && chain.AfterTaskId != old?.Chain?.AfterTaskId)
        {
            if (chain.AfterTaskId == task.Id) throw new HostInvalidException("A task cannot run after itself.");
            var seen = new HashSet<string>(StringComparer.Ordinal) { task.Id };
            for (var upstream = chain.AfterTaskId; ;)
            {
                var row = Catalog.AgentTask(upstream) ?? (upstream == chain.AfterTaskId ? throw new HostInvalidException($"chain.afterTaskId: no task {upstream}.") : null);
                if (row is null || row.Value.Task.Chain is not { } next) break;
                if (!seen.Add(next.AfterTaskId) || next.AfterTaskId == task.Id) throw new HostInvalidException("These chains would form a loop.");
                upstream = next.AfterTaskId;
            }
        }
        return task with { Name = name, Cwd = cwd };
    }

    private (AgentTaskDefinition Task, JsonObject State) RequireTask(string id) =>
        Catalog.AgentTask(id?.Trim() ?? "") ?? throw new HostNotFoundException($"No task {id}.");

    private AgentTaskDefinition Present(AgentTaskDefinition task, JsonObject state) => task with
    {
        NextAt = task.Enabled && task.Schedule is { } schedule ? TaskSchedules.Next(schedule, state["lastSlotAt"]?.GetValue<long>() ?? task.CreatedAt) : null,
        LastRun = Catalog.LastTaskRun(task.Id),
    };

    // ─── Locks, notices and the loop ────────────────────────────────────────

    private async Task EnterTasksAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await taskLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (Volatile.Read(ref disposed) != 0)
        {
            taskLock.Release();
            ThrowIfDisposed();
        }
    }

    private void ExitTasks()
    {
        taskLock.Release();
        while (taskNotices.TryDequeue(out var notice)) notice();
    }

    private AgentTaskRun SaveRun(AgentTaskRun run)
    {
        Catalog.SaveTaskRun(run);
        if (!run.IsTerminal && run.SessionId is { } session) taskRunSessions[run.Id] = session;
        else taskRunSessions.TryRemove(run.Id, out _);
        NoticeRun(run);
        return run;
    }

    private void NoticeRun(AgentTaskRun run) => taskNotices.Enqueue(() =>
    {
        try { Options.OnTaskRunChanged?.Invoke(run); }
        catch (Exception error) { Options.OnReport?.Invoke(run.SessionId, error); }
        Notify(new DeviceChange(DeviceChangeKind.Tasks, run.SessionId) { TaskId = run.TaskId, RunId = run.Id });
    });

    private void NoticeTask(string taskId) => taskNotices.Enqueue(() => Notify(new DeviceChange(DeviceChangeKind.Tasks, null) { TaskId = taskId }));

    private void WakeTasks() => Volatile.Read(ref taskWake).TrySetResult();

    private long Now() => Options.TimeProvider.GetUtcNow().ToUnixTimeMilliseconds();

    private static string DerivedRunId(string taskId, string key) =>
        "r_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(taskId + "\n" + key)))[..24];

    private static Chord.JsonObjectValue? ChordInput(JsonObject? input) =>
        input is null ? null : Chord.JsonValue.Parse(input.ToJsonString()) as Chord.JsonObjectValue;

    private void StartTasks()
    {
        foreach (var run in Catalog.OpenTaskRuns())
            if (run.SessionId is { } session) taskRunSessions[run.Id] = session;
        if (!Options.RunTasks) return;
        taskWakeSubscription = SubscribeChanges(change =>
        {
            if (change.Kind == DeviceChangeKind.Session && change.SessionId is { } session && taskRunSessions.Values.Contains(session, StringComparer.Ordinal)) WakeTasks();
        });
        taskLoop = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(Options.TaskPollInterval, Options.TimeProvider);
                Task<bool>? tick = null;
                while (!taskStop.IsCancellationRequested)
                {
                    Interlocked.Exchange(ref taskWake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                    try { await TickTasksAsync(taskStop.Token).ConfigureAwait(false); }
                    catch (Exception error) when (error is not (OperationCanceledException or ObjectDisposedException)) { Options.OnReport?.Invoke(null, error); }
                    tick ??= timer.WaitForNextTickAsync(taskStop.Token).AsTask();
                    var woken = Volatile.Read(ref taskWake).Task;
                    if (await Task.WhenAny(tick, woken).ConfigureAwait(false) == tick)
                    {
                        if (!await tick.ConfigureAwait(false)) break;
                        tick = null;
                    }
                    else await Task.Delay(TimeSpan.FromMilliseconds(50), taskStop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (taskStop.IsCancellationRequested) { }
        });
    }

    private async Task StopTasksAsync()
    {
        taskStop.Cancel();
        await taskLoop.ConfigureAwait(false);
        taskWakeSubscription?.Dispose();
        await taskLock.WaitAsync().ConfigureAwait(false);
        try { taskWatchers?.Dispose(); }
        finally { taskLock.Release(); }
    }
}
