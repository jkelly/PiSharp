// Decision 0022: registry and lifecycle manager for external coding-agent harnesses (Antigravity ACP, Codex app-server, Claude CLI).
using System.Collections.Concurrent;
using PiSharp.Harnesses;
using PiSharp.Harnesses.Acp;
using PiSharp.Harnesses.Claude;
using PiSharp.Harnesses.Codex;
using PiSharp.Harnesses.Faux;

namespace PiSharp.Desktop.Host.Harnesses;

/// <summary>Wire DTO returned by <c>GET /v1/desk/harnesses</c> and <c>POST /v1/desk/harnesses/{id}/probe</c>.</summary>
internal sealed record DeskHarnessStatus(
    string Id,
    string Name,
    string Protocol,
    bool Available,
    string? BinaryPath,
    string? Version,
    string? StatusNote,
    string SignInHint,
    HarnessCapabilities Capabilities,
    IReadOnlyList<HarnessModelInfo> Models,
    HarnessOverrideConfig Settings);

/// <summary>Owns external harness adapters, probe cache, and live external thread runtimes.</summary>
internal sealed class ExternalHarnessManager : IAsyncDisposable
{
    private readonly Desk desk;
    private readonly HarnessSettingsStore settingsStore;
    private readonly HarnessTrustStore trustStore;
    private readonly Dictionary<string, IHarnessAdapter> adapters;
    private readonly ConcurrentDictionary<string, ExternalThreadRuntime> threads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HarnessProbeResult> probeCache = new(StringComparer.Ordinal);
    private int disposed;

    public ExternalHarnessManager(Desk desk, HostArguments arguments)
    {
        this.desk = desk;
        settingsStore = new HarnessSettingsStore(desk.Folder.HarnessesSettingsFile);
        trustStore = new HarnessTrustStore(Path.Join(desk.Folder.Root, "harness-trust.json"));
        adapters = arguments.Faux
            ? new Dictionary<string, IHarnessAdapter>(StringComparer.Ordinal)
            {
                [HarnessIds.Antigravity] = new FauxHarnessAdapter(HarnessIds.Antigravity, "Antigravity", "ACP"),
                [HarnessIds.Codex] = new FauxHarnessAdapter(HarnessIds.Codex, "Codex", "JSON-RPC"),
                [HarnessIds.Claude] = new FauxHarnessAdapter(HarnessIds.Claude, "Claude Code", "stream-json"),
            }
            : new Dictionary<string, IHarnessAdapter>(StringComparer.Ordinal)
            {
                [HarnessIds.Antigravity] = new AntigravityAcpAdapter(),
                [HarnessIds.Codex] = new CodexAppServerAdapter(),
                [HarnessIds.Claude] = new ClaudeCliAdapter(),
            };
    }

    public HarnessSettingsStore Settings => settingsStore;

    // ─── Folder trust (security review 2026-12-17, M8; see HarnessTrustStore) ─────────

    /// <summary>Whether external harnesses may start in project <paramref name="projectId"/>'s folder, and what agent configuration it holds.</summary>
    public HarnessFolderTrust FolderTrust(string projectId)
    {
        var project = desk.Store.Project(projectId) ?? throw new DeskException("not_found", $"No project {projectId}.");
        return new HarnessFolderTrust(project.Id, project.Path, trustStore.IsTrusted(project.Path), HarnessTrustStore.Inspect(project.Path));
    }

    /// <summary>Trusts (or stops trusting) project <paramref name="projectId"/>'s folder for external harnesses.</summary>
    public HarnessFolderTrust SetFolderTrust(string projectId, bool trusted)
    {
        var project = desk.Store.Project(projectId) ?? throw new DeskException("not_found", $"No project {projectId}.");
        trustStore.Set(project.Path, trusted);
        desk.Events.Signal(DeskEventKinds.Harnesses);
        return FolderTrust(projectId);
    }

    /// <summary>Refuses to start <paramref name="harnessId"/> in a folder nobody trusted: the project's folder, else
    /// <paramref name="cwd"/>. The refusal names the agent configuration <paramref name="cwd"/> holds.</summary>
    /// <exception cref="DeskException"><c>forbidden</c>: the folder is not trusted.</exception>
    public void RequireTrustedFolder(string harnessId, string? projectId, string cwd)
    {
        var folder = projectId is { Length: > 0 } id && desk.Store.Project(id) is { } project ? project.Path : cwd;
        if (trustStore.IsTrusted(folder)) return;
        var warnings = HarnessTrustStore.Inspect(cwd);
        throw new DeskException("forbidden",
            $"Trust the folder {folder} before running {DisplayNameOf(harnessId)} in it: an external harness loads the folder's own agent settings " +
            "as soon as it starts." + (warnings.Count > 0 ? " The folder holds " + string.Join("; ", warnings) + "." : ""));
    }

