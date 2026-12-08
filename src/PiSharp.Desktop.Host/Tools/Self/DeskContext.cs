// Decision 0020 (docs/desktop-host-api.md, section 5.2): the desk-context extension, one prompt section (desk-context) rendered for every
// request of a session. It tells the agent that it runs inside PiSharp Desktop (the version, the PC, the per-user host), where it works (the
// project, the thread's name, its access mode and workspace), for a task run the task, the run, what fired it and, for a chain, the previous
// run's status and summary (cut to 600 characters), the names of the MCP servers, skills and script tools the session has, and one line
// pointing to the desk_* tools and search_app_docs. It holds no secrets: no tokens, keys or account ids.
//
// The section renders before every request, so it never waits long: the MCP and skills areas' answers (DeskTools.McpAsync/SkillsAsync
// "session") are cached for a few seconds per session, a render waits at most a moment for a fetch, and a failed, absent or slow area is
// left out of that render. Everything else comes from memory (desk.json, the device's sessions and task runs). The text only changes when
// what it describes changes, so it doesn't add a system entry to every request.
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Durable;
using PiSharp.Durable.Hosting;
using PiSharp.WebAgent.Contracts;

namespace PiSharp.Desktop.Host;

/// <summary>The <c>desk-context</c> extension.</summary>
internal static class DeskContext
{
    /// <summary>The extension's name and its section's key.</summary>
    public const string Name = "desk-context";

    /// <summary>How long an area's answer is reused.</summary>
    internal static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(10);

    /// <summary>How long a render waits for an area's answer it doesn't have yet.</summary>
    internal static readonly TimeSpan RenderWait = TimeSpan.FromMilliseconds(1500);

    /// <summary>How long a fetch may take before it counts as failed.</summary>
    internal static readonly TimeSpan FetchLimit = TimeSpan.FromSeconds(10);

    /// <summary>How much of the previous run's summary a chained run sees.</summary>
    public const int PreviousSummaryLength = 600;

    public static Extension CreateExtension(Desk desk, string sessionId) => Define.Extension(new Extension
    {
        Name = Name,
        Sections = [Define.Section(Name, async (_, context) => await RenderAsync(desk, sessionId, context.CancellationToken).ConfigureAwait(false))],
    });

    /// <summary>The section's text for <paramref name="sessionId"/>.</summary>
    public static async Task<string> RenderAsync(Desk desk, string sessionId, CancellationToken cancellationToken)
    {
        var state = DeskTools.SelfOf(desk);
        var host = state.Host;
        var session = Find(host, sessionId);
        var record = desk.Store.Thread(sessionId);
        var run = Safe(() => host?.TaskRunForSession(sessionId));
        var task = run is null ? null : Safe(() => host?.AgentTask(run.TaskId));

        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"PiSharp Desktop {DataFolder.Version}. You are an agent running inside PiSharp Desktop, on the user's ")
            .AppendLine("Windows PC, through its per-user host process.");

        var projectId = record?.ProjectId ?? task?.ProjectId;
        if (projectId is not null && desk.Store.Project(projectId) is { } project)
            text.AppendLine(CultureInfo.InvariantCulture, $"Project: {project.Name} ({project.Path})");
        else text.AppendLine("Project: none");
        if (session is not null) text.AppendLine(CultureInfo.InvariantCulture, $"Thread: {session.Name}");

        text.AppendLine("Access mode: " + AccessMode(desk, record, run, task));
        text.AppendLine("Workspace: " + Workspace(record, session, run, task));

        if (run is not null)
        {
            text.Append(CultureInfo.InvariantCulture, $"Task run: run {run.Id} of the Agent Task \"{run.TaskName}\" ({run.TaskId}), ")
                .AppendLine(CultureInfo.InvariantCulture, $"fired by {Fired(run.Reason.Kind)}.");
            if (run.Reason.Kind == "chain" && run.Reason.Detail is { Length: > 0 } previousId && Safe(() => host?.TaskRun(previousId)) is { } previous)
            {
                text.Append(CultureInfo.InvariantCulture, $"Previous run: {previous.Id} of \"{previous.TaskName}\", {previous.Status}.");
                if (previous.Summary is { Length: > 0 } summary) text.Append(" Its summary: ").Append(Trim(summary.Trim(), PreviousSummaryLength));
                text.AppendLine();
            }
        }

        var mcp = await FetchAsync(desk, state, "mcp", sessionId, cancellationToken).ConfigureAwait(false);
        if (Strings(mcp) is { } servers) text.AppendLine("MCP servers: " + List(servers));
        var skills = await FetchAsync(desk, state, "skills", sessionId, cancellationToken).ConfigureAwait(false);
        if (skills is JsonObject found)
        {
            if (Strings(found["skills"]) is { } named) text.AppendLine("Skills: " + List(named));
            if (Strings(found["scriptTools"]) is { } scripts) text.AppendLine("Script tools: " + List(scripts));
        }

