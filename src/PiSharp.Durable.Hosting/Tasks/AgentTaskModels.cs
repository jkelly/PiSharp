// PiSharp-only (Decision 0019, P3): the Agent Task records of docs/desktop-host-api.md section 3. A task is agent work that runs on a schedule
// (cron, once, interval), on a trigger (file change, git commit, webhook) or after another task (a chain), unattended. Each run is a normal
// durable session. The records read and write the contract's camelCase JSON; reading checks every field, so a bad body is a 400 with the field
// named, and the catalog stores the same JSON.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiSharp.Durable.Hosting;

/// <summary>What a task runs: a prompt in a new session (<c>prompt</c>) or a registered job (<c>job</c>, with <see cref="HostedSession.RunJobAsync"/>'s
/// admission).</summary>
/// <param name="Kind"><c>prompt</c> or <c>job</c>.</param>
/// <param name="Prompt">The prompt, for <c>prompt</c>. <c>{{task.name}}</c>, <c>{{run.id}}</c>, <c>{{run.started}}</c> and, for a chained run,
/// <c>{{previous.summary}}</c>, <c>{{previous.status}}</c>, <c>{{previous.thread}}</c>, <c>{{previous.files}}</c> and <c>{{previous.diff}}</c> are
/// replaced when the run starts.</param>
/// <param name="JobId">The job, for <c>job</c>.</param>
/// <param name="Input">The job's input, for <c>job</c>.</param>
public sealed record AgentTaskTarget(string Kind, string? Prompt = null, string? JobId = null, JsonObject? Input = null)
{
    /// <summary>A prompt target.</summary>
    public static AgentTaskTarget ForPrompt(string prompt) => new("prompt", prompt);

    /// <summary>A job target.</summary>
    public static AgentTaskTarget ForJob(string jobId, JsonObject? input = null) => new("job", null, jobId, input);

    internal JsonObject ToJson() => Kind == "job"
        ? new JsonObject { ["kind"] = Kind, ["jobId"] = JobId, ["input"] = Input?.DeepClone() ?? new JsonObject() }
        : new JsonObject { ["kind"] = Kind, ["prompt"] = Prompt };

    internal static AgentTaskTarget Read(JsonNode? node)
    {
        var json = TaskJson.Object(node, "target") ?? throw new HostInvalidException("target is required.");
        return TaskJson.Choice(json, "kind", "target.kind", "prompt", "job") switch
        {
            "job" => new("job", null, TaskJson.RequiredString(json, "jobId", "target.jobId"), json["input"] switch
            {
                null => null,
                JsonObject input => (JsonObject)input.DeepClone(),
                _ => throw new HostInvalidException("target.input must be a JSON object."),
            }),
            _ => new("prompt", TaskJson.RequiredString(json, "prompt", "target.prompt") is { Length: <= HostedSession.MaxMessageLength } prompt
                ? prompt : throw new HostInvalidException($"target.prompt must have at most {HostedSession.MaxMessageLength} characters.")),
        };
    }
}

/// <summary>Where a run works.</summary>
/// <param name="Mode"><c>in-place</c> (the task's cwd), <c>worktree-per-run</c> (a new worktree from <paramref name="BaseBranch"/> per run, on
/// a branch named by <paramref name="BranchTemplate"/>) or <c>reuse-worktree</c> (one worktree on <paramref name="Branch"/>). Worktrees are made
/// by <see cref="DurableDeviceOptions.PrepareTaskWorkspace"/>; without it only <c>in-place</c> is accepted.</param>
public sealed record AgentTaskWorkspace(string Mode, string? BaseBranch = null, string? BranchTemplate = null, string? Branch = null)
{
    /// <summary>The default branch template: <c>task/{task}-{run}</c>.</summary>
    public const string DefaultBranchTemplate = "task/{task}-{run}";

    /// <summary>Runs in the task's cwd.</summary>
    public static AgentTaskWorkspace InPlace { get; } = new("in-place");

    internal JsonObject ToJson()
    {
        var json = new JsonObject { ["mode"] = Mode };
        if (BaseBranch is not null) json["baseBranch"] = BaseBranch;
        if (Mode == "worktree-per-run") json["branchTemplate"] = BranchTemplate ?? DefaultBranchTemplate;
        if (Branch is not null) json["branch"] = Branch;
        return json;
    }

