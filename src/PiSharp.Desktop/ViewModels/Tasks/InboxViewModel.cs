// Decision 0019 (PiSharp Desktop, P8): the Inbox of pages/inbox.html: what needs a person, from threads and task runs. Approvals (the host's
// /v1/desk/approvals, labelled with their thread or task run, answered inline: allow once, always, deny), open questions (a waiting thread's
// pending ask_user_question calls from the durable /interactions route, answered inline), recent failed runs (retry, open), and runs that
// finished while the person was away.
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Desktop.ViewModels.Threads;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Tasks;

/// <summary>An approval in the Inbox.</summary>
public sealed partial class InboxApprovalViewModel : ObservableObject
{
    private readonly AppServices services;
    private readonly ITaskNavigation navigation;

    public InboxApprovalViewModel(AppServices services, ITaskNavigation navigation, DeskApproval approval, AgentTaskInfo? task, AgentTaskRunInfo? run, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(navigation);
        this.services = services;
        this.navigation = navigation;
        Approval = approval;
        var thread = navigation.Threads.FirstOrDefault(each => each.SessionId == approval.SessionId);
        IsTaskRun = approval.Source?.Kind == "task-run";
        Where = IsTaskRun ? "in task run" : "in thread";
        WhereName = IsTaskRun ? task?.Name ?? run?.TaskName ?? thread?.Name ?? approval.Source?.AgentTaskId ?? "a task" : thread?.Name ?? approval.SessionId;
        var projectId = IsTaskRun ? task?.ProjectId ?? thread?.ProjectId : thread?.ProjectId;
        ProjectName = navigation.Projects.FirstOrDefault(project => project.Id == projectId)?.Name ?? "";
        Worktree = thread?.Workspace == "worktree" || task?.Workspace?.Mode is "worktree-per-run" or "reuse-worktree";
        ModelName = IsTaskRun && task is not null ? TaskApi.ModelName(navigation.Catalog, task.Model) : "";
        Title = ApprovalRow.TitleOf(approval);
        // Security review 2026-12-17 (L2, H3): as the thread's card (ApprovalRow): marks for hidden characters, the host's notice, and no
        // "Always" on a call that asks every time.
        Detail = VisibleText.Of(ApprovalRow.Describe(approval));
        AlwaysLabel = ApprovalRow.AlwaysText(approval);
        IsAlwaysAsk = DeskToolCatalog.AlwaysAsks(approval.Tool) || approval.EveryTime;
        CanAlways = !approval.EveryTime;
        Waiting = $"waiting {Ago(approval.CreatedAt, now)} · {TaskApi.Clock((long)approval.CreatedAt)}";
        if (run is not null)
            RunLine = $"Started {(run.StartedAt is { } started ? TaskApi.Clock(started) : "—")} by {TaskApi.ReasonText(run.Reason).ToLowerInvariant()} · the run is paused until you answer";
    }

    public DeskApproval Approval { get; }
    public bool IsTaskRun { get; }
    public string Title { get; }
    public string Tool => Approval.Tool;
    public string Where { get; }
    public string WhereName { get; }
    public string ProjectName { get; }
    public bool Worktree { get; }
    public string ModelName { get; }
    public string Detail { get; }
    public string AlwaysLabel { get; }
    /// <summary>A tool that changes the app: it asks in every access mode (decision 0020), or a call that reaches the app's data folder.</summary>
    public bool IsAlwaysAsk { get; }
    /// <summary>Whether "Always" is offered: not for a call that asks every time.</summary>
    public bool CanAlways { get; }
    /// <summary>Why the call asks whatever the access mode, else null.</summary>
    public string? Notice => Approval.Notice;
    public string Waiting { get; }
    public string? RunLine { get; }
    public string OpenLabel => IsTaskRun ? "Open run" : "Open thread";
    [ObservableProperty] private string? resolved;
    [ObservableProperty] private string? error;
    [ObservableProperty] private bool busy;

    [RelayCommand] private Task AllowOnce() => Decide(ApprovalChoices.AllowOnce, "Allowed once");
    [RelayCommand] private Task AllowAlways() => CanAlways ? Decide(ApprovalChoices.Always, "Always allowed") : Decide(ApprovalChoices.AllowOnce, "Allowed once");
    [RelayCommand] private Task Deny() => Decide(ApprovalChoices.Deny, "Denied");
    [RelayCommand] private void Open() => navigation.OpenThread(Approval.SessionId);

