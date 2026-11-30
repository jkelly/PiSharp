// Decision 0021 (docs/desktop-host-api.md, section 6): Tools/Computer, the agent's computer use. It implements DeskTools' *Computer seams:
// - Install tracks every session's registry; the desk.computer extension (ComputerTools.cs: the tools and the "computer" prompt section) is
//   installed only in the threads, and the Agent Tasks' run sessions, that have computer use on (computer.json, ComputerStore.cs), and is
//   installed or removed while they run (Reconcile, on every change and every 3 seconds);
// - Policy answers the approval mode: auto lets every call through; everyAction asks before every call; perApp asks before the first look
//   at the screen in a thread ("screen") and before the first action in each app (the app in front when the call is judged), then lets
//   that thread's calls in that app through. The approval card names what it asks for (Subject). Answering "always" grants that app (or the
//   screen) to the thread instead of the whole tool, so a computer tool never gets a chat-wide grant; in everyAction mode it allows once;
// - Map serves /v1/desk/computer: settings, each thread's and task's switch and mode, status (which threads control the screen now) and
//   stop. Stop cancels every action in progress, aborts the agents that used the computer in the last minute, removes every grant and turns
//   computer use off in the threads and tasks that were using it; the person turns it on again.
// The grants, scales and active uses live in memory and end with the host. The target is the person's desktop (LocalDesktopTarget), or the
// tests' FakeComputerTarget when PISHARP_DESKTOP_COMPUTER_FAKE names its file.
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using PiSharp.Desktop.Computer;
using PiSharp.Durable;
using PiSharp.Durable.Hosting;
using PiSharp.WebAgent.Chat;

namespace PiSharp.Desktop.Host;

internal static partial class DeskTools
{
    private static readonly ConditionalWeakTable<Desk, ComputerState> ComputerStates = new();

    /// <summary>The Tools/Computer state of <paramref name="desk"/>.</summary>
    internal static ComputerState ComputerOf(Desk desk) => ComputerStates.GetValue(desk, open => new ComputerState(open));

    static partial void OpenComputer(Desk desk) => _ = ComputerOf(desk);

    static partial void InstallComputer(Desk desk, HostedSessionContext context, IRegistry registry) => ComputerOf(desk).Track(context.SessionId, registry);

    static partial void AttachComputer(Desk desk, DurableDeviceHost host) => ComputerOf(desk).Attach();

    static partial void PolicyComputer(Desk desk, string sessionId, string tool, ref ToolCallPolicy? policy)
    {
        if (ComputerTools.Names.Contains(tool)) policy = ComputerOf(desk).Policy(sessionId, tool);
    }

    static partial void SubjectComputer(Desk desk, ApprovalRequest request, ref string? subject)
    {
        if (ComputerTools.Names.Contains(request.Tool)) subject = ComputerOf(desk).SubjectOf(request.SessionId, request.Tool);
    }

    static partial void AnswerComputer(Desk desk, ApprovalRequest request, ref ApprovalDecision decision, ref Action? afterDecided)
    {
        if (!ComputerTools.Names.Contains(request.Tool) || decision.Choice != ApprovalChoice.AllowChat) return;
        var state = ComputerOf(desk);
        var subject = state.SubjectOf(request.SessionId, request.Tool);
        decision = new ApprovalDecision(ApprovalChoice.AllowOnce, decision.Reason);
        if (state.ModeOf(request.SessionId) == ComputerModes.PerApp && subject is not null)
            afterDecided = () => state.Grant(request.SessionId, subject);
    }

    static partial void MapComputer(Desk desk, RouteGroupBuilder group) => ComputerRoutes.Map(desk, ComputerOf(desk), group);

    static partial void CloseComputer(Desk desk, ref Task? closing)
    {
        if (ComputerStates.TryGetValue(desk, out var state)) state.Close();
    }
}

/// <summary>What Tools/Computer keeps for one desk.</summary>
internal sealed class ComputerState(Desk desk)
{
    /// <summary>The subject of the screen grant (seeing the screen in a thread).</summary>
    public const string Screen = "screen";

    private static readonly TimeSpan ReconcileEvery = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RecentUse = TimeSpan.FromMinutes(1);

