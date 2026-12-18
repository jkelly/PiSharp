// Decision 0019 (docs/desktop-host-api.md, sections 1 and 2): the host's desk: the durable device and what /v1/desk serves over it.
//
// The device is opened the way the Web Agent opens its own (Workbench DeviceHostService.CreateOptions): the durable default registry plus
// web-approval with this host's one ApprovalBroker, reading Settings › Tools at every call, and no jobs or schedules; the device is named
// "PiSharp Desktop". A session's stream metadata names its account: the account the thread bound at creation (ChatBindings, as a chat does),
// or, once the thread's model moved to another provider, that provider's active account (AccountRouter sends nothing without one).
//
// A thread is a durable session. desk.json (DeskStore) adds its project, workspace, branches and access mode. A thread with an access mode
// of its own is judged by that mode instead of Settings › Tools' (a WebApproval per-session override whose workspace root never exists, so
// "ask" asks before every writing call, as Settings › Tools' Ask does; "allowList" uses Settings › Tools' allow-list; "auto" asks nothing).
// Agent Tasks add their own overrides for task-run sessions through the DeskTasks seams. Deleting a thread archives its session (nothing is
// deleted, as in the Web Agent) and, when asked, removes its worktree.
using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PiSharp.Desktop.Host.Harnesses;
using PiSharp.Desktop.Host.LocalLlama;
using PiSharp.Desktop.Host.Network;
using PiSharp.Durable;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Hosting;
using PiSharp.Harnesses;
using PiSharp.WebAgent.AgentCompare.Workspaces;
using PiSharp.WebAgent.Chat;
using PiSharp.WebAgent.Contracts;
using PiSharp.WebAgent.Credentials;
using PiSharp.WebAgent.CustomProviders;
using PiSharp.WebAgent.Spend;

namespace PiSharp.Desktop.Host;

