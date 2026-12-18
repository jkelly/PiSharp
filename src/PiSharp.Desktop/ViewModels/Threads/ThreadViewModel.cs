// Decision 0019 (PiSharp Desktop): one open thread. The agent's event stream (GET /v1/sessions/{s}/agents/{a}/events, followed across
// reconnects by DurableDeviceClient.FollowAsync) is reduced by PiSharp.Durable.Client's AgentModel; its items become rows
// (TranscriptProjection), followed by the cards that wait for a person: the host's approvals for this session, the agent's pending
// questions and plan reviews, and a failed run. The composer sends with POST .../messages (Enter: follow up when idle, steer while running;
// Alt+Enter queues), stops with .../abort, and changes model and thinking (PATCH .../config), plan mode (PATCH .../plan-mode) and access
// (PATCH /v1/desk/threads/{s}).
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Desktop.ViewModels.Tools;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Threads;

/// <summary>A queued message, shown as a chip above the composer.</summary>
public sealed record QueuedMessage(long Id, string Text);

/// <summary>An open thread.</summary>
public sealed partial class ThreadViewModel : ObservableObject, IThreadActions, IDisposable
{
    private readonly AppServices services;
    private readonly AgentModel model = new();
    private CancellationTokenSource? follow;
    private IReadOnlyList<DeskApproval> approvals = [];

    public ThreadViewModel(AppServices services, DeskThread thread, DeskProject? project, DeskModelCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(thread);
        this.services = services;
        Thread = thread;
        Project = project;
        Composer = new ComposerViewModel(this, catalog, thread);
        RightPanel = new RightPanelViewModel(thread.WorktreePath ?? thread.Cwd ?? project?.Path ?? "",
            thread.WorktreePath is null ? null : thread.BaseBranch,
            services.Host.IsRemote, services.Host.ActiveHostName);
        Tools = new ThreadToolsViewModel(services, thread.SessionId, thread.ProjectId);
    }

    public DeskThread Thread { get; private set; }
    public DeskProject? Project { get; }
    public string SessionId => Thread.SessionId;
    public long AgentId => Thread.AgentId;
    public ComposerViewModel Composer { get; }
    public RightPanelViewModel RightPanel { get; }
    /// <summary>The header's Tools chip: this thread's MCP servers (decision 0020).</summary>
    public ThreadToolsViewModel Tools { get; }
    public AgentModel Model => model;

    /// <summary>The transcript and its cards.</summary>
    public ObservableCollection<TranscriptRow> Rows { get; } = [];

    public string Title => Thread.Name.Length > 0 ? Thread.Name : "New thread";
    public string ProjectName => Project?.Name ?? "Thread";
    public string? Branch => Thread.Branch ?? Project?.Branch;
    public bool IsWorktree => Thread.Workspace == "worktree";
    /// <summary>Marked done: out of the Inbox and waiting counts until reopened (or sent a message).</summary>
    public bool IsSettled => Thread.IsSettled;
    /// <summary>Archived: listed under Archived in the sidebar; its work was stopped. Sending a message restores it.</summary>
    public bool IsArchived => Thread.IsArchived;
    public string SettleLabel => IsSettled ? "Reopen" : "Mark as done";
    public string ArchiveLabel => IsArchived ? "Restore" : "Archive";
    public bool IsTaskRun => Thread.TaskRunId is not null;
    public bool IsExternalHarness => Thread.IsExternalHarness;
    public string? HarnessBadge => Thread.HarnessLabel;
    public string WorkingDirectory => RightPanel.WorkingDirectory;

    [ObservableProperty] private bool isRunning;
    [ObservableProperty] private bool isConnected;
    [ObservableProperty] private string spendText = "";
    [ObservableProperty] private string? streamNote;
    [ObservableProperty] private string? error;
    [ObservableProperty] private bool isRenaming;
    [ObservableProperty] private string renameText = "";

    /// <summary>"Started by task …" for a task run's thread.</summary>
    public string? RunBanner => Thread.TaskRunId is { } run ? $"Started by task {Thread.AgentTaskId ?? "?"} · run {run}" : null;

