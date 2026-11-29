// Decision 0019 (PiSharp Desktop, P8): the Runs screen of pages/runs.html: every task's runs, newest first (GET /v1/task-runs with status,
// taskId and before for older pages), four stat cards, and a detail panel per run (summary, error, files, open its thread, cancel, re-run).
// A `tasks` event that names a run refreshes that row.
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Tasks;

/// <summary>A run row.</summary>
public sealed class RunRowViewModel
{
    public RunRowViewModel(AgentTaskRunInfo run, AgentTaskInfo? task, ITaskNavigation navigation, DateTimeOffset now, Func<string, string?>? runTask = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(navigation);
        Run = run;
        AgentTask = task;
        ProjectName = navigation.Projects.FirstOrDefault(project => project.Id == task?.ProjectId)?.Name
            ?? (run.Cwd is { Length: > 0 } cwd ? Path.GetFileName(cwd.TrimEnd('\\', '/')) : "");
        ModelName = task is null ? "" : TaskApi.ModelName(navigation.Catalog, task.Model);
        ModelLogo = task is null ? null : TaskApi.ModelLogo(navigation.Catalog, task.Model);
        Reason = TaskApi.ReasonText(run.Reason, runTask);
        Started = run.StartedAt is { } at ? TaskApi.Day(at, now) : "Not started";
        Duration = TaskApi.Duration(run, now.ToUnixTimeMilliseconds()) ?? "—";
    }

    public AgentTaskRunInfo Run { get; }
    public AgentTaskInfo? AgentTask { get; }
    public string Id => Run.Id;
    public string Status => Run.Status;
    public string StatusLabel => TaskApi.StatusLabel(Run.Status);
    public string Tone => TaskApi.StatusTone(Run.Status);
    public string Glyph => TaskApi.StatusGlyph(Run.Status);
    public string TaskName => Run.TaskName.Length > 0 ? Run.TaskName : AgentTask?.Name ?? Run.TaskId;
    public string ProjectName { get; }
    public string ModelName { get; }
    public string? ModelLogo { get; }
    public string Reason { get; }
    public string ReasonGlyph => TaskApi.ReasonGlyph(Run.Reason.Kind);
    public string Started { get; }
    public string Duration { get; }
    public bool Counting => Run.Status is "running" or "waiting";
    public string Cost => TaskApi.Cost(Run.CostUsd);
    public bool HasThread => Run.SessionId is not null;
    public bool CanCancel => Run.Status is "queued" or "running" or "waiting";
    public string? Summary => Run.Summary;
    public string? Error => Run.Error;
    public IReadOnlyList<string> Files => Run.Files ?? [];
    public bool HasFiles => Files.Count > 0;
    public string FilesTitle => HasFiles ? $"Files changed · {Files.Count}" : "Files changed";
    public string Title => $"{TaskName} · {Started}";
    public string Branch => Run.Branch ?? "";
    public string Queued => TaskApi.Absolute(Run.QueuedAt);
    public string Ended => TaskApi.Absolute(Run.EndedAt);
}

/// <summary>The Runs screen.</summary>
public sealed partial class RunsViewModel : ObservableObject
{
    public const int PageSize = 100;

    private readonly AppServices services;
    private readonly ITaskNavigation navigation;
    private List<AgentTaskInfo> tasks = [];
    private bool ready;

    public RunsViewModel(AppServices services, ITaskNavigation navigation, string? taskId = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(navigation);
        this.services = services;
        this.navigation = navigation;
        taskFilter = taskId is null ? AllTasks : new Choice(taskId, taskId);
        TaskChoices.Add(taskFilter);
        ready = true;
    }

    private static readonly Choice AllTasks = new("", "All tasks");

    /// <summary>The clock (tests replace it).</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.Now;

    public ObservableCollection<RunRowViewModel> Runs { get; } = [];
    public ObservableCollection<Choice> TaskChoices { get; } = [];

    public IReadOnlyList<Choice> Filters { get; } =
    [
        new("", "All"), new("succeeded", "OK"), new("failed", "Failed"), new("waiting", "Needs approval"), new("running", "Running"), new("queued", "Queued"),
    ];