/// <summary>An error the desk API answers with <c>{error: {code, message}}</c>.</summary>
internal sealed class DeskException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>The host's desk. A singleton.</summary>
internal sealed class Desk(HostArguments arguments, DataFolder folder, DeskStore store, Worktrees worktrees, ApprovalBroker broker,
    ChatBindings bindings, ISettingsStore settings, IModelCatalog catalog, IAccountStore accounts, ISignInFlows signIns, Autostart autostart,
    DeskEvents events, CustomProviderService customProviders, CustomProviderTester customProviderTester, CredentialsOptions credentialsOptions,
    LocalLlamaManager localLlama, NetworkManager network, ILogger<Desk> log) : IAsyncDisposable
{
    /// <summary>The device's name.</summary>
    public const string DeviceName = "PiSharp Desktop";

    private readonly CancellationTokenSource stop = new();
    private DurableDeviceHost? host;
    private LocalLlamaDurableModels? localModels;
    private PeerDurableModels? peerModels;
    private ExternalHarnessManager? harnesses;
    private Task? watching;
    private int disposed;

    public HostArguments Arguments => arguments;
    public DataFolder Folder => folder;
    public DeskStore Store => store;
    public Worktrees Worktrees => worktrees;
    public ApprovalBroker Broker => broker;
    public ISettingsStore Settings => settings;
    public DeskEvents Events => events;
    public CustomProviderService CustomProviders => customProviders;
    public CustomProviderTester CustomProviderTester => customProviderTester;
    public CredentialsOptions CredentialsOptions => credentialsOptions;
    public LocalLlamaManager LocalLlama => localLlama;
    public NetworkManager Network => network;
    public ILogger Log => log;
    public ExternalHarnessManager Harnesses => Volatile.Read(ref harnesses) ?? throw new InvalidOperationException("Harnesses are not open.");

    /// <summary>When the host started (Unix ms).</summary>
    public long StartedAt { get; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>The open device.</summary>
    public DurableDeviceHost Host => Volatile.Read(ref host) ?? throw new InvalidOperationException("The durable device is not open.");

    /// <summary>Where no thread's workspace is: a write is never "inside" it, so an override's Ask asks before every writing call.</summary>
    public string NoWorkspaceRoot => Path.Join(folder.Root, "no-workspace");

    /// <summary>Opens the device on <c>device\</c> with <paramref name="models"/>.</summary>
    public async Task OpenAsync(IDurableModels models, CancellationToken cancellationToken)
    {
        var tools = settings.Get<ToolsSettings>();
        localModels = new LocalLlamaDurableModels(models, localLlama);
        peerModels = new PeerDurableModels(localModels, network);
        models = DeskTasks.WrapModels(this, peerModels);
        var options = DeviceHostService.CreateOptions(folder.Device, tools.EffectiveWorkingDirectory, models, settings, bindings, broker,
            (session, error) => log.LogWarning(error, "Durable session {Session}: {Message}", session ?? "-", error.Message)) with
        {
            DeviceName = DeviceName,
            SessionStream = sessionId => SpendMetadata.Chat(StreamFields(sessionId), sessionId),
        };
        options = DeskTasks.ConfigureOptions(this, options);
        // Decision 0020: the desk's tools (MCP servers, the app's own tools, skills and script tools) join every session's registry.
        DeskTools.Open(this);
        var registryOf = options.CreateRegistry ?? DurableDeviceHost.DefaultRegistry;
        options = options with
        {
            CreateRegistry = context =>
            {
                var registry = registryOf(context);
                DeskTools.Install(this, context, registry);
                return registry;
            },
        };
        WebApproval.SetCallPolicy(broker, (sessionId, tool, arguments) => DeskTools.Policy(this, sessionId, tool, arguments));
        var device = await DurableDeviceHost.OpenAsync(options, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref host, device);
        DeskTools.Attach(this, device);
        WebApproval.SetOverrides(broker, OverrideFor);
        broker.Changed += _ => events.Signal(DeskEventKinds.Approvals, DeskEventKinds.Threads, DeskEventKinds.Status);
        accounts.Changed += OnAccountsChanged;
        localLlama.StateChanged += OnLocalLlamaStateChanged;
        localLlama.CatalogChanged += OnLocalLlamaCatalogChanged;
        network.NetworkChanged += OnNetworkChanged;
        network.CatalogChanged += OnNetworkCatalogChanged;
        DeskTasks.AttachHost(this, device);
        var manager = new ExternalHarnessManager(this, arguments);
        manager.RestorePersistedThreads();
        Volatile.Write(ref harnesses, manager);
        watching = WatchAsync(device, stop.Token);
    }

    private void OnAccountsChanged(object? sender, AccountChangedEventArgs change) => events.Signal(DeskEventKinds.Models);
    private void OnLocalLlamaStateChanged() => events.Signal(DeskEventKinds.LocalLlama);
    private void OnLocalLlamaCatalogChanged() => events.Signal(DeskEventKinds.Models);
    private void OnNetworkChanged() => events.Signal(DeskEventKinds.Network);
    private void OnNetworkCatalogChanged() => events.Signal(DeskEventKinds.Models);

    private JsonObjectValue? StreamFields(string sessionId)
    {
        var provider = Volatile.Read(ref host)?.Sessions.FirstOrDefault(session => session.Id == sessionId)?.Model?.Provider;
        if (bindings.Get(sessionId) is not { } binding)
        {
            // A session the desk did not create (an Agent Task run, made by the scheduler) has no binding: it uses its provider's active
            // account, as a thread does when its model moves to another provider.
            var active = provider is not null && CustomProviderJson.IsBuiltin(provider) ? accounts.Active(provider)?.Id : null;
            return active is null ? null : SessionStreamMetadata.Fields(("account", active));
        }
        var account = binding.AccountId;
        if (provider is not null && provider != binding.Provider)
            account = CustomProviderJson.IsBuiltin(provider) ? accounts.Active(provider)?.Id : null;
        else if (account is null && CustomProviderJson.IsBuiltin(binding.Provider))
            // A thread made before its provider had an account (for example, before a ChatGPT sign-in) uses the account signed in since.
            account = accounts.Active(binding.Provider)?.Id;
        return SessionStreamMetadata.Fields(("account", account), ("tier", binding.Tier));
    }

    private ApprovalOverride? OverrideFor(string sessionId)
    {
        if (DeskTasks.OverrideFor(this, sessionId) is { } task) return task;
        if (store.Thread(sessionId)?.AccessMode is not { } mode) return null;
        var cwd = Volatile.Read(ref host)?.Sessions.FirstOrDefault(session => session.Id == sessionId)?.Cwd ?? NoWorkspaceRoot;
        return new ApprovalOverride(ParseMode(mode), NoWorkspaceRoot, cwd);
    }

    /// <summary>Whether a run in session <paramref name="sessionId"/> would use tools without asking: an active task run's approvals looser
    /// than "ask", else the thread's access mode, else Settings › Tools' (security review 2026-12-17, HostSecurity.cs). False for an unknown
    /// session (the route answers 404).</summary>
    public bool RunsWithoutAsking(string sessionId)
    {
        var id = sessionId;
        if (!Harnesses.IsExternalThread(sessionId))
        {
            try { id = Host.ResolveSession(sessionId).Id; }
            catch (Exception error) when (error is HostNotFoundException or HostAmbiguousException) { return false; }
        }
        if (DeskTasks.ActiveLinkOf(this, id) is { } link)
            return Host.AgentTask(link.AgentTaskId) is not { } task || HostGate.LooseApprovals(task.Approvals);
        var mode = store.Thread(id)?.AccessMode is { } own ? ParseMode(own) : settings.Get<ToolsSettings>().ApprovalMode;
        return mode != ToolApprovalMode.Ask;
    }

    /// <summary>An access mode's approval mode.</summary>
    public static ToolApprovalMode ParseMode(string mode) => mode switch
    {
        "ask" => ToolApprovalMode.Ask,
        "allowList" => ToolApprovalMode.AllowList,
        "auto" => ToolApprovalMode.Auto,
        _ => throw new DeskException("invalid", $"accessMode must be ask, allowList or auto, not \"{mode}\"."),
    };

    private async Task WatchAsync(DurableDeviceHost device, CancellationToken token)
    {
        try
        {
            await foreach (var changes in device.WatchChangesAsync(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false))
            {
                // A task's own change (created, changed, paused, deleted, pause-all) is relayed as tasks {taskId?}; run changes are relayed
                // as they happen by the Agent Tasks wiring (OnTaskRunChanged).
                foreach (var change in changes.Where(change => change.Kind == DeviceChangeKind.Tasks && change.RunId is null)
                    .DistinctBy(change => change.TaskId ?? "", StringComparer.Ordinal))
                {
                    var data = new JsonObject();
                    if (change.TaskId is { } taskId) data["taskId"] = taskId;
                    events.Publish(new DeskSignal(DeskEventKinds.Tasks, data));
                }
                events.Signal(DeskEventKinds.Threads, DeskEventKinds.Status);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { /* Stopped. */ }
        catch (ObjectDisposedException) { /* Closed. */ }
    }

    // ─── Status ─────────────────────────────────────────────────────────────

    public async Task<DeskStatus> StatusAsync(CancellationToken cancellationToken)
    {
        var running = 0;
        foreach (var session in Host.Sessions.Where(session => session.IsAvailable))
        {
            try { if ((await session.AgentsAsync(cancellationToken).ConfigureAwait(false)).Any(agent => agent.Busy)) running++; }
            catch (Exception error) when (error is DurableHostException or ObjectDisposedException or InvalidOperationException) { /* Closing. */ }
        }
        running += Harnesses.RunningCount();
        return new DeskStatus(DataFolder.Version, Environment.ProcessId, StartedAt, folder.Root, arguments.Faux, autostart.Enabled,
            DeskTasks.IsPaused(this), running, broker.Pending().Count);
    }

    public bool SetAutostart(bool enabled)
    {
        var result = autostart.Set(enabled);
        events.Signal(DeskEventKinds.Status);
        return result;
    }

    // ─── Projects ───────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<DeskProject>> ProjectsAsync(CancellationToken cancellationToken)
    {
        var list = new List<DeskProject>();
        foreach (var project in store.Projects()) list.Add(await ProjectAsync(project, cancellationToken).ConfigureAwait(false));
        return list;
    }

    public async Task<DeskProject> AddProjectAsync(string? path, string? name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new DeskException("invalid", "path is required.");
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim())); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new DeskException("invalid", $"\"{path}\" is not a folder path.");
        }
        if (!Path.IsPathFullyQualified(path.Trim())) throw new DeskException("invalid", "path must be a full path.");
        if (!Directory.Exists(full)) throw new DeskException("invalid", $"The folder {full} does not exist.");
        var project = store.AddProject(full, name, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return await ProjectAsync(project, cancellationToken).ConfigureAwait(false);
    }

    public void RemoveProject(string id)
    {
        if (!store.RemoveProject(id)) throw new DeskException("not_found", $"No project {id}.");
    }

    private async Task<DeskProject> ProjectAsync(ProjectRecord project, CancellationToken cancellationToken)
    {
        var (isGit, branch) = Directory.Exists(project.Path) ? await worktrees.InspectAsync(project.Path, cancellationToken).ConfigureAwait(false) : (false, null);
        return new DeskProject(project.Id, project.Name, project.Path, isGit, branch);
    }

    // ─── Threads ────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<DeskThread>> ThreadsAsync(CancellationToken cancellationToken)
    {
        var list = new List<DeskThread>();
        foreach (var session in Host.Sessions)
            list.Add(await ThreadAsync(session, cancellationToken).ConfigureAwait(false));
        list.AddRange(Harnesses.ListThreads());
        list.Sort((a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
        return list;
    }

    public async Task<DeskThread> GetThreadAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (Harnesses.IsExternalThread(sessionId) && store.Thread(sessionId) is { } external)
            return Harnesses.BuildDeskThread(sessionId, external);
        return await ThreadAsync(Host.ResolveSession(sessionId), cancellationToken).ConfigureAwait(false);
    }

    public async Task<DeskThread> ThreadAsync(HostedSession session, CancellationToken cancellationToken)
    {
        long main = 1;
        var busy = false;
        var waiting = broker.Pending(session.Id).Count > 0;
        if (session.IsAvailable)
        {
            try
            {
                var agents = await session.AgentsAsync(cancellationToken).ConfigureAwait(false);
                main = agents.Where(agent => agent.Kind == AgentKind.Root).Select(agent => agent.Id).DefaultIfEmpty(1).Min();
                busy = agents.Any(agent => agent.Busy);
                if (!waiting)
                {
                    foreach (var agent in agents)
                    {
                        if ((await session.PendingInteractionsAsync(agent.Id, cancellationToken).ConfigureAwait(false)).Count == 0) continue;
                        waiting = true;
                        break;
                    }
                }
            }
            catch (Exception error) when (error is DurableHostException or ObjectDisposedException or InvalidOperationException) { /* Closing. */ }
        }
        var record = store.Thread(session.Id);
        var link = DeskTasks.LinkOf(this, session.Id);
        return new DeskThread(session.Id, main, record?.ProjectId ?? link?.ProjectId, session.Name, session.Cwd, record?.Workspace ?? DeskWorkspace.InPlace,
            record?.Branch, record?.WorktreePath, record?.BaseBranch, session.CreatedAt.ToUnixTimeMilliseconds(), busy, waiting, link?.RunId,
            link?.AgentTaskId, session.Model is { } model ? new DeskModelRef(model.Provider, model.ModelId) : null)
        { AccessMode = record?.AccessMode, SettledAt = record?.SettledAt, ArchivedAt = record?.ArchivedAt };
    }

    public async Task<DeskThread> CreateThreadAsync(NewThread request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var project = request.ProjectId is { Length: > 0 } projectId ? store.Project(projectId) ?? throw new DeskException("not_found", $"No project {projectId}.")
            : throw new DeskException("invalid", "projectId is required.");
        if (!Directory.Exists(project.Path)) throw new DeskException("invalid", $"The project folder {project.Path} no longer exists.");
        var workspace = request.Workspace ?? DeskWorkspace.InPlace;
        if (workspace is not (DeskWorkspace.InPlace or DeskWorkspace.Worktree)) throw new DeskException("invalid", "workspace must be in-place or worktree.");
        if (request.AccessMode is { } access) ParseMode(access);
        var harness = string.IsNullOrWhiteSpace(request.Harness) ? HarnessIds.PiSharp : request.Harness.Trim();
        if (!HarnessIds.IsKnown(harness))
            throw new DeskException("invalid", $"harness must be pisharp, antigravity, codex or claude, not \"{harness}\".");

        if (HarnessIds.IsExternal(harness))
        {
            WorktreeInfo? extWorktree = null;
            var extCwd = project.Path;
            if (workspace == DeskWorkspace.Worktree)
            {
                try
                {
                    extWorktree = await worktrees.AddAsync(project.Path, "t-" + Guid.NewGuid().ToString("N")[..10], request.Branch, request.BaseBranch, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (WorkspaceException error)
                {
                    throw new DeskException(error.Code switch
                    {
                        WorkspaceException.Exists => "conflict",
                        WorkspaceException.GitMissing => "unavailable",
                        WorkspaceException.GitFailed or WorkspaceException.GitTimeout => "internal",
                        _ => "invalid",
                    }, error.Message);
                }
                extCwd = extWorktree.Path;
            }
            try
            {
                return await Harnesses.CreateThreadAsync(harness, project, workspace, extWorktree, extCwd, request, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (extWorktree is not null) await RemoveWorktreeQuietlyAsync(project.Path, extWorktree.Path).ConfigureAwait(false);
                throw;
            }
        }
        var model = request.Model is { } chosen ? new ModelRef(chosen.Provider, chosen.ModelId)
            : DefaultModel() is { } fallback ? new ModelRef(fallback.Provider, fallback.ModelId)
            : throw new DeskException("invalid", "Choose a model: no provider is connected.");
        var thinking = request.ThinkingLevel ?? settings.Get<DefaultsSettings>().Thinking;
        if (catalog.FindModel(model.Provider, model.ModelId) is { } listed)
        {
            ImmutableArray<string> levels = listed.ThinkingLevels.Count > 0
                ? [.. listed.ThinkingLevels]
                : listed.Reasoning ? ["off", "minimal", "low", "medium", "high"] : ["off"];
            if (thinking is not null)
                thinking = PiSharp.AI.ThinkingLevels.Clamp(levels, thinking);
            else if (!listed.Reasoning)
                thinking = "off";
            else if (!levels.Contains("low", StringComparer.Ordinal))
                thinking = PiSharp.AI.ThinkingLevels.Clamp(levels, "low");
        }

        WorktreeInfo? worktree = null;
        var cwd = project.Path;
        if (workspace == DeskWorkspace.Worktree)
        {
            try
            {
                worktree = await worktrees.AddAsync(project.Path, "t-" + Guid.NewGuid().ToString("N")[..10], request.Branch, request.BaseBranch, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (WorkspaceException error)
            {
                throw new DeskException(error.Code switch
                {
                    WorkspaceException.Exists => "conflict",
                    WorkspaceException.GitMissing => "unavailable",
                    WorkspaceException.GitFailed or WorkspaceException.GitTimeout => "internal",
                    _ => "invalid",
                }, error.Message);
            }
            cwd = worktree.Path;
        }

        HostedSession session;
        try
        {
            session = await Host.CreateSessionAsync(new SessionCreateRequest { Cwd = cwd, Name = request.Name, Model = model, ThinkingLevel = thinking },
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (worktree is not null) await RemoveWorktreeQuietlyAsync(project.Path, worktree.Path).ConfigureAwait(false);
            throw;
        }
        store.SetThread(session.Id, new ThreadRecord
        {
            ProjectId = project.Id,
            Workspace = workspace,
            Branch = worktree?.Branch,
            BaseBranch = worktree?.BaseBranch,
            WorktreePath = worktree?.Path,
            AccessMode = request.AccessMode,
        });
        var now = bindings.Now();
        var account = CustomProviderJson.IsBuiltin(model.Provider) ? accounts.Active(model.Provider)?.Id : null;
        bindings.Add(new ChatBinding(session.Id, session.Name, model.Provider, model.ModelId, account, thinking ?? "low", null, 1, now, now, null, null));
        var thread = await ThreadAsync(session, cancellationToken).ConfigureAwait(false);
        if (request.PlanMode == true) await session.SetPlanModeAsync(thread.AgentId, true, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(request.FirstMessage))
            await session.SendAsync(thread.AgentId, new SendRequest(request.FirstMessage, "desk-first:" + session.Id), cancellationToken).ConfigureAwait(false);
        events.Signal(DeskEventKinds.Threads, DeskEventKinds.Status);
        return await ThreadAsync(session, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DeskThread> RenameThreadAsync(string sessionId, string? name, CancellationToken cancellationToken)
    {
        if (Harnesses.IsExternalThread(sessionId))
        {
            var record = store.Thread(sessionId) ?? throw new DeskException("not_found", $"No thread {sessionId}.");
            var updated = record with { Name = string.IsNullOrWhiteSpace(name) ? record.Name : name.Trim() };
            store.SetThread(sessionId, updated);
            events.Signal(DeskEventKinds.Threads);
            return Harnesses.BuildDeskThread(sessionId, updated);
        }
        var session = await Host.RenameSessionAsync(sessionId, name, cancellationToken).ConfigureAwait(false);
        if (bindings.Get(session.Id) is not null) bindings.Update(session.Id, binding => binding with { Title = session.Name, Updated = bindings.Now() });
        events.Signal(DeskEventKinds.Threads);
        return await ThreadAsync(session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sets (or, with null, clears) thread <paramref name="sessionId"/>'s access mode; its next tool call is judged by it. A session
    /// without a desk record (a task run, or one made through /v1) gets one.</summary>
    public async Task<DeskThread> SetAccessModeAsync(string sessionId, string? accessMode, CancellationToken cancellationToken)
    {
        if (accessMode is not null) ParseMode(accessMode);
        if (Harnesses.IsExternalThread(sessionId))
        {
            var extRecord = store.Thread(sessionId) ?? throw new DeskException("not_found", $"No thread {sessionId}.");
            var updated = extRecord with { AccessMode = accessMode };
            store.SetThread(sessionId, updated);
            if (Harnesses.TryGet(sessionId) is { } runtime)
                await runtime.SetAccessModeAsync(accessMode, cancellationToken).ConfigureAwait(false);
            events.Signal(DeskEventKinds.Threads);
            return Harnesses.BuildDeskThread(sessionId, updated);
        }
        var session = Host.ResolveSession(sessionId);
        var record = store.Thread(session.Id) ?? new ThreadRecord { ProjectId = DeskTasks.LinkOf(this, session.Id)?.ProjectId };
        store.SetThread(session.Id, record with { AccessMode = accessMode });
        events.Signal(DeskEventKinds.Threads);
        return await ThreadAsync(session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Marks thread <paramref name="sessionId"/> done or not (<paramref name="settled"/>) and archives or restores it
    /// (<paramref name="archived"/>); null leaves either as it is. Archiving stops the thread's work and drops its approvals first. A session
    /// without a desk record (a task run, or one made through /v1) gets one.</summary>
    public async Task<DeskThread> SetThreadStateAsync(string sessionId, bool? settled, bool? archived, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (Harnesses.IsExternalThread(sessionId))
        {
            var extRecord = store.Thread(sessionId) ?? throw new DeskException("not_found", $"No thread {sessionId}.");
            if (archived == true && extRecord.ArchivedAt is null) await Harnesses.StopThreadAsync(sessionId).ConfigureAwait(false);
            extRecord = extRecord with
            {
                SettledAt = settled switch { true => extRecord.SettledAt ?? now, false => null, null => extRecord.SettledAt },
                ArchivedAt = archived switch { true => extRecord.ArchivedAt ?? now, false => null, null => extRecord.ArchivedAt },
            };
            store.SetThread(sessionId, extRecord);
            events.Signal(DeskEventKinds.Threads, DeskEventKinds.Status);
            return Harnesses.BuildDeskThread(sessionId, extRecord);
        }
        var session = Host.ResolveSession(sessionId);
        var record = store.Thread(session.Id) ?? new ThreadRecord { ProjectId = DeskTasks.LinkOf(this, session.Id)?.ProjectId };
        if (archived == true && record.ArchivedAt is null) await StopThreadAsync(session).ConfigureAwait(false);
        record = record with
        {
            SettledAt = settled switch { true => record.SettledAt ?? now, false => null, null => record.SettledAt },
            ArchivedAt = archived switch { true => record.ArchivedAt ?? now, false => null, null => record.ArchivedAt },
        };
        store.SetThread(session.Id, record);
        events.Signal(DeskEventKinds.Threads, DeskEventKinds.Status);
        return await ThreadAsync(session, cancellationToken).ConfigureAwait(false);
    }

    // Aborts every busy agent of a thread being archived, and drops its approvals (they could never be answered from the sidebar).
    private async Task StopThreadAsync(HostedSession session)
    {
        if (session.IsAvailable)
        {
            try
            {
                foreach (var agent in await session.AgentsAsync(CancellationToken.None).ConfigureAwait(false))
                    if (agent.Busy) await session.AbortAsync(agent.Id).ConfigureAwait(false);
            }
            catch (Exception error) when (error is DurableHostException or ObjectDisposedException or InvalidOperationException) { /* Closing. */ }
        }
        broker.Forget(session.Id, notify: true);
    }

    /// <summary>Deletes thread <paramref name="sessionId"/> for good: its session and history (the durable host's delete, not an archive), its
    /// desk record and, with <paramref name="removeWorktree"/>, its worktree (the branch is kept).</summary>
    public async Task DeleteThreadAsync(string sessionId, bool removeWorktree, CancellationToken cancellationToken)
    {
        if (Harnesses.IsExternalThread(sessionId))
        {
            var extRecord = store.Thread(sessionId);
            await Harnesses.DeleteThreadAsync(sessionId).ConfigureAwait(false);
            if (removeWorktree && extRecord?.WorktreePath is { } extPath)
            {
                var project = extRecord.ProjectId is { } id ? store.Project(id)?.Path : null;
                await RemoveWorktreeQuietlyAsync(project ?? worktrees.Root, extPath).ConfigureAwait(false);
            }
            store.RemoveThread(sessionId);
            events.Signal(DeskEventKinds.Threads, DeskEventKinds.Status);
            return;
        }
        var session = Host.ResolveSession(sessionId);
        var record = store.Thread(session.Id);
        await Host.DeleteSessionAsync(session.Id, cancellationToken).ConfigureAwait(false);
        broker.Forget(session.Id, notify: true);
        if (bindings.Get(session.Id) is not null) bindings.Update(session.Id, binding => binding with { Archived = bindings.Now() });
        if (removeWorktree && record?.WorktreePath is { } path)
        {
            var project = record.ProjectId is { } id ? store.Project(id)?.Path : null;
            await RemoveWorktreeQuietlyAsync(project ?? worktrees.Root, path).ConfigureAwait(false);
        }
        store.RemoveThread(session.Id);
        events.Signal(DeskEventKinds.Threads, DeskEventKinds.Status);
    }

    private async Task RemoveWorktreeQuietlyAsync(string project, string path)
    {
        try { await worktrees.RemoveAsync(project, path, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorkspaceException)
        {
            log.LogWarning(error, "The worktree {Path} could not be removed.", path);
        }
    }

    // ─── Approvals ──────────────────────────────────────────────────────────

    public IReadOnlyList<DeskApproval> Approvals() => [.. broker.Pending().Select(ToApproval)];

    private DeskApproval ToApproval(PendingApproval pending)
    {
        var request = pending.Request;
        var source = DeskTasks.ActiveLinkOf(this, request.SessionId) is { } link ? new DeskApprovalSource("task-run", link.AgentTaskId, link.RunId) : DeskApprovalSource.Thread;
        var everyTime = request.Grantable == ApprovalGrantable.Never;
        return new DeskApproval($"{request.SessionId}.{request.TaskId}", request.SessionId, request.AgentId, request.TaskId, request.CallId, request.Tool,
            (JsonObject)request.Arguments.DeepClone(), pending.Since.ToUnixTimeMilliseconds(), source)
        {
            Subject = DeskTools.Subject(this, request),
            // Security review 2026-12-17 (H3): the only calls that ask every time here are those DataFolderGuard stops.
            Notice = everyTime ? DataFolderGuard.Notice : request.Notice,
            EveryTime = everyTime,
        };
    }

    public async Task AnswerApprovalAsync(string id, string? choice, string? reason, CancellationToken cancellationToken)
    {
        var dot = id.LastIndexOf('.');
        if (dot <= 0 || !long.TryParse(id[(dot + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var taskId))
            throw new DeskException("not_found", $"No approval {id}.");
        var sessionId = id[..dot];
        var decision = choice switch
        {
            "allow-once" => new ApprovalDecision(ApprovalChoice.AllowOnce),
            "always" => new ApprovalDecision(ApprovalChoice.AllowChat),
            "deny" => new ApprovalDecision(ApprovalChoice.Deny, reason),
            _ => throw new DeskException("invalid", "choice must be allow-once, always or deny."),
        };
        // Decision 0021: an area may change the answer (computer use grants an app, not the whole tool).
        Action? afterDecided = null;
        // Security review 2026-12-17 (H3): "always" on a call that asks every time (the data folder) allows it once and grants nothing, so
        // it can't widen into a whole-tool grant (a write anywhere).
        if (decision.Choice == ApprovalChoice.AllowChat && broker.Find(sessionId, taskId) is { Request.Grantable: ApprovalGrantable.Never })
            decision = new ApprovalDecision(ApprovalChoice.AllowOnce);
        if (broker.Find(sessionId, taskId) is { } waiting) (decision, afterDecided) = DeskTools.Answer(this, waiting.Request, decision);
        var outcome = await broker.DecideAsync(sessionId, taskId, decision, cancellationToken).ConfigureAwait(false);
        if (outcome.Status == ApprovalOutcomeStatus.Decided) afterDecided?.Invoke();
        switch (outcome.Status)
        {
            case ApprovalOutcomeStatus.NotPending: throw new DeskException("not_found", $"No approval {id} is waiting.");
            case ApprovalOutcomeStatus.AlreadyDecided: throw new DeskException("conflict", $"Approval {id} was already decided ({outcome.Decision?.Name}).");
        }
        if (decision.Choice == ApprovalChoice.AllowChat && outcome.Request is { } request)
        {
            var rules = ToolAllowList.RulesFor(request.Tool, request.Arguments);
            if (!await DeskTasks.GrantForTaskAsync(this, sessionId, rules).ConfigureAwait(false)) await broker.GrantAsync(sessionId, rules, cancellationToken).ConfigureAwait(false);
        }
    }

    // ─── Models, tools, accounts ────────────────────────────────────────────

    public DeskModels Models()
    {
        var hidden = settings.Get<ModelsSettings>();
        var providers = catalog.Providers.Select(provider => new DeskProvider(provider.Id, provider.DisplayName, provider.LogoKey, Connected(provider),
            [.. catalog.Models(provider.Id).Where(model => !hidden.IsHidden(provider.Id, model.Id)).Select(model =>
                new DeskModel(model.Id, model.Name, model.Reasoning, model.ContextWindow, model.Cost?.Input, model.Cost?.Output,
                    model.ThinkingLevels is { Count: > 0 } levels ? levels : [model.Reasoning ? "medium" : "off"]))])).ToList();
        return new DeskModels(providers, DefaultModel());
    }

    private bool Connected(CatalogProvider provider) =>
        provider.AuthKinds.Count == 0 || provider.AuthKinds.Contains(ProviderAuthKind.None) || accounts.Active(provider.Id) is { Status: AccountStatus.Connected };

    /// <summary>Settings › Defaults' model when it is listed, else the first model of the first connected provider, else null.</summary>
    public DeskModelRef? DefaultModel()
    {
        var defaults = settings.Get<DefaultsSettings>();
        if (defaults is { Provider: { } provider, Model: { } model } && catalog.FindModel(provider, model) is not null) return new DeskModelRef(provider, model);
        foreach (var candidate in catalog.Providers.Where(Connected))
            if (catalog.Models(candidate.Id).FirstOrDefault() is { } first) return new DeskModelRef(candidate.Id, first.Id);
        return null;
    }

    public IReadOnlyList<DeskAccount> Accounts() => [.. accounts.List().Select(ToAccount)];

    public static DeskAccount ToAccount(AccountInfo account) => new(account.Id, account.Provider, account.Label,
        account.Kind switch
        {
            AccountKind.ApiKey => "apiKey",
            AccountKind.OAuth => "oauth",
            AccountKind.Environment => "environment",
            _ => "ambient",
        },
        account.Status switch
        {
            AccountStatus.Connected => "connected",
            AccountStatus.Expired => "expired",
            _ => "unavailable",
        },
        string.IsNullOrEmpty(account.Hint) ? null : account.Hint,
        account.Details.TryGetValue("plan", out var plan) && plan.Length > 0 ? plan : null);

    public async Task<DeskAccount> AddApiKeyAsync(string? provider, string? key, string? label, IReadOnlyDictionary<string, string>? settingsMap, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(provider)) throw new DeskException("invalid", "provider is required.");
        if (string.IsNullOrWhiteSpace(key)) throw new DeskException("invalid", "key is required.");
        var added = await accounts.AddApiKeyAsync(new ApiKeyAccountRequest(provider.Trim(), key) { Label = label, Settings = settingsMap }, cancellationToken).ConfigureAwait(false);
        return ToAccount(added.Account);
    }

    public async Task RemoveAccountAsync(string id, CancellationToken cancellationToken)
    {
        try { await accounts.RemoveAsync(id, cancellationToken).ConfigureAwait(false); }
        catch (KeyNotFoundException) { throw new DeskException("not_found", $"No account {id}."); }
    }

    public async Task<DeskSignInStarted> StartSignInAsync(string? provider, string? method, CancellationToken cancellationToken)
    {
        var how = method switch
        {
            "browser" => SignInMethod.Browser,
            "deviceCode" => SignInMethod.DeviceCode,
            _ => throw new DeskException("invalid", "method must be browser or deviceCode."),
        };
        var status = await signIns.StartAsync(new SignInRequest(provider ?? "", how), cancellationToken).ConfigureAwait(false);
        return new DeskSignInStarted(status.FlowId, status.AuthorizeUrl, status.UserCode, status.VerificationUrl);
    }

    public DeskSignInState SignInStatusOf(string flowId)
    {
        var status = signIns.Get(flowId) ?? throw new DeskException("not_found", $"No sign-in {flowId}.");
        return status.State switch
        {
            PiSharp.WebAgent.Credentials.SignInState.Succeeded => new DeskSignInState("done", null, status.AccountId ?? status.Account?.Id),
            PiSharp.WebAgent.Credentials.SignInState.Failed or PiSharp.WebAgent.Credentials.SignInState.Cancelled => new DeskSignInState("failed", status.Message ?? "The sign-in did not finish.", null),
            _ => new DeskSignInState("pending", null, null),
        };
    }

    // ─── Lifetime ───────────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await stop.CancelAsync().ConfigureAwait(false);
        if (watching is { } loop)
        {
            try { await loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { /* Stopped. */ }
        }
        if (Interlocked.Exchange(ref harnesses, null) is { } manager) await manager.DisposeAsync().ConfigureAwait(false);
        DeskTasks.DetachHost(this);
        accounts.Changed -= OnAccountsChanged;
        localLlama.StateChanged -= OnLocalLlamaStateChanged;
        localLlama.CatalogChanged -= OnLocalLlamaCatalogChanged;
        network.NetworkChanged -= OnNetworkChanged;
        network.CatalogChanged -= OnNetworkCatalogChanged;
        await DeskTools.CloseAsync(this).ConfigureAwait(false);
        WebApproval.SetOverrides(broker, null);
        WebApproval.SetPolicy(broker, null);
        if (Interlocked.Exchange(ref host, null) is { } device) await device.DisposeAsync().ConfigureAwait(false);
        if (Interlocked.Exchange(ref peerModels, null) is { } remote) await remote.DisposeAsync().ConfigureAwait(false);
        if (Interlocked.Exchange(ref localModels, null) is { } local) await local.DisposeAsync().ConfigureAwait(false);
        await network.DisposeAsync().ConfigureAwait(false);
        await localLlama.DisposeAsync().ConfigureAwait(false);
        stop.Dispose();
    }
}
