// Decision 0019 (docs/desktop-host-api.md, section 3): the host's Agent Tasks wiring. It implements the DeskTasks seams against
// PiSharp.Durable.Hosting's Agent Tasks (DurableDeviceOptions' task hooks, DurableDeviceHost.AgentTask / TaskRunForSession / UpdateTaskAsync).
//
// - The host runs tasks (RunTasks = true); PISHARP_DESKTOP_TASK_POLL_MS (tests) shortens the scheduler's poll (15 s).
// - PrepareTaskWorkspace makes a task run's workspace: worktree-per-run is a new worktree <data>\worktrees\run-<run id> on branchTemplate
//   (default task/{task}-{run}, {task} and {run} replaced) from baseBranch; reuse-worktree is the worktree <data>\worktrees\task-<task id> on
//   its branch (default task/<task id>), made once and reused. A run started again after a crash finds its worktree folder.
// - CollectTaskRunChanges reads what a run changed in its cwd since it started (Worktrees.ChangesAsync: `git diff <start>` plus untracked
//   files). The start is the worktree's HEAD when it was prepared, or the cwd's HEAD at the run's first model request (in place, before any
//   tool ran); after a host restart, the base branch's commit (worktree-per-run) or HEAD. A cwd that is not a git work tree records nothing.
// - IsTaskRunWaiting: an approval of the run's session waits in the broker.
// - While a run is active (queued, running or waiting), its session is judged by its task's approval policy instead of Settings › Tools (a
//   WebApproval per-session override in Ask mode whose workspace root never exists, so every writer is judged): auto-allow lets the allow
//   rules through and asks for anything else; ask asks for every writer (the allow list is not used); deny lets the allow rules through and
//   refuses anything else without waiting for anyone (the approval is denied as soon as it appears). A rule's prefix matches that command and
//   any arguments after it (the Workbench pattern "<prefix> *", the prefix's stars literal); an exact rule (exact: true) matches that command
//   alone; a rule without a prefix allows the whole tool.
// - Approvals of an active run have source {kind: "task-run", agentTaskId, runId}. "Always" on one adds the approved call to the task's
//   allow list (UpdateTaskAsync, so every later run has it; a command becomes an exact rule of that command, security review 2026-12-17
//   L1); on an ask task, whose list is not used, it grants the call to this run's thread only. Threads of run sessions carry taskRunId and agentTaskId (and the task's
//   projectId) after the run ends too; after it ends, the thread is judged as any other thread.
// - budgetUsd: TaskBudget counts each run's model spend and stops the run at its cap (TaskRunStop: "budget reached"); it is also the run's
//   costUsd (TaskRunCost).
// - Every run change is relayed on /v1/desk/events as tasks {taskId, runId}, with fresh threads and status (task changes come from the
//   device change feed, Desk.WatchAsync).
using System.Collections.Concurrent;
using PiSharp.Durable;
using PiSharp.Durable.Hosting;
using PiSharp.WebAgent.AgentCompare.Workspaces;
using PiSharp.WebAgent.Chat;
using PiSharp.WebAgent.Contracts;

namespace PiSharp.Desktop.Host;

internal static partial class DeskTasks
{
    /// <summary>The variable that shortens the task scheduler's poll, in milliseconds (tests).</summary>
    public const string PollVariable = "PISHARP_DESKTOP_TASK_POLL_MS";

    // Where each run started (run id → commit), for its changes.
    private static readonly ConcurrentDictionary<string, string> Starts = new(StringComparer.Ordinal);

    private static DurableDeviceHost? device;
    private static TaskBudget? budget;

    static partial void Models(Desk desk, ref IDurableModels models)
    {
        budget = new TaskBudget(models, Budget, (sessionId, cancellationToken) => RecordStartAsync(desk, sessionId, cancellationToken));
        models = budget;
    }