    /// <summary>The status filter; empty for all.</summary>
    [ObservableProperty] private string status = "";
    [ObservableProperty] private Choice taskFilter;
    [ObservableProperty] private string? error;
    [ObservableProperty] private string? notice;
    [ObservableProperty] private bool loading;
    [ObservableProperty] private bool hasMore;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSelection))] private RunRowViewModel? selected;

    public bool HasSelection => Selected is not null;
    public bool IsEmpty => !Loading && Runs.Count == 0;
    public bool OneTask => TaskFilter.Value.Length > 0;
    public string Heading => OneTask ? TaskFilter.Label : "Run history";
    public string Subheading => OneTask
        ? "Runs of this task, newest first. Each run is a thread you can open and continue."
        : "Every run of every task, newest first. Each run is a thread you can open and continue.";

    public string RunsCount => Runs.Count.ToString(CultureInfo.InvariantCulture);
    public string RunsDetail => Runs.Count == 0 ? "None loaded" : $"Since {TaskApi.Day(Runs.Min(run => run.Run.QueuedAt), Now())}";
    public string SuccessRate
    {
        get
        {
            var ended = Runs.Count(run => run.Status is "succeeded" or "failed");
            return ended == 0 ? "—" : $"{(Runs.Count(run => run.Status == "succeeded") * 100 / ended).ToString(CultureInfo.InvariantCulture)}%";
        }
    }

    public string SuccessDetail =>
        $"{Runs.Count(run => run.Status == "succeeded")} OK · {Runs.Count(run => run.Status == "failed")} failed · {Runs.Count(run => run.Status == "waiting")} waiting";

    public string Spend => TaskApi.Cost(Runs.Sum(run => run.Run.CostUsd ?? 0));
    public string SpendDetail => $"{Runs.Count(run => run.Run.CostUsd is not null)} runs with a cost";

    public string AverageDuration
    {
        get
        {
            var ended = Runs.Where(run => run.Run is { StartedAt: not null, EndedAt: not null }).ToList();
            return ended.Count == 0 ? "—" : TaskApi.Span(TimeSpan.FromMilliseconds(ended.Average(run => run.Run.EndedAt!.Value - run.Run.StartedAt!.Value)));
        }
    }

    public string CountNote => $"Showing {Runs.Count.ToString(CultureInfo.InvariantCulture)} runs";

    partial void OnStatusChanged(string value)
    {
        if (ready) _ = LoadAsync();
    }

    partial void OnTaskFilterChanged(Choice value)
    {
        if (!ready) return;
        Selected = null;
        OnPropertyChanged(nameof(OneTask));
        OnPropertyChanged(nameof(Heading));
        OnPropertyChanged(nameof(Subheading));
        _ = LoadAsync();
    }

    /// <summary>The query of <c>GET /v1/task-runs</c> for the current filters.</summary>
    public (string? Status, string? TaskId) Query => (Status.Length > 0 ? Status : null, TaskFilter.Value.Length > 0 ? TaskFilter.Value : null);

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (!services.Host.IsConnected) return;
        Loading = true;
        Error = null;
        try
        {
            if (tasks.Count == 0) await LoadTasksAsync().ConfigureAwait(true);
            var (status, taskId) = Query;
            var runs = await services.Host.Tasks.TaskRunsAsync(PageSize, status, taskId).ConfigureAwait(true);
            Runs.Clear();
            foreach (var run in runs) Runs.Add(Row(run));
            HasMore = runs.Count == PageSize;
            if (Selected is { } selected) Selected = Runs.FirstOrDefault(run => run.Id == selected.Id);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally
        {
            Loading = false;
            Changed();
        }
    }

    private async Task LoadTasksAsync()
    {
        tasks = [.. await services.Host.Tasks.ListAsync().ConfigureAwait(true)];
        var current = TaskFilter;
        ready = false;
        try
        {
            TaskChoices.Clear();
            TaskChoices.Add(AllTasks);
            foreach (var task in tasks) TaskChoices.Add(new Choice(task.Id ?? "", task.Name));
            TaskFilter = TaskChoices.FirstOrDefault(choice => choice.Value == current.Value) ?? AllTasks;
            if (current.Value.Length > 0 && TaskFilter == AllTasks)
            {
                // A deleted task's runs can still be listed.
                TaskChoices.Add(current);
                TaskFilter = current;
            }
        }
        finally { ready = true; }
        OnPropertyChanged(nameof(Heading));
    }

    private RunRowViewModel Row(AgentTaskRunInfo run) =>
        new(run, tasks.FirstOrDefault(task => task.Id == run.TaskId), navigation, Now(),
            upstream => Runs.FirstOrDefault(row => row.Id == upstream)?.TaskName);

    [RelayCommand]
    private async Task LoadOlder()
    {
        if (Runs.Count == 0) return;
        try
        {
            var (status, taskId) = Query;
            var older = await services.Host.Tasks.TaskRunsAsync(PageSize, status, taskId, Runs.Min(run => run.Run.QueuedAt)).ConfigureAwait(true);
            foreach (var run in older.Where(run => Runs.All(row => row.Id != run.Id))) Runs.Add(Row(run));
            HasMore = older.Count == PageSize;
            Changed();
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    /// <summary>Re-reads one run (a <c>tasks</c> event named it), or the list.</summary>
    public async Task RefreshRunAsync(string? runId)
    {
        if (runId is null)
        {
            await LoadAsync().ConfigureAwait(true);
            return;
        }
        try
        {
            var run = await services.Host.Tasks.TaskRunAsync(runId).ConfigureAwait(true);
            Replace(run);
        }
        catch (DurableApiException) { /* It may be gone; the next load shows the truth. */ }
    }

    private void Replace(AgentTaskRunInfo run)
    {
        var row = Row(run);
        var index = Runs.ToList().FindIndex(each => each.Id == run.Id);
        var (status, taskId) = Query;
        var matches = (status is null || run.Status == status) && (taskId is null || run.TaskId == taskId);
        if (index >= 0)
        {
            if (matches) Runs[index] = row;
            else Runs.RemoveAt(index);
        }
        else if (matches) Runs.Insert(0, row);
        if (Selected?.Id == run.Id) Selected = matches ? row : null;
        Changed();
    }

    private void Changed()
    {
        foreach (var name in new[]
                 {
                     nameof(IsEmpty), nameof(RunsCount), nameof(RunsDetail), nameof(SuccessRate), nameof(SuccessDetail), nameof(Spend), nameof(SpendDetail),
                     nameof(AverageDuration), nameof(CountNote),
                 })
            OnPropertyChanged(name);
    }

    [RelayCommand] private void SetStatus(string value) => Status = value;
    [RelayCommand] private void Select(RunRowViewModel row) => Selected = row;
    [RelayCommand] private void CloseDetail() => Selected = null;
    [RelayCommand] private void ShowTasks() => navigation.ShowTasks();

    [RelayCommand]
    private void OpenThread(RunRowViewModel? row)
    {
        if ((row ?? Selected)?.Run.SessionId is { } session) navigation.OpenThread(session);
    }

    [RelayCommand]
    private void ViewTask(RunRowViewModel? row)
    {
        if ((row ?? Selected) is { } target) navigation.EditTask(target.Run.TaskId);
    }

    [RelayCommand]
    private async Task Cancel(RunRowViewModel? row)
    {
        if ((row ?? Selected) is not { } target) return;
        if (!services.Shell.Confirm("Cancel run", $"Cancel the run of \"{target.TaskName}\"? A queued run never starts; a running one is aborted.")) return;
        Error = null;
        try { Replace(await services.Host.Tasks.CancelRunAsync(target.Id).ConfigureAwait(true)); }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private async Task Rerun(RunRowViewModel? row)
    {
        if ((row ?? Selected) is not { } target) return;
        Error = null;
        try
        {
            var run = await services.Host.Tasks.RunAsync(target.Run.TaskId).ConfigureAwait(true);
            Notice = $"Run started: {target.TaskName}.";
            Replace(run);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }
}