    internal static AgentTaskWorkspace Read(JsonNode? node)
    {
        if (node is null) return InPlace;
        var json = TaskJson.Object(node, "workspace")!;
        return TaskJson.Choice(json, "mode", "workspace.mode", "in-place", "worktree-per-run", "reuse-worktree") switch
        {
            "worktree-per-run" => new("worktree-per-run", TaskJson.RequiredString(json, "baseBranch", "workspace.baseBranch").Trim(),
                TaskJson.String(json, "branchTemplate", "workspace.branchTemplate") is { Length: > 0 } template ? template.Trim() : DefaultBranchTemplate),
            "reuse-worktree" => new("reuse-worktree", TaskJson.String(json, "baseBranch", "workspace.baseBranch")?.Trim(), null,
                TaskJson.RequiredString(json, "branch", "workspace.branch").Trim()),
            _ => InPlace,
        };
    }
}

/// <summary>When a task runs by the clock: <c>cron</c> (5 fields in <see cref="TimeZone"/>), <c>once</c> (at <see cref="At"/>) or
/// <c>interval</c> (every <see cref="EveryMinutes"/> from <see cref="AnchorAt"/>).</summary>
public sealed record TaskSchedule(string Kind, string? Expression = null, string? TimeZone = null, long? At = null, int? EveryMinutes = null,
    long? AnchorAt = null)
{
    /// <summary>A cron schedule; <paramref name="timeZone"/> is a Windows or IANA id, or <c>local</c>.</summary>
    public static TaskSchedule Cron(string expression, string timeZone = "local") => new("cron", expression, timeZone);

    /// <summary>One run at <paramref name="at"/> (Unix milliseconds).</summary>
    public static TaskSchedule Once(long at) => new("once", At: at);

    /// <summary>A run every <paramref name="minutes"/>, counted from <paramref name="anchorAt"/> (the creation time when null).</summary>
    public static TaskSchedule Interval(int minutes, long? anchorAt = null) => new("interval", EveryMinutes: minutes, AnchorAt: anchorAt);

    /// <summary>The wire representation.</summary>
    public JsonObject ToJson() => Kind switch
    {
        "cron" => new JsonObject { ["kind"] = Kind, ["expression"] = Expression, ["timeZone"] = TimeZone ?? "local" },
        "once" => new JsonObject { ["kind"] = Kind, ["at"] = At },
        _ => new JsonObject { ["kind"] = Kind, ["everyMinutes"] = EveryMinutes, ["anchorAt"] = AnchorAt },
    };

    /// <summary>Reads and checks a schedule body (<see cref="TaskSchedules.Check"/> checks the expression and time zone).</summary>
    /// <exception cref="HostInvalidException">A field is missing or out of range.</exception>
    public static TaskSchedule? FromJson(JsonNode? node)
    {
        if (node is null) return null;
        var json = TaskJson.Object(node, "schedule")!;
        return TaskJson.Choice(json, "kind", "schedule.kind", "cron", "once", "interval") switch
        {
            "cron" => new("cron", TaskJson.RequiredString(json, "expression", "schedule.expression").Trim(),
                TaskJson.String(json, "timeZone", "schedule.timeZone") is { Length: > 0 } zone ? zone.Trim() : "local"),
            "once" => new("once", At: TaskJson.Long(json, "at", "schedule.at", 0, TaskJson.MaxTime) ?? throw new HostInvalidException("schedule.at is required.")),
            _ => new("interval", EveryMinutes: (int)(TaskJson.Long(json, "everyMinutes", "schedule.everyMinutes", 1, 525_600)
                ?? throw new HostInvalidException("schedule.everyMinutes is required.")), AnchorAt: TaskJson.Long(json, "anchorAt", "schedule.anchorAt", 0, TaskJson.MaxTime)),
        };
    }
}

/// <summary>What else starts a task: <c>file-change</c> (files matching <see cref="Globs"/> under the task's cwd, after <see cref="DebounceSeconds"/>
/// of quiet), <c>git-commit</c> (<see cref="Ref"/> moved, checked every <see cref="PollSeconds"/>) or <c>webhook</c>
/// (<c>POST /v1/tasks/{id}/trigger</c>).</summary>
public sealed record TaskTrigger(string Kind, IReadOnlyList<string>? Globs = null, int? DebounceSeconds = null, string? Ref = null, int? PollSeconds = null)
{
    /// <summary>A file-change trigger.</summary>
    public static TaskTrigger FileChange(IReadOnlyList<string> globs, int debounceSeconds = 30) => new("file-change", globs, debounceSeconds);

