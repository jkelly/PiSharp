// PiSharp-only (Decision 0019, P3): starting and watching Agent Task runs. A run is a normal durable session (a thread the desktop app can
// open), created with SpawnKey = run id; a prompt is sent to its Main with RequestId = run id, and a job is started with the run id as its
// idempotency key. Every step is therefore safe to repeat: a run left half-started by a crash is started again on the next pass and finds its
// session, message or job, and a run left running or waiting is watched again. The watch reads the submission (or job run): an answer
// succeeds, no answer fails, an open question or approval is "waiting", and a run past its timeout (or one the host stops through
// TaskRunStop, such as a spent budget) is aborted and failed. An ended run records its cost (TaskRunCost) and admits the tasks chained after it.
using System.Globalization;
using System.Text.RegularExpressions;
using PiSharp.Durable.Chord;

namespace PiSharp.Durable.Hosting;

public sealed partial class DurableDeviceHost
{
    /// <summary>The longest diff a run keeps.</summary>
    private const int MaxRunDiffLength = 100_000;

    // Starts (or resumes starting) a run: its workspace, its session, then its message or job.
    private async Task<AgentTaskRun> LaunchAsync(AgentTaskDefinition task, AgentTaskRun run, CancellationToken cancellationToken)
    {
        try
        {
            var cwd = run.Cwd;
            var branch = run.Branch;
            if (cwd is null)
            {
                if (task.Workspace.Mode == "in-place") cwd = ResolveDirectory(task.Cwd);
                else
                {
                    var prepare = Options.PrepareTaskWorkspace ?? throw new HostInvalidException($"{Info.Name} cannot make worktrees for tasks.");
                    var workspace = await prepare(task, run, cancellationToken).ConfigureAwait(false)
                        ?? throw new HostInvalidException("The task workspace hook returned no workspace.");
                    cwd = ResolveDirectory(workspace.Cwd);
                    branch = workspace.Branch;
                }
            }
            run = SaveRun(run with { Status = AgentTaskRunStatus.Running, StartedAt = run.StartedAt ?? Now(), Cwd = cwd, Branch = branch });
            var session = await CreateSessionAsync(new SessionCreateRequest
            {
                Cwd = cwd,
                Name = task.Name,
                Model = task.Model,
                ThinkingLevel = task.ThinkingLevel,
                SpawnKey = run.Id,
            }, cancellationToken).ConfigureAwait(false);
            if (run.SessionId != session.Id) run = SaveRun(run with { SessionId = session.Id, AgentId = ConversationId.Root.Value });
            var agent = run.AgentId ?? ConversationId.Root.Value;
            if (task.Target.Kind == "job")
            {
                var started = await session.StartExecutionAsync(agent, task.Target.JobId!, ChordInput(task.Target.Input), null, run.Id, cancellationToken)
                    .ConfigureAwait(false);
                return SaveRun(run with { JobTaskId = started.TaskId.Value });
            }
            var sent = await session.SendAsync(agent, new SendRequest(Prompt(task, run), run.Id), cancellationToken).ConfigureAwait(false);
            return SaveRun(run with { SubmissionId = sent.SubmissionId.Value });
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (error is ObjectDisposedException) throw;
            return await FinishRunAsync(task, run, AgentTaskRunStatus.Failed, null, "The run could not start: " + error.Message, cancellationToken).ConfigureAwait(false);
        }
    }

