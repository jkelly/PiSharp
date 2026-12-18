// Decision 0019 (PiSharp Desktop, P8): the task editor of pages/task-edit.html, for a new task and an existing one. What (name, a prompt with
// {{…}} variables or a job id and its JSON input, project → cwd, provider → model, thinking), Where (in place, a worktree per run, one reused
// worktree), When (none, cron with presets and a time zone, once, interval, with the next 5 fire times and the description from
// POST /v1/tasks/preview, debounced; and the file-change, git-commit and webhook triggers, with a task-scoped trigger token shown once), After
// (the task this one runs after, on success, failure or either), Guardrails (approval mode and its allow rules, overlap, missed slots,
// timeout, budget). Save is POST /v1/tasks for a new task and PATCH /v1/tasks/{id} for an existing one; leaving with unsaved changes asks.
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Tasks;

/// <summary>A preview fire time: "Sun Nov 29" and "03:00".</summary>
public sealed record PreviewTime(string Day, string Clock);

/// <summary>An approval allow rule: a tool and, for a shell, a command prefix (or, <see cref="Exact"/>, the whole command).</summary>
public sealed record TaskRuleRow(string Tool, string? Prefix, bool Exact = false)
{
    public string Label => Prefix is { Length: > 0 } prefix ? (Tool is "bash" ? prefix : $"{Tool}: {prefix}") + (Exact ? " (exactly)" : "") : Tool;
}

/// <summary>A <c>{{…}}</c> variable a prompt can use.</summary>
public sealed record PromptVariable(string Name, string Meaning);

/// <summary>The task editor.</summary>
public sealed partial class TaskEditorViewModel : ObservableObject
{
    private static readonly HashSet<string> ScheduleFields = new(StringComparer.Ordinal)
    {
        nameof(ScheduleKind), nameof(CronExpression), nameof(TimeZone), nameof(OnceDate), nameof(OnceTime), nameof(IntervalEvery), nameof(IntervalUnit),
    };

    private readonly AppServices services;
    private readonly ITaskNavigation navigation;
    private readonly bool loading;
    private string baseline = "";
    private string preferredThinking = "medium";
    private bool syncingThinking;
    private CancellationTokenSource? previewCancel;