    /// <summary>Starts following the agent's stream and reads its plan mode.</summary>
    public void Start()
    {
        if (follow is not null) return;
        follow = new CancellationTokenSource();
        var token = follow.Token;
        _ = Task.Run(() => FollowAsync(token), token);
        _ = LoadPlanModeAsync(token);
        if (!IsExternalHarness) _ = Tools.LoadAsync();
    }

    /// <summary>Follows the stream again on the host's current client: after the app reattached to a host (it may have restarted on another
    /// port, and the old client is disposed).</summary>
    public void Reconnect()
    {
        follow?.Cancel();
        follow?.Dispose();
        follow = null;
        Start();
    }

    private async Task FollowAsync(CancellationToken cancellationToken)
    {
        try
        {
            var path = IsExternalHarness
                ? DeskClient.ExternalThreadEventsPath(SessionId)
                : DurableDeviceClient.AgentEventsPath(SessionId, AgentId);
            await foreach (var frame in services.Host.Device.FollowAsync(path,
                reason => services.Ui.Post(() => { IsConnected = false; StreamNote = "Reconnecting: " + reason; }), cancellationToken).ConfigureAwait(false))
            {
                var data = frame.Data;
                services.Ui.Post(() =>
                {
                    IsConnected = true;
                    StreamNote = null;
                    ApplyFrame(data);
                });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (DurableApiException failure)
        {
            services.Ui.Post(() => { IsConnected = false; StreamNote = failure.Message; });
        }
    }

    private async Task LoadPlanModeAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (IsExternalHarness)
            {
                var on = await services.Host.Desk.ExternalPlanModeAsync(SessionId, cancellationToken).ConfigureAwait(false);
                services.Ui.Post(() => Composer.SetPlanModeQuietly(on));
                return;
            }
            var answer = await services.Host.Device.GetAsync($"/v1/sessions/{Uri.EscapeDataString(SessionId)}/agents/{AgentId.ToString(CultureInfo.InvariantCulture)}/plan-mode",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (answer?["enabled"] is JsonValue value && value.TryGetValue<bool>(out var enabled))
                services.Ui.Post(() => Composer.SetPlanModeQuietly(enabled));
        }
        catch (DurableApiException) { /* Plan mode is optional on a host. */ }
        catch (OperationCanceledException) { }
    }

    /// <summary>Applies one frame of the agent stream.</summary>
    public void ApplyFrame(JsonObject frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (model.Apply(frame)) Refresh();
    }

    /// <summary>The host's approvals changed.</summary>
    public void UpdateApprovals(IReadOnlyList<DeskApproval> all)
    {
        ArgumentNullException.ThrowIfNull(all);
        approvals = [.. all.Where(approval => approval.SessionId == SessionId)];
        Refresh();
    }

    /// <summary>The host's thread record changed.</summary>
    public void UpdateThread(DeskThread thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        Thread = thread;
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Branch));
        OnPropertyChanged(nameof(RunBanner));
        OnPropertyChanged(nameof(IsSettled));
        OnPropertyChanged(nameof(IsArchived));
        OnPropertyChanged(nameof(SettleLabel));
        OnPropertyChanged(nameof(ArchiveLabel));
        Composer.SetAccessQuietly(thread.AccessMode);
    }

    /// <summary>The rows for the current state: transcript, approvals, questions, plan reviews, failure.</summary>
    public List<TranscriptRow> BuildRows()
    {
        var rows = TranscriptProjection.Rows(model.Items);
        foreach (var approval in approvals.OrderBy(approval => approval.CreatedAt)) rows.Add(new ApprovalRow(approval, this));
        foreach (var call in model.Pending)
            rows.Add(call.IsPlan ? new PlanReviewRow(call, this) : new QuestionRow(call, this));
        if (!model.Running && model.RunFailure is { Reason: not "aborted" } failure) rows.Add(new FailedRow(failure, this));
        return rows;
    }

    private void Refresh()
    {
        TranscriptProjection.Reconcile(Rows, BuildRows());
        IsRunning = model.Running;
        Composer.Update(model);
        UsageTotals? usage;
        try { usage = DurableWire.Read<UsageTotals>(model.Usage); }
        catch (System.Text.Json.JsonException) { usage = null; }
        var total = Transcript.Sum(usage);
        SpendText = total.Tokens > 0
            ? $"${total.Cost.ToString("0.00", CultureInfo.InvariantCulture)} · {Tokens(total.Tokens)} tokens"
            : "";
    }

    internal static string Tokens(double tokens) => tokens >= 1000
        ? (tokens / 1000).ToString("0.0", CultureInfo.InvariantCulture) + "k"
        : tokens.ToString("0", CultureInfo.InvariantCulture);

    // ---- IThreadActions ----

    public Task DecideAsync(DeskApproval approval, string choice, string? reason) =>
        services.Host.Desk.DecideAsync(approval.Id, choice, reason);

    public async Task AnswerAsync(long taskId, JsonObject answer)
    {
        if (IsExternalHarness)
            await services.Host.Desk.AnswerExternalInteractionAsync(SessionId, taskId, answer).ConfigureAwait(true);
        else
            await services.Host.Device.AnswerInteractionAsync(SessionId, AgentId, taskId, answer).ConfigureAwait(true);
    }

    public Task RetryAsync() => SendAsync("Continue.", "followUp");

    public void ChooseAnotherModel() => Composer.IsModelMenuOpen = true;

    // ---- composer calls ----

    internal async Task SendAsync(string content, string whenBusy)
    {
        Error = null;
        try
        {
            // A message reopens a thread marked done and restores an archived one.
            if ((IsSettled || IsArchived) && await services.Host.Desk.UpdateThreadAsync(SessionId, settled: IsSettled ? false : null,
                    archived: IsArchived ? false : null).ConfigureAwait(true) is { } reopened) UpdateThread(reopened);
            if (IsExternalHarness)
                await SendExternalAsync(content, whenBusy).ConfigureAwait(true);
            else
                await services.Host.Device.SendMessageAsync(SessionId, AgentId, content, Guid.NewGuid().ToString("N"), whenBusy).ConfigureAwait(true);
        }
        catch (DurableApiException failure)
        {
            Error = failure.Message;
            throw;
        }
    }

    // Security review 2026-12-17 (M8): the host refuses (forbidden) to start an external harness in a folder nobody trusted, for example a
    // thread made before folder trust existed. Ask once, then send again.
    private async Task SendExternalAsync(string content, string whenBusy)
    {
        var requestId = Guid.NewGuid().ToString("N");
        try
        {
            await services.Host.Desk.SendExternalMessageAsync(SessionId, content, requestId, whenBusy).ConfigureAwait(true);
        }
        catch (DurableApiException failure) when (failure.Code == DurableErrorCodes.Forbidden && Thread.ProjectId is { Length: > 0 })
        {
            if (!await HarnessTrustPrompt.EnsureAsync(services, Thread.ProjectId!, Thread.HarnessLabel ?? Thread.Harness).ConfigureAwait(true)) throw;
            await services.Host.Desk.SendExternalMessageAsync(SessionId, content, requestId, whenBusy).ConfigureAwait(true);
        }
    }

    internal async Task StopAsync()
    {
        try
        {
            if (IsExternalHarness) await services.Host.Desk.AbortExternalAsync(SessionId).ConfigureAwait(true);
            else await services.Host.Device.AbortAgentAsync(SessionId, AgentId).ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    internal async Task ConfigureAsync(JsonObject change)
    {
        try
        {
            if (IsExternalHarness) await services.Host.Desk.ConfigureExternalAsync(SessionId, change).ConfigureAwait(true);
            else await services.Host.Device.ConfigureAgentAsync(SessionId, AgentId, change).ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    internal async Task SetPlanModeAsync(bool enabled)
    {
        try
        {
            if (IsExternalHarness)
                await services.Host.Desk.SetExternalPlanModeAsync(SessionId, enabled).ConfigureAwait(true);
            else
                await services.Host.Device.SendAsync(HttpMethod.Patch,
                    $"/v1/sessions/{Uri.EscapeDataString(SessionId)}/agents/{AgentId.ToString(CultureInfo.InvariantCulture)}/plan-mode",
                    new JsonObject { ["enabled"] = enabled }).ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    internal async Task SetAccessAsync(string accessMode)
    {
        try
        {
            if (await services.Host.Desk.UpdateThreadAsync(SessionId, accessMode: accessMode).ConfigureAwait(true) is { } updated) Thread = updated;
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    internal async Task RemoveQueuedAsync(QueuedMessage message)
    {
        try
        {
            await services.Host.Device.SendAsync(HttpMethod.Delete,
                $"/v1/sessions/{Uri.EscapeDataString(SessionId)}/agents/{AgentId.ToString(CultureInfo.InvariantCulture)}/inbox/{message.Id.ToString(CultureInfo.InvariantCulture)}")
                .ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    internal IReadOnlyList<string> PickFiles() => services.Shell.PickFiles();

    // ---- header actions ----

    [RelayCommand]
    private void BeginRename()
    {
        RenameText = Title;
        IsRenaming = true;
    }

    [RelayCommand]
    private async Task CommitRename()
    {
        IsRenaming = false;
        var name = RenameText.Trim();
        if (name.Length == 0 || name == Title) return;
        try
        {
            if (await services.Host.Desk.UpdateThreadAsync(SessionId, name: name).ConfigureAwait(true) is { } updated) UpdateThread(updated);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private void CancelRename() => IsRenaming = false;

    [RelayCommand]
    private async Task Compact()
    {
        try
        {
            await services.Host.Device.SendAsync(HttpMethod.Post,
                $"/v1/sessions/{Uri.EscapeDataString(SessionId)}/agents/{AgentId.ToString(CultureInfo.InvariantCulture)}/compact", new JsonObject()).ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private void ExportMarkdown()
    {
        var safe = string.Concat(Title.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c));
        if (services.Shell.SaveFile(safe + ".md", "Markdown (*.md)|*.md") is not { } path) return;
        try { File.WriteAllText(path, Transcript.ToMarkdown(model.Items)); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { Error = failure.Message; }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (WorkingDirectory.Length > 0) services.Shell.Open(WorkingDirectory);
    }

    /// <summary>Raised when the thread was deleted.</summary>
    public event Action<ThreadViewModel>? Deleted;

    /// <summary>Decision 0022: raised when the user picks a model belonging to a different harness from the composer picker.</summary>
    public event Action<string, ModelRef>? SwitchHarnessRequested;

    internal void RequestHarnessSwitch(string harnessId, ModelRef model) => SwitchHarnessRequested?.Invoke(harnessId, model);

    /// <summary>The delete confirmation's text.</summary>
    internal static string DeleteText(string name, bool worktree)
    {
        var what = name.Length > 0 ? $"\"{name}\"" : "this thread";
        return worktree
            ? $"Delete {what} and remove its worktree? Its history is deleted for good. This cannot be undone. (Archive keeps it.)"
            : $"Delete {what}? Its history is deleted for good. This cannot be undone. (Archive keeps it.)";
    }

    [RelayCommand]
    private Task ToggleSettled() => ChangeStateAsync(settled: !IsSettled);

    [RelayCommand]
    private Task ToggleArchived() => ChangeStateAsync(archived: !IsArchived);

    private async Task ChangeStateAsync(bool? settled = null, bool? archived = null)
    {
        Error = null;
        try
        {
            if (await services.Host.Desk.UpdateThreadAsync(SessionId, settled: settled, archived: archived).ConfigureAwait(true) is { } updated) UpdateThread(updated);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private async Task Delete()
    {
        if (!services.Shell.Confirm("Delete thread", DeleteText(Thread.Name, IsWorktree))) return;
        try
        {
            await services.Host.Desk.DeleteThreadAsync(SessionId, removeWorktree: IsWorktree).ConfigureAwait(true);
            Deleted?.Invoke(this);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    [RelayCommand]
    private void DismissError() => Error = null;

    public void Dispose()
    {
        follow?.Cancel();
        follow?.Dispose();
        follow = null;
        RightPanel.Dispose();
    }
}

/// <summary>The composer: text, model, thinking, access, plan mode, attachments, queue, send and stop.</summary>
public sealed partial class ComposerViewModel : ObservableObject
{
    private readonly ThreadViewModel thread;
    private bool quiet;

    internal ComposerViewModel(ThreadViewModel thread, DeskModelCatalog catalog, DeskThread record)
    {
        this.thread = thread;
        Picker.Load(catalog, record.Model);
        thinking = Choices.ClampThinking(Picker.Model, Choices.ThinkingOf(Picker.Model?.DefaultThinkingLevel ?? "medium"));
        Picker.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(ModelPicker.HasThinkingChoices) or nameof(ModelPicker.Model))
            {
                OnPropertyChanged(nameof(ShowThinkingChip));
                var clamped = Choices.ClampThinking(Picker.Model, Thinking);
                if (clamped.Value != Thinking.Value) Quietly(() => Thinking = clamped);
            }
        };
        Picker.Changed += selected =>
        {
            var targetHarness = Picker.Provider?.IsExternalHarness == true ? Picker.Provider.Harness! : "pisharp";
            var currentHarness = string.IsNullOrWhiteSpace(thread.Thread.Harness) ? "pisharp" : thread.Thread.Harness;
            if (!string.Equals(targetHarness, currentHarness, StringComparison.OrdinalIgnoreCase))
            {
                thread.RequestHarnessSwitch(targetHarness, selected);
                return;
            }
            var change = new JsonObject
            {
                ["model"] = new JsonObject { ["provider"] = selected.Provider, ["modelId"] = selected.ModelId },
            };
            if (Picker.ThinkingChoices.Count > 0)
            {
                var clamped = Choices.ClampThinking(Picker.Model, Thinking);
                if (clamped.Value != Thinking.Value) Quietly(() => Thinking = clamped);
                change["thinkingLevel"] = clamped.Value;
            }
            _ = thread.ConfigureAsync(change);
        };
        access = Choices.AccessOf(record.AccessMode);
    }

    public bool ShowThinkingChip => Picker.HasThinkingChoices;

    /// <summary>Updates the model picker when accounts, custom providers, or external harnesses change, preserving the thread's current model.</summary>
    public void RefreshCatalog(DeskModelCatalog catalog)
    {
        Picker.Load(catalog, Picker.Selected ?? thread.Thread.Model);
        OnPropertyChanged(nameof(ShowThinkingChip));
        var clamped = Choices.ClampThinking(Picker.Model, Thinking);
        if (clamped.Value != Thinking.Value) Quietly(() => Thinking = clamped);
    }

    public ModelPicker Picker { get; } = new();
    public ObservableCollection<Choice> ThinkingChoices => Picker.ThinkingChoices;
    public IReadOnlyList<Choice> AccessChoices => Choices.Access;
    public ObservableCollection<string> Attachments { get; } = [];
    public ObservableCollection<QueuedMessage> Queue { get; } = [];

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SendCommand))] private string text = "";
    [ObservableProperty] private bool isRunning;
    [ObservableProperty] private Choice thinking;
    [ObservableProperty] private Choice access;
    [ObservableProperty] private bool planMode;
    [ObservableProperty] private bool isModelMenuOpen;
    [ObservableProperty] private bool isThinkingMenuOpen;
    [ObservableProperty] private bool isAccessMenuOpen;
    [ObservableProperty] private string contextText = "";
    [ObservableProperty] private bool sending;

    public string ThinkingLabel => "Effort: " + (Thinking?.Label ?? "Medium").ToLowerInvariant();

    partial void OnThinkingChanged(Choice value)
    {
        OnPropertyChanged(nameof(ThinkingLabel));
        if (!quiet && value is not null) _ = thread.ConfigureAsync(new JsonObject { ["thinkingLevel"] = value.Value });
    }

    partial void OnAccessChanged(Choice value)
    {
        if (!quiet) _ = thread.SetAccessAsync(value.Value);
    }

    partial void OnPlanModeChanged(bool value)
    {
        if (!quiet) _ = thread.SetPlanModeAsync(value);
    }

    internal void SetPlanModeQuietly(bool enabled) => Quietly(() => PlanMode = enabled);

    internal void SetAccessQuietly(string? accessMode)
    {
        if (accessMode is not null) Quietly(() => Access = Choices.AccessOf(accessMode));
    }

    private void Quietly(Action change)
    {
        quiet = true;
        try { change(); }
        finally { quiet = false; }
    }

    /// <summary>Takes the agent model's running state, queue, thinking level and context use.</summary>
    internal void Update(AgentModel model)
    {
        IsRunning = model.Running;
        var queued = model.Inbox.Where(item => item.Mode is "followUp" or "queued" or "steer").Select(item => new QueuedMessage(item.Id, item.Content ?? "")).ToList();
        if (!queued.SequenceEqual(Queue))
        {
            Queue.Clear();
            foreach (var item in queued) Queue.Add(item);
        }
        if (model.Agent["thinkingLevel"] is JsonValue level && level.TryGetValue<string>(out var thinkingLevel))
            Quietly(() => Thinking = Choices.ThinkingOf(thinkingLevel));
        if (model.Agent["planMode"] is JsonValue planVal && planVal.TryGetValue<bool>(out var planEnabled))
            Quietly(() => PlanMode = planEnabled);
        var window = Picker.Model?.ContextWindow ?? 0;
        var used = model.ContextTokens;
        ContextText = window > 0 && used > 0 ? $"Context {Math.Min(100, used * 100 / window).ToString("0", CultureInfo.InvariantCulture)}% used" : "";
    }

    private bool CanSend() => Text.Trim().Length > 0 || Attachments.Count > 0;

    /// <summary>Enter: follows up when idle, steers while running.</summary>
    [RelayCommand(CanExecute = nameof(CanSend))]
    private Task Send() => SendWith(IsRunning ? "steer" : "followUp");

    /// <summary>Alt+Enter: queues the message after the current run.</summary>
    [RelayCommand]
    private Task QueueMessage() => SendWith("followUp");

    private async Task SendWith(string whenBusy)
    {
        var content = Content();
        if (content.Length == 0 || Sending) return;
        Sending = true;
        var typed = Text;
        var attached = Attachments.ToList();
        Text = "";
        Attachments.Clear();
        try { await thread.SendAsync(content, whenBusy); }
        catch (DurableApiException)
        {
            Text = typed;
            foreach (var file in attached) Attachments.Add(file);
        }
        finally { Sending = false; }
    }

    /// <summary>The message: the text, then one <c>@path</c> line per attachment.</summary>
    public string Content()
    {
        var body = Text.Trim();
        if (Attachments.Count == 0) return body;
        var files = string.Join("\n", Attachments.Select(path => "@" + path));
        return body.Length == 0 ? files : body + "\n\n" + files;
    }

    [RelayCommand] private Task Stop() => thread.StopAsync();

    [RelayCommand] private Task RemoveQueued(QueuedMessage message) => thread.RemoveQueuedAsync(message);

    [RelayCommand]
    private void Attach()
    {
        foreach (var file in thread.PickFiles()) if (!Attachments.Contains(file)) Attachments.Add(file);
        SendCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void RemoveAttachment(string file)
    {
        Attachments.Remove(file);
        SendCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand] private void TogglePlan() => PlanMode = !PlanMode;

    /// <summary>The provider the model menu shows models for; picking one only browses.</summary>
    [ObservableProperty] private DeskProvider? menuProvider;

    public bool ShowModelPricingFooter => MenuProvider is { IsExternalHarness: false };

    partial void OnMenuProviderChanged(DeskProvider? value) => OnPropertyChanged(nameof(ShowModelPricingFooter));

    partial void OnIsModelMenuOpenChanged(bool value)
    {
        if (value) MenuProvider = Picker.Provider ?? Picker.Providers.FirstOrDefault();
    }

    [RelayCommand]
    private void PickModel(DeskModel model)
    {
        if (MenuProvider is { } provider) Picker.Pick(provider, model);
        IsModelMenuOpen = false;
    }

    [RelayCommand]
    private void PickProvider(DeskProvider provider) => MenuProvider = provider;

    [RelayCommand]
    private void PickThinking(Choice choice)
    {
        Thinking = choice;
        IsThinkingMenuOpen = false;
    }

    [RelayCommand]
    private void PickAccess(Choice choice)
    {
        Access = choice;
        IsAccessMenuOpen = false;
    }
}
