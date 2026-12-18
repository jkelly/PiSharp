// Decision 0019 (PiSharp Desktop): the main window. It connects to the host (HostConnection), loads projects, threads, approvals, models and
// status from /v1/desk, then follows /v1/desk/events (one snapshot of each on connect, then changes) and keeps the sidebar, the open thread,
// the Inbox and the title bar's host pill current. A new approval raises a notification. Pages are view models (Welcome, Thread, Tasks, Runs,
// Inbox, Settings) shown through DataTemplates; dialogs and the command palette are overlays. mcp and 	ools events (decision 0020)
// refresh Settings › Tools & MCP and the open thread's Tools chip. computer events (decision 0021) show or hide the "agent is using your
// computer" banner, keep the stop hotkey registered, and refresh the Tools chip and Settings › Computer use.
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Desktop.ViewModels.Tasks;
using PiSharp.Desktop.ViewModels.Threads;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels;

/// <summary>The first-launch and empty state: host, provider, first project.</summary>
public sealed partial class WelcomeViewModel(MainViewModel main) : ObservableObject
{
    public MainViewModel Main { get; } = main;
}

/// <summary>The main window.</summary>
public sealed partial class MainViewModel : ObservableObject, ITaskNavigation, IThreadRowActions, IDisposable
{
    private readonly AppServices services;
    private readonly Action<string> applyTheme;
    private readonly HashSet<string> seenApprovals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> notifiedRuns = new(StringComparer.Ordinal);
    private CancellationTokenSource? events;
    private bool approvalsSeeded;

    public MainViewModel(AppServices services, Action<string>? applyTheme = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
        this.applyTheme = applyTheme ?? (_ => { });
        Welcome = new WelcomeViewModel(this);
        currentPage = Welcome;
        services.Host.StateChanged += state => services.Ui.Post(() => OnHostState(state));
        theme = services.Preferences.Theme;
    }

    public AppServices Services => services;
    public WelcomeViewModel Welcome { get; }
    public ObservableCollection<ProjectGroupViewModel> Groups { get; } = [];
    public ObservableCollection<PeerViewDto> NetworkPeers { get; } = [];

    public IReadOnlyList<DeskProject> Projects { get; private set; } = [];
    public IReadOnlyList<DeskThread> Threads { get; private set; } = [];
    public IReadOnlyList<DeskApproval> Approvals { get; private set; } = [];
    public DeskModelCatalog Catalog { get; private set; } = new();

    [ObservableProperty] private object currentPage;
    [ObservableProperty] private string activeNav = "welcome";
    [ObservableProperty] private OverlayViewModel? overlay;
    [ObservableProperty] private ThreadViewModel? currentThread;
    [ObservableProperty] private HostState hostState;
    [ObservableProperty] private string hostMessage = "";
    [ObservableProperty] private DeskStatus? status;
    [ObservableProperty] private int tasksCount;
    [ObservableProperty] private string? nextTaskText;
    [ObservableProperty] private string theme;
    [ObservableProperty] private string? error;

    public bool IsOffline => HostState == HostState.Unreachable;
    public bool IsStarting => HostState is HostState.Connecting or HostState.Starting or HostState.Idle;
    public bool IsConnected => HostState == HostState.Connected;
    public bool IsRemoteHost => services.Host.IsRemote;
    public string ActiveHostName => services.Host.ActiveHostName;
    public int InboxCount => Approvals.Count + Threads.Count(thread => thread.Waiting && !thread.IsSettled && !thread.IsArchived && Approvals.All(approval => approval.SessionId != thread.SessionId));
    public bool HasProvider => Catalog.Providers.Any(provider => provider.Connected);
    public bool HasProjects => Projects.Count > 0;

    /// <summary>"Host running · 6 tasks", "Remote: Workstation", "Starting host…", "Host not reachable".</summary>
    public string HostPill => HostState switch
    {
        HostState.Connected when services.Host.IsRemote => $"Remote: {services.Host.ActiveHostName}",
        HostState.Connected => Status is { } s
            ? $"Host running{(TasksCount > 0 ? $" · {TasksCount.ToString(CultureInfo.InvariantCulture)} tasks" : "")}{(s.TasksPaused ? " · paused" : "")}"
            : "Host running",
        HostState.Unreachable => "Host not reachable",
        HostState.Starting => "Starting host…",
        _ => "Connecting…",
    };

    /// <summary><c>ok</c>, <c>warn</c>, <c>failed</c>: the pill's dot.</summary>
    public string HostTone => HostState switch { HostState.Connected => "ok", HostState.Unreachable => "failed", _ => "running" };

    /// <summary>Raised when a notification asks for the window.</summary>
    public event Action? ActivateRequested;