    /// <summary>A git-commit trigger.</summary>
    public static TaskTrigger GitCommit(string gitRef, int pollSeconds = 60) => new("git-commit", Ref: gitRef, PollSeconds: pollSeconds);

    /// <summary>A webhook trigger.</summary>
    public static TaskTrigger Webhook { get; } = new("webhook");

    internal JsonObject ToJson() => Kind switch
    {
        "file-change" => new JsonObject
        {
            ["kind"] = Kind, ["globs"] = new JsonArray([.. (Globs ?? []).Select(glob => (JsonNode)glob)]), ["debounceSeconds"] = DebounceSeconds ?? 30,
        },
        "git-commit" => new JsonObject { ["kind"] = Kind, ["ref"] = Ref, ["pollSeconds"] = PollSeconds ?? 60 },
        _ => new JsonObject { ["kind"] = Kind },
    };

    internal static TaskTrigger Read(JsonNode? node, int index)
    {
        var at = $"triggers[{index}]";
        var json = TaskJson.Object(node, at) ?? throw new HostInvalidException($"{at} must be an object.");
        switch (TaskJson.Choice(json, "kind", at + ".kind", "file-change", "git-commit", "webhook"))
        {
            case "file-change":
                var globs = json["globs"] as JsonArray ?? throw new HostInvalidException($"{at}.globs must be an array of globs.");
                if (globs.Count is < 1 or > 20) throw new HostInvalidException($"{at}.globs must have 1 to 20 globs.");
                var read = globs.Select(glob => glob is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim().Replace('\\', '/')
                    : throw new HostInvalidException($"{at}.globs must be strings.")).ToList();
                if (read.Any(glob => glob.Length is 0 or > 300 || glob.StartsWith('/') || Path.IsPathRooted(glob) || glob.Split('/').Contains("..")))
                    throw new HostInvalidException($"{at}.globs must be relative to the task's cwd, without '..'.");
                return new("file-change", read, (int)(TaskJson.Long(json, "debounceSeconds", at + ".debounceSeconds", 1, 3600) ?? 30));
            case "git-commit":
                var gitRef = TaskJson.RequiredString(json, "ref", at + ".ref").Trim();
                if (gitRef.Length is 0 or > 200 || gitRef.Any(char.IsWhiteSpace) || gitRef.StartsWith('-') || gitRef.Contains("..", StringComparison.Ordinal))
                    throw new HostInvalidException($"{at}.ref must be a git ref such as refs/heads/main.");
                return new("git-commit", Ref: gitRef, PollSeconds: (int)(TaskJson.Long(json, "pollSeconds", at + ".pollSeconds", 5, 86_400) ?? 60));
            default:
                return Webhook;
        }
    }
}

/// <summary>Runs a task after another task's run ends: <c>success</c> (it succeeded), <c>failure</c> (it failed) or <c>finished</c> (it
/// succeeded, failed or was cancelled).</summary>
public sealed record TaskChain(string AfterTaskId, string On)
{
    internal JsonObject ToJson() => new() { ["afterTaskId"] = AfterTaskId, ["on"] = On };

    internal static TaskChain? Read(JsonNode? node)
    {
        if (node is null) return null;
        var json = TaskJson.Object(node, "chain")!;
        return new(TaskJson.RequiredString(json, "afterTaskId", "chain.afterTaskId"), TaskJson.Choice(json, "on", "chain.on", "success", "failure", "finished"));
    }

    internal bool Matches(string status) => On switch
    {
        "success" => status == AgentTaskRunStatus.Succeeded,
        "failure" => status == AgentTaskRunStatus.Failed,
        _ => status is AgentTaskRunStatus.Succeeded or AgentTaskRunStatus.Failed or AgentTaskRunStatus.Cancelled,
    };
}

/// <summary>A tool call a task's approval policy names: a tool, and for <c>bash</c> the command prefix it allows (the Workbench <c>ToolAllowRule</c>, whose
/// <c>Command</c> is <see cref="Prefix"/>). JSON <c>{tool, prefix?, exact?}</c>; <c>command</c> is read as another name for <c>prefix</c>.</summary>
public sealed record TaskToolRule(string Tool, string? Prefix = null)
{
    /// <summary>Security review 2026-12-17 (L1): <see cref="Prefix"/> is the whole command, with no arguments after it ("Always" on one
    /// call stores the call's exact command, so it allows that command and nothing longer). JSON <c>exact: true</c>, left out when false.</summary>
    public bool Exact { get; init; }
}

