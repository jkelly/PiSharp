// Decision 0020 (docs/desktop-host-api.md, section 5.4): the desk's skills and script tools. One SkillsArea per desk (a ConditionalWeakTable)
// keeps what the skills and tools folders hold (user: <data>\skills and <data>\tools; each project: .pisharp\skills, .claude\skills and
// .pisharp\tools), the trust of project script tools (<data>\script-tools-state.json: a SHA-256 of each trusted file; any change untrusts
// it), the registries of open sessions, and file watchers. A watcher's change reloads everything after a 300 ms quiet spell; when something
// changed, the scripts extension is installed again into every tracked registry (registry.Install replaces it by name, so each session gets
// the new set at its next request) and the desk signals tools.
//
// A session's project: its desk record's project, else its task run's, else the project whose folder holds its cwd (a git worktree's main
// repository counts). The desk-skills section re-resolves it at every render, since a thread's record is written after its session opens.
// In a session, a project skill or script tool shadows the user's one of the same name.
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PiSharp.Durable;
using PiSharp.Durable.Hosting;
using PiSharp.WebAgent.Chat;
using Chord = PiSharp.Durable.Chord;

namespace PiSharp.Desktop.Host;

/// <summary>A desk's skills and script tools.</summary>
internal sealed class SkillsArea : IDisposable
{
    public const string SkillsExtension = "desk-skills";
    public const string ScriptsExtension = "scripts";
    public const string ReadSkillTool = "read_skill";
    private const string UserKey = "user";

    private static readonly ConditionalWeakTable<Desk, SkillsArea> Areas = new();

    private readonly Desk desk;
    private readonly Lock gate = new();
    private readonly Lock reloading = new();
    private readonly List<Tracked> tracked = [];
    private readonly Dictionary<string, FileSystemWatcher> watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer debounce;
    private readonly string statePath;
    private Dictionary<string, Scope> scopes = new(StringComparer.Ordinal);
    private Dictionary<string, string> trusted;
    private bool closed;

    private SkillsArea(Desk desk)
    {
        this.desk = desk;
        statePath = Path.Join(desk.Folder.Root, "script-tools-state.json");
        trusted = LoadTrust(statePath);
        debounce = new Timer(_ => OnQuiet(), null, Timeout.Infinite, Timeout.Infinite);
        Directory.CreateDirectory(SkillFiles.UserSkills(desk.Folder.Root));
        Directory.CreateDirectory(SkillFiles.UserTools(desk.Folder.Root));
        scopes = ScanAll();
        RefreshWatchers();
    }

    public static SkillsArea Open(Desk desk)
    {
        var area = new SkillsArea(desk);
        Areas.AddOrUpdate(desk, area);
        return area;
    }

    public static SkillsArea? Of(Desk desk) => Areas.TryGetValue(desk, out var area) ? area : null;