    public TaskEditorViewModel(AppServices services, ITaskNavigation navigation, AgentTaskInfo? task, IReadOnlyList<AgentTaskInfo> tasks)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(tasks);
        this.services = services;
        this.navigation = navigation;
        loading = true;
        Projects = navigation.Projects;
        ChainTasks = [new Choice("", "Nothing"), .. tasks.Where(each => each.Id is not null && each.Id != task?.Id).Select(each => new Choice(each.Id!, each.Name))];
        TimeZones = Zones(task?.Schedule?.TimeZone);
        timeZone = TimeZones[0];
        intervalUnit = IntervalUnits[1];
        thinkingChoices = Choices.Thinking;
        thinking = Choices.ThinkingOf("medium");
        chainAfter = ChainTasks[0];
        chainOn = ChainOnChoices[0];
        Picker.Load(navigation.Catalog, null, includeExternalHarnesses: false);
        Load(task);
        Picker.PropertyChanged += (_, e) =>
        {
            if (!loading && e.PropertyName == nameof(ModelPicker.Model))
                SyncThinkingChoices(preserveCurrent: false);
        };
        loading = false;
        baseline = Json().ToJsonString();
        PropertyChanged += OnAnyChange;
        Globs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasGlobs));
        SchedulePreview();
        computerMode = ComputerModeOptions[0];
        InitialComputerLoad = LoadComputerAsync();
    }

    // ---- what ----

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsNew), nameof(Title), nameof(WebhookUrl), nameof(CurlExample))] private string? taskId;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Title))] private string name = "";
    [ObservableProperty] private bool enabled = true;
    /// <summary><c>prompt</c> or <c>job</c>.</summary>
    [ObservableProperty] private string targetKind = "prompt";
    [ObservableProperty] private string prompt = "";
    [ObservableProperty] private string jobId = "";
    [ObservableProperty] private string jobInput = "{}";

    public bool IsNew => TaskId is null;
    public string Title => IsNew ? "New task" : Name.Length > 0 ? Name : TaskId!;
    public long? CreatedAt { get; private set; }
    public long? UpdatedAt { get; private set; }
    public long? NextAt { get; private set; }

    public IReadOnlyList<DeskProject> Projects { get; }
    [ObservableProperty] private DeskProject? project;
    [ObservableProperty] private string cwd = "";

    public ModelPicker Picker { get; } = new();
    /// <summary>Updates the model picker when accounts or custom providers change, preserving the task's current selection.</summary>
    public void RefreshCatalog(DeskModelCatalog catalog)
    {
        Picker.Reload(catalog, includeExternalHarnesses: false);
        SyncThinkingChoices(preserveCurrent: true);
    }

    [ObservableProperty] private IReadOnlyList<Choice> thinkingChoices;
    [ObservableProperty] private Choice thinking;

    partial void OnThinkingChanged(Choice value)
    {
        if (!loading && !syncingThinking && value is not null) preferredThinking = value.Value;
    }

    private void SyncThinkingChoices(bool preserveCurrent)
    {
        var next = Choices.ThinkingFor(Picker.Model);
        Choice target;
        if (preserveCurrent)
        {
            target = Choices.ThinkingOf(preferredThinking);
            if (!next.Any(c => string.Equals(c.Value, target.Value, StringComparison.Ordinal)))
            {
                var merged = new List<Choice>(next.Count + 1);
                var inserted = false;
                var targetIndex = -1;
                for (var i = 0; i < Choices.Thinking.Count; i++)
                    if (string.Equals(Choices.Thinking[i].Value, target.Value, StringComparison.Ordinal)) { targetIndex = i; break; }
                foreach (var item in next)
                {
                    if (!inserted && targetIndex >= 0)
                    {
                        var itemIndex = -1;
                        for (var i = 0; i < Choices.Thinking.Count; i++)
                            if (string.Equals(Choices.Thinking[i].Value, item.Value, StringComparison.Ordinal)) { itemIndex = i; break; }
                        if (itemIndex > targetIndex) { merged.Add(target); inserted = true; }
                    }
                    merged.Add(item);
                }
                if (!inserted) merged.Add(target);
                next = merged;
            }
        }
        else
        {
            target = Choices.ClampThinking(preferredThinking, next);
        }
        syncingThinking = true;
        try
        {
            ThinkingChoices = next;
            Thinking = target;
        }
        finally { syncingThinking = false; }
    }

    public IReadOnlyList<PromptVariable> Variables { get; } =
    [
        new("{{task.name}}", "This task's name"), new("{{run.id}}", "The run's id"), new("{{run.started}}", "When the run started"),
    ];

    // ---- where ----

    /// <summary><c>in-place</c>, <c>worktree-per-run</c> or <c>reuse-worktree</c>.</summary>
    [ObservableProperty] private string workspaceMode = "in-place";
    [ObservableProperty] private string baseBranch = "";
    [ObservableProperty] private string branchTemplate = "task/{task}-{run}";
    [ObservableProperty] private string reuseBranch = "";

    // ---- when ----

    /// <summary><c>none</c>, <c>cron</c>, <c>once</c> or <c>interval</c>.</summary>
    [ObservableProperty] private string scheduleKind = "cron";
    [ObservableProperty] private string cronExpression = "0 3 * * *";
    public IReadOnlyList<Choice> TimeZones { get; }
    [ObservableProperty] private Choice timeZone;
    [ObservableProperty] private DateTime? onceDate = DateTime.Today.AddDays(1);
    [ObservableProperty] private string onceTime = "09:00";
    [ObservableProperty] private string intervalEvery = "6";
    public IReadOnlyList<Choice> IntervalUnits { get; } = [new("1", "minutes"), new("60", "hours"), new("1440", "days")];
    [ObservableProperty] private Choice intervalUnit;

    public IReadOnlyList<Choice> CronPresets { get; } =
    [
        new("0 * * * *", "Hourly"), new("0 9 * * 1-5", "Weekdays 9:00"), new("0 3 * * *", "Nightly 3:00"), new("0 9 * * 0", "Weekly Sun 9:00"),
    ];

    public ObservableCollection<PreviewTime> PreviewTimes { get; } = [];
    [ObservableProperty] private string previewDescription = "";
    [ObservableProperty] private string? previewError;
    [ObservableProperty] private bool previewBusy;

    /// <summary>How long the editor waits after a change of the schedule before it asks the host for a preview.</summary>
    public TimeSpan PreviewDelay { get; set; } = TimeSpan.FromMilliseconds(400);

    /// <summary>The preview being waited for (tests).</summary>
    internal Task PendingPreview { get; private set; } = Task.CompletedTask;

    public string PreviewNote => ScheduleKind == "cron" && TimeZone.Value != "local"
        ? $"Shown in this PC's time · the task follows {TimeZone.Label}"
        : "Local time · follows this PC's time zone";

    [ObservableProperty] private bool fileTrigger;
    public ObservableCollection<string> Globs { get; } = [];
    public bool HasGlobs => Globs.Count > 0;
    [ObservableProperty] private string newGlob = "";
    [ObservableProperty] private string debounceSeconds = "30";
    [ObservableProperty] private bool gitTrigger;
    [ObservableProperty] private string gitRef = "refs/remotes/origin/main";
    [ObservableProperty] private string pollSeconds = "60";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(WebhookUrl), nameof(CurlExample))] private bool webhookTrigger;
    [ObservableProperty] private string? issuedToken;
    [ObservableProperty] private string? tokenError;

    public string WebhookUrl => services.Host.Info?.Url is { } url
        ? TaskApi.WebhookUrl(url, TaskId ?? "<task id>")
        : "/v1/tasks/" + (TaskId ?? "<task id>") + "/trigger";

    public string CurlExample => TaskApi.CurlExample(WebhookUrl);

    // ---- after ----

    public IReadOnlyList<Choice> ChainTasks { get; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasChain))] private Choice chainAfter;
    public IReadOnlyList<Choice> ChainOnChoices { get; } = [new("success", "succeeds"), new("failure", "fails"), new("finished", "finishes")];
    [ObservableProperty] private Choice chainOn;
    public bool HasChain => ChainAfter.Value.Length > 0;

    public IReadOnlyList<PromptVariable> ChainVariables { get; } =
    [
        new("{{previous.summary}}", "The last assistant message of that run"),
        new("{{previous.diff}}", "Unified diff of files changed (worktree runs)"),
        new("{{previous.status}}", "succeeded, failed or cancelled"),
        new("{{previous.thread}}", "That run's thread (session id)"),
        new("{{previous.files}}", "Changed file paths, one per line"),
    ];

    // ---- guardrails ----

    /// <summary><c>auto-allow</c>, <c>ask</c> or <c>deny</c>.</summary>
    [ObservableProperty] private string approvalMode = "auto-allow";
    public ObservableCollection<TaskRuleRow> Rules { get; } = [];
    public IReadOnlyList<string> RuleTools { get; } = ["bash", "powershell", "edit", "write"];
    [ObservableProperty] private string newRuleTool = "bash";
    [ObservableProperty] private string newRulePrefix = "";
    /// <summary><c>skip</c>, <c>queue</c> or <c>parallel</c>.</summary>
    [ObservableProperty] private string overlap = "skip";
    /// <summary><c>run-once</c> or <c>skip</c>.</summary>
    [ObservableProperty] private string missed = "run-once";
    [ObservableProperty] private string timeoutMinutes = "60";
    [ObservableProperty] private string budgetUsd = "";

    // ---- state ----

    public ObservableCollection<string> Errors { get; } = [];
    [ObservableProperty] private string? error;
    [ObservableProperty] private string? notice;
    [ObservableProperty] private bool saving;

    /// <summary>"Last edited Nov 21 · next run Sun Nov 29 03:00".</summary>
    public string Footer
    {
        get
        {
            if (IsNew) return "Not saved yet";
            var parts = new List<string>();
            if (UpdatedAt is { } updated) parts.Add("Last edited " + TaskApi.Local(updated).ToString("MMM d HH:mm", CultureInfo.CurrentCulture));
            if (NextAt is > 0) parts.Add("next run " + TaskApi.Absolute(NextAt));
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Whether the form differs from what was loaded or last saved.</summary>
    public bool IsDirty => Json().ToJsonString() != baseline || ComputerKey() != computerBaseline;

    // ---- decision 0021: computer use in the task's runs ----

    private string computerBaseline = "False|";

    /// <summary>The mode picker: "Use the default" and the three modes.</summary>
    public IReadOnlyList<ComputerModeOption> ComputerModeOptions { get; } =
        [new ComputerModeOption(null, "Use the default", "Settings › Tools & MCP › Computer use."), .. ComputerModes.Options];

    [ObservableProperty] private bool computerUse;
    [ObservableProperty] private ComputerModeOption? computerMode;

    internal Task InitialComputerLoad { get; }

    private string ComputerKey() => ComputerUse + "|" + ComputerMode?.Mode;

    /// <summary>Reads the task's computer use (<c>GET /v1/desk/computer/tasks/{id}</c>).</summary>
    public async Task LoadComputerAsync()
    {
        ComputerMode ??= ComputerModeOptions[0];
        if (TaskId is not { } id || !services.Host.IsConnected) return;
        try
        {
            var choice = await services.Host.Desk.TaskComputerAsync(id).ConfigureAwait(true);
            ComputerUse = choice.Enabled;
            ComputerMode = ComputerModeOptions.FirstOrDefault(option => option.Mode == choice.Mode) ?? ComputerModeOptions[0];
            computerBaseline = ComputerKey();
        }
        catch (DurableApiException) { /* A host without computer use: the switch stays off. */ }
    }

    private void OnAnyChange(object? sender, PropertyChangedEventArgs e)
    {
        if (loading || e.PropertyName is null) return;
        if (ScheduleFields.Contains(e.PropertyName))
        {
            SchedulePreview();
            if (e.PropertyName is nameof(ScheduleKind) or nameof(TimeZone)) OnPropertyChanged(nameof(PreviewNote));
        }
    }

    partial void OnProjectChanged(DeskProject? value)
    {
        if (loading || value is null) return;
        Cwd = value.Path;
        if (BaseBranch.Length == 0 && value.Branch is { Length: > 0 } branch) BaseBranch = branch;
    }

    private void Load(AgentTaskInfo? task)
    {
        if (task is null)
        {
            Project = Projects.FirstOrDefault();
            Cwd = Project?.Path ?? "";
            BaseBranch = Project?.Branch ?? "main";
            if (services.Preferences.DefaultProvider is { } provider && services.Preferences.DefaultModel is { } model)
                Picker.Load(navigation.Catalog, new ModelRef(provider, model), includeExternalHarnesses: false);
            preferredThinking = services.Preferences.DefaultThinking;
            SyncThinkingChoices(preserveCurrent: false);
            return;
        }
        TaskId = task.Id;
        CreatedAt = task.CreatedAt;
        UpdatedAt = task.UpdatedAt;
        NextAt = task.NextAt;
        Name = task.Name;
        Enabled = task.Enabled;
        TargetKind = task.Target.Kind == "job" ? "job" : "prompt";
        Prompt = task.Target.Prompt ?? "";
        JobId = task.Target.JobId ?? "";
        JobInput = task.Target.Input?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "{}";
        Project = Projects.FirstOrDefault(each => each.Id == task.ProjectId)
            ?? Projects.FirstOrDefault(each => string.Equals(each.Path.TrimEnd('\\'), task.Cwd?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        Cwd = task.Cwd ?? Project?.Path ?? "";
        Picker.Load(navigation.Catalog, task.Model is { } wire ? new ModelRef(wire.Provider, wire.ModelId) : null, includeExternalHarnesses: false);
        if (task.Model is null) Picker.Model = null;
        preferredThinking = task.ThinkingLevel ?? "medium";
        SyncThinkingChoices(preserveCurrent: true);
        WorkspaceMode = task.Workspace?.Mode ?? "in-place";
        BaseBranch = task.Workspace?.BaseBranch ?? Project?.Branch ?? "main";
        BranchTemplate = task.Workspace?.BranchTemplate ?? "task/{task}-{run}";
        ReuseBranch = task.Workspace?.Branch ?? "";
        switch (task.Schedule)
        {
            case null:
                ScheduleKind = "none";
                break;
            case { Kind: "cron" } cron:
                ScheduleKind = "cron";
                CronExpression = cron.Expression ?? "";
                TimeZone = TimeZones.FirstOrDefault(zone => zone.Value == (cron.TimeZone ?? "local")) ?? TimeZones[0];
                break;
            case { Kind: "once" } once:
                ScheduleKind = "once";
                if (once.At is { } at)
                {
                    var local = TaskApi.Local(at);
                    OnceDate = local.Date;
                    OnceTime = local.ToString("HH:mm", CultureInfo.InvariantCulture);
                }
                break;
            case { Kind: "interval" } interval:
                ScheduleKind = "interval";
                var minutes = interval.EveryMinutes ?? 60;
                IntervalUnit = minutes % 1440 == 0 ? IntervalUnits[2] : minutes % 60 == 0 ? IntervalUnits[1] : IntervalUnits[0];
                IntervalEvery = (minutes / int.Parse(IntervalUnit.Value, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture);
                break;
        }
        foreach (var trigger in task.Triggers ?? [])
            switch (trigger.Kind)
            {
                case "file-change":
                    FileTrigger = true;
                    foreach (var glob in trigger.Globs ?? []) Globs.Add(glob);
                    DebounceSeconds = (trigger.DebounceSeconds ?? 30).ToString(CultureInfo.InvariantCulture);
                    break;
                case "git-commit":
                    GitTrigger = true;
                    GitRef = trigger.Ref ?? "";
                    PollSeconds = (trigger.PollSeconds ?? 60).ToString(CultureInfo.InvariantCulture);
                    break;
                case "webhook":
                    WebhookTrigger = true;
                    break;
            }
        if (task.Chain is { } chain)
        {
            ChainAfter = ChainTasks.FirstOrDefault(choice => choice.Value == chain.AfterTaskId) ?? new Choice(chain.AfterTaskId, $"Deleted task ({chain.AfterTaskId})");
            ChainOn = ChainOnChoices.FirstOrDefault(choice => choice.Value == chain.On) ?? ChainOnChoices[0];
        }
        ApprovalMode = task.Approvals?.Mode ?? "ask";
        // Security review 2026-12-17 (L1): an exact rule ("Always") stays exact when the task is saved again.
        foreach (var rule in task.Approvals?.Allow ?? []) Rules.Add(new TaskRuleRow(rule.Tool, rule.Prefix, rule.Exact && rule.Prefix is { Length: > 0 }));
        Overlap = task.Overlap ?? "skip";
        Missed = task.Missed ?? "run-once";
        TimeoutMinutes = task.TimeoutMinutes?.ToString(CultureInfo.InvariantCulture) ?? "";
        BudgetUsd = task.BudgetUsd?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
    }

    private static List<Choice> Zones(string? current)
    {
        var zones = new List<Choice> { new("local", "Local time (this PC)"), new("UTC", "UTC") };
        foreach (var zone in TimeZoneInfo.GetSystemTimeZones())
            if (zone.Id != "UTC") zones.Add(new Choice(zone.Id, zone.DisplayName));
        if (current is { Length: > 0 } && zones.All(zone => zone.Value != current)) zones.Insert(2, new Choice(current, current));
        return zones;
    }

    // ---- JSON ----

    /// <summary>The task's JSON as the editor would save it: the body of <c>POST /v1/tasks</c>, or of a <c>PATCH</c> that replaces every field.</summary>
    public JsonObject Json() => new()
    {
        ["name"] = Name.Trim(),
        ["enabled"] = Enabled,
        ["target"] = TargetJson(),
        ["cwd"] = Cwd.Trim(),
        ["projectId"] = Project?.Id,
        ["model"] = Picker.Selected is { } model ? new JsonObject { ["provider"] = model.Provider, ["modelId"] = model.ModelId } : null,
        ["thinkingLevel"] = Thinking?.Value ?? preferredThinking,
        ["workspace"] = WorkspaceJson(),
        ["schedule"] = ScheduleJson(out _),
        ["triggers"] = TriggersJson(),
        ["chain"] = HasChain ? new JsonObject { ["afterTaskId"] = ChainAfter.Value, ["on"] = ChainOn.Value } : null,
        ["approvals"] = new JsonObject
        {
            ["mode"] = ApprovalMode,
            ["allow"] = new JsonArray([.. Rules.Select(rule => (JsonNode)(rule.Prefix is { Length: > 0 } prefix
                ? rule.Exact ? new JsonObject { ["tool"] = rule.Tool, ["prefix"] = prefix, ["exact"] = true } : new JsonObject { ["tool"] = rule.Tool, ["prefix"] = prefix }
                : new JsonObject { ["tool"] = rule.Tool }))]),
        },
        ["overlap"] = Overlap,
        ["missed"] = Missed,
        ["timeoutMinutes"] = int.TryParse(TimeoutMinutes.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var timeout) ? timeout : null,
        ["budgetUsd"] = double.TryParse(BudgetUsd.Trim().TrimStart('$'), NumberStyles.Float, CultureInfo.InvariantCulture, out var budget) && budget > 0 ? budget : null,
    };

    private JsonObject TargetJson()
    {
        if (TargetKind != "job") return new JsonObject { ["kind"] = "prompt", ["prompt"] = Prompt.Trim() };
        JsonNode? input = null;
        try { input = JsonNode.Parse(JobInput.Trim().Length == 0 ? "{}" : JobInput); }
        catch (JsonException) { /* Validate reports it. */ }
        return new JsonObject { ["kind"] = "job", ["jobId"] = JobId.Trim(), ["input"] = input as JsonObject ?? new JsonObject() };
    }

    private JsonObject WorkspaceJson() => WorkspaceMode switch
    {
        "worktree-per-run" => new JsonObject
        {
            ["mode"] = "worktree-per-run", ["baseBranch"] = BaseBranch.Trim(),
            ["branchTemplate"] = BranchTemplate.Trim().Length > 0 ? BranchTemplate.Trim() : "task/{task}-{run}",
        },
        "reuse-worktree" => BaseBranch.Trim().Length > 0
            ? new JsonObject { ["mode"] = "reuse-worktree", ["branch"] = ReuseBranch.Trim(), ["baseBranch"] = BaseBranch.Trim() }
            : new JsonObject { ["mode"] = "reuse-worktree", ["branch"] = ReuseBranch.Trim() },
        _ => new JsonObject { ["mode"] = "in-place" },
    };

    /// <summary>The schedule's JSON, or null for none (and when it cannot be built: then <paramref name="problem"/> says why).</summary>
    public JsonObject? ScheduleJson(out string? problem)
    {
        problem = null;
        switch (ScheduleKind)
        {
            case "cron":
                if (CronExpression.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length != 5)
                    problem = "A cron expression has 5 fields: minute hour day month weekday.";
                return new JsonObject { ["kind"] = "cron", ["expression"] = CronExpression.Trim(), ["timeZone"] = TimeZone.Value };
            case "once":
                if (OnceDate is not { } date || !TryClock(OnceTime, out var clock))
                {
                    problem = "Pick a date and a time (HH:mm).";
                    return null;
                }
                var at = new DateTimeOffset(DateTime.SpecifyKind(date.Date + clock, DateTimeKind.Local)).ToUnixTimeMilliseconds();
                return new JsonObject { ["kind"] = "once", ["at"] = at };
            case "interval":
                if (!int.TryParse(IntervalEvery.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var every) || every < 1)
                {
                    problem = "The interval must be a whole number of at least 1.";
                    return null;
                }
                var minutes = (long)every * int.Parse(IntervalUnit.Value, CultureInfo.InvariantCulture);
                if (minutes > 525_600)
                {
                    problem = "The interval can be at most a year.";
                    return null;
                }
                return new JsonObject { ["kind"] = "interval", ["everyMinutes"] = (int)minutes };
            default:
                return null;
        }
    }

    private JsonArray TriggersJson()
    {
        var triggers = new JsonArray();
        if (FileTrigger)
            triggers.Add(new JsonObject
            {
                ["kind"] = "file-change", ["globs"] = new JsonArray([.. Globs.Select(glob => (JsonNode)glob)]),
                ["debounceSeconds"] = int.TryParse(DebounceSeconds.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var debounce) ? debounce : 30,
            });
        if (GitTrigger)
            triggers.Add(new JsonObject
            {
                ["kind"] = "git-commit", ["ref"] = GitRef.Trim(),
                ["pollSeconds"] = int.TryParse(PollSeconds.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var poll) ? poll : 60,
            });
        if (WebhookTrigger) triggers.Add(new JsonObject { ["kind"] = "webhook" });
        return triggers;
    }

    private static bool TryClock(string text, out TimeSpan clock) =>
        TimeSpan.TryParseExact(text.Trim(), ["h\\:mm", "hh\\:mm"], CultureInfo.InvariantCulture, out clock) && clock < TimeSpan.FromDays(1);

    /// <summary>What is wrong with the form; empty when it can be saved.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (Name.Trim().Length is 0 or > 100) problems.Add("Give the task a name (at most 100 characters).");
        if (TargetKind == "job")
        {
            if (JobId.Trim().Length == 0) problems.Add("Enter the job id to run.");
            try
            {
                if (JobInput.Trim().Length > 0 && JsonNode.Parse(JobInput) is not JsonObject) problems.Add("The job input must be a JSON object.");
            }
            catch (JsonException failure) { problems.Add("The job input is not valid JSON: " + failure.Message); }
        }
        else if (Prompt.Trim().Length == 0) problems.Add("Write the prompt each run starts with.");
        if (Cwd.Trim().Length == 0) problems.Add("Pick a project or a folder to work in.");
        if (WorkspaceMode == "worktree-per-run" && BaseBranch.Trim().Length == 0) problems.Add("A worktree per run needs a base branch.");
        if (WorkspaceMode == "reuse-worktree" && ReuseBranch.Trim().Length == 0) problems.Add("A reused worktree needs a branch.");
        ScheduleJson(out var scheduleProblem);
        if (scheduleProblem is not null) problems.Add(scheduleProblem);
        if (FileTrigger)
        {
            if (Globs.Count == 0) problems.Add("Add at least one path glob for the file-change trigger.");
            if (Globs.Any(glob => Path.IsPathRooted(glob) || glob.StartsWith('/') || glob.Replace('\\', '/').Split('/').Contains("..")))
                problems.Add("File globs are relative to the project, without '..'.");
            if (!int.TryParse(DebounceSeconds.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var debounce) || debounce is < 1 or > 3600)
                problems.Add("The debounce is 1 to 3600 seconds.");
        }
        if (GitTrigger)
        {
            if (GitRef.Trim().Length == 0 || GitRef.Trim().Any(char.IsWhiteSpace) || GitRef.Contains("..", StringComparison.Ordinal))
                problems.Add("The git-commit trigger needs a ref such as refs/remotes/origin/main.");
            if (!int.TryParse(PollSeconds.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var poll) || poll is < 5 or > 86_400)
                problems.Add("The git poll interval is 5 to 86400 seconds.");
        }
        if (TimeoutMinutes.Trim().Length > 0 &&
            (!int.TryParse(TimeoutMinutes.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var timeout) || timeout is < 1 or > 10_080))
            problems.Add("The timeout is 1 to 10080 minutes, or empty for none.");
        if (BudgetUsd.Trim().Length > 0 &&
            (!double.TryParse(BudgetUsd.Trim().TrimStart('$'), NumberStyles.Float, CultureInfo.InvariantCulture, out var budget) || budget <= 0))
            problems.Add("The budget cap is a positive amount in dollars, or empty for none.");
        return problems;
    }

    // ---- preview ----

    /// <summary>Asks for a preview after <see cref="PreviewDelay"/>; a newer change cancels the wait.</summary>
    private void SchedulePreview()
    {
        previewCancel?.Cancel();
        previewCancel?.Dispose();
        var cancel = previewCancel = new CancellationTokenSource();
        PendingPreview = PreviewLaterAsync(cancel.Token);
    }

    private async Task PreviewLaterAsync(CancellationToken cancellationToken)
    {
        try { await Task.Delay(PreviewDelay, cancellationToken).ConfigureAwait(true); }
        catch (OperationCanceledException) { return; }
        await RefreshPreviewAsync(cancellationToken).ConfigureAwait(true);
    }

    /// <summary><c>POST /v1/tasks/preview</c> with the form's schedule: the next 5 fire times and the description, or the host's error.</summary>
    public async Task RefreshPreviewAsync(CancellationToken cancellationToken = default)
    {
        var schedule = ScheduleJson(out var problem);
        if (problem is not null || schedule is null)
        {
            PreviewTimes.Clear();
            PreviewError = problem;
            PreviewDescription = problem is null ? NoScheduleText() : "";
            return;
        }
        if (!services.Host.IsConnected) return;
        PreviewBusy = true;
        try
        {
            var info = new TaskScheduleInfo(Str(schedule["kind"])!, Str(schedule["expression"]), Str(schedule["timeZone"]),
                schedule["at"]?.GetValue<long>(), schedule["everyMinutes"]?.GetValue<int>());
            var preview = await services.Host.Tasks.PreviewScheduleAsync(info, 5, cancellationToken).ConfigureAwait(true);
            if (cancellationToken.IsCancellationRequested) return;
            PreviewTimes.Clear();
            foreach (var time in preview.Times)
            {
                var local = TaskApi.Local(time);
                PreviewTimes.Add(new PreviewTime(local.ToString("ddd MMM d", CultureInfo.CurrentCulture), local.ToString("HH:mm", CultureInfo.CurrentCulture)));
            }
            PreviewDescription = preview.Description;
            PreviewError = preview.Times.Count == 0 ? "This schedule never fires again." : null;
        }
        catch (DurableApiException failure)
        {
            if (cancellationToken.IsCancellationRequested) return;
            PreviewTimes.Clear();
            PreviewDescription = "";
            PreviewError = failure.Message;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally { PreviewBusy = false; }
    }

    private string NoScheduleText() =>
        FileTrigger || GitTrigger || WebhookTrigger ? "No clock: the triggers below start it." : HasChain ? "No clock: it runs after its chain." : "No schedule: it runs only when you click Run now.";

    private static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    // ---- commands ----

    [RelayCommand] private void SetTarget(string kind) => TargetKind = kind;
    [RelayCommand] private void SetWorkspace(string mode) => WorkspaceMode = mode;
    [RelayCommand] private void SetSchedule(string kind) => ScheduleKind = kind;
    [RelayCommand] private void SetApprovalMode(string mode) => ApprovalMode = mode;
    [RelayCommand] private void SetOverlap(string value) => Overlap = value;
    [RelayCommand] private void SetMissed(string value) => Missed = value;

    [RelayCommand]
    private void ApplyPreset(Choice preset)
    {
        ScheduleKind = "cron";
        CronExpression = preset.Value;
    }

    [RelayCommand]
    private void AddGlob()
    {
        var glob = NewGlob.Trim().Replace('\\', '/');
        if (glob.Length > 0 && !Globs.Contains(glob)) Globs.Add(glob);
        NewGlob = "";
    }

    [RelayCommand] private void RemoveGlob(string glob) => Globs.Remove(glob);

    [RelayCommand]
    private void AddRule()
    {
        var tool = NewRuleTool.Trim();
        var prefix = NewRulePrefix.Trim();
        if (tool.Length == 0) return;
        var rule = new TaskRuleRow(tool, prefix.Length > 0 ? prefix : null);
        if (!Rules.Contains(rule)) Rules.Add(rule);
        NewRulePrefix = "";
    }

    [RelayCommand] private void RemoveRule(TaskRuleRow rule) => Rules.Remove(rule);

    [RelayCommand]
    private void BrowseFolder()
    {
        if (services.Shell.PickFolder(Cwd.Length > 0 ? Cwd : null) is not { } folder) return;
        Project = Projects.FirstOrDefault(each => string.Equals(each.Path.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        Cwd = folder;
    }

    [RelayCommand]
    private void InsertVariable(PromptVariable variable) => Prompt = Prompt.Length == 0 || Prompt.EndsWith(' ') || Prompt.EndsWith('\n')
        ? Prompt + variable.Name : Prompt + " " + variable.Name;

    /// <summary>Issues a trigger credential that may only call this task's webhook; the token is shown once.</summary>
    [RelayCommand]
    public async Task CreateTokenAsync()
    {
        TokenError = null;
        if (TaskId is null)
        {
            TokenError = "Save the task first, then create its token.";
            return;
        }
        try { IssuedToken = (await services.Host.Device.IssueTaskTriggerAsync(TaskId, $"Webhook: {Name.Trim()}").ConfigureAwait(true)).Token; }
        catch (DurableApiException failure) { TokenError = failure.Message; }
    }

    [RelayCommand]
    private void CopyToken()
    {
        if (IssuedToken is { } token) services.Shell.Copy(token);
    }

    [RelayCommand] private void CopyUrl() => services.Shell.Copy(WebhookUrl);
    [RelayCommand] private void CopyCurl() => services.Shell.Copy(CurlExample);

    /// <summary>Validates and saves: <c>POST /v1/tasks</c> for a new task, <c>PATCH /v1/tasks/{id}</c> otherwise. True when saved.</summary>
    [RelayCommand]
    public async Task<bool> SaveAsync()
    {
        Errors.Clear();
        foreach (var problem in Validate()) Errors.Add(problem);
        if (Errors.Count > 0) return false;
        Error = null;
        Saving = true;
        try
        {
            var json = Json();
            var saved = TaskId is { } id
                ? await services.Host.Tasks.UpdateAsync(id, json).ConfigureAwait(true)
                : await services.Host.Tasks.CreateAsync(json).ConfigureAwait(true);
            baseline = json.ToJsonString();
            TaskId = saved.Id;
            if (ComputerKey() != computerBaseline && saved.Id is { } savedId)
            {
                await services.Host.Desk.SetTaskComputerAsync(savedId, ComputerUse, ComputerMode?.Mode).ConfigureAwait(true);
                computerBaseline = ComputerKey();
            }
            UpdatedAt = saved.UpdatedAt;
            NextAt = saved.NextAt;
            Notice = "Saved.";
            OnPropertyChanged(nameof(Footer));
            return true;
        }
        catch (DurableApiException failure)
        {
            Error = failure.Message;
            return false;
        }
        finally { Saving = false; }
    }

    /// <summary>True when the editor may close: nothing changed, or the person agrees to drop the changes.</summary>
    public bool ConfirmLeave() =>
        !IsDirty || services.Shell.Confirm("Discard changes?", $"\"{Title}\" has unsaved changes. Leave without saving them?");

    [RelayCommand] private void Cancel() => navigation.ShowTasks();

    [RelayCommand]
    private void ViewRuns()
    {
        if (TaskId is { } id) navigation.ShowRuns(id);
    }

    [RelayCommand]
    private async Task RunNow()
    {
        if (TaskId is not { } id) return;
        Error = null;
        try
        {
            var run = await services.Host.Tasks.RunAsync(id).ConfigureAwait(true);
            Notice = IsDirty ? "Run started with the saved settings (your edits are not saved yet)." : "Run started.";
            if (run.SessionId is { } session) services.Notifier.Notify("Run started", Name, () => navigation.OpenThread(session));
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private async Task Delete()
    {
        if (TaskId is not { } id) return;
        if (!services.Shell.Confirm("Delete task", $"Delete \"{Name}\"? Its queued runs are cancelled and its trigger tokens revoked. Past runs stay in the history.")) return;
        try
        {
            await services.Host.Tasks.DeleteAsync(id).ConfigureAwait(true);
            baseline = Json().ToJsonString();
            navigation.ShowTasks();
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }
}