    /// <summary>Answers the approval (<c>POST /v1/desk/approvals/{id}</c>).</summary>
    public async Task Decide(string choice, string label)
    {
        if (Busy || Resolved is not null) return;
        Busy = true;
        Error = null;
        try
        {
            await services.Host.Desk.DecideAsync(Approval.Id, choice).ConfigureAwait(true);
            Resolved = $"{label} · {DateTime.Now.ToString("HH:mm", CultureInfo.CurrentCulture)}";
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally { Busy = false; }
    }

    internal static string Ago(double at, DateTimeOffset now)
    {
        var span = now - DateTimeOffset.FromUnixTimeMilliseconds((long)at);
        return span.TotalMinutes < 1 ? "just now" : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} min" : span.TotalDays < 1 ? $"{(int)span.TotalHours} h" : $"{(int)span.TotalDays} d";
    }
}

/// <summary>A waiting thread's question (or plan review) in the Inbox.</summary>
public sealed partial class InboxQuestionViewModel : ObservableObject, IThreadActions
{
    private readonly AppServices services;
    private readonly ITaskNavigation navigation;

    public InboxQuestionViewModel(AppServices services, ITaskNavigation navigation, DeskThread thread, PendingCall? call, bool plan)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(navigation);
        this.services = services;
        this.navigation = navigation;
        Thread = thread;
        IsPlan = plan;
        if (call is not null && !plan) Card = new QuestionRow(call, this);
        ProjectName = navigation.Projects.FirstOrDefault(project => project.Id == thread.ProjectId)?.Name ?? "";
        Where = thread.TaskRunId is not null ? "in task run" : "in thread";
        Title = plan ? "Plan ready for review" : "The agent has a question";
        When = TaskApi.Day((long)thread.CreatedAt, DateTimeOffset.Now);
    }

    public DeskThread Thread { get; }
    public QuestionRow? Card { get; }
    public bool HasCard => Card is not null;
    public bool IsPlan { get; }
    public string Title { get; }
    public string Where { get; }
    public string ThreadName => Thread.Name;
    public string ProjectName { get; }
    public string When { get; }
    [ObservableProperty] private string? resolved;

    [RelayCommand] private void Open() => navigation.OpenThread(Thread.SessionId);

    public Task DecideAsync(DeskApproval approval, string choice, string? reason) => services.Host.Desk.DecideAsync(approval.Id, choice, reason);

    /// <summary>Answers through <c>POST /v1/sessions/{s}/agents/{a}/interactions/{taskId}</c>.</summary>
    public async Task AnswerAsync(long taskId, JsonObject answer)
    {
        await services.Host.Device.AnswerInteractionAsync(Thread.SessionId, Thread.AgentId, taskId, answer).ConfigureAwait(true);
        Resolved = "Answered · " + DateTime.Now.ToString("HH:mm", CultureInfo.CurrentCulture);
    }

    public Task RetryAsync() => Task.CompletedTask;

    public void ChooseAnotherModel() => Open();
}

/// <summary>The Inbox screen.</summary>
public sealed partial class InboxViewModel : ObservableObject
{
    private readonly AppServices services;
    private readonly ITaskNavigation navigation;
    private List<AgentTaskInfo> tasks = [];
    private readonly Dictionary<string, AgentTaskRunInfo> runs = new(StringComparer.Ordinal);

