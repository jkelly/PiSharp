// Decision 0019 (PiSharp Desktop, P8): the Tasks screen of pages/tasks.html over the Agent Tasks API (docs/desktop-host-api.md section 3).
// All tasks (filter chips, a project filter; per row the enable switch, the schedule or trigger, model, next and last run, and a menu with
// edit, run now, pause or resume, runs and delete) and Chains (each chained task as an A → B link). Pause all / Resume all in the header.
// Rows refresh one task at a time when the host's `tasks` events name it.
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Tasks;

/// <summary>What the task screens need from the main window.</summary>
public interface ITaskNavigation
{
    void OpenThread(string sessionId);
    /// <summary>Opens the task editor for a task, or for a new one when <paramref name="taskId"/> is null.</summary>
    void EditTask(string? taskId);
    void ShowTasks();
    /// <summary>The Runs screen, of one task or all.</summary>
    void ShowRuns(string? taskId);
    IReadOnlyList<DeskProject> Projects { get; }
    IReadOnlyList<DeskThread> Threads { get; }
    IReadOnlyList<DeskApproval> Approvals { get; }
    DeskModelCatalog Catalog { get; }
}

/// <summary>A task row (and a card of the chain view).</summary>
public sealed partial class TaskRowViewModel : ObservableObject
{
    private readonly TasksViewModel owner;
    private bool replacing;

    public TaskRowViewModel(AgentTaskInfo task, TasksViewModel owner)
    {
        ArgumentNullException.ThrowIfNull(task);
        Info = task;
        this.owner = owner;
        enabled = task.Enabled;
    }

    public AgentTaskInfo Info { get; private set; }
    public string Id => Info.Id ?? "";
    public string Name => Info.Name;
    public string ProjectName => owner.ProjectName(Info);
    public string Workspace => TaskApi.WorkspaceText(Info.Workspace);
    public string Subtitle => $"{ProjectName} · {Workspace}";
    public string Target => TaskApi.TargetSummary(Info.Target);
    public string WhenGlyph => TaskApi.WhenGlyph(Info);
    public string WhenTitle => TaskApi.WhenTitle(Info);
    public string WhenDetail => TaskApi.WhenDetail(Info, owner.TaskName);
    public string ModelName => TaskApi.ModelName(owner.Catalog, Info.Model);
    public string? ModelLogo => TaskApi.ModelLogo(owner.Catalog, Info.Model);
    public bool IsPaused => !Info.Enabled;
    public bool HasChain => Info.Chain is not null;
    public bool HasTriggers => Info.Triggers is { Count: > 0 };
    public bool HasSchedule => Info.Schedule is not null;
    public string PauseLabel => Info.Enabled ? "Pause" : "Resume";

    /// <summary>"Tomorrow 03:00", "On next commit", "After chain", "Paused".</summary>
    public string NextRun
    {
        get
        {
            if (!Info.Enabled) return "Paused";
            if (Info.NextAt is > 0) return TaskApi.Day(Info.NextAt, owner.Now());
            if (Info.Triggers is { Count: > 0 } triggers)
                return triggers[0].Kind switch { "file-change" => "On next change", "git-commit" => "On next commit", _ => "On webhook call" };
            if (Info.Chain is not null) return "After chain";
            return Info.Schedule is { Kind: "once" } ? "Done" : "Manual";
        }
    }

    /// <summary>"in 16 h", "one run at a time", "waits for a success".</summary>
    public string NextDetail
    {
        get
        {
            if (!Info.Enabled) return "";
            if (Info.NextAt is > 0) return TaskApi.Relative(Info.NextAt, owner.Now());
            if (Info.Triggers is { Count: > 0 }) return Info.Overlap switch { "parallel" => "runs in parallel", "queue" => "queues one run", _ => "one run at a time" };
            if (Info.Chain is { } chain) return chain.On switch { "success" => "waits for a success", "failure" => "waits for a failure", _ => "waits for a run" };
            return "Run now only";
        }
    }

    public bool HasLastRun => Info.LastRun is not null;
    public string LastStatus => TaskApi.StatusLabel(Info.LastRun?.Status);
    public string LastTone => TaskApi.StatusTone(Info.LastRun?.Status);
    public string LastGlyph => TaskApi.StatusGlyph(Info.LastRun?.Status);

    /// <summary>"Today 03:00 · 4m 12s · $0.03", the error of a failed run, or "Never run".</summary>
    public string LastDetail
    {
        get
        {
            if (Info.LastRun is not { } run) return "Never run";
            var now = owner.Now();
            var parts = new List<string> { TaskApi.Day(run.EndedAt ?? run.StartedAt ?? run.QueuedAt, now) };
            if (run.Status == "failed" && run.Error is { Length: > 0 } error) parts.Add(error.Length > 40 ? error[..40] + "…" : error);
            else if (TaskApi.Duration(run, now.ToUnixTimeMilliseconds()) is { } duration) parts.Add(duration);
            if (run.CostUsd is not null) parts.Add(TaskApi.Cost(run.CostUsd));
            return string.Join(" · ", parts);
        }
    }