/// <summary>How an unattended run's tool calls are approved. The device stores and exposes it; the host process enforces it through its
/// approval extension (<see cref="DurableDeviceHost.TaskRunForSession"/> finds the run, and its task, of a session).</summary>
/// <param name="Mode"><c>auto-allow</c> (the rules run, any other state-changing call pauses and asks), <c>ask</c> (every writer asks) or
/// <c>deny</c> (the rules run, anything else is refused without asking).</param>
public sealed record TaskApprovalPolicy(string Mode, IReadOnlyList<TaskToolRule> Allow)
{
    /// <summary>Every writer asks.</summary>
    public static TaskApprovalPolicy Ask { get; } = new("ask", []);

    internal JsonObject ToJson() => new()
    {
        ["mode"] = Mode,
        ["allow"] = new JsonArray([.. Allow.Select(rule => (JsonNode)(rule.Prefix is null
            ? new JsonObject { ["tool"] = rule.Tool }
            : rule.Exact ? new JsonObject { ["tool"] = rule.Tool, ["prefix"] = rule.Prefix, ["exact"] = true }
            : new JsonObject { ["tool"] = rule.Tool, ["prefix"] = rule.Prefix }))]),
    };

    internal static TaskApprovalPolicy Read(JsonNode? node)
    {
        if (node is null) return Ask;
        var json = TaskJson.Object(node, "approvals")!;
        var mode = TaskJson.Choice(json, "mode", "approvals.mode", "auto-allow", "ask", "deny");
        var allow = json["allow"] switch
        {
            null => [],
            JsonArray rules when rules.Count <= 100 => rules.Select((rule, index) =>
            {
                var item = TaskJson.Object(rule, $"approvals.allow[{index}]") ?? throw new HostInvalidException($"approvals.allow[{index}] must be an object.");
                var tool = TaskJson.RequiredString(item, "tool", $"approvals.allow[{index}].tool").Trim();
                // "command" (the Workbench ToolAllowRule's name) is accepted for "prefix".
                var command = TaskJson.String(item, "prefix", $"approvals.allow[{index}].prefix") ?? TaskJson.String(item, "command", $"approvals.allow[{index}].command");
                if (tool.Length is 0 or > 100 || command is { Length: > 1000 }) throw new HostInvalidException($"approvals.allow[{index}] is too long or blank.");
                var blank = string.IsNullOrWhiteSpace(command);
                return new TaskToolRule(tool, blank ? null : command!.Trim())
                {
                    Exact = !blank && TaskJson.Bool(item, "exact", $"approvals.allow[{index}].exact") == true,
                };
            }).Distinct().ToList(),
            _ => throw new HostInvalidException("approvals.allow must be an array of at most 100 rules."),
        };
        return new(mode, allow);
    }
}