        if (desk.LocalLlama.Document.Models.Count > 0)
        {
            try
            {
                var snap = await desk.LocalLlama.SnapshotAsync(cancellationToken).WaitAsync(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
                if (snap.Gpu.Devices.Count > 0)
                {
                    var gpus = string.Join(", ", snap.Gpu.Devices.Select(d => $"{d.Name} ({d.TotalMiB / 1024.0:0.#} GB)"));
                    text.AppendLine(CultureInfo.InvariantCulture, $"GPUs: {gpus}");
                }
                var models = string.Join(", ", snap.Models.Select(m => $"{m.Config.Id} [{m.Runtime.State}]"));
                text.AppendLine(CultureInfo.InvariantCulture, $"Local GGUF models (provider local-llama): {models}");
            }
            catch (Exception error) when (error is not OutOfMemoryException and not OperationCanceledException)
            {
                // Best effort: omit if GPU probe timed out.
            }
        }

        if (desk.Network.Document.Peers.Count > 0)
        {
            var peerText = string.Join(", ", desk.Network.Document.Peers.Select(p =>
            {
                var st = desk.Network.StatusOf(p.Id);
                var state = st.Online ? "online" : "offline";
                return st.GpuTotalMiB > 0
                    ? $"{p.Name} ({p.Slug}, {state}, {st.GpuTotalMiB / 1024.0:0.#} GB GPU)"
                    : $"{p.Name} ({p.Slug}, {state})";
            }));
            text.AppendLine(CultureInfo.InvariantCulture, $"Network peers (use peer_* tools): {peerText}");
        }

        text.Append("To see or change the app itself (its projects, threads, Agent Tasks and MCP servers), use the desk_* tools; to check live GPU VRAM or load/unload local GGUF models, use desk_gpu_status, desk_llama_list_models, desk_llama_load_model and desk_llama_unload_model; to look up how ")
            .Append("PiSharp Desktop works, use search_app_docs. The desk_* tools that change the app always ask the user first.");
        return text.ToString();
    }

    private static string AccessMode(Desk desk, ThreadRecord? record, AgentTaskRun? run, AgentTaskDefinition? task)
    {
        if (run is { IsTerminal: false } && task is not null) return $"{task.Approvals.Mode} (the Agent Task's approval policy, while this run is active)";
        if (record?.AccessMode is { } mode) return mode + " (this thread's own)";
        var settings = desk.Settings.Get<ToolsSettings>().ApprovalMode switch
        {
            ToolApprovalMode.Auto => "auto",
            ToolApprovalMode.AllowList => "allowList",
            _ => "ask",
        };
        return settings + " (Settings › Tools)";
    }

    private static string Workspace(ThreadRecord? record, HostedSession? session, AgentTaskRun? run, AgentTaskDefinition? task)
    {
        if (record is { Workspace: DeskWorkspace.Worktree })
            return Worktree(record.WorktreePath ?? session?.Cwd, record.Branch, record.BaseBranch);
        if (run is not null && task is { Workspace.Mode: not "in-place" } && run.Cwd is { } cwd)
            return Worktree(cwd, run.Branch, task.Workspace.Mode == "worktree-per-run" ? task.Workspace.BaseBranch : null);
        var folder = session?.Cwd ?? run?.Cwd;
        return folder is null ? "in-place" : $"in-place ({folder})";
    }

    private static string Worktree(string? path, string? branch, string? baseBranch)
    {
        var text = new StringBuilder("worktree");
        if (path is not null) text.Append(" at ").Append(path);
        if (branch is not null) text.Append(" on branch ").Append(branch);
        if (baseBranch is not null) text.Append(" from ").Append(baseBranch);
        return text.ToString();
    }

    /// <summary>The contract's name for a run's reason.</summary>
    internal static string Fired(string reason) => reason switch
    {
        "cron" => "schedule",
        "file-change" => "file",
        "git-commit" => "commit",
        _ => reason,
    };

    /// <summary>An area's answer for the section: cached for <see cref="CacheFor"/>, waited for at most <see cref="RenderWait"/>, null when the
    /// area is absent, failed or is slow.</summary>
    private static async Task<JsonNode?> FetchAsync(Desk desk, SelfState state, string area, string sessionId, CancellationToken cancellationToken)
    {
        var now = Environment.TickCount64;
        var entry = state.Fetches.AddOrUpdate(area + ":" + sessionId, _ => Start(desk, area, sessionId),
            (_, old) => old.Fetch.IsCompleted && now - old.StartedAt > (long)CacheFor.TotalMilliseconds ? Start(desk, area, sessionId) : old);
        try { return await entry.Fetch.WaitAsync(RenderWait, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }
    }

    private static CachedFetch Start(Desk desk, string area, string sessionId) => new(Task.Run(async () =>
    {
        using var limit = new CancellationTokenSource(FetchLimit);
        try
        {
            var arguments = new JsonObject { ["sessionId"] = sessionId };
            var call = area == "mcp" ? DeskTools.McpAsync(desk, "session", arguments, limit.Token) : DeskTools.SkillsAsync(desk, "session", arguments, limit.Token);
            return await call.WaitAsync(FetchLimit).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }), Environment.TickCount64);

    private static List<string>? Strings(JsonNode? node) => node is JsonArray items
        ? [.. items.OfType<JsonValue>().Select(item => item.TryGetValue<string>(out var text) ? text : null).OfType<string>().Where(text => text.Length > 0)]
        : null;

    private static string List(List<string> names) => names.Count == 0 ? "none" : string.Join(", ", names);

    internal static string Trim(string text, int length) => text.Length <= length ? text : text[..length] + "…";

    private static HostedSession? Find(DurableDeviceHost? host, string sessionId) =>
        Safe(() => host?.Sessions.FirstOrDefault(session => session.Id == sessionId));

    private static T? Safe<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch (ObjectDisposedException) { return null; }
    }
}