    [ObservableProperty] private bool enabled;

    partial void OnEnabledChanged(bool value)
    {
        if (!replacing && value != Info.Enabled) _ = owner.SetEnabledAsync(this, value);
    }

    internal void Replace(AgentTaskInfo task)
    {
        Info = task;
        replacing = true;
        try { Enabled = task.Enabled; }
        finally { replacing = false; }
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand] private void Edit() => owner.Navigation.EditTask(Id);
    [RelayCommand] private Task RunNow() => owner.RunNowAsync(this);
    [RelayCommand] private Task TogglePause() => owner.TogglePauseAsync(this);
    [RelayCommand] private void ViewRuns() => owner.Navigation.ShowRuns(Id);
    [RelayCommand] private Task Delete() => owner.DeleteAsync(this);
}

/// <summary>A chain: <see cref="From"/>'s run ends, then <see cref="To"/> runs.</summary>
public sealed record ChainLinkViewModel(TaskRowViewModel? From, string FromName, TaskRowViewModel To)
{
    public string OnLabel => To.Info.Chain?.On switch { "success" => "on success", "failure" => "on failure", _ => "when it finishes" };
    public string OnTone => To.Info.Chain?.On switch { "success" => "ok", "failure" => "failed", _ => "idle" };
    public bool Missing => From is null;
}

/// <summary>The Tasks screen.</summary>
public sealed partial class TasksViewModel : ObservableObject
{
    private readonly AppServices services;
    private List<AgentTaskInfo> all = [];