    public void Dispose()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            foreach (var watcher in watchers.Values) watcher.Dispose();
            watchers.Clear();
        }
        debounce.Dispose();
        Areas.Remove(desk);
    }

    // ─── Sessions ───────────────────────────────────────────────────────────

    /// <summary>Installs <c>desk-skills</c> and <c>scripts</c> into a session's registry and tracks it.</summary>
    public void Install(HostedSessionContext context, IRegistry registry)
    {
        var session = new Tracked(new WeakReference<IRegistry>(registry), context.SessionId, context.Cwd) { ProjectId = ProjectOf(context.SessionId, context.Cwd) };
        lock (gate)
        {
            tracked.RemoveAll(item => !item.Registry.TryGetTarget(out _));
            tracked.Add(session);
        }
        registry.Install(SkillsExtensionFor(session));
        registry.Install(ScriptsExtensionFor(session));
    }

    /// <summary>The policy of a call: <c>read_skill</c> and read script tools never ask.</summary>
    public ToolCallPolicy? Policy(string sessionId, string tool)
    {
        if (tool == ReadSkillTool) return ToolCallPolicy.Allow;
        if (!tool.StartsWith(SkillFiles.ToolPrefix, StringComparison.Ordinal)) return null;
        Tracked? session;
        lock (gate) session = tracked.LastOrDefault(item => item.SessionId == sessionId && item.Registry.TryGetTarget(out _));
        if (session is null) return null;
        lock (session) return session.Effects.TryGetValue(tool, out var effect) && effect == "read" ? ToolCallPolicy.Allow : null;
    }

    /// <summary>The names of the skills and script tools session <paramref name="sessionId"/> has.</summary>
    public JsonObject SessionSummary(string sessionId)
    {
        Tracked? session;
        lock (gate) session = tracked.LastOrDefault(item => item.SessionId == sessionId && item.Registry.TryGetTarget(out _));
        string? projectId;
        if (session is not null) projectId = ProjectOf(session.SessionId, session.Cwd);
        else
        {
            var hosted = desk.Host.Sessions.FirstOrDefault(item => item.Id == sessionId) ?? throw new DeskException("not_found", $"No session {sessionId}.");
            projectId = ProjectOf(hosted.Id, hosted.Cwd);
        }
        return new JsonObject
        {
            ["skills"] = new JsonArray([.. EffectiveSkills(projectId).Select(skill => (JsonNode)JsonValue.Create(skill.Name))]),
            ["scriptTools"] = new JsonArray([.. EffectiveTools(projectId).Select(tool => (JsonNode)JsonValue.Create(tool.Name))]),
        };
    }

    private Extension SkillsExtensionFor(Tracked session) => Define.Extension(new Extension
    {
        Name = SkillsExtension,
        Sections = [Define.Section(SkillsExtension, (_, _) => ValueTask.FromResult(RenderSkills(session)))],
        Tools = [ReadSkill(session)],
    });

    private string? RenderSkills(Tracked session)
    {
        var projectId = ProjectOf(session.SessionId, session.Cwd);
        if (projectId != session.ProjectId)
        {
            // The thread's record came after its session opened: its project's script tools join at the next request.
            session.ProjectId = projectId;
            if (session.Registry.TryGetTarget(out var registry)) InstallQuietly(registry, ScriptsExtensionFor(session));
        }
        var skills = EffectiveSkills(projectId);
        if (skills.Count == 0) return null;
        var text = new StringBuilder("Skills are instructions for particular kinds of tasks, kept as folders on this PC. When a task matches a " +
            "skill's description, call read_skill with the skill's name before you start, and follow it.\n");
        foreach (var skill in skills) text.Append("\n- ").Append(skill.Name).Append(": ").Append(skill.Description);
        return text.ToString();
    }

    private ToolRegistration ReadSkill(Tracked session) => Define.Tool(new ToolRegistration
    {
        Name = ReadSkillTool,
        Description = "Read one of the skills listed in the desk-skills section: the instructions in its SKILL.md, and the other files of its folder.",
        Parameters = (Chord.JsonObjectValue)Chord.JsonValue.Parse("""{"type":"object","required":["name"],"properties":{"name":{"type":"string","description":"The skill's name, as listed."}}}"""),
        Replay = ToolReplay.Safe,
        Execute = (arguments, _, _) =>
        {
            var name = arguments is Chord.JsonObjectValue json && json.TryGetValue("name", out var value) && value is Chord.JsonStringValue text ? text.Value.Trim() : "";
            var skills = EffectiveSkills(ProjectOf(session.SessionId, session.Cwd));
            if (skills.FirstOrDefault(skill => skill.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is not { } found)
                return Task.FromResult(Result($"No skill named \"{name}\". Skills: {(skills.Count == 0 ? "none" : string.Join(", ", skills.Select(skill => skill.Name)))}.", true));
            try { return Task.FromResult(Result(SkillFiles.ReadSkill(found), false)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return Task.FromResult(Result($"The skill {found.Name} could not be read: {error.Message}", true));
            }
        },
    });

    private Extension ScriptsExtensionFor(Tracked session)
    {
        var tools = EffectiveTools(session.ProjectId);
        lock (session) session.Effects = tools.ToDictionary(tool => tool.ToolName, tool => tool.Effect, StringComparer.Ordinal);
        return Define.Extension(new Extension { Name = ScriptsExtension, Tools = [.. tools.Select(tool => ScriptTool(session, tool))] });
    }

    private ToolRegistration ScriptTool(Tracked session, ScriptToolInfo tool) => Define.Tool(new ToolRegistration
    {
        Name = tool.ToolName,
        Description = tool.Description,
        Parameters = tool.Spec!.Parameters,
        Replay = ToolReplay.Unsafe,
        Execute = async (arguments, _, context) =>
        {
            // A file that changed since it was loaded (and, for a project tool, trusted) does not run; the reload brings the new version.
            string now;
            try { now = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(tool.Path, context.CancellationToken).ConfigureAwait(false))); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { now = ""; }
            if (now != tool.Hash)
            {
                Poke();
                return Result($"{tool.Path} changed or is gone since it was loaded; script tools are reloading. Try again on a later turn.", true);
            }
            var outcome = await ScriptRunner.RunAsync(tool, arguments.ToJson(), session.Cwd, context.CancellationToken).ConfigureAwait(false);
            return Result(outcome.Text, outcome.IsError);
        },
    });

    private static ToolExecutionResult Result(string text, bool error) => new()
    {
        Output = Chord.JsonValue.Array([Chord.JsonValue.Object([new("type", "text"), new("text", text)])]),
        IsError = error ? true : null,
    };

    private void InstallQuietly(IRegistry registry, Extension extension)
    {
        try { registry.Install(extension); }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException)
        {
            desk.Log.LogDebug(error, "A session's registry no longer takes extensions.");
        }
    }

    private void ReinstallAll()
    {
        List<Tracked> all;
        lock (gate)
        {
            tracked.RemoveAll(item => !item.Registry.TryGetTarget(out _));
            all = [.. tracked];
        }
        foreach (var session in all)
        {
            if (!session.Registry.TryGetTarget(out var registry)) continue;
            session.ProjectId = ProjectOf(session.SessionId, session.Cwd);
            InstallQuietly(registry, ScriptsExtensionFor(session));
        }
    }

    // ─── Projects ───────────────────────────────────────────────────────────

    /// <summary>The project of session <paramref name="sessionId"/>, or null.</summary>
    private string? ProjectOf(string sessionId, string cwd)
    {
        if (desk.Store.Thread(sessionId)?.ProjectId is { } recorded && desk.Store.Project(recorded) is not null) return recorded;
        if (DeskTasks.LinkOf(desk, sessionId)?.ProjectId is { } linked && desk.Store.Project(linked) is not null) return linked;
        var projects = desk.Store.Projects();
        var folder = Normalize(cwd);
        if (folder is null) return null;
        var holder = projects.Select(project => (project, path: Normalize(project.Path)))
            .Where(item => item.path is not null && (folder == item.path || folder.StartsWith(item.path + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
            .OrderByDescending(item => item.path!.Length).Select(item => item.project).FirstOrDefault();
        if (holder is not null) return holder.Id;
        // A git worktree: its .git file names <main>\.git\worktrees\<name>.
        try
        {
            var dotGit = Path.Join(cwd, ".git");
            if (!File.Exists(dotGit)) return null;
            var line = File.ReadLines(dotGit).FirstOrDefault(text => text.StartsWith("gitdir:", StringComparison.Ordinal));
            if (line is null) return null;
            var gitdir = Normalize(Path.GetFullPath(line[7..].Trim(), cwd));
            var marker = Path.DirectorySeparatorChar + ".git" + Path.DirectorySeparatorChar + "worktrees" + Path.DirectorySeparatorChar;
            var at = gitdir?.IndexOf(marker, StringComparison.Ordinal) ?? -1;
            if (at <= 0) return null;
            var main = gitdir![..at];
            return projects.FirstOrDefault(project => Normalize(project.Path) == main)?.Id;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Replace('/', Path.DirectorySeparatorChar)));
            return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private ProjectRecord RequireProject(string projectId) => desk.Store.Project(projectId) ?? throw new DeskException("not_found", $"No project {projectId}.");

    // ─── Catalog ────────────────────────────────────────────────────────────

    /// <summary>What one scope's folders hold.</summary>
    private sealed record Scope(IReadOnlyList<SkillInfo> Skills, IReadOnlyList<ScriptToolInfo> Tools)
    {
        public string Fingerprint { get; } = string.Join('\n', Skills.Select(skill => $"s|{skill.Name}|{skill.Description}|{skill.Path}")
            .Concat(Tools.Select(tool => $"t|{tool.Name}|{tool.Path}|{tool.Hash}|{tool.Error}")));
    }

    private Scope ScanUser()
    {
        var root = desk.Folder.Root;
        return new Scope(SkillFiles.Skills([SkillFiles.UserSkills(root)], SkillFiles.UserScope, Skipped),
            SkillFiles.ScriptTools(SkillFiles.UserTools(root), SkillFiles.UserScope));
    }

    private Scope ScanProject(ProjectRecord project) =>
        new(SkillFiles.Skills(SkillFiles.ProjectSkills(project.Path), SkillFiles.ProjectScope, Skipped),
            SkillFiles.ScriptTools(SkillFiles.ProjectTools(project.Path), SkillFiles.ProjectScope));

    private void Skipped(string path, string reason) => desk.Log.LogWarning("The skill {Path} is skipped: {Reason}", path, reason);

    private Dictionary<string, Scope> ScanAll()
    {
        var all = new Dictionary<string, Scope>(StringComparer.Ordinal) { [UserKey] = ScanUser() };
        foreach (var project in desk.Store.Projects()) all[project.Id] = ScanProject(project);
        return all;
    }

    private Scope UserScope()
    {
        lock (gate) return scopes[UserKey];
    }

    /// <summary>A project's scope; a project first seen here is scanned and watched.</summary>
    private Scope? ProjectScope(string? projectId)
    {
        if (projectId is null) return null;
        lock (gate) if (scopes.TryGetValue(projectId, out var known)) return known;
        if (desk.Store.Project(projectId) is not { } project) return null;
        var scanned = ScanProject(project);
        lock (gate) scopes[projectId] = scanned;
        RefreshWatchers();
        return scanned;
    }

    private List<SkillInfo> EffectiveSkills(string? projectId)
    {
        var project = ProjectScope(projectId)?.Skills ?? [];
        var names = project.Select(skill => skill.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. project, .. UserScope().Skills.Where(skill => !names.Contains(skill.Name))];
    }

    private List<ScriptToolInfo> EffectiveTools(string? projectId)
    {
        var project = (ProjectScope(projectId)?.Tools ?? []).Where(tool => tool.Spec is not null && IsTrusted(tool)).ToList();
        var names = project.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. project, .. UserScope().Tools.Where(tool => tool.Spec is not null && !names.Contains(tool.Name))];
    }

    private bool IsTrusted(ScriptToolInfo tool)
    {
        if (tool.Scope == SkillFiles.UserScope) return true;
        if (tool.Hash.Length == 0) return false;
        lock (gate) return trusted.TryGetValue(TrustKey(tool.Path), out var hash) && hash == tool.Hash;
    }

    /// <summary>Rescans every folder; when something changed (or <paramref name="force"/>), reinstalls and signals <c>tools</c>.</summary>
    public void Reload(bool force)
    {
        lock (reloading)
        {
            var next = ScanAll();
            bool changed;
            lock (gate)
            {
                if (closed) return;
                changed = next.Count != scopes.Count || next.Any(pair => !scopes.TryGetValue(pair.Key, out var old) || old.Fingerprint != pair.Value.Fingerprint);
                scopes = next;
            }
            RefreshWatchers();
            if (!changed && !force) return;
            ReinstallAll();
            desk.Events.Signal(DeskEventKinds.Tools);
        }
    }

    private void OnQuiet()
    {
        try { Reload(force: false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            desk.Log.LogWarning(error, "Reloading skills and script tools failed.");
        }
    }

    private void Poke()
    {
        lock (gate)
        {
            if (closed) return;
            debounce.Change(300, Timeout.Infinite);
        }
    }

    // ─── Watchers ───────────────────────────────────────────────────────────

    private void RefreshWatchers()
    {
        var wanted = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var root = desk.Folder.Root;
        wanted[SkillFiles.UserSkills(root)] = true;
        wanted[SkillFiles.UserTools(root)] = true;
        foreach (var project in desk.Store.Projects())
        {
            if (!Directory.Exists(project.Path)) continue;
            foreach (var target in SkillFiles.ProjectSkills(project.Path).Append(SkillFiles.ProjectTools(project.Path)))
            {
                if (Directory.Exists(target))
                {
                    wanted[target] = true;
                    continue;
                }
                // Not there yet: watch the nearest folder that is, for the folder's creation.
                var parent = Path.GetDirectoryName(target)!;
                var watch = Directory.Exists(parent) ? parent : project.Path;
                wanted.TryAdd(watch, false);
            }
        }
        lock (gate)
        {
            if (closed) return;
            foreach (var key in watchers.Keys.ToList())
            {
                var (path, recursive) = Split(key);
                if (wanted.TryGetValue(path, out var want) && want == recursive) continue;
                watchers[key].Dispose();
                watchers.Remove(key);
            }
            foreach (var (path, recursive) in wanted)
            {
                var key = (recursive ? "r|" : "n|") + path;
                if (watchers.ContainsKey(key)) continue;
                try
                {
                    var watcher = new FileSystemWatcher(path)
                    {
                        IncludeSubdirectories = recursive,
                        NotifyFilter = recursive ? NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                            : NotifyFilters.DirectoryName,
                    };
                    watcher.Changed += (_, _) => Poke();
                    watcher.Created += (_, _) => Poke();
                    watcher.Deleted += (_, _) => Poke();
                    watcher.Renamed += (_, _) => Poke();
                    watcher.Error += (_, _) => Poke();
                    watcher.EnableRaisingEvents = true;
                    watchers[key] = watcher;
                }
                catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    desk.Log.LogDebug(error, "Not watching {Path}.", path);
                }
            }
        }

        static (string Path, bool Recursive) Split(string key) => (key[2..], key[0] == 'r');
    }

    // ─── Trust ──────────────────────────────────────────────────────────────

    private static string TrustKey(string path) => Normalize(path) ?? path;

    private static Dictionary<string, string> LoadTrust(string path)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(path)) return map;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path))?["trusted"] is JsonObject entries)
                foreach (var (key, value) in entries)
                    if (value is JsonValue hash && hash.TryGetValue<string>(out var text)) map[key] = text;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { /* Unreadable: nothing is trusted. */ }
        return map;
    }

    private void SaveTrust()
    {
        var json = new JsonObject { ["version"] = 1, ["trusted"] = new JsonObject([.. trusted.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new KeyValuePair<string, JsonNode?>(pair.Key, pair.Value))]) };
        var temporary = statePath + ".tmp";
        File.WriteAllText(temporary, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, statePath, overwrite: true);
    }

    // ─── Routes ─────────────────────────────────────────────────────────────

    /// <summary>GET /skills: the user's skills, plus the project's.</summary>
    public JsonArray ListSkills(string? projectId)
    {
        var project = projectId is null ? null : ProjectScope(RequireProject(projectId).Id);
        return new JsonArray([.. UserScope().Skills.Concat(project?.Skills ?? []).Select(skill => (JsonNode)new JsonObject
        {
            ["name"] = skill.Name,
            ["description"] = skill.Description,
            ["scope"] = skill.Scope,
            ["path"] = skill.Path,
        })]);
    }

    /// <summary>GET /script-tools: the user's script tools, plus the project's.</summary>
    public JsonArray ListScriptTools(string? projectId)
    {
        var project = projectId is null ? null : ProjectScope(RequireProject(projectId).Id);
        return new JsonArray([.. UserScope().Tools.Concat(project?.Tools ?? []).Select(tool => (JsonNode)Describe(tool))]);
    }

    private JsonObject Describe(ScriptToolInfo tool)
    {
        var json = new JsonObject
        {
            ["name"] = tool.Name,
            ["toolName"] = tool.ToolName,
            ["description"] = tool.Description,
            ["scope"] = tool.Scope,
            ["path"] = tool.Path,
            ["effect"] = tool.Effect,
            ["trusted"] = IsTrusted(tool),
        };
        if (tool.Error is { } error) json["error"] = error;
        return json;
    }

    /// <summary>PATCH /script-tools/{name}: trusts (or untrusts) a project script tool as its file is now.</summary>
    public JsonObject SetTrust(string name, string? projectId, bool trust)
    {
        if (projectId is null)
        {
            var user = UserScope().Tools.FirstOrDefault(tool => tool.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new DeskException("not_found", $"No user script tool {name}.");
            if (!trust) throw new DeskException("invalid", "User script tools are always trusted; give projectId for a project's script tool.");
            return Describe(user);
        }
        var project = RequireProject(projectId);
        // The file as it is now: trust covers exactly what the person saw.
        var scanned = ScanProject(project);
        lock (gate) scopes[project.Id] = scanned;
        var found = scanned.Tools.FirstOrDefault(tool => tool.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new DeskException("not_found", $"No script tool {name} in project {projectId}.");
        if (trust && found.Hash.Length == 0) throw new DeskException("invalid", $"{found.Path} could not be read: {found.Error}");
        lock (gate)
        {
            if (trust) trusted[TrustKey(found.Path)] = found.Hash;
            else trusted.Remove(TrustKey(found.Path));
            SaveTrust();
        }
        ReinstallAll();
        desk.Events.Signal(DeskEventKinds.Tools);
        return Describe(found);
    }

    /// <summary>One session's registry and what it was given.</summary>
    private sealed class Tracked(WeakReference<IRegistry> registry, string sessionId, string cwd)
    {
        public WeakReference<IRegistry> Registry { get; } = registry;
        public string SessionId { get; } = sessionId;
        public string Cwd { get; } = cwd;
        public volatile string? ProjectId;
        public Dictionary<string, string> Effects { get; set; } = new(StringComparer.Ordinal);
    }
}