    /// <summary>Rehydrates persisted external threads from <c>desk.json</c> when the host opens.</summary>
    public void RestorePersistedThreads()
    {
        foreach (var (sessionId, record) in desk.Store.AllThreads())
        {
            if (!HarnessIds.IsExternal(record.Harness)) continue;
            if (!adapters.TryGetValue(record.Harness, out var adapter)) continue;
            threads.TryAdd(sessionId, CreateRuntime(sessionId, record, adapter));
        }
    }

    public bool IsExternalThread(string sessionId) =>
        threads.ContainsKey(sessionId) || (desk.Store.Thread(sessionId) is { } r && HarnessIds.IsExternal(r.Harness));

    public ExternalThreadRuntime? TryGet(string sessionId)
    {
        if (threads.TryGetValue(sessionId, out var runtime)) return runtime;
        if (desk.Store.Thread(sessionId) is { } record && HarnessIds.IsExternal(record.Harness) && adapters.TryGetValue(record.Harness, out var adapter))
            return threads.GetOrAdd(sessionId, _ => CreateRuntime(sessionId, record, adapter));
        return null;
    }

    public ExternalThreadRuntime Require(string sessionId) =>
        TryGet(sessionId) ?? throw new DeskException("not_found", $"No external harness thread {sessionId}.");

    public int RunningCount() => threads.Values.Count(t => t.Busy);

    public IReadOnlyList<DeskThread> ListThreads()
    {
        var list = new List<DeskThread>();
        foreach (var (sessionId, record) in desk.Store.AllThreads())
        {
            if (!HarnessIds.IsExternal(record.Harness)) continue;
            list.Add(BuildDeskThread(sessionId, record));
        }
        return list;
    }

    public DeskThread BuildDeskThread(string sessionId, ThreadRecord record)
    {
        var runtime = TryGet(sessionId);
        var modelId = runtime?.ActiveModelId ?? record.ModelId;
        var modelProvider = record.ModelProvider ?? record.Harness;
        var waiting = desk.Broker.Pending(sessionId).Count > 0 || (runtime?.HasPendingInteraction ?? false);
        return new DeskThread(
            SessionId: sessionId,
            AgentId: 1,
            ProjectId: record.ProjectId,
            Name: record.Name ?? $"{DisplayNameOf(record.Harness)} thread",
            Cwd: record.WorktreePath ?? record.Cwd ?? "",
            Workspace: record.Workspace,
            Branch: record.Branch,
            WorktreePath: record.WorktreePath,
            BaseBranch: record.BaseBranch,
            CreatedAt: record.CreatedAt ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Busy: runtime?.Busy ?? false,
            Waiting: waiting,
            TaskRunId: null,
            AgentTaskId: null,
            Model: modelId is { Length: > 0 } ? new DeskModelRef(modelProvider, modelId) : null)
        {
            AccessMode = record.AccessMode,
            SettledAt = record.SettledAt,
            ArchivedAt = record.ArchivedAt,
            Harness = record.Harness,
            ExternalSessionId = runtime?.ExternalSessionId ?? record.ExternalSessionId,
            HarnessStatus = runtime?.Status ?? "idle",
        };
    }

    public async Task<DeskThread> CreateThreadAsync(
        string harnessId,
        ProjectRecord project,
        string workspace,
        WorktreeInfo? worktree,
        string cwd,
        NewThread request,
        CancellationToken cancellationToken)
    {
        if (!adapters.TryGetValue(harnessId, out var adapter))
            throw new DeskException("invalid", $"Unknown harness \"{harnessId}\".");
        RequireTrustedFolder(harnessId, project.Id, cwd);

        var probe = await ProbeInternalAsync(harnessId, force: false, cancellationToken).ConfigureAwait(false);
        if (!probe.Available)
            throw new DeskException("unavailable", probe.StatusNote ?? $"{adapter.DisplayName} is not available.");

        var sessionId = $"ext_{harnessId}_{Guid.NewGuid().ToString("N")[..12]}";
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var modelId = request.Model?.ModelId ?? probe.Models.FirstOrDefault()?.Id;
        var name = string.IsNullOrWhiteSpace(request.Name) ? $"{adapter.DisplayName} thread" : request.Name.Trim();

        var record = new ThreadRecord
        {
            ProjectId = project.Id,
            Workspace = workspace,
            Branch = worktree?.Branch,
            BaseBranch = worktree?.BaseBranch,
            WorktreePath = worktree?.Path,
            AccessMode = request.AccessMode,
            Harness = harnessId,
            Name = name,
            Cwd = cwd,
            CreatedAt = now,
            ModelProvider = harnessId,
            ModelId = modelId,
            ThinkingLevel = request.ThinkingLevel ?? probe.Models.FirstOrDefault(m => m.Id == modelId)?.DefaultThinkingLevel,
            PlanMode = request.PlanMode == true,
        };
        desk.Store.SetThread(sessionId, record);

        var runtime = CreateRuntime(sessionId, record, adapter);
        threads[sessionId] = runtime;

        if (!string.IsNullOrWhiteSpace(request.FirstMessage))
            await runtime.SendMessageAsync(request.FirstMessage, cancellationToken).ConfigureAwait(false);

        desk.Events.Signal(DeskEventKinds.Threads, DeskEventKinds.Status);
        return BuildDeskThread(sessionId, desk.Store.Thread(sessionId) ?? record);
    }