/// <summary>An Agent Task (docs/desktop-host-api.md section 3). <see cref="NextAt"/> and <see cref="LastRun"/> are filled in by the device
/// when it returns a task.</summary>
public sealed record AgentTaskDefinition
{
    /// <summary>The task's id, <c>t_</c> and 12 hex digits.</summary>
    public required string Id { get; init; }
    /// <summary>Its name, 1 to 100 characters.</summary>
    public required string Name { get; init; }
    /// <summary>Whether its schedule and triggers run; a paused task still runs by hand.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>Bumped by every change.</summary>
    public int Revision { get; init; } = 1;
    /// <summary>Unix milliseconds.</summary>
    public long CreatedAt { get; init; }
    /// <summary>Unix milliseconds.</summary>
    public long UpdatedAt { get; init; }
    /// <summary>What it runs.</summary>
    public required AgentTaskTarget Target { get; init; }
    /// <summary>The working directory (a repository for the worktree modes), absolute.</summary>
    public required string Cwd { get; init; }
    /// <summary>The desktop project it belongs to, if any.</summary>
    public string? ProjectId { get; init; }
    /// <summary>The model of its runs; null is the device's default.</summary>
    public ModelRef? Model { get; init; }
    /// <summary>The thinking level of its runs; null is the device's default.</summary>
    public string? ThinkingLevel { get; init; }
    /// <summary>Where its runs work.</summary>
    public AgentTaskWorkspace Workspace { get; init; } = AgentTaskWorkspace.InPlace;
    /// <summary>Its clock, or null for triggers and chains only.</summary>
    public TaskSchedule? Schedule { get; init; }
    /// <summary>Its triggers.</summary>
    public IReadOnlyList<TaskTrigger> Triggers { get; init; } = [];
    /// <summary>The task it runs after, if any.</summary>
    public TaskChain? Chain { get; init; }
    /// <summary>Its approval policy (enforced by the host process).</summary>
    public TaskApprovalPolicy Approvals { get; init; } = TaskApprovalPolicy.Ask;
    /// <summary>A due run while one is active: <c>skip</c>, <c>queue</c> or <c>parallel</c>.</summary>
    public string Overlap { get; init; } = "skip";
    /// <summary>Slots missed while the device was off: <c>run-once</c> or <c>skip</c>.</summary>
    public string Missed { get; init; } = "run-once";
    /// <summary>A run is aborted and failed after this many minutes; null is no limit.</summary>
    public int? TimeoutMinutes { get; init; } = 60;
    /// <summary>A cost cap per run in US dollars, or null. Stored; the host enforces it (for example through <see cref="DurableDeviceOptions.TaskRunStop"/>).</summary>
    public double? BudgetUsd { get; init; }
    /// <summary>The next time its schedule fires (Unix milliseconds), or null.</summary>
    public long? NextAt { get; init; }
    /// <summary>Its newest run, or null.</summary>
    public AgentTaskRun? LastRun { get; init; }

    /// <summary>Whether it has a trigger of this kind.</summary>
    public bool HasTrigger(string kind) => Triggers.Any(trigger => trigger.Kind == kind);

    /// <summary>The wire representation.</summary>
    public JsonObject ToJson()
    {
        var json = StoredJson();
        json["nextAt"] = NextAt;
        json["lastRun"] = LastRun?.ToJson();
        return json;
    }

    /// <summary>Reads a task from its wire JSON (a <c>POST /v1/tasks</c> body has no id, revision, timestamps or nextAt; they are ignored when
    /// given). Fields the device checks against its state (the cwd, model, job and chain) are checked when it is saved.</summary>
    /// <exception cref="HostInvalidException">A field is missing, of the wrong type or out of range.</exception>
    public static AgentTaskDefinition FromJson(JsonObject json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var name = TaskJson.RequiredString(json, "name", "name").Trim();
        if (name.Length is 0 or > HostNames.MaxLength || name.Any(char.IsControl)) throw new HostInvalidException($"name must have 1 to {HostNames.MaxLength} characters.");
        var triggers = json["triggers"] switch
        {
            null => [],
            JsonArray items when items.Count <= 10 => items.Select(TaskTrigger.Read).ToList(),
            _ => throw new HostInvalidException("triggers must be an array of at most 10 triggers."),
        };
        var cwd = TaskJson.String(json, "cwd", "cwd");
        var model = json["model"] switch
        {
            null => null,
            JsonObject value => new ModelRef(TaskJson.RequiredString(value, "provider", "model.provider"), TaskJson.RequiredString(value, "modelId", "model.modelId")),
            _ => throw new HostInvalidException("model must be {provider, modelId} or null."),
        };
        var budget = json["budgetUsd"] switch
        {
            null => (double?)null,
            JsonValue value when TaskJson.Number(value, out var usd) && double.IsFinite(usd) && usd > 0 && usd <= 1_000_000 => usd,
            _ => throw new HostInvalidException("budgetUsd must be a positive number or null."),
        };
        return new AgentTaskDefinition
        {
            Id = TaskJson.String(json, "id", "id") ?? "",
            Name = name,
            Enabled = TaskJson.Bool(json, "enabled", "enabled") ?? true,
            Revision = (int)(TaskJson.Long(json, "revision", "revision", 1, int.MaxValue) ?? 1),
            CreatedAt = TaskJson.Long(json, "createdAt", "createdAt", 0, TaskJson.MaxTime) ?? 0,
            UpdatedAt = TaskJson.Long(json, "updatedAt", "updatedAt", 0, TaskJson.MaxTime) ?? 0,
            Target = AgentTaskTarget.Read(json["target"]),
            Cwd = string.IsNullOrWhiteSpace(cwd) ? "" : cwd.Trim(),
            ProjectId = TaskJson.String(json, "projectId", "projectId") is { Length: > 0 } project
                ? project.Length <= 200 ? project : throw new HostInvalidException("projectId must have at most 200 characters.") : null,
            Model = model,
            ThinkingLevel = TaskJson.String(json, "thinkingLevel", "thinkingLevel") is { Length: > 0 } level ? HostNames.Thinking(level) : null,
            Workspace = AgentTaskWorkspace.Read(json["workspace"]),
            Schedule = TaskSchedule.FromJson(json["schedule"]),
            Triggers = triggers,
            Chain = TaskChain.Read(json["chain"]),
            Approvals = TaskApprovalPolicy.Read(json["approvals"]),
            Overlap = json["overlap"] is null ? "skip" : TaskJson.Choice(json, "overlap", "overlap", "skip", "queue", "parallel"),
            Missed = json["missed"] is null ? "run-once" : TaskJson.Choice(json, "missed", "missed", "run-once", "skip"),
            TimeoutMinutes = json.ContainsKey("timeoutMinutes") ? (int?)TaskJson.Long(json, "timeoutMinutes", "timeoutMinutes", 1, 10_080) : 60,
            BudgetUsd = budget,
        };
    }

