// Decision 0019 (PiSharp Desktop, P8 app side): simple working list views over the Agent Tasks API, as navigation targets until the full task
// editor lands. Tasks (GET /v1/tasks; enable, run now, pause or resume all), Runs (GET /v1/task-runs, filtered by status; open the run's
// thread) and Inbox (the host's approvals with allow once / always / deny, threads waiting on a question, recent failed runs).
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Tasks;

/// <summary>What the task screens need from the main window.</summary>
public interface ITaskNavigation
{
    void OpenThread(string sessionId);
    IReadOnlyList<DeskProject> Projects { get; }
    IReadOnlyList<DeskThread> Threads { get; }
    IReadOnlyList<DeskApproval> Approvals { get; }
}

/// <summary>A task row.</summary>
public sealed partial class TaskRowViewModel : ObservableObject
{
    private readonly TasksViewModel owner;

    public TaskRowViewModel(AgentTaskInfo task, string? projectName, TasksViewModel owner)
    {
        Info = task;
        this.owner = owner;
        enabled = task.Enabled;
        ProjectName = projectName ?? task.Cwd ?? "";
    }

    public AgentTaskInfo Info { get; private set; }
    public string Name => Info.Name;
    public string ProjectName { get; }
    public string Workspace => Info.Workspace?["mode"]?.ToString() switch { "worktree-per-run" => "new worktree per run", "reuse-worktree" => "reused worktree", _ => "project folder" };
    public string Schedule => TaskApi.Describe(Info);
    public string Model => Info.Model?.ModelId ?? "default";
    public string NextRun => Info.Enabled ? TaskApi.Time(Info.NextAt) : "paused";
    public string LastStatus => Info.LastRun?.Status ?? "";
    public string LastRun => Info.LastRun is { } run ? TaskApi.Time(run.EndedAt ?? run.StartedAt ?? run.QueuedAt) : "Never run";

    [ObservableProperty] private bool enabled;

    partial void OnEnabledChanged(bool value)
    {
        if (value != Info.Enabled) _ = owner.SetEnabledAsync(this, value);
    }

    internal void Replace(AgentTaskInfo task)
    {
        Info = task;
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand] private Task RunNow() => owner.RunNowAsync(this);
}

/// <summary>The Tasks screen.</summary>
public sealed partial class TasksViewModel : ObservableObject
{
    private readonly AppServices services;
    private readonly ITaskNavigation navigation;

    public TasksViewModel(AppServices services, ITaskNavigation navigation)
    {
        this.services = services;
        this.navigation = navigation;
    }

    public ObservableCollection<TaskRowViewModel> Tasks { get; } = [];

    [ObservableProperty] private bool loading;
    [ObservableProperty] private string? error;
    [ObservableProperty] private string? notice;
    [ObservableProperty] private bool paused;
    [ObservableProperty] private string filter = "all";

    public string Summary => $"{Tasks.Count.ToString(CultureInfo.InvariantCulture)} tasks · {Tasks.Count(task => task.Enabled).ToString(CultureInfo.InvariantCulture)} enabled";

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (!services.Host.IsConnected) return;
        Loading = true;
        Error = null;
        try
        {
            var tasks = await services.Host.Tasks.TasksAsync().ConfigureAwait(true);
            Tasks.Clear();
            foreach (var task in tasks)
                Tasks.Add(new TaskRowViewModel(task, navigation.Projects.FirstOrDefault(project => project.Id == task.ProjectId)?.Name, this));
            Paused = (await services.Host.Desk.StatusAsync().ConfigureAwait(true)).TasksPaused;
            OnPropertyChanged(nameof(Summary));
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally { Loading = false; }
    }

    internal async Task SetEnabledAsync(TaskRowViewModel row, bool enabled)
    {
        try
        {
            if (await services.Host.Tasks.SetEnabledAsync(row.Info.Id, enabled).ConfigureAwait(true) is { } updated) row.Replace(updated);
            OnPropertyChanged(nameof(Summary));
        }
        catch (DurableApiException failure)
        {
            Error = failure.Message;
            row.Enabled = row.Info.Enabled;
        }
    }