    static partial void Configure(Desk desk, ref DurableDeviceOptions options)
    {
        var poll = Environment.GetEnvironmentVariable(PollVariable) is { Length: > 0 } text &&
            int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ms) && ms is >= 10 and <= 600_000
            ? TimeSpan.FromMilliseconds(ms) : options.TaskPollInterval;
        options = options with
        {
            RunTasks = true,
            TaskPollInterval = poll,
            PrepareTaskWorkspace = (task, run, cancellationToken) => PrepareAsync(desk, task, run, cancellationToken),
            CollectTaskRunChanges = (task, run, cancellationToken) => CollectAsync(desk, task, run, cancellationToken),
            IsTaskRunWaiting = run => run.SessionId is { } session && desk.Broker.Pending(session).Count > 0,
            TaskRunStop = run => budget?.Stop(run.SessionId),
            TaskRunCost = run => budget?.Spent(run.SessionId),
            OnTaskRunChanged = run =>
            {
                if (run.IsTerminal) Starts.TryRemove(run.Id, out _);
                desk.Events.Publish(new DeskSignal(DeskEventKinds.Tasks, new System.Text.Json.Nodes.JsonObject { ["taskId"] = run.TaskId, ["runId"] = run.Id }));
                desk.Events.Signal(DeskEventKinds.Threads, DeskEventKinds.Status);
            },
        };
    }

    static partial void Attach(Desk desk, DurableDeviceHost host)
    {
        device = host;
        // Deny mode: a writer the allow rules don't cover is refused at once, without waiting for anyone.
        desk.Broker.Changed += sessionId =>
        {
            if (Policy(sessionId) is not { Mode: "deny" }) return;
            foreach (var pending in desk.Broker.Pending(sessionId))
                _ = Task.Run(() => desk.Broker.DecideAsync(sessionId, pending.Request.TaskId,
                    new ApprovalDecision(ApprovalChoice.Deny, "This task's approval policy refuses tool calls outside its allow list.")));
        };
    }

    static partial void Detach(Desk desk)
    {
        device = null;
        Starts.Clear();
    }

    static partial void Override(Desk desk, string sessionId, ref ApprovalOverride? over)
    {
        if (Policy(sessionId) is not { } policy) return;
        over = new ApprovalOverride(ToolApprovalMode.Ask, desk.NoWorkspaceRoot, policy.Cwd) { Grants = policy.Mode == "ask" ? [] : policy.Allow };
    }

    static partial void Link(Desk desk, string sessionId, ref TaskLink? link)
    {
        if (RunOf(sessionId) is not { } run) return;
        link = new TaskLink(run.TaskId, run.Id, TaskOf(run.TaskId)?.ProjectId);
    }

    static partial void Active(Desk desk, string sessionId, ref TaskLink? link)
    {
        if (RunOf(sessionId) is not { IsTerminal: false } run) return;
        link = new TaskLink(run.TaskId, run.Id, TaskOf(run.TaskId)?.ProjectId);
    }

    static partial void Always(Desk desk, string sessionId, IReadOnlyList<ToolAllowRule> rules, ref Task<bool>? handled)
    {
        if (RunOf(sessionId) is not { IsTerminal: false } run || TaskOf(run.TaskId) is not { } task || task.Approvals.Mode == "ask") return;
        handled = AddRulesAsync(task, rules);
    }

    static partial void Paused(Desk desk, ref bool paused)
    {
        try { paused = device?.TasksPaused ?? false; }
        catch (ObjectDisposedException) { paused = false; }
    }

    private sealed record TaskPolicy(string Mode, IReadOnlyList<ToolAllowRule> Allow, string Cwd);

    private static AgentTaskRun? RunOf(string sessionId)
    {
        try { return device?.TaskRunForSession(sessionId); }
        catch (ObjectDisposedException) { return null; }
    }

    private static AgentTaskDefinition? TaskOf(string taskId)
    {
        try { return device?.AgentTask(taskId); }
        catch (ObjectDisposedException) { return null; }
    }

    private static double? Budget(string sessionId) =>
        RunOf(sessionId) is { IsTerminal: false } run && TaskOf(run.TaskId) is { BudgetUsd: { } cap } ? cap : null;

    private static TaskPolicy? Policy(string sessionId)
    {
        if (RunOf(sessionId) is not { IsTerminal: false } run || TaskOf(run.TaskId) is not { } task) return null;
        var mode = task.Approvals.Mode is "auto-allow" or "deny" ? task.Approvals.Mode : "ask";
        return new TaskPolicy(mode, [.. task.Approvals.Allow.Select(ToAllowRule)], run.Cwd ?? task.Cwd);
    }

    /// <summary>A task's allow rule as a Workbench rule: the prefix's command with any arguments after it, or (an exact rule) that command
    /// alone.</summary>
    private static ToolAllowRule ToAllowRule(TaskToolRule rule) =>
        new(rule.Tool, rule.Prefix is { Length: > 0 } prefix
            ? ToolAllowList.ExactPattern(prefix.Trim()) + (rule.Exact ? "" : " *")
            : null);

    /// <summary>A rule "Always" made (an exact command, its stars written <c>\*</c>, or a whole tool) as a task rule. Security review
    /// 2026-12-17 (L1): it stays exact. It was stored as a prefix, so "Always" on <c>rm -rf build</c> let later runs run
    /// <c>rm -rf build /</c> without asking.</summary>
    private static TaskToolRule ToTaskRule(ToolAllowRule rule) => rule.Command is { Length: > 0 } command
        ? new TaskToolRule(rule.Tool, command.Replace(@"\*", "*", StringComparison.Ordinal)) { Exact = true }
        : new TaskToolRule(rule.Tool);

    private static async Task<bool> AddRulesAsync(AgentTaskDefinition task, IReadOnlyList<ToolAllowRule> rules)
    {
        if (device is not { } host) return false;
        var added = rules.Select(ToTaskRule).Where(rule => !task.Approvals.Allow.Contains(rule)).Distinct().ToList();
        if (added.Count > 0)
            await host.UpdateTaskAsync(task with { Approvals = task.Approvals with { Allow = [.. task.Approvals.Allow, .. added] } }).ConfigureAwait(false);
        return true;
    }

    // The start of an in-place run: the cwd's HEAD at its first model request, before any tool ran.
    private static async Task RecordStartAsync(Desk desk, string sessionId, CancellationToken cancellationToken)
    {
        if (RunOf(sessionId) is not { IsTerminal: false, Cwd: { } cwd } run || Starts.ContainsKey(run.Id)) return;
        if (await desk.Worktrees.CommitAsync(cwd, cancellationToken: cancellationToken).ConfigureAwait(false) is { } head) Starts.TryAdd(run.Id, head);
    }

    private static async Task<TaskWorkspace> PrepareAsync(Desk desk, AgentTaskDefinition task, AgentTaskRun run, CancellationToken cancellationToken)
    {
        WorktreeInfo made;
        try
        {
            switch (task.Workspace.Mode)
            {
                case "worktree-per-run":
                {
                    var template = task.Workspace.BranchTemplate is { Length: > 0 } given ? given : "task/{task}-{run}";
                    var branch = template.Replace("{task}", task.Id, StringComparison.Ordinal).Replace("{run}", run.Id, StringComparison.Ordinal);
                    var name = "run-" + run.Id;
                    var existing = Path.Join(desk.Worktrees.Root, name);
                    // Started again after a crash between making the worktree and saving the run.
                    made = Directory.Exists(existing) ? new WorktreeInfo(existing, branch, task.Workspace.BaseBranch ?? "HEAD")
                        : await desk.Worktrees.AddAsync(task.Cwd, name, branch, task.Workspace.BaseBranch, cancellationToken).ConfigureAwait(false);
                    break;
                }
                case "reuse-worktree":
                {
                    var branch = task.Workspace.Branch is { Length: > 0 } named ? named : "task/" + task.Id;
                    made = await desk.Worktrees.ReuseAsync(task.Cwd, "task-" + task.Id, branch, cancellationToken).ConfigureAwait(false);
                    break;
                }
                default:
                    return new TaskWorkspace(task.Cwd, null);
            }
        }
        catch (WorkspaceException error)
        {
            throw new HostInvalidException(error.Message);
        }
        if (await desk.Worktrees.CommitAsync(made.Path, cancellationToken: cancellationToken).ConfigureAwait(false) is { } head) Starts[run.Id] = head;
        return new TaskWorkspace(made.Path, made.Branch);
    }

    private static async Task<TaskRunChanges?> CollectAsync(Desk desk, AgentTaskDefinition? task, AgentTaskRun run, CancellationToken cancellationToken)
    {
        if (run.Cwd is not { } cwd || !Directory.Exists(cwd)) return null;
        if (!Starts.TryRemove(run.Id, out var start))
        {
            start = task?.Workspace is { Mode: "worktree-per-run", BaseBranch: { Length: > 0 } baseBranch }
                ? await desk.Worktrees.CommitAsync(cwd, baseBranch, cancellationToken).ConfigureAwait(false) : null;
            start ??= await desk.Worktrees.CommitAsync(cwd, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        if (start is null) return null;
        return await desk.Worktrees.ChangesAsync(cwd, start, cancellationToken: cancellationToken).ConfigureAwait(false) is { } changes
            ? new TaskRunChanges(changes.Files, changes.Diff) : null;
    }
}