    /// <summary>Raised when the app should exit (tray "Quit").</summary>
    public event Action? QuitRequested;

    private void OnHostState(HostState state)
    {
        HostState = state;
        HostMessage = services.Host.Message;
        OnPropertyChanged(nameof(IsOffline));
        OnPropertyChanged(nameof(IsStarting));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(IsRemoteHost));
        OnPropertyChanged(nameof(ActiveHostName));
        OnPropertyChanged(nameof(HostPill));
        OnPropertyChanged(nameof(HostTone));
    }

    partial void OnStatusChanged(DeskStatus? value) => OnPropertyChanged(nameof(HostPill));
    partial void OnTasksCountChanged(int value) => OnPropertyChanged(nameof(HostPill));

    /// <summary>Connects (starting the host when <paramref name="startIfMissing"/>) and loads everything.</summary>
    public async Task StartAsync(bool startIfMissing = true)
    {
        events?.Cancel();
        if (!await services.Host.ConnectAsync(startIfMissing).ConfigureAwait(true))
        {
            OnHostState(services.Host.State);
            return;
        }
        OnHostState(services.Host.State);
        await LoadAllAsync().ConfigureAwait(true);
        // A reattach (Retry, or a host that restarted elsewhere) replaced the clients the open thread was following.
        CurrentThread?.Reconnect();
        events = new CancellationTokenSource();
        var token = events.Token;
        _ = Task.Run(() => FollowEventsAsync(token), token);
    }

    [RelayCommand] private Task Retry() => StartAsync(startIfMissing: false);
    [RelayCommand] private Task StartHost() => StartAsync(startIfMissing: true);

    private DeskModelCatalog rawCatalog = new();
    private IReadOnlyList<DeskHarnessInfo> harnesses = [];

    /// <summary>Loads projects, threads, approvals, models, harnesses and status.</summary>
    public async Task LoadAllAsync()
    {
        try
        {
            var desk = services.Host.Desk;
            var projects = desk.ProjectsAsync();
            var threads = desk.ThreadsAsync();
            var approvals = desk.ApprovalsAsync();
            var models = desk.ModelsAsync();
            var harnessTask = TryLoadHarnessesAsync(desk);
            var status = desk.StatusAsync();
            Projects = await projects.ConfigureAwait(true);
            Threads = await threads.ConfigureAwait(true);
            SetApprovals(await approvals.ConfigureAwait(true));
            rawCatalog = await models.ConfigureAwait(true);
            harnesses = await harnessTask.ConfigureAwait(true);
            Catalog = rawCatalog.WithHarnesses(harnesses);
            CurrentThread?.Composer.RefreshCatalog(Catalog);
            Status = await status.ConfigureAwait(true);
            Regroup();
            OnPropertyChanged(nameof(HasProvider));
            OnPropertyChanged(nameof(HasProjects));
            if (CurrentPage is WelcomeViewModel && Threads.Count > 0) OpenThread(Threads[0].SessionId);
            _ = LoadTaskCountAsync();
            _ = LoadComputerAsync();
            _ = LoadNetworkPeersAsync();
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    /// <summary>Loads configured peers from the local host for the title-bar Host Switcher.</summary>
    public async Task LoadNetworkPeersAsync()
    {
        if (!services.Host.IsConnected) return;
        try
        {
            var snap = await services.Host.LocalDesk.NetworkAsync().ConfigureAwait(true);
            services.Ui.Post(() =>
            {
                NetworkPeers.Clear();
                foreach (var p in snap.Peers) NetworkPeers.Add(p);
            });
        }
        catch (DurableApiException) { }
        catch (HttpRequestException) { }
    }

    /// <summary>Switches the active workspace target to a paired peer (or back to This PC when peerId is null).</summary>
    public async Task SwitchHostAsync(string? peerId, string? name = null, string? kind = null)
    {
        if (!services.Host.IsConnected || !CanLeavePage()) return;
        if (services.Host.ActivePeerId == peerId) return;
        events?.Cancel();
        CurrentThread?.Dispose();
        CurrentThread = null;
        Overlay = null;
        Error = null;
        services.Host.SwitchTarget(peerId, name, kind);
        OnHostState(services.Host.State);
        CurrentPage = Welcome;
        ActiveNav = "welcome";
        await LoadAllAsync().ConfigureAwait(true);
        events = new CancellationTokenSource();
        var token = events.Token;
        _ = Task.Run(() => FollowEventsAsync(token), token);
    }

    [RelayCommand] private Task SwitchToLocalHostAsync() => SwitchHostAsync(null);

    [RelayCommand]
    private void OpenNetworkSettings()
    {
        Navigate("settings");
        if (CurrentPage is SettingsViewModel settings) settings.Section = SettingsViewModel.Network;
    }

    private static async Task<IReadOnlyList<DeskHarnessInfo>> TryLoadHarnessesAsync(DeskClient desk)
    {
        try { return await desk.HarnessesAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is DurableApiException or System.Text.Json.JsonException) { return []; }
    }

    private async Task RefreshHarnessesCatalogAsync()
    {
        if (!services.Host.IsConnected) return;
        harnesses = await TryLoadHarnessesAsync(services.Host.Desk).ConfigureAwait(true);
        var merged = rawCatalog.WithHarnesses(harnesses);
        services.Ui.Post(() => ApplyMergedCatalog(merged));
    }

    // ---- Decision 0021: computer use's banner and stop hotkey ----

    private string? stopHotkey;
    private int computerVersion;

    /// <summary>The last computer-use status.</summary>
    [ObservableProperty] private ComputerStatusInfo? computerStatus;

    /// <summary>Why the stop hotkey could not be registered, or null.</summary>
    [ObservableProperty] private string? hotkeyError;

    /// <summary>Reads the settings (registering the stop hotkey when it changed) and the status (showing or hiding the banner).</summary>
    public async Task LoadComputerAsync()
    {
        if (!services.Host.IsConnected) return;
        var version = ++computerVersion;
        try
        {
            var settings = await services.Host.Desk.ComputerSettingsAsync().ConfigureAwait(true);
            if (settings.StopHotkey != stopHotkey)
            {
                stopHotkey = settings.StopHotkey;
                HotkeyError = services.Computer.SetStopHotkey(settings.StopHotkey, () => services.Ui.Post(() => _ = StopComputerAsync()));
                if (HotkeyError is not null) Error = "Computer use: " + HotkeyError;
            }
            ComputerStatus = await services.Host.Desk.ComputerStatusAsync().ConfigureAwait(true);
            services.Computer.ShowBanner(BannerText(ComputerStatus, Threads, stopHotkey));
            // The host lists a thread for a minute after its last action and sends no event when that minute ends: look again then.
            if (ComputerStatus.Active.Count > 0) _ = RecheckComputerAsync(version);
        }
        catch (DurableApiException failure) when (failure.Code == "not_found") { /* A host without computer use. */ }
        catch (DurableApiException failure) { Error = failure.Message; }
        catch (HttpRequestException) { /* The event stream's health check reports a lost host. */ }
    }

    private async Task RecheckComputerAsync(int version)
    {
        await Task.Delay(ComputerRecheck).ConfigureAwait(true);
        if (version == computerVersion) await LoadComputerAsync().ConfigureAwait(true);
    }

    /// <summary>How long after a status with active threads the app reads it again (tests shorten it).</summary>
    internal static TimeSpan ComputerRecheck { get; set; } = TimeSpan.FromSeconds(62);

    /// <summary>"PiSharp agent is using your computer · Fix the build · Ctrl+Alt+Escape to stop", or null when no thread is.</summary>
    public static string? BannerText(ComputerStatusInfo? status, IReadOnlyList<DeskThread> threads, string? hotkey)
    {
        ArgumentNullException.ThrowIfNull(threads);
        if (status is not { Active.Count: > 0 }) return null;
        var names = status.Active
            .Select(use => threads.FirstOrDefault(thread => thread.SessionId == use.SessionId)?.Name is { Length: > 0 } name ? name : "a thread")
            .Distinct(StringComparer.Ordinal).ToList();
        var who = names.Count == 1 ? names[0] : $"{names.Count.ToString(CultureInfo.InvariantCulture)} threads";
        var stop = string.IsNullOrWhiteSpace(hotkey) ? "" : $" · {PrettyChord(hotkey)} to stop";
        return $"PiSharp agent is using your computer · {who}{stop}";
    }

    /// <summary>"ctrl+alt+escape" → "Ctrl+Alt+Escape".</summary>
    public static string PrettyChord(string chord) =>
        string.Join('+', chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Length <= 1 ? part.ToUpperInvariant() : char.ToUpperInvariant(part[0]) + part[1..].ToLowerInvariant()));

    /// <summary>A <c>computer</c> event: the banner, the open thread's Tools chip and Settings › Computer use.</summary>
    public async Task OnComputerChangedAsync()
    {
        await LoadComputerAsync().ConfigureAwait(true);
        if (CurrentThread is { } thread) await thread.Tools.OnComputerChangedAsync().ConfigureAwait(true);
        if (CurrentPage is SettingsViewModel settings) await settings.ToolsPage.Computer.OnComputerChangedAsync().ConfigureAwait(true);
    }

    /// <summary>The stop hotkey (and the tray's Stop): aborts every computer-using run and turns computer use off.</summary>
    [RelayCommand]
    public async Task StopComputerAsync()
    {
        try
        {
            var stopped = await services.Host.Desk.StopComputerAsync().ConfigureAwait(true);
            services.Computer.ShowBanner(null);
            if (stopped.Count > 0)
                services.Notifier.Notify("Computer use stopped", stopped.Count == 1
                    ? "The agent was stopped and computer use is off in its thread."
                    : $"{stopped.Count.ToString(CultureInfo.InvariantCulture)} agents were stopped and computer use is off in their threads.");
            await LoadComputerAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = "Stopping computer use failed: " + failure.Message; }
        catch (HttpRequestException failure) { Error = "Stopping computer use failed: " + failure.Message; }
    }

    private async Task LoadTaskCountAsync()
    {
        try
        {
            var tasks = await services.Host.Tasks.ListAsync().ConfigureAwait(true);
            TasksCount = tasks.Count(task => task.Enabled);
            var next = tasks.Where(task => task.Enabled && task.NextAt > 0).OrderBy(task => task.NextAt).FirstOrDefault();
            NextTaskText = next is null ? null : $"Next task: {next.Name} at {TaskApi.Day(next.NextAt, DateTimeOffset.Now)}";
        }
        catch (DurableApiException) { TasksCount = 0; }
    }

    private async Task FollowEventsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var item in services.Host.Desk.EventsAsync(cancellationToken).ConfigureAwait(false))
            {
                var evt = item;
                if (evt.Type == "disconnected")
                {
                    var healthy = await services.Host.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
                    if (healthy) continue;
                    // The host may have restarted on another port: host.json then names it, and this stream (bound to the old address) never
                    // would. Reattach; StartAsync ends this loop. Each failed retry of the stream checks again (1 s doubling to 15 s).
                    if (await services.Host.MovedAsync(cancellationToken).ConfigureAwait(false))
                    {
                        services.Ui.Post(() => _ = StartAsync(startIfMissing: false));
                        return;
                    }
                    services.Ui.Post(() => services.Host.MarkUnreachable("The host stopped answering. " + Transcript.Describe(evt.Data)));
                    continue;
                }
                services.Ui.Post(() => Handle(evt));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    /// <summary>Applies one desk event.</summary>
    public void Handle(DeskEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        try
        {
            switch (evt.Type)
            {
                case "connected":
                    if (services.Host.State != HostState.Connected) _ = StartAsync(false);
                    break;
                case "approvals":
                    SetApprovals(DeskJson.Read<List<DeskApproval>>(evt.Data) ?? []);
                    Regroup();
                    break;
                case "threads":
                    Threads = DeskJson.Read<List<DeskThread>>(evt.Data) ?? [];
                    if (CurrentThread is { } open && Threads.FirstOrDefault(thread => thread.SessionId == open.SessionId) is { } record) open.UpdateThread(record);
                    Regroup();
                    break;
                case "status":
                    Status = DeskJson.Read<DeskStatus>(evt.Data);
                    break;
                case "tasks":
                    _ = OnTasksChangedAsync(DeskJson.Read<DeskTaskChange>(evt.Data) ?? new DeskTaskChange());
                    break;
                case "mcp":
                    var change = DeskJson.Read<McpChange>(evt.Data) ?? new McpChange();
                    if (CurrentPage is SettingsViewModel settings) _ = settings.ToolsPage.OnMcpChangedAsync(change);
                    if (CurrentThread is { } thread) _ = thread.Tools.OnMcpChangedAsync();
                    break;
                case "tools":
                    if (CurrentPage is SettingsViewModel page) _ = page.ToolsPage.OnToolsChangedAsync();
                    break;
                case "computer":
                    _ = OnComputerChangedAsync();
                    break;
                case "models":
                    _ = RefreshCatalogAsync();
                    break;
                case "local-llama":
                    if (CurrentPage is SettingsViewModel localSettings) _ = localSettings.LocalModelsPage.OnLocalLlamaChangedAsync();
                    break;
                case "network":
                    _ = LoadNetworkPeersAsync();
                    if (CurrentPage is SettingsViewModel netSettings) _ = netSettings.NetworkPage.OnNetworkChangedAsync();
                    break;
                case "harnesses":
                    _ = RefreshHarnessesCatalogAsync();
                    if (CurrentPage is SettingsViewModel harnessesPage && harnessesPage.HarnessesPage.Loaded)
                        _ = harnessesPage.HarnessesPage.LoadAsync();
                    break;
            }
        }
        catch (System.Text.Json.JsonException failure) { Error = "The host sent an event the app cannot read: " + failure.Message; }
    }

    /// <summary>A <c>tasks</c> event: refreshes what it names on the open page, and raises a notification when a run starts waiting or fails.</summary>
    public async Task OnTasksChangedAsync(DeskTaskChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        _ = LoadTaskCountAsync();
        try
        {
            switch (CurrentPage)
            {
                case TasksViewModel tasks: await tasks.RefreshAsync(change.TaskId).ConfigureAwait(true); break;
                case RunsViewModel runs: await runs.RefreshRunAsync(change.RunId).ConfigureAwait(true); break;
                case InboxViewModel inbox when change.RunId is not null: await inbox.LoadAsync().ConfigureAwait(true); break;
            }
            if (change.RunId is { } runId && services.Host.IsConnected)
                NotifyRun(await services.Host.Tasks.TaskRunAsync(runId).ConfigureAwait(true));
        }
        catch (DurableApiException) { /* The run may be gone; the next event or load shows the truth. */ }
        catch (HttpRequestException) { /* The event stream's health check reports a lost host. */ }
    }

    /// <summary>Shows a notification when a run is <c>waiting</c> or <c>failed</c>, once per run and status; clicking it opens the run's thread.</summary>
    public void NotifyRun(AgentTaskRunInfo run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.Status is not ("waiting" or "failed")) return;
        if (notifiedRuns.TryGetValue(run.Id, out var last) && last == run.Status) return;
        notifiedRuns[run.Id] = run.Status;
        var name = run.TaskName.Length > 0 ? run.TaskName : run.TaskId;
        // An approval already raised its own notification for the same wait.
        if (run.Status == "waiting" && (!services.Preferences.NotifyApprovals || Approvals.Any(approval => approval.SessionId == run.SessionId))) return;
        var (title, text) = run.Status == "waiting"
            ? ("Task run needs you", $"{name} is waiting for an approval or an answer.")
            : ("Task run failed", $"{name}: {Cut(run.Error is { Length: > 0 } error ? error : "the run failed.", 140)}");
        var session = run.SessionId;
        services.Notifier.Notify(title, text, () =>
        {
            if (session is not null) OpenThread(session);
            else ShowRuns(run.TaskId);
            ActivateRequested?.Invoke();
        });
    }

    private void SetApprovals(IReadOnlyList<DeskApproval> approvals)
    {
        Approvals = approvals;
        foreach (var approval in approvals)
        {
            if (!seenApprovals.Add(approval.Id) || !approvalsSeeded || !services.Preferences.NotifyApprovals) continue;
            var thread = Threads.FirstOrDefault(each => each.SessionId == approval.SessionId);
            var who = approval.Source?.Kind == "task-run" ? "A task run" : thread?.Name is { Length: > 0 } name ? name : "A thread";
            var session = approval.SessionId;
            services.Notifier.Notify("Approval needed", $"{who} wants to run {approval.Tool}: {Cut(ApprovalRow.Describe(approval), 120)}", () =>
            {
                OpenThread(session);
                ActivateRequested?.Invoke();
            });
        }
        approvalsSeeded = true;
        CurrentThread?.UpdateApprovals(approvals);
        if (CurrentPage is InboxViewModel inbox) inbox.Refresh();
        OnPropertyChanged(nameof(InboxCount));
    }

    private static string Cut(string text, int length) => text.Length > length ? text[..length] + "…" : text;

    /// <summary>Rebuilds the sidebar, keeping each project's expanded state and the active thread.</summary>
    public void Regroup()
    {
        var expanded = Groups.ToDictionary(group => group.Key, group => (group.IsExpanded, group.ShowAll), StringComparer.Ordinal);
        Groups.Clear();
        foreach (var group in SidebarGrouping.Group(Projects, Threads, Approvals, DateTimeOffset.UtcNow, this))
        {
            if (expanded.TryGetValue(group.Key, out var state))
            {
                group.IsExpanded = state.IsExpanded;
                group.ShowAll = state.ShowAll;
            }
            foreach (var row in group.All) row.IsActive = row.SessionId == CurrentThread?.SessionId && ActiveNav == "thread";
            Groups.Add(group);
        }
        OnPropertyChanged(nameof(InboxCount));
    }

    // ---- navigation ----

    /// <summary>Opens a thread by session id.</summary>
    public void OpenThread(string sessionId)
    {
        if (CurrentThread?.SessionId == sessionId && ActiveNav == "thread") return;
        var thread = Threads.FirstOrDefault(each => each.SessionId == sessionId);
        if (thread is null)
        {
            // A task run's thread may be newer than the last threads event.
            _ = ReloadThreadsAndOpenAsync(sessionId);
            return;
        }
        if (!CanLeavePage()) return;
        CurrentThread?.Dispose();
        var view = new ThreadViewModel(services, thread, Projects.FirstOrDefault(project => project.Id == thread.ProjectId), Catalog);
        view.Deleted += deleted =>
        {
            Threads = [.. Threads.Where(each => each.SessionId != deleted.SessionId)];
            CurrentThread = null;
            Navigate("welcome");
            Regroup();
        };
        view.SwitchHarnessRequested += (harnessId, selectedModel) =>
            _ = SwitchToHarnessAsync(view, harnessId, selectedModel);
        view.UpdateApprovals(Approvals);
        CurrentThread = view;
        CurrentPage = view;
        ActiveNav = "thread";
        if (services.Host.IsConnected) view.Start();
        Regroup();
    }

    [RelayCommand]
    private void OpenThreadRow(ThreadRowViewModel row) => OpenThread(row.SessionId);

    private async Task SwitchToHarnessAsync(ThreadViewModel source, string targetHarness, ModelRef selectedModel)
    {
        if (!services.Host.IsConnected) return;
        var projectId = source.Project?.Id ?? source.Thread.ProjectId ?? Projects.FirstOrDefault()?.Id;
        if (string.IsNullOrWhiteSpace(projectId))
        {
            source.Error = "Add a project folder first to start a thread on another harness.";
            return;
        }
        try
        {
            // Security review 2026-12-17 (M8): an external harness starts only in a folder the person trusted.
            if (!string.Equals(targetHarness, "pisharp", StringComparison.OrdinalIgnoreCase) &&
                !await HarnessTrustPrompt.EnsureAsync(services, projectId, HarnessTrustPrompt.NameOf(targetHarness)).ConfigureAwait(true))
            {
                source.Error = HarnessTrustPrompt.Declined;
                return;
            }
            var created = await services.Host.Desk.CreateThreadAsync(new NewThreadRequest
            {
                ProjectId = projectId,
                Harness = string.Equals(targetHarness, "pisharp", StringComparison.OrdinalIgnoreCase) ? null : targetHarness,
                Workspace = source.Thread.Workspace == "worktree" ? "worktree" : "in-place",
                Model = selectedModel,
                ThinkingLevel = source.Composer.ShowThinkingChip ? source.Composer.Thinking.Value : null,
                AccessMode = source.Composer.Access.Value,
                PlanMode = source.Composer.PlanMode ? true : null,
            }).ConfigureAwait(true);
            Threads = [created, .. Threads.Where(each => each.SessionId != created.SessionId)];
            OpenThread(created.SessionId);
        }
        catch (DurableApiException failure)
        {
            source.Error = failure.Message;
        }
    }

    // ---- a sidebar row's menu (IThreadRowActions) ----

    public Task SetSettledAsync(string sessionId, bool settled) => ChangeThreadAsync(sessionId, settled: settled);

    public Task SetArchivedAsync(string sessionId, bool archived) => ChangeThreadAsync(sessionId, archived: archived);

    private async Task ChangeThreadAsync(string sessionId, bool? settled = null, bool? archived = null)
    {
        if (!services.Host.IsConnected) return;
        try
        {
            if (await services.Host.Desk.UpdateThreadAsync(sessionId, settled: settled, archived: archived).ConfigureAwait(true) is not { } updated) return;
            Threads = [.. Threads.Select(each => each.SessionId == sessionId ? updated : each)];
            if (CurrentThread?.SessionId == sessionId) CurrentThread.UpdateThread(updated);
            Regroup();
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    public async Task DeleteAsync(string sessionId)
    {
        if (!services.Host.IsConnected || Threads.FirstOrDefault(each => each.SessionId == sessionId) is not { } thread) return;
        var worktree = thread.Workspace == "worktree";
        if (!services.Shell.Confirm("Delete thread", ThreadViewModel.DeleteText(thread.Name, worktree))) return;
        try
        {
            await services.Host.Desk.DeleteThreadAsync(sessionId, removeWorktree: worktree).ConfigureAwait(true);
            Threads = [.. Threads.Where(each => each.SessionId != sessionId)];
            if (CurrentThread?.SessionId == sessionId)
            {
                CurrentThread.Dispose();
                CurrentThread = null;
                Navigate("welcome");
            }
            Regroup();
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }
    private async Task ReloadThreadsAndOpenAsync(string sessionId)
    {
        if (!services.Host.IsConnected) return;
        try
        {
            Threads = await services.Host.Desk.ThreadsAsync().ConfigureAwait(true);
            Regroup();
        }
        catch (DurableApiException failure)
        {
            Error = failure.Message;
            return;
        }
        if (Threads.Any(each => each.SessionId == sessionId)) OpenThread(sessionId);
        else Error = "That thread is not on this host any more.";
    }

    /// <summary>False when the open page (the task editor) has unsaved changes the person wants to keep.</summary>
    private bool CanLeavePage() => CurrentPage is not TaskEditorViewModel editor || editor.ConfirmLeave();

    /// <summary>Opens the task editor: a new task, or <paramref name="taskId"/> read from the host.</summary>
    public void EditTask(string? taskId) => _ = EditTaskAsync(taskId);

    public async Task EditTaskAsync(string? taskId)
    {
        if (!services.Host.IsConnected || !CanLeavePage()) return;
        try
        {
            var tasks = await services.Host.Tasks.ListAsync().ConfigureAwait(true);
            var task = taskId is null ? null : tasks.FirstOrDefault(each => each.Id == taskId) ?? await services.Host.Tasks.GetAsync(taskId).ConfigureAwait(true);
            ShowPage(new TaskEditorViewModel(services, this, task, tasks), "tasks");
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    public void ShowTasks() => Navigate("tasks");

    public void ShowRuns(string? taskId)
    {
        if (!CanLeavePage()) return;
        var runs = new RunsViewModel(services, this, taskId);
        ShowPage(runs, "runs");
        _ = runs.LoadAsync();
    }

    private void ShowPage(object page, string nav)
    {
        Overlay = null;
        CurrentThread?.Dispose();
        CurrentThread = null;
        CurrentPage = page;
        ActiveNav = nav;
        Regroup();
    }

    [RelayCommand]
    public void Navigate(string page)
    {
        if (!CanLeavePage()) return;
        Overlay = null;
        object target = page switch
        {
            "tasks" => new TasksViewModel(services, this),
            "runs" => new RunsViewModel(services, this),
            "inbox" => new InboxViewModel(services, this),
            "settings" => Settings(),
            "thread" when CurrentThread is not null => CurrentThread,
            _ => Welcome,
        };
        if (page != "thread")
        {
            CurrentThread?.Dispose();
            CurrentThread = null;
        }
        CurrentPage = target;
        ActiveNav = target == Welcome ? "welcome" : page;
        switch (target)
        {
            case TasksViewModel tasks: _ = tasks.LoadAsync(); break;
            case RunsViewModel runs: _ = runs.LoadAsync(); break;
            case InboxViewModel inbox: _ = inbox.LoadAsync(); break;
            case SettingsViewModel settings: _ = settings.LoadAsync(); break;
        }
        Regroup();
    }

    /// <summary>Re-fetches /v1/desk/models and updates all active model pickers without restarting.</summary>
    public async Task RefreshCatalogAsync()
    {
        if (!services.Host.IsConnected) return;
        try
        {
            rawCatalog = await services.Host.Desk.ModelsAsync().ConfigureAwait(true);
            var merged = rawCatalog.WithHarnesses(harnesses);
            SettingsViewModel? reloadSettings = null;
            services.Ui.Post(() =>
            {
                ApplyMergedCatalog(merged);
                if (CurrentPage is SettingsViewModel settings && settings.CustomProvidersPage.Loaded && !settings.CustomProvidersPage.Busy)
                    reloadSettings = settings;
            });
            if (reloadSettings is not null) await reloadSettings.CustomProvidersPage.LoadAsync().ConfigureAwait(true);
        }
        catch (DurableApiException) { /* Next event or reconnect updates. */ }
        catch (HttpRequestException) { /* Event stream reports host loss. */ }
    }

    private void ApplyMergedCatalog(DeskModelCatalog merged)
    {
        Catalog = merged;
        OnPropertyChanged(nameof(Catalog));
        OnPropertyChanged(nameof(HasProvider));
        CurrentThread?.Composer.RefreshCatalog(merged);
        if (CurrentPage is SettingsViewModel settings) settings.RefreshCatalog(merged);
        else if (CurrentPage is TaskEditorViewModel taskEditor) taskEditor.RefreshCatalog(merged);
        if (Overlay is NewThreadViewModel newThread) newThread.RefreshCatalog(merged);
    }

    private SettingsViewModel Settings()
    {
        var settings = new SettingsViewModel(services, Catalog, name =>
        {
            Theme = name;
            applyTheme(name);
        }, Projects);
        settings.CustomProvidersPage.ShowDialog = Show;
        settings.CustomProvidersPage.RefreshCatalog = RefreshCatalogAsync;
        settings.LocalModelsPage.ShowDialog = Show;
        settings.LocalModelsPage.RefreshCatalog = RefreshCatalogAsync;
        settings.NetworkPage.ShowDialog = Show;
        settings.NetworkPage.RefreshCatalog = RefreshCatalogAsync;
        settings.NetworkPage.SwitchHost = (peerId, name, kind) => SwitchHostAsync(peerId, name, kind);
        settings.NetworkPage.RestartHost = async () =>
        {
            await StopHostAsync().ConfigureAwait(true);
            await StartAsync(startIfMissing: true).ConfigureAwait(true);
        };
        settings.ToolsPage.ShowDialog = Show;
        settings.HostAction += async restart =>
        {
            await StopHostAsync().ConfigureAwait(true);
            if (restart) await StartAsync(startIfMissing: true).ConfigureAwait(true);
        };
        return settings;
    }

    private void Show(OverlayViewModel overlay)
    {
        overlay.Close = () => { if (Overlay == overlay) Overlay = null; };
        Overlay = overlay;
    }

    [RelayCommand]
    private void NewThread(ProjectGroupViewModel? group)
    {
        if (!services.Host.IsConnected) return;
        if (Projects.Count == 0)
        {
            AddProject();
            return;
        }
        Show(new NewThreadViewModel(services, Projects, Catalog, group?.Project ?? CurrentThread?.Project, thread =>
        {
            Threads = [thread, .. Threads.Where(each => each.SessionId != thread.SessionId)];
            OpenThread(thread.SessionId);
        }));
    }

    [RelayCommand]
    private void AddProject()
    {
        if (!services.Host.IsConnected) return;
        Show(new AddProjectViewModel(services, project =>
        {
            Projects = [.. Projects.Where(each => each.Id != project.Id), project];
            OnPropertyChanged(nameof(HasProjects));
            Regroup();
        }));
    }

    [RelayCommand]
    private void OpenPalette()
    {
        var items = new List<PaletteItem>();
        foreach (var thread in Threads.Take(30))
        {
            var session = thread.SessionId;
            var project = Projects.FirstOrDefault(each => each.Id == thread.ProjectId)?.Name ?? "";
            items.Add(new PaletteItem("Threads", "", thread.Name, project + (thread.Workspace == "worktree" ? " · worktree" : ""), () => OpenThread(session)));
        }
        items.Add(new PaletteItem("Commands", "", "New thread", "Ctrl N", () => NewThread(null)));
        items.Add(new PaletteItem("Commands", "", "Add project folder", "", AddProject));
        items.Add(new PaletteItem("Commands", "", "Tasks", "", () => Navigate("tasks")));
        items.Add(new PaletteItem("Commands", "", "Runs", "", () => Navigate("runs")));
        items.Add(new PaletteItem("Commands", "", "Inbox", InboxCount > 0 ? InboxCount.ToString(CultureInfo.InvariantCulture) : "", () => Navigate("inbox")));
        items.Add(new PaletteItem("Commands", "", "Toggle right panel", "Ctrl J", () => CurrentThread?.RightPanel.ToggleCommand.Execute(null)));
        items.Add(new PaletteItem("Commands", "", "Toggle theme", "", ToggleTheme));
        items.Add(new PaletteItem("Commands", "", Status?.TasksPaused == true ? "Resume all tasks" : "Pause all tasks", "", () => _ = PauseAllTasksAsync()));
        items.Add(new PaletteItem("Commands", "", "Settings", "Ctrl ,", () => Navigate("settings")));
        Show(new CommandPaletteViewModel(items));
    }

    [RelayCommand]
    private void CloseOverlay() => Overlay = null;

    [RelayCommand]
    public void ToggleTheme()
    {
        Theme = Theme == "light" ? "dark" : "light";
        services.Preferences.Theme = Theme;
        services.SavePreferences();
        applyTheme(Theme);
    }

    [RelayCommand]
    public async Task PauseAllTasksAsync()
    {
        if (!services.Host.IsConnected) return;
        try
        {
            var paused = await services.Host.Tasks.PauseAllAsync(!(Status?.TasksPaused ?? false)).ConfigureAwait(true);
            if (Status is { } current) Status = current with { TasksPaused = paused };
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    /// <summary>Stops the host (POST /v1/desk/stop).</summary>
    public async Task StopHostAsync()
    {
        events?.Cancel();
        if (!services.Host.IsConnected) return;
        try { await services.Host.Desk.StopHostAsync().ConfigureAwait(true); }
        catch (DurableApiException) { /* It may close the connection while it stops. */ }
        services.Host.MarkUnreachable("The host was stopped.");
    }

    [RelayCommand]
    private void Quit() => QuitRequested?.Invoke();

    [RelayCommand]
    private async Task StopHostAndQuit()
    {
        await StopHostAsync().ConfigureAwait(true);
        QuitRequested?.Invoke();
    }

    [RelayCommand]
    private void DismissError() => Error = null;

    /// <summary>The body of a desk approval decision, for tests.</summary>
    public static JsonObject DecisionBody(string choice) => new() { ["choice"] = choice };

    public void Dispose()
    {
        events?.Cancel();
        events?.Dispose();
        CurrentThread?.Dispose();
    }
}