    internal async Task RunNowAsync(TaskRowViewModel row)
    {
        try
        {
            var run = await services.Host.Tasks.RunNowAsync(row.Info.Id).ConfigureAwait(true);
            Notice = run is null ? $"{row.Name} started." : $"{row.Name}: run {run.Id} {run.Status}.";
            if (run?.SessionId is { } session) services.Notifier.Notify("Task started", row.Name, () => navigation.OpenThread(session));
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private async Task TogglePauseAll()
    {
        try { Paused = await services.Host.Tasks.PauseAllAsync(!Paused).ConfigureAwait(true); }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private void NewTask() => Notice = "The task editor is coming in a later phase. Create tasks with `pisharp durable tasks` for now.";
}

/// <summary>A run row.</summary>
public sealed record RunRowViewModel(AgentTaskRunInfo Run)
{
    public string Status => Run.Status;
    public string TaskName => Run.TaskName ?? Run.TaskId ?? "";
    public string Trigger => Run.Reason is { } reason
        ? reason.Kind + (reason.Detail is { } detail ? " · " + Transcript.Describe(detail) : "")
        : "";
    public string Started => Run.StartedAt is { } at ? TaskApi.Time(at) : "Not started";
    public string Duration => Run.StartedAt is { } start
        ? Format(TimeSpan.FromMilliseconds((Run.EndedAt ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) - start)) + (Run.EndedAt is null ? " and counting" : "")
        : "—";
    public string Cost => Run.CostUsd is { } cost ? "$" + cost.ToString("0.00", CultureInfo.InvariantCulture) : "—";
    public bool HasThread => Run.SessionId is not null;

    private static string Format(TimeSpan span) => span.TotalHours >= 1
        ? $"{(int)span.TotalHours}h {span.Minutes}m"
        : span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes}m {span.Seconds}s" : $"{span.Seconds}s";
}

/// <summary>The Runs screen.</summary>
public sealed partial class RunsViewModel : ObservableObject
{
    private readonly AppServices services;
    private readonly ITaskNavigation navigation;

    public RunsViewModel(AppServices services, ITaskNavigation navigation)
    {
        this.services = services;
        this.navigation = navigation;
    }

    public ObservableCollection<RunRowViewModel> Runs { get; } = [];
    public IReadOnlyList<Choice> Filters { get; } =
    [
        new("", "All"), new("succeeded", "OK"), new("failed", "Failed"), new("waiting", "Needs approval"), new("queued", "Queued"),
    ];

    [ObservableProperty] private Choice? filter;
    [ObservableProperty] private string? error;
    [ObservableProperty] private string stats = "";

    partial void OnFilterChanged(Choice? value) => _ = LoadAsync();

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (!services.Host.IsConnected) return;
        Error = null;
        try
        {
            var runs = await services.Host.Tasks.RunsAsync(100, Filter?.Value is { Length: > 0 } status ? status : null).ConfigureAwait(true);
            Runs.Clear();
            foreach (var run in runs) Runs.Add(new RunRowViewModel(run));
            var ended = runs.Count(run => run.Status is "succeeded" or "failed");
            var ok = runs.Count(run => run.Status == "succeeded");
            Stats = $"{runs.Count.ToString(CultureInfo.InvariantCulture)} runs · " +
                (ended > 0 ? $"{(ok * 100 / ended).ToString(CultureInfo.InvariantCulture)}% succeeded" : "none finished") +
                $" · ${runs.Sum(run => run.CostUsd ?? 0).ToString("0.00", CultureInfo.InvariantCulture)} spent";
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    [RelayCommand] private void SetFilter(Choice choice) => Filter = choice;

    [RelayCommand]
    private void OpenThread(RunRowViewModel row)
    {
        if (row.Run.SessionId is { } session) navigation.OpenThread(session);
    }
}

/// <summary>An approval in the Inbox.</summary>
public sealed partial class InboxApprovalViewModel : ObservableObject
{
    private readonly AppServices services;
    private readonly ITaskNavigation navigation;

    public InboxApprovalViewModel(AppServices services, ITaskNavigation navigation, DeskApproval approval, string where)
    {
        this.services = services;
        this.navigation = navigation;
        Approval = approval;
        Where = where;
        Detail = Threads.ApprovalRow.Describe(approval);
        AlwaysLabel = Threads.ApprovalRow.AlwaysText(approval);
    }

    public DeskApproval Approval { get; }
    public string Tool => Approval.Tool;
    public string Where { get; }
    public string Detail { get; }
    public string AlwaysLabel { get; }
    public string Waiting => SidebarGrouping.Ago(Approval.CreatedAt, DateTimeOffset.UtcNow);
    [ObservableProperty] private string? resolved;
    [ObservableProperty] private string? error;

    [RelayCommand] private Task AllowOnce() => Decide(ApprovalChoices.AllowOnce, "Allowed once");
    [RelayCommand] private Task AllowAlways() => Decide(ApprovalChoices.Always, "Always allowed");
    [RelayCommand] private Task Deny() => Decide(ApprovalChoices.Deny, "Denied");
    [RelayCommand] private void Open() => navigation.OpenThread(Approval.SessionId);

    private async Task Decide(string choice, string label)
    {
        try
        {
            await services.Host.Desk.DecideAsync(Approval.Id, choice).ConfigureAwait(true);
            Resolved = label;
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }
}

/// <summary>A thread waiting on a question, in the Inbox.</summary>
public sealed record InboxQuestion(DeskThread Thread)
{
    public string Title => Thread.Name;
}

/// <summary>The Inbox screen.</summary>
public sealed partial class InboxViewModel : ObservableObject
{
    private readonly AppServices services;
    private readonly ITaskNavigation navigation;

    public InboxViewModel(AppServices services, ITaskNavigation navigation)
    {
        this.services = services;
        this.navigation = navigation;
    }

    public ObservableCollection<InboxApprovalViewModel> Approvals { get; } = [];
    public ObservableCollection<InboxQuestion> Questions { get; } = [];
    public ObservableCollection<RunRowViewModel> Failures { get; } = [];

    [ObservableProperty] private string? error;
    public int Count => Approvals.Count + Questions.Count;

    /// <summary>Rebuilds approvals and questions from the main window's lists.</summary>
    public void Refresh()
    {
        Approvals.Clear();
        foreach (var approval in navigation.Approvals.OrderBy(approval => approval.CreatedAt))
        {
            var thread = navigation.Threads.FirstOrDefault(each => each.SessionId == approval.SessionId);
            var where = approval.Source?.Kind == "task-run" ? $"in task run {approval.Source.RunId}" : $"in thread {thread?.Name ?? approval.SessionId}";
            Approvals.Add(new InboxApprovalViewModel(services, navigation, approval, where));
        }
        Questions.Clear();
        var approving = navigation.Approvals.Select(approval => approval.SessionId).ToHashSet(StringComparer.Ordinal);
        foreach (var thread in navigation.Threads.Where(thread => thread.Waiting && !approving.Contains(thread.SessionId))) Questions.Add(new InboxQuestion(thread));
        OnPropertyChanged(nameof(Count));
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        Refresh();
        if (!services.Host.IsConnected) return;
        try
        {
            var failed = await services.Host.Tasks.RunsAsync(10, "failed").ConfigureAwait(true);
            Failures.Clear();
            foreach (var run in failed) Failures.Add(new RunRowViewModel(run));
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    [RelayCommand] private void OpenQuestion(InboxQuestion question) => navigation.OpenThread(question.Thread.SessionId);

    [RelayCommand]
    private void OpenRun(RunRowViewModel row)
    {
        if (row.Run.SessionId is { } session) navigation.OpenThread(session);
    }
}