    private readonly Lock gate = new();
    private readonly Dictionary<string, (IRegistry Registry, bool Installed)> sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HashSet<string>> grants = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Session, string Tool), string> asked = new();
    private readonly ConcurrentDictionary<string, ScreenScale> scales = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ActiveUse> uses = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim mouse = new(1, 1);
    private readonly CancellationTokenSource closing = new();
    private CancellationTokenSource stopping = new();
    private IComputerTarget? target;

    public ComputerStore Store { get; } = new(Path.Join(desk.Folder.Root, "computer.json"));

    /// <summary>How long an action waits before its screenshot (the screen settles).</summary>
    public TimeSpan SettleDelay { get; } = TimeSpan.FromMilliseconds(Environment.GetEnvironmentVariable(FakeComputerTarget.Variable) is { Length: > 0 } ? 0 : 400);

    /// <summary>The target: the tests' fake when its variable is set, else this desktop.</summary>
    public IComputerTarget Target
    {
        get
        {
            lock (gate)
            {
                if (target is not null) return target;
                if (Environment.GetEnvironmentVariable(FakeComputerTarget.Variable) is { Length: > 0 } file) return target = new FakeComputerTarget(file);
                if (!OperatingSystem.IsWindows()) throw new DeskException("unavailable", "Computer use needs Windows.");
                return target = new LocalDesktopTarget();
            }
        }
    }

    // ─── Sessions and the extension ─────────────────────────────────────────

    public void Track(string sessionId, IRegistry registry)
    {
        lock (gate) sessions[sessionId] = (registry, false);
        Reconcile(sessionId);
    }

    public void Attach()
    {
        _ = Task.Run(async () =>
        {
            using var ticks = new PeriodicTimer(ReconcileEvery);
            try
            {
                while (await ticks.WaitForNextTickAsync(closing.Token).ConfigureAwait(false))
                {
                    try { Reconcile(); }
                    catch (Exception error) when (error is not OperationCanceledException) { desk.Log.LogWarning(error, "Installing the computer tools failed."); }
                }
            }
            catch (OperationCanceledException) { /* Closed. */ }
        });
    }

    /// <summary>Installs or removes desk.computer in every tracked session (or only <paramref name="only"/>) to match its switch.</summary>
    public void Reconcile(string? only = null)
    {
        lock (gate)
        {
            HashSet<string>? live = null;
            try { live = [.. desk.Host.Sessions.Select(session => session.Id)]; }
            catch (InvalidOperationException) { /* The device is opening. */ }
            foreach (var sessionId in sessions.Keys.Where(id => only is null || id == only).ToList())
            {
                if (live is not null && only is null && !live.Contains(sessionId)) { sessions.Remove(sessionId); continue; }
                var (registry, installed) = sessions[sessionId];
                var wanted = EnabledFor(sessionId);
                if (wanted == installed) continue;
                try
                {
                    if (wanted) registry.Install(ComputerTools.CreateExtension(desk, this, sessionId));
                    else registry.Uninstall(new Extension { Name = ComputerTools.Name });
                    sessions[sessionId] = (registry, wanted);
                }
                catch (Exception error) when (error is not OutOfMemoryException) { desk.Log.LogWarning(error, "Installing the computer tools of {Session} failed.", sessionId); }
            }
        }
    }

    /// <summary>Whether <paramref name="sessionId"/> has computer use on: its thread's switch, or its Agent Task's for a task run.</summary>
    public bool EnabledFor(string sessionId) => ChoiceOf(sessionId).Enabled;

    private ComputerChoice ChoiceOf(string sessionId)
    {
        var thread = Store.Thread(sessionId);
        if (thread.Enabled || thread.Mode is not null) return thread;
        return DeskTasks.LinkOf(desk, sessionId) is { } link ? Store.Task(link.AgentTaskId) : thread;
    }

    /// <summary>The approval mode of <paramref name="sessionId"/>: its own, else Settings › Computer use's.</summary>
    public string ModeOf(string sessionId) => ChoiceOf(sessionId).Mode ?? Store.Settings().Mode;

    // ─── Approvals ──────────────────────────────────────────────────────────

    public ToolCallPolicy? Policy(string sessionId, string tool)
    {
        if (tool == "computer_wait") return ToolCallPolicy.Allow;
        var mode = ModeOf(sessionId);
        if (mode == ComputerModes.Auto) return ToolCallPolicy.Allow;
        var subject = Subject(tool);
        // A blocked app is refused by the tool itself; asking first would offer a grant that can never be used.
        if (Store.Settings().BlockedApps.Contains(subject, StringComparer.Ordinal)) return ToolCallPolicy.Allow;
        asked[(sessionId, tool)] = subject;
        if (mode == ComputerModes.EveryAction) return ToolCallPolicy.AlwaysAsk;
        return Granted(sessionId, subject) ? ToolCallPolicy.Allow : ToolCallPolicy.AlwaysAsk;
    }

    /// <summary>What a call of <paramref name="tool"/> would need now: the screen, or the app in front (focus needs only the screen).</summary>
    private string Subject(string tool)
    {
        if (!ComputerTools.Actions.Contains(tool) || tool == "computer_focus") return Screen;
        try { return Target.Foreground()?.App is { Length: > 0 } app ? app : "desktop"; }
        catch (Exception error) when (error is ComputerException or DeskException) { return "desktop"; }
    }

    /// <summary>What the last judged call of <paramref name="tool"/> in <paramref name="sessionId"/> asked for, or null.</summary>
    public string? SubjectOf(string sessionId, string tool) => asked.TryGetValue((sessionId, tool), out var subject) ? subject : null;

    public void Grant(string sessionId, string subject)
    {
        var set = grants.GetOrAdd(sessionId, _ => new HashSet<string>(StringComparer.Ordinal));
        lock (set) set.Add(subject);
        desk.Events.Signal(DeskEventKinds.Computer);
    }

    private bool Granted(string sessionId, string subject) => grants.TryGetValue(sessionId, out var set) && Locked(set, () => set.Contains(subject));

    /// <summary>The grants of <paramref name="sessionId"/>: <c>screen</c> and app names.</summary>
    public IReadOnlyList<string> GrantsOf(string sessionId) => grants.TryGetValue(sessionId, out var set) ? Locked(set, () => set.Order(StringComparer.Ordinal).ToList()) : [];

    /// <summary>Whether a perApp thread may act in <paramref name="app"/>: it was granted, or this very call was approved for it.</summary>
    public bool MayControl(string sessionId, string tool, string app)
    {
        var name = app.Length == 0 ? "desktop" : app;
        if (Granted(sessionId, name)) return true;
        return asked.TryRemove(new KeyValuePair<(string, string), string>((sessionId, tool), name));
    }

    public void RevokeGrants(string sessionId, string? subject)
    {
        if (!grants.TryGetValue(sessionId, out var set)) return;
        lock (set) { if (subject is null) set.Clear(); else set.Remove(subject); }
        desk.Events.Signal(DeskEventKinds.Computer);
    }

    private static T Locked<T>(HashSet<string> set, Func<T> read) { lock (set) return read(); }

    // ─── Scales and active use ──────────────────────────────────────────────

    public ScreenScale? ScaleOf(string sessionId) => scales.TryGetValue(sessionId, out var scale) ? scale : null;

    public void SetScale(string sessionId, ScreenScale scale) => scales[sessionId] = scale;

    /// <summary>Takes the mouse for one action of <paramref name="sessionId"/> (one at a time across the host), cancelled by stop.</summary>
    public async Task<ActionScope> BeginAsync(string sessionId, long agentId, CancellationToken cancellationToken)
    {
        CancellationTokenSource stop;
        lock (gate) stop = stopping;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop.Token, closing.Token);
        try { await mouse.WaitAsync(linked.Token).ConfigureAwait(false); }
        catch { linked.Dispose(); throw; }
        var use = uses.AddOrUpdate(sessionId, _ => new ActiveUse(agentId, DateTimeOffset.UtcNow), (_, old) => old with { AgentId = agentId, Since = old.Acting ? old.Since : DateTimeOffset.UtcNow });
        uses[sessionId] = use with { Acting = true, Last = DateTimeOffset.UtcNow };
        desk.Events.Signal(DeskEventKinds.Computer);
        return new ActionScope(this, sessionId, linked);
    }

    private void End(string sessionId, string? app)
    {
        if (uses.TryGetValue(sessionId, out var use)) uses[sessionId] = use with { Acting = false, Last = DateTimeOffset.UtcNow, App = app ?? use.App };
        mouse.Release();
        desk.Events.Signal(DeskEventKinds.Computer);
    }

    /// <summary>The threads that used the computer in the last minute, newest first.</summary>
    public JsonObject Status()
    {
        var now = DateTimeOffset.UtcNow;
        var active = new JsonArray();
        foreach (var (sessionId, use) in uses.OrderByDescending(pair => pair.Value.Last))
        {
            if (!use.Acting && now - use.Last > RecentUse) continue;
            active.Add(new JsonObject
            {
                ["sessionId"] = sessionId, ["app"] = use.App, ["acting"] = use.Acting,
                ["since"] = use.Since.ToUnixTimeMilliseconds(), ["last"] = use.Last.ToUnixTimeMilliseconds(),
            });
        }
        string? kind = null; string? error = null;
        try { kind = Target.Kind; }
        catch (DeskException failure) { error = failure.Message; }
        return new JsonObject
        {
            ["available"] = error is null, ["target"] = kind, ["error"] = error, ["active"] = active,
            ["threads"] = new JsonArray([.. Store.EnabledThreads().Select(id => (JsonNode)id)]),
        };
    }

    /// <summary>Stops all computer use (see the header). Answers the threads that were stopped.</summary>
    public async Task<IReadOnlyList<string>> StopAsync()
    {
        CancellationTokenSource old;
        lock (gate) { old = stopping; stopping = new CancellationTokenSource(); }
        await old.CancelAsync().ConfigureAwait(false);
        old.Dispose();
        var now = DateTimeOffset.UtcNow;
        var stopped = new List<string>();
        foreach (var (sessionId, use) in uses.ToList())
        {
            if (!use.Acting && now - use.Last > RecentUse) continue;
            stopped.Add(sessionId);
            try
            {
                if (desk.Host.Sessions.FirstOrDefault(session => session.Id == sessionId) is { } session)
                    await session.AbortAsync(use.AgentId).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException) { desk.Log.LogWarning(error, "Stopping computer use in {Session} failed.", sessionId); }
        }
        foreach (var sessionId in stopped.Concat(Store.EnabledThreads()).Distinct(StringComparer.Ordinal).ToList())
        {
            if (Store.Thread(sessionId) is { Enabled: true } choice) Store.SetThread(sessionId, choice with { Enabled = false });
            else if (DeskTasks.LinkOf(desk, sessionId) is { } link && Store.Task(link.AgentTaskId) is { Enabled: true } task)
                Store.SetTask(link.AgentTaskId, task with { Enabled = false });
            if (!stopped.Contains(sessionId)) stopped.Add(sessionId);
        }
        grants.Clear();
        asked.Clear();
        uses.Clear();
        Reconcile();
        desk.Events.Signal(DeskEventKinds.Computer, DeskEventKinds.Threads);
        desk.Log.LogInformation("Computer use stopped in {Count} thread(s).", stopped.Count);
        return stopped;
    }

    public void Close()
    {
        closing.Cancel();
        lock (gate) sessions.Clear();
    }

    /// <summary>One action holding the mouse.</summary>
    internal sealed class ActionScope(ComputerState owner, string sessionId, CancellationTokenSource linked) : IDisposable
    {
        public CancellationToken Token => linked.Token;
        public string? App { get; set; }
        public void Dispose()
        {
            owner.End(sessionId, App);
            linked.Dispose();
        }
    }

    internal sealed record ActiveUse(long AgentId, DateTimeOffset Since)
    {
        public bool Acting { get; init; }
        public DateTimeOffset Last { get; init; } = Since;
        public string? App { get; init; }
    }
}