    // Checks one running or waiting run.
    private async Task MonitorRunAsync(AgentTaskRun run, CancellationToken cancellationToken)
    {
        var task = Catalog.AgentTask(run.TaskId)?.Task;
        var job = run.JobTaskId is not null || task?.Target.Kind == "job";
        if (run.SessionId is null || (job ? run.JobTaskId is null : run.SubmissionId is null))
        {
            if (task is null) await FinishRunAsync(null, run, AgentTaskRunStatus.Failed, null, "The task was deleted before its run started.", cancellationToken).ConfigureAwait(false);
            else await LaunchAsync(task, run, cancellationToken).ConfigureAwait(false);
            return;
        }
        var session = Sessions.FirstOrDefault(item => item.Id == run.SessionId);
        if (session is null)
        {
            await FinishRunAsync(task, run, AgentTaskRunStatus.Failed, null, "The run's session was deleted.", cancellationToken).ConfigureAwait(false);
            return;
        }
        if (!session.IsAvailable) return;
        // The host stops the run (its budget is spent): before the answer is read, so the reason wins over a late answer.
        if (Options.TaskRunStop?.Invoke(run) is { Length: > 0 } stop)
        {
            await StopRunAsync(run, cancellationToken).ConfigureAwait(false);
            await FinishRunAsync(task, run, AgentTaskRunStatus.Failed, null, stop, cancellationToken).ConfigureAwait(false);
            return;
        }
        var agent = run.AgentId ?? ConversationId.Root.Value;
        string status;
        if (job)
        {
            var item = (await session.JobRunsAsync(agent, cancellationToken).ConfigureAwait(false)).OfType<JsonObjectValue>()
                .FirstOrDefault(candidate => Hosting.Jobs.Long(candidate, "id") == run.JobTaskId);
            var state = item is null ? null : Hosting.Jobs.String(item, "status");
            switch (state)
            {
                case "completed":
                    await FinishRunAsync(task, run, AgentTaskRunStatus.Succeeded, JobSummary(item!), null, cancellationToken).ConfigureAwait(false);
                    return;
                case "failed" or "aborted" or "declined" or "expired":
                    await FinishRunAsync(task, run, AgentTaskRunStatus.Failed, JobSummary(item!), Hosting.Jobs.String(item!, "error") ?? "The job was " + state + ".",
                        cancellationToken).ConfigureAwait(false);
                    return;
            }
            status = state == "waiting" || Options.IsTaskRunWaiting?.Invoke(run) == true ? AgentTaskRunStatus.Waiting : AgentTaskRunStatus.Running;
        }
        else
        {
            var result = await session.SubmissionAsync(run.SubmissionId!.Value, null, cancellationToken).ConfigureAwait(false);
            if (result.Status == SendStatus.Done)
            {
                await FinishRunAsync(task, run, AgentTaskRunStatus.Succeeded, result.AnswerText, null, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (result.Status == SendStatus.Unanswered)
            {
                await FinishRunAsync(task, run, AgentTaskRunStatus.Failed, null, result.Reason ?? "The run ended without an answer.", cancellationToken).ConfigureAwait(false);
                return;
            }
            var waiting = (await session.PendingInteractionsAsync(agent, cancellationToken).ConfigureAwait(false)).Count > 0 || Options.IsTaskRunWaiting?.Invoke(run) == true;
            status = waiting ? AgentTaskRunStatus.Waiting : AgentTaskRunStatus.Running;
        }
        // An answer wins over the timeout, even a late one; a run still working past it is aborted.
        if (task?.TimeoutMinutes is { } minutes && run.StartedAt is { } started && Now() - started >= minutes * 60_000L)
        {
            await StopRunAsync(run, cancellationToken).ConfigureAwait(false);
            await FinishRunAsync(task, run, AgentTaskRunStatus.Failed, null, "timed out", cancellationToken).ConfigureAwait(false);
            return;
        }
        if (status != run.Status) SaveRun(run with { Status = status });
    }

    // Aborts a started run's work: the prompt's agent (background too), or the job.
    private async Task StopRunAsync(AgentTaskRun run, CancellationToken cancellationToken)
    {
        if (run.SessionId is null || Sessions.FirstOrDefault(item => item.Id == run.SessionId) is not { IsAvailable: true } session) return;
        try
        {
            if (run.JobTaskId is { } jobTask) await session.AbortTaskAsync(jobTask, cancellationToken).ConfigureAwait(false);
            else await session.AbortAsync(run.AgentId ?? ConversationId.Root.Value, background: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Options.OnReport?.Invoke(run.SessionId, error);
        }
    }

    // Ends a run, records what it changed, and admits the tasks chained after it.
    private async Task<AgentTaskRun> FinishRunAsync(AgentTaskDefinition? task, AgentTaskRun run, string status, string? summary, string? error,
        CancellationToken cancellationToken)
    {
        TaskRunChanges? changes = null;
        if (Options.CollectTaskRunChanges is { } collect && run.StartedAt is not null)
        {
            try { changes = await collect(task, run with { Status = status }, cancellationToken).ConfigureAwait(false); }
            catch (Exception failure) when (failure is not OperationCanceledException) { Options.OnReport?.Invoke(run.SessionId, failure); }
        }
        var cost = run.CostUsd;
        if (Options.TaskRunCost is { } price && run.StartedAt is not null)
        {
            try { cost = price(run with { Status = status }) ?? cost; }
            catch (Exception failure) when (failure is not OperationCanceledException) { Options.OnReport?.Invoke(run.SessionId, failure); }
        }
        var ended = SaveRun(run with
        {
            Status = status,
            CostUsd = cost,
            EndedAt = Now(),
            Summary = summary is { Length: > AgentTaskRun.MaxSummaryLength } ? summary[..AgentTaskRun.MaxSummaryLength] : summary,
            Error = error,
            Files = changes?.Files is { } files ? [.. files.Take(1000)] : run.Files,
            Diff = changes?.Diff is { Length: > MaxRunDiffLength } diff ? diff[..MaxRunDiffLength] : changes?.Diff ?? run.Diff,
        });
        if (ended.StartedAt is not null && !Catalog.TasksPaused())
        {
            foreach (var (next, _) in Catalog.AgentTasks().Where(row => row.Task.Enabled && row.Task.Chain is { } chain && chain.AfterTaskId == ended.TaskId &&
                chain.Matches(ended.Status)))
                Admit(next, new TaskRunReason("chain", ended.Id), 0, DerivedRunId(next.Id, "chain:" + ended.Id));
        }
        return ended;
    }

    private static string? JobSummary(JsonObjectValue run) =>
        Hosting.Jobs.Items(run, "phases").OfType<JsonObjectValue>().Select(phase => Hosting.Jobs.String(phase, "summary")).LastOrDefault(summary => summary is { Length: > 0 });

    // The prompt of a run, with its placeholders replaced.
    private string Prompt(AgentTaskDefinition task, AgentTaskRun run)
    {
        var previous = run.Reason is { Kind: "chain", Detail: { } upstream } ? Catalog.TaskRun(upstream) : null;
        var started = DateTimeOffset.FromUnixTimeMilliseconds(run.StartedAt ?? Now()).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var text = Placeholder().Replace(task.Target.Prompt ?? "", match => match.Groups[1].Value switch
        {
            "task.name" => task.Name,
            "run.id" => run.Id,
            "run.started" => started,
            "previous.summary" => previous?.Summary ?? "",
            "previous.status" => previous?.Status ?? "",
            "previous.thread" => previous?.SessionId ?? "",
            "previous.files" => string.Join('\n', previous?.Files ?? []),
            "previous.diff" => previous?.Diff ?? "",
            _ => match.Value,
        });
        return text.Length > HostedSession.MaxMessageLength ? text[..HostedSession.MaxMessageLength] : text;
    }

    [GeneratedRegex(@"\{\{\s*([a-z]+\.[a-z]+)\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();
}