    public InboxViewModel(AppServices services, ITaskNavigation navigation)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(navigation);
        this.services = services;
        this.navigation = navigation;
    }

    /// <summary>The clock (tests replace it).</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.Now;

    public ObservableCollection<InboxApprovalViewModel> Approvals { get; } = [];
    public ObservableCollection<InboxQuestionViewModel> Questions { get; } = [];
    public ObservableCollection<RunRowViewModel> Failures { get; } = [];
    public ObservableCollection<RunRowViewModel> Finished { get; } = [];

    /// <summary><c>all</c>, <c>approvals</c>, <c>questions</c> or <c>failures</c>.</summary>
    [ObservableProperty] private string section = "all";
    [ObservableProperty] private string? error;

    public int Count => Approvals.Count(approval => approval.Resolved is null) + Questions.Count(question => question.Resolved is null);
    public bool NeedsYou => Approvals.Count + Questions.Count > 0;
    public bool Nothing => !NeedsYou && Failures.Count == 0 && Finished.Count == 0;
    public string CountText => $"{Count.ToString(CultureInfo.InvariantCulture)} need you";

    [RelayCommand] private void SetSection(string value) => Section = value;

    /// <summary>Rebuilds the approvals from the main window's list (an <c>approvals</c> event), keeping decided cards' state.</summary>
    public void Refresh()
    {
        var now = Now();
        var kept = Approvals.ToDictionary(approval => approval.Approval.Id, StringComparer.Ordinal);
        Approvals.Clear();
        foreach (var approval in navigation.Approvals.OrderBy(approval => approval.CreatedAt))
        {
            if (kept.TryGetValue(approval.Id, out var existing))
            {
                Approvals.Add(existing);
                continue;
            }
            var task = tasks.FirstOrDefault(each => each.Id == approval.Source?.AgentTaskId);
            var run = approval.Source?.RunId is { } runId ? runs.GetValueOrDefault(runId) : null;
            var item = new InboxApprovalViewModel(services, navigation, approval, task, run, now);
            item.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(InboxApprovalViewModel.Resolved)) Counts(); };
            Approvals.Add(item);
        }
        Counts();
    }

    private void Counts()
    {
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(NeedsYou));
        OnPropertyChanged(nameof(Nothing));
    }

    [RelayCommand]
    public async Task LoadAsync()
    {
        Refresh();
        if (!services.Host.IsConnected) return;
        Error = null;
        try
        {
            tasks = [.. await services.Host.Tasks.ListAsync().ConfigureAwait(true)];
            foreach (var runId in navigation.Approvals.Select(approval => approval.Source?.RunId).OfType<string>().Distinct().Where(id => !runs.ContainsKey(id)))
            {
                try { runs[runId] = await services.Host.Tasks.TaskRunAsync(runId).ConfigureAwait(true); }
                catch (DurableApiException) { /* The card still shows without the run's line. */ }
            }
            Approvals.Clear();
            Refresh();
            await LoadQuestionsAsync().ConfigureAwait(true);
            var now = Now();
            var failed = await services.Host.Tasks.TaskRunsAsync(10, "failed").ConfigureAwait(true);
            Failures.Clear();
            foreach (var run in failed) Failures.Add(new RunRowViewModel(run, TaskOf(run.TaskId), navigation, now));
            var since = now.AddDays(-1).ToUnixTimeMilliseconds();
            var finished = await services.Host.Tasks.TaskRunsAsync(5, "succeeded").ConfigureAwait(true);
            Finished.Clear();
            foreach (var run in finished.Where(run => (run.EndedAt ?? 0) >= since)) Finished.Add(new RunRowViewModel(run, TaskOf(run.TaskId), navigation, now));
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally { Counts(); }
    }

    private AgentTaskInfo? TaskOf(string id) => tasks.FirstOrDefault(task => task.Id == id);

    private async Task LoadQuestionsAsync()
    {
        var approving = navigation.Approvals.Select(approval => approval.SessionId).ToHashSet(StringComparer.Ordinal);
        var items = new List<InboxQuestionViewModel>();
        foreach (var thread in navigation.Threads.Where(thread => thread.Waiting && !approving.Contains(thread.SessionId)))
        {
            JsonNode? pending = null;
            try { pending = await services.Host.Device.InteractionsAsync(thread.SessionId, thread.AgentId).ConfigureAwait(true); }
            catch (DurableApiException) { /* Show the thread without the form. */ }
            var calls = (pending as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            if (calls.Count == 0)
            {
                items.Add(new InboxQuestionViewModel(services, navigation, thread, null, plan: false));
                continue;
            }
            foreach (var call in calls)
            {
                var plan = call["kind"]?.GetValue<string>() == "plan";
                var pendingCall = new PendingCall(call["taskId"]?.GetValue<long>() ?? 0, call["callId"]?.GetValue<string>() ?? "",
                    plan ? "exit_plan_mode" : "ask_user_question", call["details"] as JsonObject ?? new JsonObject());
                var item = new InboxQuestionViewModel(services, navigation, thread, pendingCall, plan);
                item.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(InboxQuestionViewModel.Resolved)) Counts(); };
                items.Add(item);
            }
        }
        Questions.Clear();
        foreach (var item in items) Questions.Add(item);
    }

    [RelayCommand]
    private void OpenRun(RunRowViewModel row)
    {
        if (row.Run.SessionId is { } session) navigation.OpenThread(session);
    }

    [RelayCommand]
    private async Task Retry(RunRowViewModel row)
    {
        Error = null;
        try
        {
            var run = await services.Host.Tasks.RunAsync(row.Run.TaskId).ConfigureAwait(true);
            if (run.SessionId is { } session) services.Notifier.Notify("Run started", row.TaskName, () => navigation.OpenThread(session));
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    [RelayCommand] private void ShowRuns() => navigation.ShowRuns(null);
}