    internal JsonObject StoredJson()
    {
        var json = new JsonObject
        {
            ["id"] = Id, ["name"] = Name, ["enabled"] = Enabled, ["revision"] = Revision, ["createdAt"] = CreatedAt, ["updatedAt"] = UpdatedAt,
            ["target"] = Target.ToJson(), ["cwd"] = Cwd, ["projectId"] = ProjectId,
            ["model"] = Model is null ? null : new JsonObject { ["provider"] = Model.Provider, ["modelId"] = Model.ModelId },
            ["thinkingLevel"] = ThinkingLevel, ["workspace"] = Workspace.ToJson(), ["schedule"] = Schedule?.ToJson(),
            ["triggers"] = new JsonArray([.. Triggers.Select(trigger => (JsonNode)trigger.ToJson())]), ["chain"] = Chain?.ToJson(),
            ["approvals"] = Approvals.ToJson(), ["overlap"] = Overlap, ["missed"] = Missed, ["timeoutMinutes"] = TimeoutMinutes, ["budgetUsd"] = BudgetUsd,
        };
        return json;
    }
}

/// <summary>Why a run started: <c>cron</c>, <c>once</c>, <c>interval</c>, <c>file-change</c> (detail: the changed files), <c>git-commit</c>
/// (detail: the commit), <c>webhook</c>, <c>chain</c> (detail: the upstream run id) or <c>manual</c>.</summary>
public sealed record TaskRunReason(string Kind, string? Detail = null)
{
    /// <summary>The reasons a run can have.</summary>
    public static IReadOnlyList<string> Kinds { get; } = ["cron", "once", "interval", "file-change", "git-commit", "webhook", "chain", "manual"];

    internal JsonObject ToJson() => new() { ["kind"] = Kind, ["detail"] = Detail };

    internal static TaskRunReason Read(JsonNode? node) => node is JsonObject json
        ? new(json["kind"]?.GetValue<string>() ?? "manual", json["detail"] is JsonValue detail && detail.TryGetValue<string>(out var text) ? text : null)
        : new("manual");
}

/// <summary>The statuses of a run.</summary>
public static class AgentTaskRunStatus
{
    /// <summary>Admitted, not started (or waiting for the active run, under <c>overlap: queue</c>).</summary>
    public const string Queued = "queued";
    /// <summary>Its session works.</summary>
    public const string Running = "running";
    /// <summary>An approval or question is open.</summary>
    public const string Waiting = "waiting";
    /// <summary>It answered.</summary>
    public const string Succeeded = "succeeded";
    /// <summary>It failed or timed out.</summary>
    public const string Failed = "failed";
    /// <summary>Someone cancelled it.</summary>
    public const string Cancelled = "cancelled";
    /// <summary>It did not run: a run was active, or its slot was missed under <c>missed: skip</c>.</summary>
    public const string Skipped = "skipped";

    /// <summary>Every status.</summary>
    public static IReadOnlyList<string> All { get; } = [Queued, Running, Waiting, Succeeded, Failed, Cancelled, Skipped];

    /// <summary>Whether a run in this status is over.</summary>
    public static bool IsTerminal(string status) => status is Succeeded or Failed or Cancelled or Skipped;
}

