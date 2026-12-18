// Decision 0020 (docs/desktop-host-api.md, section 5.3): the desk's MCP servers. One hub per desk (a ConditionalWeakTable entry) owns:
// - the config files (re-read when they change on disk), the secrets and mcp-state.json (McpFiles.cs);
// - one McpConnection per scope, project and server, shared by every session that uses it, replaced when its config changes;
// - the registries of the sessions (from the Install seam), into which it installs one extension mcp.<server> per server the session uses.
//
// Which servers a session uses: its project is its thread record's, else its task run's, else the project whose folder holds its cwd (a
// worktree's main repository counts). It uses every enabled user server and its project's enabled, trusted servers (a project server
// replaces a user server of the same name), or only the names its thread chose (PUT .../mcp-servers). Hidden tools and tools whose policy
// is deny aren't installed; deferred ones are Deferred, with the durable tool_search extension installed beside them so the model can load
// them. Every change (config, trust, policy, a thread's choice, a server's tools) reconciles every tracked session; a 3 s timer also
// reconciles, which picks up a new thread's record, a task run's link and edits made to the config files outside the desk.
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PiSharp.Cli.Mcp;
using PiSharp.Contracts;
using PiSharp.Durable;
using JsonObjectValue = PiSharp.Durable.Chord.JsonObjectValue;
using PiSharp.Durable.Hosting;
using PiSharp.Durable.Tools;
using PiSharp.Extensions.Mcp.Configuration;
using PiSharp.WebAgent.Chat;

namespace PiSharp.Desktop.Host;

/// <summary>A server as the API shows it (section 5.3).</summary>
internal sealed record McpServerView(string Name, string Scope, string? ProjectId, string Source, string Transport, string? Command,
    IReadOnlyList<string>? Args, string? Url, bool Enabled, bool Trusted, string Exposure, string State, string? Error, IReadOnlyList<McpToolView> Tools,
    JsonObject Config, string? Auth = null, bool? SignedIn = null);

/// <summary>A server's tool as the API shows it.</summary>
internal sealed record McpToolView(string Name, string ToolName, string Description, string? Policy, bool? ReadOnlyHint);

/// <summary>The desk's MCP servers.</summary>
internal sealed partial class McpHub : IAsyncDisposable
{
    private static readonly ConditionalWeakTable<Desk, McpHub> Hubs = [];
    /// <summary>What masked config values look like.</summary>
    public const string Mask = "•••";
    private static readonly TimeSpan ReconcileEvery = TimeSpan.FromSeconds(3);

    private readonly Desk desk;
    private readonly Lock gate = new();
    private readonly Lock reconciling = new();
    private readonly Dictionary<string, CachedFile> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, McpConnection> connections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionLink> sessions = new(StringComparer.Ordinal);
    private readonly HttpClient http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly CancellationTokenSource stop = new();
    private Task? timer;
    private int pendingReconcile;
    private bool closed;