    public TasksViewModel(AppServices services, ITaskNavigation navigation)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(navigation);
        this.services = services;
        Navigation = navigation;
        ProjectChoices = [new Choice("", "All projects"), .. navigation.Projects.Select(project => new Choice(project.Id, project.Name))];
        projectFilter = ProjectChoices[0];
    }

    internal ITaskNavigation Navigation { get; }
    internal DeskModelCatalog Catalog => Navigation.Catalog;

    /// <summary>The clock (tests replace it).</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.Now;

    public ObservableCollection<TaskRowViewModel> Tasks { get; } = [];
    public ObservableCollection<ChainLinkViewModel> Chains { get; } = [];
    public IReadOnlyList<Choice> ProjectChoices { get; }
    public IReadOnlyList<AgentTaskInfo> All => all;

    [ObservableProperty] private bool loading;
    [ObservableProperty] private bool loaded;
    [ObservableProperty] private string? error;
    [ObservableProperty] private string? notice;
    [ObservableProperty] private bool paused;
    /// <summary><c>all</c> or <c>chains</c>.</summary>
    [ObservableProperty] private string tab = "all";
    /// <summary><c>all</c>, <c>scheduled</c>, <c>triggers</c>, <c>chained</c> or <c>paused</c>.</summary>
    [ObservableProperty] private string filter = "all";
    [ObservableProperty] private Choice projectFilter;

    public int AllCount => all.Count;
    public int ScheduledCount => all.Count(task => task.Schedule is not null);
    public int TriggerCount => all.Count(task => task.Triggers is { Count: > 0 });
    public int ChainedCount => all.Count(task => task.Chain is not null);
    public int PausedCount => all.Count(task => !task.Enabled);
    public bool IsEmpty => Loaded && all.Count == 0;
    public bool NoMatch => all.Count > 0 && Tasks.Count == 0;

    public string Summary => $"{all.Count.ToString(CultureInfo.InvariantCulture)} tasks · {all.Count(task => task.Enabled).ToString(CultureInfo.InvariantCulture)} enabled";

    partial void OnFilterChanged(string value) => Rebuild();
    partial void OnProjectFilterChanged(Choice value) => Rebuild();

    internal string ProjectName(AgentTaskInfo task) =>
        Navigation.Projects.FirstOrDefault(project => project.Id == task.ProjectId)?.Name
        ?? (task.Cwd is { Length: > 0 } cwd ? Path.GetFileName(cwd.TrimEnd('\\', '/')) : "");

    internal string? TaskName(string id) => all.FirstOrDefault(task => task.Id == id)?.Name;

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (!services.Host.IsConnected) return;
        Loading = true;
        Error = null;
        try
        {
            all = [.. await services.Host.Tasks.ListAsync().ConfigureAwait(true)];
            Rebuild();
            try { Paused = (await services.Host.Desk.StatusAsync().ConfigureAwait(true)).TasksPaused; }
            catch (DurableApiException) { /* The list is what matters. */ }
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException failure) { Error = failure.Message; }
        finally
        {
            Loading = false;
            Loaded = true;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    /// <summary>Re-reads one task (a <c>tasks</c> event named it), or the whole list.</summary>
    public async Task RefreshAsync(string? taskId)
    {
        if (taskId is null)
        {
            await LoadAsync().ConfigureAwait(true);
            return;
        }
        try
        {
            var task = await services.Host.Tasks.GetAsync(taskId).ConfigureAwait(true);
            var index = all.FindIndex(each => each.Id == taskId);
            if (index >= 0) all[index] = task;
            else all.Add(task);
        }
        catch (DurableApiException failure) when (failure.Status == 404 || failure.Code == "not_found")
        {
            all.RemoveAll(each => each.Id == taskId);
        }
        catch (DurableApiException failure) { Error = failure.Message; return; }
        Rebuild();
    }

    /// <summary>Rebuilds the visible rows and chains from the loaded tasks, reusing rows so switches keep their state.</summary>
    public void Rebuild()
    {
        var rows = Tasks.ToDictionary(row => row.Id, StringComparer.Ordinal);
        Tasks.Clear();
        var byId = new Dictionary<string, TaskRowViewModel>(StringComparer.Ordinal);
        foreach (var task in all)
        {
            var row = rows.TryGetValue(task.Id ?? "", out var existing) ? existing : new TaskRowViewModel(task, this);
            if (!ReferenceEquals(row.Info, task)) row.Replace(task);
            byId[row.Id] = row;
            if (Matches(task)) Tasks.Add(row);
        }
        Chains.Clear();
        foreach (var task in all.Where(task => task.Chain is not null))
        {
            var after = task.Chain!.AfterTaskId;
            var from = byId.GetValueOrDefault(after);
            Chains.Add(new ChainLinkViewModel(from, from?.Name ?? $"Deleted task ({after})", byId[task.Id ?? ""]));
        }
        foreach (var name in new[] { nameof(AllCount), nameof(ScheduledCount), nameof(TriggerCount), nameof(ChainedCount), nameof(PausedCount), nameof(Summary), nameof(IsEmpty), nameof(NoMatch), nameof(All) })
            OnPropertyChanged(name);
    }

    private bool Matches(AgentTaskInfo task)
    {
        if (ProjectFilter.Value.Length > 0 && task.ProjectId != ProjectFilter.Value) return false;
        return Filter switch
        {
            "scheduled" => task.Schedule is not null,
            "triggers" => task.Triggers is { Count: > 0 },
            "chained" => task.Chain is not null,
            "paused" => !task.Enabled,
            _ => true,
        };
    }

    private void Replace(AgentTaskInfo task)
    {
        var index = all.FindIndex(each => each.Id == task.Id);
        if (index >= 0) all[index] = task;
        Rebuild();
    }

    internal async Task SetEnabledAsync(TaskRowViewModel row, bool enabled)
    {
        Error = null;
        try { Replace(await services.Host.Tasks.UpdateAsync(row.Id, new JsonObject { ["enabled"] = enabled }).ConfigureAwait(true)); }
        catch (DurableApiException failure)
        {
            Error = failure.Message;
            row.Replace(row.Info);
        }
    }

    internal async Task TogglePauseAsync(TaskRowViewModel row)
    {
        Error = null;
        try
        {
            Replace(row.Info.Enabled
                ? await services.Host.Tasks.PauseAsync(row.Id).ConfigureAwait(true)
                : await services.Host.Tasks.ResumeAsync(row.Id).ConfigureAwait(true));
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    internal async Task RunNowAsync(TaskRowViewModel row)
    {
        Error = null;
        try
        {
            var run = await services.Host.Tasks.RunAsync(row.Id).ConfigureAwait(true);
            Notice = $"Run started: {row.Name} ({TaskApi.StatusLabel(run.Status).ToLowerInvariant()}).";
            if (run.SessionId is { } session) services.Notifier.Notify("Run started", row.Name, () => Navigation.OpenThread(session));
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    internal async Task DeleteAsync(TaskRowViewModel row)
    {
        var chained = all.Where(task => task.Chain?.AfterTaskId == row.Id).Select(task => task.Name).ToList();
        var text = $"Delete \"{row.Name}\"? Its queued runs are cancelled and its trigger tokens revoked. Past runs stay in the history." +
            (chained.Count > 0 ? $" {string.Join(", ", chained)} no longer run as a chain." : "");
        if (!services.Shell.Confirm("Delete task", text)) return;
        Error = null;
        try
        {
            await services.Host.Tasks.DeleteAsync(row.Id).ConfigureAwait(true);
            all.RemoveAll(task => task.Id == row.Id);
            Rebuild();
            Notice = $"Deleted {row.Name}.";
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private async Task TogglePauseAll()
    {
        Error = null;
        try { Paused = await services.Host.Tasks.PauseAllAsync(!Paused).ConfigureAwait(true); }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    [RelayCommand] private void NewTask() => Navigation.EditTask(null);
    [RelayCommand] private void ShowAllRuns() => Navigation.ShowRuns(null);
    [RelayCommand] private void SetTab(string value) => Tab = value;
    [RelayCommand] private void SetFilter(string value) => Filter = value;
    [RelayCommand] private void DismissNotice() => Notice = null;
}