/// <summary>One run of a task (docs/desktop-host-api.md section 3). A slot's run id is derived from (task, revision, slot), and its session is
/// created with <c>SpawnKey = Id</c> and its message sent with <c>RequestId = Id</c>, so a restart never starts or sends a run twice.</summary>
public sealed record AgentTaskRun
{
    /// <summary>The longest summary kept: the last answer, cut to this many characters.</summary>
    public const int MaxSummaryLength = 4000;

    /// <summary>The run's id, <c>r_</c> and 24 hex digits.</summary>
    public required string Id { get; init; }
    /// <summary>Its task.</summary>
    public required string TaskId { get; init; }
    /// <summary>The task's revision when it was admitted.</summary>
    public int TaskRevision { get; init; }
    /// <summary>The task's name when it was admitted.</summary>
    public required string TaskName { get; init; }
    /// <summary>Why it started.</summary>
    public required TaskRunReason Reason { get; init; }
    /// <summary>The schedule slot (Unix milliseconds) of a scheduled run; 0 otherwise.</summary>
    public long Slot { get; init; }
    /// <summary>See <see cref="AgentTaskRunStatus"/>.</summary>
    public string Status { get; init; } = AgentTaskRunStatus.Queued;
    /// <summary>Its session (thread), once started.</summary>
    public string? SessionId { get; init; }
    /// <summary>Its agent in the session.</summary>
    public long? AgentId { get; init; }
    /// <summary>The submission of its prompt.</summary>
    public long? SubmissionId { get; init; }
    /// <summary>The job task of a job run (a PiSharp addition to the contract's run).</summary>
    public long? JobTaskId { get; init; }
    /// <summary>Where it works.</summary>
    public string? Cwd { get; init; }
    /// <summary>Its worktree's branch, if any.</summary>
    public string? Branch { get; init; }
    /// <summary>Unix milliseconds.</summary>
    public long QueuedAt { get; init; }
    /// <summary>Unix milliseconds.</summary>
    public long? StartedAt { get; init; }
    /// <summary>Unix milliseconds.</summary>
    public long? EndedAt { get; init; }
    /// <summary>Its last answer, cut to <see cref="MaxSummaryLength"/> characters.</summary>
    public string? Summary { get; init; }
    /// <summary>Why it failed, was skipped or was cancelled.</summary>
    public string? Error { get; init; }
    /// <summary>What it cost, when the host knows.</summary>
    public double? CostUsd { get; init; }
    /// <summary>The files it changed, when <see cref="DurableDeviceOptions.CollectTaskRunChanges"/> supplies them (<c>{{previous.files}}</c>).</summary>
    public IReadOnlyList<string>? Files { get; init; }
    /// <summary>Its diff, when <see cref="DurableDeviceOptions.CollectTaskRunChanges"/> supplies it (<c>{{previous.diff}}</c>).</summary>
    public string? Diff { get; init; }

    /// <summary>Whether it is over.</summary>
    public bool IsTerminal => AgentTaskRunStatus.IsTerminal(Status);

    /// <summary>The wire representation.</summary>
    public JsonObject ToJson() => new()
    {
        ["id"] = Id, ["taskId"] = TaskId, ["taskRevision"] = TaskRevision, ["taskName"] = TaskName, ["reason"] = Reason.ToJson(), ["slot"] = Slot,
        ["status"] = Status, ["sessionId"] = SessionId, ["agentId"] = AgentId, ["submissionId"] = SubmissionId, ["jobTaskId"] = JobTaskId,
        ["cwd"] = Cwd, ["branch"] = Branch, ["queuedAt"] = QueuedAt, ["startedAt"] = StartedAt, ["endedAt"] = EndedAt, ["summary"] = Summary,
        ["error"] = Error, ["costUsd"] = CostUsd, ["files"] = Files is null ? null : new JsonArray([.. Files.Select(file => (JsonNode)file)]), ["diff"] = Diff,
    };