    private McpHub(Desk desk)
    {
        this.desk = desk;
        State = new McpStateStore(Path.Join(desk.Folder.Root, "mcp-state.json"));
        Secrets = new McpSecrets(Path.Join(desk.Folder.Root, "mcp-secrets.json"));
        try { SeedUserTrust(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            desk.Log.LogWarning(error, "The user MCP servers' trust could not be saved.");
        }
    }

    public McpStateStore State { get; }
    public McpSecrets Secrets { get; }

    /// <summary><c>&lt;data&gt;\mcp.json</c>.</summary>
    public string UserFile => Path.Join(desk.Folder.Root, "mcp.json");

    /// <summary><c>&lt;project&gt;\.pisharp\mcp.json</c>.</summary>
    public static string ProjectFile(string projectPath) => Path.Join(projectPath, ".pisharp", "mcp.json");

    public static McpHub Open(Desk desk) => Hubs.GetValue(desk, created => new McpHub(created));

    public static McpHub? Of(Desk desk) => Hubs.TryGetValue(desk, out var hub) ? hub : null;

    // ─── Definitions ────────────────────────────────────────────────────────

    /// <summary>The user servers, plus project <paramref name="projectId"/>'s.</summary>
    public IReadOnlyList<McpDefinition> Definitions(string? projectId)
    {
        var list = new List<McpDefinition>(Read(UserFile, null).Servers);
        if (projectId is not null) list.AddRange(Read(ProjectFile(ProjectPath(projectId)), projectId).Servers);
        return list;
    }

    /// <summary>The server <paramref name="name"/> of a scope (the project's when <paramref name="projectId"/> is given), or 404.</summary>
    public McpDefinition Find(string name, string? projectId)
    {
        var path = projectId is null ? UserFile : ProjectFile(ProjectPath(projectId));
        return Read(path, projectId).Servers.FirstOrDefault(server => server.Name == name)
            ?? throw new DeskException("not_found", projectId is null ? $"No user MCP server \"{name}\"." : $"No MCP server \"{name}\" in project {projectId}.");
    }

    public string ProjectPath(string projectId) =>
        desk.Store.Project(projectId)?.Path ?? throw new DeskException("not_found", $"No project {projectId}.");

    private (IReadOnlyList<McpDefinition> Servers, string? Error) Read(string path, string? projectId)
    {
        var stamp = McpConfigFiles.Stamp(path);
        lock (gate)
        {
            if (files.TryGetValue(path, out var cached) && cached.Stamp == stamp && cached.ProjectId == projectId) return (cached.Servers, cached.Error);
        }
        var (servers, error) = McpConfigFiles.Read(path, projectId);
        if (error is not null) desk.Log.LogWarning("MCP config {Path}: {Error}", path, error);
        lock (gate) files[path] = new CachedFile(stamp, projectId, servers, error);
        return (servers, error);
    }

    private void Forget(string path)
    {
        lock (gate) files.Remove(path);
    }

    /// <summary>Whether <paramref name="definition"/> may connect: when its config's hash is the trusted one. Security review 2026-12-17
    /// (H3): user servers too, since an allowed write could add one to <c>&lt;data&gt;\mcp.json</c>. The desk trusts a user server the
    /// person adds, imports or edits through it (Add, Replace, Import, the always-asking desk tools); one that appears in the file
    /// otherwise waits for Trust. The user servers there when this version first starts are trusted once (<see cref="SeedUserTrust"/>).</summary>
    public bool Trusted(McpDefinition definition) => State.TrustedHash(definition.Key) == definition.Hash;

    /// <summary>Once per data folder: trusts the user servers as they are (until this version every user server was trusted).</summary>
    public void SeedUserTrust()
    {
        if (State.UserTrustSeeded) return;
        var (servers, error) = Read(UserFile, null);
        if (error is not null && File.Exists(UserFile)) return; // Unreadable now: seed once it can be read.
        State.SeedUserTrust(servers.Select(server => (server.Key, server.Hash)));
    }

    /// <summary>Trusts user server <paramref name="name"/> as it is now (a change the person made through the desk).</summary>
    private void TrustUserServer(string name, string? projectId)
    {
        if (projectId is not null) return;
        Forget(UserFile);
        var definition = Find(name, null);
        State.SetTrust(definition.Key, definition.Hash);
    }

    private bool Usable(McpDefinition definition) => definition.Entry is not null && definition.Enabled && Trusted(definition);

    // ─── Views ──────────────────────────────────────────────────────────────

    public McpServerView View(McpDefinition definition)
    {
        var raw = definition.Raw;
        var transport = definition.Entry?.Config.Transport switch
        {
            McpTransportKind.Http => "http",
            McpTransportKind.Stdio => "stdio",
            _ => raw.ContainsKey("url") ? "http" : "stdio",
        };
        var command = raw["command"] is JsonValue c && c.TryGetValue<string>(out var commandText) ? commandText : null;
        var args = raw["args"] is JsonArray a ? a.Select(item => item is JsonValue v && v.TryGetValue<string>(out var text) ? text : item?.ToJsonString() ?? "").ToList() : null;
        var url = raw["url"] is JsonValue u && u.TryGetValue<string>(out var urlText) ? urlText : null;
        // An entry that names no exposure reports "auto": direct up to DirectToolLimit tools, deferred above (see Build).
        var exposure = raw["exposure"] is null ? "auto" : definition.Entry is { } entry ? ExposureName(entry.Config.Exposure)
            : raw["exposure"] is JsonValue e && e.TryGetValue<string>(out var exposureText) ? exposureText : "codemode";
        var trusted = Trusted(definition);
        string state;
        string? error = null;
        McpConnection? connection = null;
        if (definition.Entry is null) (state, error) = (McpStates.Failed, definition.Error);
        else if (!definition.Enabled) state = McpStates.Disabled;
        else if (!trusted) state = McpStates.Untrusted;
        else
        {
            connection = Connection(definition, start: false);
            (state, error) = connection?.Status ?? (McpStates.Idle, null);
        }
        var policies = State.Policies(definition.Key);
        var tools = new List<McpToolView>();
        if (connection?.Tools is { } offered && definition.Entry is { } valid)
        {
            var names = ToolNames(definition.Name, offered);
            foreach (var tool in offered)
            {
                if (McpConfigurationReader.GetToolExposure(valid.Config, tool.Name) == McpExposure.Hidden) continue;
                bool? readOnly = tool.Annotations is { } hints && hints.TryGetValue("readOnlyHint", out var hint) ? hint : null;
                tools.Add(new McpToolView(tool.Name, names[tool.Name], DescriptionOf(definition.Name, tool), policies.GetValueOrDefault(tool.Name), readOnly));
            }
        }
        var oauth = UsesOAuth(definition);
        return new McpServerView(definition.Name, definition.Scope, definition.ProjectId, definition.Source, transport, command, args, url,
            definition.Enabled, trusted, exposure, state, error, tools, MaskConfig(raw), oauth ? "oauth" : null, oauth ? SignedIn(definition) : null);
    }

    private static string ExposureName(McpExposure exposure) => exposure switch
    {
        McpExposure.Direct => "direct",
        McpExposure.Deferred => "deferred",
        McpExposure.Hidden => "hidden",
        _ => "codemode",
    };

    /// <summary>The raw entry with every <c>env</c> and <c>headers</c> value that isn't a <c>secret:</c> reference shown as <c>•••</c>.</summary>
    public static JsonObject MaskConfig(JsonObject raw)
    {
        var copy = (JsonObject)raw.DeepClone();
        foreach (var field in new[] { "env", "headers" })
        {
            if (copy[field] is not JsonObject values) continue;
            foreach (var key in values.Select(pair => pair.Key).ToList())
                if (!(values[key] is JsonValue value && value.TryGetValue<string>(out var text) && text.StartsWith(McpSecrets.Prefix, StringComparison.Ordinal)))
                    values[key] = Mask;
        }
        if (copy["oauth"] is JsonObject oauth && oauth["clientSecret"] is JsonValue secret &&
            !(secret.TryGetValue<string>(out var text2) && text2.StartsWith(McpSecrets.Prefix, StringComparison.Ordinal)))
            oauth["clientSecret"] = Mask;
        return copy;
    }

    /// <summary>The views of the user servers, plus project <paramref name="projectId"/>'s.</summary>
    public IReadOnlyList<McpServerView> Views(string? projectId)
    {
        if (projectId is not null) ProjectPath(projectId);
        return [.. Definitions(projectId).Select(View)];
    }

    // ─── Changes ────────────────────────────────────────────────────────────

    /// <summary>Adds server <paramref name="name"/> to a scope; 409 when the name exists there.</summary>
    public McpServerView Add(string? name, string? scope, string? projectId, JsonNode? config)
    {
        if (!McpConfigFiles.IsValidName(name)) throw new DeskException("invalid", "name must be 1 to 64 letters, digits, \"_\" or \"-\".");
        var (path, project) = Target(scope, projectId);
        var raw = config as JsonObject ?? throw new DeskException("invalid", "config must be an MCP server entry object.");
        Validate(name!, raw, project, path);
        McpConfigFiles.Edit(path, servers =>
        {
            if (servers.ContainsKey(name!)) throw new DeskException("conflict", $"The MCP server \"{name}\" already exists in that scope.");
            servers[name!] = raw.DeepClone();
        });
        TrustUserServer(name!, project);
        return Changed(path, name!, project);
    }

    /// <summary>Replaces the entry of server <paramref name="name"/>; <c>•••</c> values keep their stored values.</summary>
    public McpServerView Replace(string name, string? projectId, JsonNode? config)
    {
        var existing = Find(name, projectId);
        var raw = config as JsonObject ?? throw new DeskException("invalid", "config must be an MCP server entry object.");
        raw = (JsonObject)raw.DeepClone();
        foreach (var field in new[] { "env", "headers" })
        {
            if (raw[field] is not JsonObject values) continue;
            foreach (var key in values.Select(pair => pair.Key).ToList())
            {
                if (!(values[key] is JsonValue value && value.TryGetValue<string>(out var text) && text == Mask)) continue;
                values[key] = existing.Raw[field] is JsonObject old && old[key] is { } kept ? kept.DeepClone()
                    : throw new DeskException("invalid", $"{field} \"{key}\" is \"{Mask}\" but has no stored value.");
            }
        }
        if (raw["oauth"] is JsonObject oauth && oauth["clientSecret"] is JsonValue secret && secret.TryGetValue<string>(out var secretText) && secretText == Mask)
            oauth["clientSecret"] = existing.Raw["oauth"] is JsonObject oldOAuth && oldOAuth["clientSecret"] is { } keptSecret ? keptSecret.DeepClone()
                : throw new DeskException("invalid", $"oauth.clientSecret is \"{Mask}\" but has no stored value.");
        Validate(name, raw, projectId, existing.Source);
        McpConfigFiles.Edit(existing.Source, servers => servers[name] = raw);
        TrustUserServer(name, projectId);
        return Changed(existing.Source, name, projectId);
    }

    /// <summary>Changes a server's enabled flag, trust and per-tool policies.</summary>
    public McpServerView Patch(string name, string? projectId, bool? enabled, bool? trusted, IReadOnlyDictionary<string, string?>? policies)
    {
        var existing = Find(name, projectId);
        foreach (var (tool, policy) in policies ?? new Dictionary<string, string?>())
            if (policy is not (null or "allow" or "ask" or "deny"))
                throw new DeskException("invalid", $"The policy of \"{tool}\" must be allow, ask, deny or null.");
        if (enabled is { } flag && flag != existing.Enabled)
        {
            McpConfigFiles.Edit(existing.Source, servers =>
            {
                if (servers[name] is JsonObject entry) entry["enabled"] = flag;
            });
            Forget(existing.Source);
            existing = Find(name, projectId);
        }
        if (trusted is { } trust) State.SetTrust(existing.Key, trust ? existing.Hash : null);
        if (policies is { Count: > 0 }) State.SetPolicies(existing.Key, policies);
        return Changed(existing.Source, name, projectId);
    }

    /// <summary>Removes a server (its connection, trust and policies go with it).</summary>
    public async Task RemoveAsync(string name, string? projectId)
    {
        var existing = Find(name, projectId);
        McpConfigFiles.Edit(existing.Source, servers => servers.Remove(name));
        ForgetSignIn(existing);
        State.Forget(existing.Key);
        Forget(existing.Source);
        McpConnection? connection;
        lock (gate)
        {
            connections.Remove(existing.Key, out connection);
        }
        Reconcile();
        if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
        Signal(name, projectId);
    }

    /// <summary>Connects server <paramref name="name"/> now (again) and lists its tools.</summary>
    public async Task<McpServerView> RestartAsync(string name, string? projectId, CancellationToken cancellationToken)
    {
        var definition = Find(name, projectId);
        if (definition.Entry is null) throw new DeskException("invalid", definition.Error ?? "The server's config is not valid.");
        if (!definition.Enabled) throw new DeskException("conflict", $"The MCP server \"{name}\" is disabled.");
        if (!Trusted(definition)) throw new DeskException("conflict", $"The MCP server \"{name}\" is not trusted.");
        var connection = Connection(definition, start: false)!;
        await connection.RestartAsync(cancellationToken).ConfigureAwait(false);
        Reconcile();
        return View(Find(name, projectId));
    }

    /// <summary>The last log lines of a server.</summary>
    public IReadOnlyList<string> Logs(string name, string? projectId, int tail)
    {
        var definition = Find(name, projectId);
        McpConnection? connection;
        lock (gate) connection = connections.GetValueOrDefault(definition.Key);
        if (connection is not null) return connection.Lines(tail);
        var file = LogFile(definition);
        if (!File.Exists(file)) return [];
        var lines = File.ReadAllLines(file);
        return lines[Math.Max(0, lines.Length - tail)..];
    }

    private (string Path, string? ProjectId) Target(string? scope, string? projectId) => scope switch
    {
        McpDefinition.User => (UserFile, null),
        McpDefinition.Project when projectId is { Length: > 0 } => (ProjectFile(ProjectPath(projectId)), projectId),
        McpDefinition.Project => throw new DeskException("invalid", "A project server needs projectId."),
        _ => throw new DeskException("invalid", "scope must be user or project."),
    };

    /// <summary>The target of an import or an add.</summary>
    public (string Path, string? ProjectId) TargetOf(string? scope, string? projectId) => Target(scope, projectId);

    private static void Validate(string name, JsonObject raw, string? projectId, string source)
    {
        var definition = McpConfigFiles.Define(name, raw, projectId, source);
        if (definition.Error is { } error) throw new DeskException("invalid", error);
    }

    private McpServerView Changed(string path, string name, string? projectId)
    {
        Forget(path);
        Reconcile();
        Signal(name, projectId);
        return View(Find(name, projectId));
    }

    /// <summary>Raises the <c>mcp</c> event.</summary>
    public void Signal(string? name, string? projectId)
    {
        var data = new JsonObject();
        if (name is not null) data["name"] = name;
        if (projectId is not null) data["projectId"] = projectId;
        desk.Events.Publish(new DeskSignal(DeskEventKinds.Mcp, data));
    }

    // ─── Connections ────────────────────────────────────────────────────────

    /// <summary>The connection of <paramref name="definition"/> (a new one when its config changed); null when it may not connect.</summary>
    private McpConnection? Connection(McpDefinition definition, bool start)
    {
        if (!Usable(definition)) return null;
        McpConnection connection;
        McpConnection? replaced = null;
        lock (gate)
        {
            if (closed) return null;
            if (!connections.TryGetValue(definition.Key, out var existing) || existing.Definition.Hash != definition.Hash)
            {
                replaced = existing;
                existing = new McpConnection(definition, new McpConnectionHost(
                    definition.ProjectId is { } projectId ? desk.Store.Project(projectId)?.Path ?? desk.Folder.Root : McpImport.Home(),
                    McpImport.Home(), LogFile(definition), http, (value, description) => ResolveValue(value, description), desk.Log, OnConnectionChanged,
                    UsesOAuth(definition) ? url => Authentication(definition, url) : null));
                connections[definition.Key] = existing;
            }
            connection = existing;
        }
        if (replaced is not null) _ = CloseQuietlyAsync(replaced);
        if (start) connection.EnsureStarted();
        return connection;
    }

    private async Task CloseQuietlyAsync(McpConnection connection)
    {
        try { await connection.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { desk.Log.LogDebug(error, "Closing the MCP server {Name} failed.", connection.Definition.Name); }
    }

    private string LogFile(McpDefinition definition) =>
        Path.Join(desk.Folder.Logs, $"mcp-{definition.ProjectId ?? McpDefinition.User}-{definition.Name}.log");

    /// <summary>An env or headers value: <c>secret:&lt;key&gt;</c> from the host's secrets, else the CLI's <c>$VAR</c>, <c>${VAR}</c> and
    /// <c>!command</c> resolution over the host's environment.</summary>
    private string ResolveValue(string value, string description)
    {
        if (value.StartsWith(McpSecrets.Prefix, StringComparison.Ordinal))
        {
            var key = value[McpSecrets.Prefix.Length..];
            return Secrets.Get(key) ?? throw new InvalidOperationException($"{description}: the secret \"{key}\" is not set.");
        }
        var environment = McpChannels.ProcessEnvironment();
        return McpChannels.ResolveConfigValue(value, description, name => environment.GetValueOrDefault(name));
    }

    private void OnConnectionChanged(McpConnection connection)
    {
        Signal(connection.Definition.Name, connection.Definition.ProjectId);
        ScheduleReconcile();
    }

    /// <summary>Reconciles soon, once per burst of changes, off the caller's thread.</summary>
    private void ScheduleReconcile()
    {
        if (Interlocked.Exchange(ref pendingReconcile, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(20).ConfigureAwait(false);
            Volatile.Write(ref pendingReconcile, 0);
            try { Reconcile(); }
            catch (Exception error) { desk.Log.LogWarning(error, "Installing MCP tools failed."); }
        });
    }

    // ─── Sessions ───────────────────────────────────────────────────────────

    /// <summary>Tracks session <paramref name="sessionId"/>'s registry and installs its servers.</summary>
    public void Track(string sessionId, string cwd, IRegistry registry)
    {
        lock (reconciling)
        {
            lock (gate) sessions[sessionId] = new SessionLink(registry, cwd);
        }
        try { Reconcile(sessionId); }
        catch (Exception error) { desk.Log.LogWarning(error, "Installing the MCP tools of session {Session} failed.", sessionId); }
    }

    /// <summary>Starts the reconcile timer (the device is open).</summary>
    public void Attach()
    {
        timer = Task.Run(async () =>
        {
            using var ticks = new PeriodicTimer(ReconcileEvery);
            try
            {
                while (await ticks.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
                {
                    try { Reconcile(); }
                    catch (Exception error) when (error is not OperationCanceledException) { desk.Log.LogWarning(error, "Installing MCP tools failed."); }
                }
            }
            catch (OperationCanceledException) { /* Closed. */ }
        });
    }

    /// <summary>The project of session <paramref name="sessionId"/>: its thread's, its task run's, else the project whose folder holds
    /// <paramref name="cwd"/> (a worktree counts as its main repository).</summary>
    public string? ProjectOf(string sessionId, string? cwd)
    {
        if (desk.Store.Thread(sessionId)?.ProjectId is { } recorded) return recorded;
        try { if (DeskTasks.LinkOf(desk, sessionId)?.ProjectId is { } linked) return linked; }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException) { /* The device is not open yet. */ }
        if (string.IsNullOrEmpty(cwd)) return null;
        var projects = desk.Store.Projects();
        string? Match(string folder)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            return projects.Where(project => Inside(full, project.Path)).OrderByDescending(project => project.Path.Length).FirstOrDefault()?.Id;
        }
        try
        {
            if (Match(cwd) is { } direct) return direct;
            // A git worktree's .git is a file "gitdir: <repo>\.git\worktrees\<name>".
            for (var folder = new DirectoryInfo(cwd); folder is not null; folder = folder.Parent)
            {
                var git = Path.Join(folder.FullName, ".git");
                if (Directory.Exists(git)) return null;
                if (!File.Exists(git)) continue;
                var line = File.ReadLines(git).FirstOrDefault() ?? "";
                if (!line.StartsWith("gitdir:", StringComparison.Ordinal)) return null;
                var gitdir = Path.GetFullPath(line[7..].Trim(), folder.FullName);
                var marker = Path.DirectorySeparatorChar + ".git" + Path.DirectorySeparatorChar + "worktrees" + Path.DirectorySeparatorChar;
                var at = gitdir.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                return at > 0 ? Match(gitdir[..at]) : null;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { /* Unknown. */ }
        return null;
    }

    private static bool Inside(string path, string folder)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        folder = Path.TrimEndingDirectorySeparator(folder);
        return string.Equals(path, folder, comparison) || path.StartsWith(folder + Path.DirectorySeparatorChar, comparison);
    }

    /// <summary>The servers session <paramref name="sessionId"/> uses.</summary>
    public IReadOnlyList<McpDefinition> ServersOf(string sessionId)
    {
        SessionLink? link;
        lock (gate) link = sessions.GetValueOrDefault(sessionId);
        var cwd = link?.Cwd;
        if (cwd is null)
        {
            try { cwd = desk.Host.Sessions.FirstOrDefault(session => session.Id == sessionId)?.Cwd; }
            catch (InvalidOperationException) { /* The device is not open. */ }
        }
        return ServersFor(ProjectOf(sessionId, cwd), State.ThreadChoice(sessionId));
    }

    /// <summary>The servers of a session of project <paramref name="projectId"/>, or of <paramref name="choice"/>'s names only.</summary>
    private IReadOnlyList<McpDefinition> ServersFor(string? projectId, IReadOnlyList<string>? choice)
    {
        var chosen = new Dictionary<string, McpDefinition>(StringComparer.Ordinal);
        foreach (var definition in Read(UserFile, null).Servers.Where(Usable)) chosen[definition.Name] = definition;
        if (projectId is not null && desk.Store.Project(projectId) is { } project)
            foreach (var definition in Read(ProjectFile(project.Path), projectId).Servers.Where(Usable)) chosen[definition.Name] = definition;
        var list = chosen.Values.ToList();
        if (choice is not null) list = [.. list.Where(definition => choice.Contains(definition.Name, StringComparer.Ordinal))];
        return list;
    }

    /// <summary>Installs and uninstalls the servers of every tracked session (or only <paramref name="only"/>).</summary>
    public void Reconcile(string? only = null)
    {
        lock (reconciling)
        {
            List<(string Id, SessionLink Link)> targets;
            lock (gate)
            {
                if (closed) return;
                targets = [.. sessions.Where(pair => only is null || pair.Key == only).Select(pair => (pair.Key, pair.Value))];
            }
            HashSet<string>? live = null;
            try { live = [.. desk.Host.Sessions.Where(session => session.IsAvailable).Select(session => session.Id)]; }
            catch (InvalidOperationException) { /* The device is opening: keep every session. */ }
            foreach (var (sessionId, link) in targets)
            {
                // A session is closed once it was available and is no longer: while its harness is being built (Install runs then) it isn't yet.
                if (live is not null && live.Contains(sessionId)) link.Seen = true;
                else if (live is not null && link.Seen && only is null)
                {
                    lock (gate) if (sessions.TryGetValue(sessionId, out var current) && ReferenceEquals(current, link)) sessions.Remove(sessionId);
                    continue;
                }
                try { ReconcileSession(sessionId, link); }
                catch (Exception error) when (error is not OutOfMemoryException) { desk.Log.LogWarning(error, "Installing the MCP tools of session {Session} failed.", sessionId); }
            }
        }
    }

    private void ReconcileSession(string sessionId, SessionLink link)
    {
        var wanted = new Dictionary<string, (McpDefinition Definition, McpConnection Connection)>(StringComparer.Ordinal);
        foreach (var definition in ServersFor(ProjectOf(sessionId, link.Cwd), State.ThreadChoice(sessionId)))
            if (Connection(definition, start: true) is { } connection) wanted["mcp." + definition.Name] = (definition, connection);
        foreach (var name in link.Installed.Keys.Where(name => !wanted.ContainsKey(name)).ToList())
        {
            link.Registry.Uninstall(new Extension { Name = name });
            link.Installed.Remove(name);
        }
        foreach (var (name, (definition, connection)) in wanted)
        {
            if (connection.Tools is not { } offered) continue;
            var policies = State.Policies(definition.Key);
            var built = Build(definition, connection, offered, policies);
            if (link.Installed.TryGetValue(name, out var installed) && installed.Signature == built.Signature) continue;
            if (built.Deferred && !link.ToolSearch)
            {
                link.Registry.Install(ToolSearch.CreateExtension());
                link.ToolSearch = true;
            }
            link.Registry.Install(built.Extension);
            link.Installed[name] = built.Installed;
        }
    }

    /// <summary>The most tools a server without an <c>exposure</c> offers directly; a larger server's tools are deferred.</summary>
    internal const int DirectToolLimit = 30;

    private (Extension Extension, InstalledServer Installed, string Signature, bool Deferred) Build(McpDefinition definition, McpConnection connection,
        ImmutableArray<McpOfferedTool> offered, IReadOnlyDictionary<string, string> policies)
    {
        var config = definition.Entry!.Config;
        var names = ToolNames(definition.Name, offered);
        var tools = new List<ToolRegistration>();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var signature = new System.Text.StringBuilder().Append(definition.Hash).Append('|').Append(RuntimeHelpers.GetHashCode(connection)).Append('|');
        var deferred = false;
        // The CLI's default exposure is codemode (deferred here). In the desktop an entry that names no exposure offers its tools directly,
        // unless the server has more than DirectToolLimit tools, whose schemas would crowd every request: those stay behind tool_search.
        // An entry with an exposure or any toolExposure (whose keys may be wildcards) is taken as written.
        var raw = config.Raw.Value;
        var directByDefault = raw.ValueKind == System.Text.Json.JsonValueKind.Object && !raw.TryGetProperty("exposure", out _) &&
            !raw.TryGetProperty("toolExposure", out _) && offered.Length <= DirectToolLimit;
        foreach (var tool in offered)
        {
            var exposure = McpConfigurationReader.GetToolExposure(config, tool.Name);
            if (directByDefault && exposure == McpExposure.Codemode) exposure = McpExposure.Direct;
            if (exposure == McpExposure.Hidden || policies.GetValueOrDefault(tool.Name) == "deny") continue;
            var name = names[tool.Name];
            var isDeferred = exposure != McpExposure.Direct;
            deferred |= isDeferred;
            map[name] = tool.Name;
            signature.Append(name).Append(isDeferred ? "~" : "").Append(':').Append(tool.Description).Append(':').Append(tool.InputSchema.Value.GetRawText()).Append(';');
            JsonObjectValue parameters;
            try { parameters = (JsonObjectValue)PiSharp.Durable.Chord.JsonValue.FromData(McpCatalogPlanner.NormalizeInputSchema(tool.InputSchema)); }
            catch (Exception error) when (error is ArgumentException or InvalidCastException or JsonException) { parameters = ToolRegistration.EmptyParameters; }
            var key = definition.Key;
            var original = tool.Name;
            var server = definition.Name;
            tools.Add(Define.Tool(new ToolRegistration
            {
                Name = name,
                Description = DescriptionOf(server, tool),
                Parameters = parameters,
                Deferred = isDeferred,
                // An MCP call is never sent again after a restart: the run reports it as interrupted (Unsafe, the default).
                Replay = ToolReplay.Unsafe,
                Execute = (arguments, api, context) => CallAsync(key, server, original, arguments, $"{api.ConversationId.Value}:{api.CallId}", context.CancellationToken),
            }));
        }
        var extension = Define.Extension(new Extension { Name = "mcp." + definition.Name, Tools = tools });
        var text = signature.ToString();
        return (extension, new InstalledServer(definition.Key, map, text), text, deferred);
    }

    private async Task<ToolExecutionResult> CallAsync(string key, string server, string tool, PiSharp.Durable.Chord.JsonValue arguments, string callId,
        CancellationToken cancellationToken)
    {
        McpConnection? connection;
        lock (gate) connection = connections.GetValueOrDefault(key);
        if (connection is null) return McpToolOutput.Error($"The MCP server \"{server}\" is not connected.");
        try
        {
            var data = arguments is JsonObjectValue ? arguments.ToData() : JsonData.EmptyObject;
            var result = await connection.CallAsync(tool, data, callId, cancellationToken).ConfigureAwait(false);
            return McpToolOutput.Convert(server, tool, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            return McpToolOutput.Error(McpConnection.Describe(error));
        }
    }

    /// <summary>The policy of <paramref name="tool"/> in session <paramref name="sessionId"/>: allow → Allow, ask → AlwaysAsk.</summary>
    public ToolCallPolicy? PolicyOf(string sessionId, string tool)
    {
        SessionLink? link;
        lock (gate) link = sessions.GetValueOrDefault(sessionId);
        if (link is null) return null;
        InstalledServer? owner;
        lock (reconciling) owner = link.Installed.Values.FirstOrDefault(installed => installed.Tools.ContainsKey(tool));
        if (owner is null) return null;
        return State.Policies(owner.Key).GetValueOrDefault(owner.Tools[tool]) switch
        {
            "allow" => ToolCallPolicy.Allow,
            "ask" => ToolCallPolicy.AlwaysAsk,
            _ => null,
        };
    }

    /// <summary>The model's names of a server's tools: <c>&lt;server&gt;__&lt;tool&gt;</c> with characters outside <c>[A-Za-z0-9_-]</c> as
    /// <c>_</c>, cut to 64 characters; names that would repeat get a number.</summary>
    public static IReadOnlyDictionary<string, string> ToolNames(string server, IEnumerable<McpOfferedTool> tools)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            if (names.ContainsKey(tool.Name)) continue;
            var raw = server + "__" + tool.Name;
            var name = new string([.. raw.Select(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' ? character : '_')]);
            if (name.Length > 64) name = name[..64];
            for (var n = 2; !taken.Add(name); n++)
            {
                var suffix = "_" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                name = (name.Length + suffix.Length > 64 ? name[..(64 - suffix.Length)] : name) + suffix;
            }
            names[tool.Name] = name;
        }
        return names;
    }

    private static string DescriptionOf(string server, McpOfferedTool tool)
    {
        var description = tool.Description?.Trim();
        if (string.IsNullOrEmpty(description)) description = tool.Title ?? tool.AnnotationTitle;
        return string.IsNullOrEmpty(description) ? $"MCP tool {tool.Name} from server {server}" : description;
    }

    // ─── Lifetime ───────────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        McpConnection[] all;
        lock (gate)
        {
            if (closed) return;
            closed = true;
            all = [.. connections.Values];
            connections.Clear();
            sessions.Clear();
        }
        await stop.CancelAsync().ConfigureAwait(false);
        await CloseSignInsAsync().ConfigureAwait(false);
        if (timer is { } running)
        {
            try { await running.ConfigureAwait(false); } catch (OperationCanceledException) { /* Closed. */ }
        }
        await Task.WhenAll(all.Select(connection => connection.DisposeAsync().AsTask())).ConfigureAwait(false);
        http.Dispose();
        stop.Dispose();
        Hubs.Remove(desk);
    }

    private sealed record CachedFile((long Ticks, long Length)? Stamp, string? ProjectId, IReadOnlyList<McpDefinition> Servers, string? Error);

    /// <summary>A tracked session: its registry and what the hub installed in it.</summary>
    private sealed class SessionLink(IRegistry registry, string cwd)
    {
        public IRegistry Registry { get; } = registry;
        public string Cwd { get; } = cwd;
        public Dictionary<string, InstalledServer> Installed { get; } = new(StringComparer.Ordinal);
        public bool ToolSearch { get; set; }
        public bool Seen { get; set; }
    }

    /// <summary>An installed <c>mcp.&lt;server&gt;</c>: its server's key and its tools (the model's name → the server's name).</summary>
    private sealed record InstalledServer(string Key, IReadOnlyDictionary<string, string> Tools, string Signature);
}