/// <summary>/v1/desk/computer.</summary>
internal static class ComputerRoutes
{
    public static void Map(Desk desk, ComputerState state, RouteGroupBuilder group)
    {
        group.MapGet("/computer/settings", () => Results.Json(state.Store.Settings(), DeskJson.Options));
        group.MapPut("/computer/settings", async (HttpContext http) =>
        {
            var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
            var current = state.Store.Settings();
            var next = current with
            {
                Mode = (string?)body["mode"] ?? current.Mode,
                BlockedApps = body["blockedApps"] is JsonArray blocked ? [.. blocked.Select(item => (string?)item ?? "")] : current.BlockedApps,
                FullScreenApps = body["fullScreenApps"] is JsonArray full ? [.. full.Select(item => (string?)item ?? "")] : current.FullScreenApps,
                IdleSeconds = (int?)body["idleSeconds"] ?? current.IdleSeconds,
                StopHotkey = (string?)body["stopHotkey"] ?? current.StopHotkey,
                ScreenshotLongEdge = (int?)body["screenshotLongEdge"] ?? current.ScreenshotLongEdge,
                ScreenshotAfterActions = (bool?)body["screenshotAfterActions"] ?? current.ScreenshotAfterActions,
            };
            var saved = state.Store.SaveSettings(next);
            state.Reconcile();
            desk.Events.Signal(DeskEventKinds.Computer);
            return Results.Json(saved, DeskJson.Options);
        });
        group.MapGet("/computer/status", () => Results.Json(state.Status(), DeskJson.Options));
        group.MapPost("/computer/stop", async () => Results.Json(new JsonObject
        {
            ["stopped"] = new JsonArray([.. (await state.StopAsync().ConfigureAwait(false)).Select(id => (JsonNode)id)]),
        }, DeskJson.Options));
        group.MapGet("/computer/threads/{sessionId}", (string sessionId) =>
        {
            _ = desk.Store.Thread(sessionId) ?? throw new DeskException("not_found", $"No thread {sessionId}.");
            return Results.Json(View(state, state.Store.Thread(sessionId), sessionId), DeskJson.Options);
        });
        group.MapPut("/computer/threads/{sessionId}", async (HttpContext http, string sessionId) =>
        {
            _ = desk.Store.Thread(sessionId) ?? throw new DeskException("not_found", $"No thread {sessionId}.");
            var choice = await ChoiceAsync(http, state.Store.Thread(sessionId)).ConfigureAwait(false);
            state.Store.SetThread(sessionId, choice);
            if (!choice.Enabled) state.RevokeGrants(sessionId, null);
            state.Reconcile(sessionId);
            desk.Events.Signal(DeskEventKinds.Computer, DeskEventKinds.Threads);
            return Results.Json(View(state, choice, sessionId), DeskJson.Options);
        });
        group.MapDelete("/computer/threads/{sessionId}/grants/{subject}", (string sessionId, string subject) =>
        {
            state.RevokeGrants(sessionId, subject);
            return Results.NoContent();
        });
        group.MapGet("/computer/tasks/{taskId}", (string taskId) =>
        {
            _ = desk.Host.Tasks().FirstOrDefault(task => task.Id == taskId) ?? throw new DeskException("not_found", $"No task {taskId}.");
            return Results.Json(View(state, state.Store.Task(taskId), null), DeskJson.Options);
        });
        group.MapPut("/computer/tasks/{taskId}", async (HttpContext http, string taskId) =>
        {
            _ = desk.Host.Tasks().FirstOrDefault(task => task.Id == taskId) ?? throw new DeskException("not_found", $"No task {taskId}.");
            var choice = await ChoiceAsync(http, state.Store.Task(taskId)).ConfigureAwait(false);
            state.Store.SetTask(taskId, choice);
            state.Reconcile();
            desk.Events.Signal(DeskEventKinds.Computer);
            return Results.Json(View(state, choice, null), DeskJson.Options);
        });
    }

    private static async Task<ComputerChoice> ChoiceAsync(HttpContext http, ComputerChoice current)
    {
        var body = await DeskRoutes.ReadBodyAsync(http).ConfigureAwait(false);
        var enabled = (bool?)body["enabled"] ?? current.Enabled;
        var mode = body.ContainsKey("mode") ? (string?)body["mode"] : current.Mode;
        if (mode is not null) ComputerModes.Check(mode);
        return new ComputerChoice(enabled, mode);
    }

    private static JsonObject View(ComputerState state, ComputerChoice choice, string? sessionId)
    {
        var view = new JsonObject { ["enabled"] = choice.Enabled, ["mode"] = choice.Mode, ["effectiveMode"] = choice.Mode ?? state.Store.Settings().Mode };
        if (sessionId is not null) view["grants"] = new JsonArray([.. state.GrantsOf(sessionId).Select(grant => (JsonNode)grant)]);
        return view;
    }
}
