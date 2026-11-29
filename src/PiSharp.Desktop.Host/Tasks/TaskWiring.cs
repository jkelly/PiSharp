// Decision 0019 (docs/desktop-host-api.md, section 3): the host's Agent Tasks wiring, written against the contract's Hosting API
// (DurableDeviceOptions.RunTasks / PrepareTaskWorkspace / OnTaskRunChanged, DurableDeviceHost.Tasks() / TaskRunForSession). It is
// excluded from compilation (PiSharp.Desktop.Host.csproj) until Agent Tasks merge into PiSharp.Durable.Hosting; it implements the
// DeskTasks seams, which are no-ops without it.
//
// - The host runs tasks (RunTasks = true).
// - PrepareTaskWorkspace makes a task run's workspace: in-place is the task's cwd; worktree-per-run is a new worktree
//   <data>\worktrees\run-<run id> on branchTemplate (default task/{task}-{run}) from baseBranch; reuse-worktree is the worktree
//   <data>\worktrees\task-<task id> on its branch, made once and reused.
// - A task run's session is judged by the task's approval policy instead of Settings › Tools (a WebApproval per-session override whose
//   workspace root never exists, so every writer is judged): auto-allow lets the allow rules through and asks for anything else; ask asks
//   for every writer; deny lets the allow rules through and refuses anything else without waiting for anyone (the approval is denied as
//   soon as it appears). "Always" on a task run's approval grants the rule to the task (every later run), until the host restarts.
// - Approvals of task-run sessions have source {kind: "task-run", agentTaskId, runId}; their threads carry taskRunId and agentTaskId.
// - Every run change is relayed on /v1/desk/events as tasks {taskId, runId}, with fresh threads and status.
//
// Mode names are compared without case or dashes, so the wiring reads them whether Hosting models them as strings ("auto-allow") or enums
// (AutoAllow). An allow rule's command pattern is its prefix followed by " *" (the Workbench ToolAllowRule pattern), or its command.
// status.tasksPaused reads DurableDeviceHost.TasksPaused, which this host's commit added to the contract's Hosting API.
using System.Collections.Concurrent;
using PiSharp.Durable.Hosting;
using PiSharp.WebAgent.Chat;
using PiSharp.WebAgent.Contracts;

namespace PiSharp.Desktop.Host;

internal static partial class DeskTasks
{
    // The grants "Always" gave a task (by task id), until the host restarts.
    private static readonly ConcurrentDictionary<string, IReadOnlyList<ToolAllowRule>> TaskGrants = new(StringComparer.Ordinal);

    private static DurableDeviceHost? device;

    static partial void Configure(Desk desk, ref DurableDeviceOptions options)
    {
        options = options with
        {
            RunTasks = true,
            PrepareTaskWorkspace = (task, run, cancellationToken) => PrepareAsync(desk, task, run, cancellationToken),
            OnTaskRunChanged = run =>
            {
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
                _ = desk.Broker.DecideAsync(sessionId, pending.Request.TaskId,
                    new ApprovalDecision(ApprovalChoice.Deny, "This task's approval policy refuses tool calls outside its allow list."));
        };
    }

    static partial void Override(Desk desk, string sessionId, ref ApprovalOverride? over)
    {
        if (Policy(sessionId) is not { } policy) return;
        var grants = TaskGrants.TryGetValue(policy.TaskId, out var given) ? given : [];
        IReadOnlyList<ToolAllowRule> rules = policy.Mode == "ask" ? [.. grants] : [.. policy.Allow, .. grants];
        over = new ApprovalOverride(ToolApprovalMode.Ask, desk.NoWorkspaceRoot, policy.Cwd) { Grants = rules };
    }

    static partial void Link(Desk desk, string sessionId, ref TaskLink? link)
    {
        if (device?.TaskRunForSession(sessionId) is not { } run) return;
        var task = device.Tasks().FirstOrDefault(candidate => candidate.Id == run.TaskId);
        link = new TaskLink(run.TaskId, run.Id, task?.ProjectId);
    }

    static partial void Always(Desk desk, string sessionId, IReadOnlyList<ToolAllowRule> rules, ref bool handled)
    {
        if (device?.TaskRunForSession(sessionId) is not { } run) return;
        TaskGrants.AddOrUpdate(run.TaskId, _ => [.. rules], (_, current) => [.. current, .. rules.Where(rule => !current.Contains(rule))]);
        handled = true;
    }

    static partial void Paused(Desk desk, ref bool paused) => paused = device?.TasksPaused ?? false;

    private sealed record TaskPolicy(string TaskId, string Mode, IReadOnlyList<ToolAllowRule> Allow, string Cwd);

    private static TaskPolicy? Policy(string sessionId)
    {
        if (device?.TaskRunForSession(sessionId) is not { } run) return null;
        if (device.Tasks().FirstOrDefault(candidate => candidate.Id == run.TaskId) is not { } task) return null;
        var mode = Name(task.Approvals?.Mode) switch
        {
            "autoallow" => "auto-allow",
            "deny" => "deny",
            _ => "ask",
        };
        var allow = (task.Approvals?.Allow ?? []).Where(rule => rule is not null && !string.IsNullOrWhiteSpace(rule.Tool))
            .Select(rule => new ToolAllowRule(rule.Tool, rule.Prefix is { Length: > 0 } prefix ? prefix.Trim() + " *" : null)).ToList();
        return new TaskPolicy(task.Id, mode, allow, run.Cwd ?? task.Cwd);
    }

    private static async Task<TaskWorkspace> PrepareAsync(Desk desk, AgentTaskDefinition task, AgentTaskRun run, CancellationToken cancellationToken)
    {
        switch (Name(task.Workspace?.Mode))
        {
            case "worktreeperrun":
            {
                var template = task.Workspace?.BranchTemplate is { Length: > 0 } given ? given : "task/{task}-{run}";
                var branch = template.Replace("{task}", task.Id, StringComparison.Ordinal).Replace("{run}", run.Id, StringComparison.Ordinal);
                var made = await desk.Worktrees.AddAsync(task.Cwd, "run-" + run.Id, branch, task.Workspace?.BaseBranch, cancellationToken).ConfigureAwait(false);
                return new TaskWorkspace(made.Path, made.Branch);
            }
            case "reuseworktree":
            {
                var branch = task.Workspace?.Branch is { Length: > 0 } named ? named : "task/" + task.Id;
                var reused = await desk.Worktrees.ReuseAsync(task.Cwd, "task-" + task.Id, branch, cancellationToken).ConfigureAwait(false);
                return new TaskWorkspace(reused.Path, reused.Branch);
            }
            default:
                return new TaskWorkspace(task.Cwd, null);
        }
    }

    /// <summary>A mode's name without case or dashes: <c>auto-allow</c> and <c>AutoAllow</c> are both <c>autoallow</c>.</summary>
    private static string Name(object? value) => (value?.ToString() ?? "").Replace("-", "", StringComparison.Ordinal).Replace("_", "", StringComparison.Ordinal)
        .ToLowerInvariant();
}