    public async Task StopThreadAsync(string sessionId)
    {
        if (threads.TryGetValue(sessionId, out var runtime))
            await runtime.AbortAsync(CancellationToken.None).ConfigureAwait(false);
        desk.Broker.Forget(sessionId, notify: true);
    }

    public async Task DeleteThreadAsync(string sessionId)
    {
        if (threads.TryRemove(sessionId, out var runtime))
            await runtime.DisposeAsync().ConfigureAwait(false);
        desk.Broker.Forget(sessionId, notify: true);
        var path = TranscriptPath(sessionId);
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public async Task<IReadOnlyList<DeskHarnessStatus>> ListHarnessesAsync(CancellationToken cancellationToken)
    {
        var results = new List<DeskHarnessStatus>();
        foreach (var id in HarnessIds.External)
            results.Add(await GetStatusAsync(id, forceProbe: false, cancellationToken).ConfigureAwait(false));
        return results;
    }

    public void UpdateDiscoveredModels(string harnessId, IReadOnlyList<HarnessModelInfo> models)
    {
        if (models.Count == 0) return;
        if (probeCache.TryGetValue(harnessId, out var existing))
        {
            probeCache[harnessId] = existing with { Models = models };
            desk.Events.Signal(DeskEventKinds.Harnesses);
        }
    }

    public async Task<DeskHarnessStatus> ProbeAsync(string harnessId, CancellationToken cancellationToken)
    {
        if (!adapters.ContainsKey(harnessId))
            throw new DeskException("not_found", $"No harness \"{harnessId}\".");
        var status = await GetStatusAsync(harnessId, forceProbe: true, cancellationToken).ConfigureAwait(false);
        desk.Events.Signal(DeskEventKinds.Harnesses);
        return status;
    }

    public HarnessesSettingsDocument SaveSettings(HarnessesSettingsDocument next)
    {
        var saved = settingsStore.Save(next);
        probeCache.Clear();
        desk.Events.Signal(DeskEventKinds.Harnesses);
        return saved;
    }

    private async Task<DeskHarnessStatus> GetStatusAsync(string harnessId, bool forceProbe, CancellationToken cancellationToken)
    {
        var probe = await ProbeInternalAsync(harnessId, forceProbe, cancellationToken).ConfigureAwait(false);
        var overrideCfg = settingsStore.GetFor(harnessId);
        return new DeskHarnessStatus(
            probe.Id,
            probe.Name,
            probe.Protocol,
            probe.Available,
            probe.BinaryPath,
            probe.Version,
            probe.StatusNote,
            probe.SignInHint,
            probe.Capabilities,
            probe.Models,
            overrideCfg);
    }

    private async Task<HarnessProbeResult> ProbeInternalAsync(string harnessId, bool force, CancellationToken cancellationToken)
    {
        if (!force && probeCache.TryGetValue(harnessId, out var cached)) return cached;
        var adapter = adapters[harnessId];
        var result = await adapter.ProbeAsync(settingsStore.GetFor(harnessId), cancellationToken).ConfigureAwait(false);
        probeCache[harnessId] = result;
        return result;
    }

    private ExternalThreadRuntime CreateRuntime(string sessionId, ThreadRecord record, IHarnessAdapter adapter) =>
        new(
            sessionId,
            record.Harness,
            TranscriptPath(sessionId),
            adapter,
            desk,
            settingsStore,
            ResolveDeskMcpEndpoint,
            record.ModelId,
            record.ThinkingLevel,
            record.ExternalSessionId);

    private HarnessMcpEndpoint? ResolveDeskMcpEndpoint()
    {
        try
        {
            if (!File.Exists(desk.Folder.HostFile) || !File.Exists(desk.Folder.TokenFile)) return null;
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(desk.Folder.HostFile));
            var url = node?["url"]?.GetValue<string>();
            var token = File.ReadAllText(desk.Folder.TokenFile).Trim();
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token)) return null;
            return new HarnessMcpEndpoint(DeskMcpEndpoint.ServerName, url.TrimEnd('/') + "/v1/desk/mcp", token);
        }
        catch
        {
            return null;
        }
    }

    private string TranscriptPath(string sessionId) => Path.Join(desk.Folder.Harnesses, sessionId + ".jsonl");

    private string DisplayNameOf(string harnessId) =>
        adapters.TryGetValue(harnessId, out var adapter) ? adapter.DisplayName : harnessId;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        foreach (var (_, runtime) in threads)
            await runtime.DisposeAsync().ConfigureAwait(false);
        threads.Clear();
    }
}