    internal static AgentTaskRun FromJson(JsonObject json) => new()
    {
        Id = json["id"]!.GetValue<string>(),
        TaskId = json["taskId"]!.GetValue<string>(),
        TaskRevision = json["taskRevision"]?.GetValue<int>() ?? 1,
        TaskName = json["taskName"]?.GetValue<string>() ?? "",
        Reason = TaskRunReason.Read(json["reason"]),
        Slot = json["slot"]?.GetValue<long>() ?? 0,
        Status = json["status"]?.GetValue<string>() ?? AgentTaskRunStatus.Queued,
        SessionId = json["sessionId"]?.GetValue<string>(),
        AgentId = json["agentId"]?.GetValue<long>(),
        SubmissionId = json["submissionId"]?.GetValue<long>(),
        JobTaskId = json["jobTaskId"]?.GetValue<long>(),
        Cwd = json["cwd"]?.GetValue<string>(),
        Branch = json["branch"]?.GetValue<string>(),
        QueuedAt = json["queuedAt"]?.GetValue<long>() ?? 0,
        StartedAt = json["startedAt"]?.GetValue<long>(),
        EndedAt = json["endedAt"]?.GetValue<long>(),
        Summary = json["summary"]?.GetValue<string>(),
        Error = json["error"]?.GetValue<string>(),
        CostUsd = json["costUsd"]?.GetValue<double>(),
        Files = json["files"] is JsonArray files ? [.. files.Select(file => file!.GetValue<string>())] : null,
        Diff = json["diff"]?.GetValue<string>(),
    };
}

/// <summary>A filter of <see cref="DurableDeviceHost.TaskRuns"/>: newest first, at most <see cref="Limit"/> (1 to 500) runs, of one status
/// and one task, queued before <see cref="Before"/> (Unix milliseconds).</summary>
public sealed record TaskRunQuery(int Limit = 50, string? Status = null, string? TaskId = null, long? Before = null);

/// <summary>Where a run works, as <see cref="DurableDeviceOptions.PrepareTaskWorkspace"/> made it.</summary>
/// <param name="Cwd">The run's working directory; it must exist.</param>
/// <param name="Branch">Its branch, if any.</param>
public sealed record TaskWorkspace(string Cwd, string? Branch = null);

/// <summary>What a run changed, as <see cref="DurableDeviceOptions.CollectTaskRunChanges"/> reads it (a chained run's
/// <c>{{previous.files}}</c> and <c>{{previous.diff}}</c>).</summary>
public sealed record TaskRunChanges(IReadOnlyList<string> Files, string? Diff = null);

/// <summary>The next fire times of a schedule and what it means in words.</summary>
/// <param name="Times">Unix milliseconds, ascending.</param>
/// <param name="Description">For example "At 03:00 every day".</param>
public sealed record TaskSchedulePreview(IReadOnlyList<long> Times, string Description);

/// <summary>Reading the contract's JSON with the field named in every error.</summary>
internal static class TaskJson
{
    /// <summary>The latest time a field accepts (year 9999).</summary>
    public const long MaxTime = 253_402_300_799_000;

    public static JsonObject? Object(JsonNode? node, string what) => node switch
    {
        null => null,
        JsonObject json => json,
        _ => throw new HostInvalidException($"{what} must be an object."),
    };

    public static string? String(JsonObject json, string key, string what) => json[key] switch
    {
        null => null,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => throw new HostInvalidException($"{what} must be a string."),
    };

    public static string RequiredString(JsonObject json, string key, string what) =>
        String(json, key, what) is { } text && !string.IsNullOrWhiteSpace(text) ? text : throw new HostInvalidException($"{what} is required.");

    public static string Choice(JsonObject json, string key, string what, params string[] choices) =>
        String(json, key, what) is { } text && choices.Contains(text, StringComparer.Ordinal)
            ? text : throw new HostInvalidException($"{what} must be one of {string.Join(", ", choices)}.");

    public static bool? Bool(JsonObject json, string key, string what) => json[key] switch
    {
        null => null,
        JsonValue value when value.TryGetValue<bool>(out var flag) => flag,
        _ => throw new HostInvalidException($"{what} must be a boolean."),
    };

    public static long? Long(JsonObject json, string key, string what, long minimum, long maximum) => json[key] switch
    {
        null => null,
        JsonValue value when Number(value, out var number) && number == Math.Floor(number) && number >= minimum && number <= maximum => (long)number,
        _ => throw new HostInvalidException($"{what} must be an integer from {minimum.ToString(CultureInfo.InvariantCulture)} to {maximum.ToString(CultureInfo.InvariantCulture)}."),
    };

    public static JsonObject Parse(string text) => JsonNode.Parse(text) as JsonObject ?? throw new JsonException("Not a JSON object.");

    /// <summary>A JSON number, parsed or built in memory from any .NET number type.</summary>
    public static bool Number(JsonValue value, out double number)
    {
        number = 0;
        return value.GetValueKind() == JsonValueKind.Number &&
            double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }
}
