// Decision 0019 (docs/desktop-host-api.md, section 2): desk.json in the data folder keeps the projects and what a thread adds to its durable
// session (its project, workspace mode, worktree, branches and access mode). A thread's name, cwd, model and creation time are its session's;
// the session is the source of truth and desk.json only annotates it, so a session with no record (a task run, or one made through /v1) is
// still a thread. The file is small and rewritten atomically on every change, under one lock; nothing here is a secret.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiSharp.Desktop.Host;

/// <summary>A project: a folder threads work in.</summary>
internal sealed record ProjectRecord(string Id, string Name, string Path, long CreatedAt);

/// <summary>What a thread adds to its session.</summary>
internal sealed record ThreadRecord
{
    public string? ProjectId { get; init; }
    public string Workspace { get; init; } = DeskWorkspace.InPlace;
    public string? Branch { get; init; }
    public string? BaseBranch { get; init; }
    public string? WorktreePath { get; init; }
    /// <summary>The thread's approval mode (<c>ask</c>, <c>allowList</c> or <c>auto</c>), or null for Settings › Tools.</summary>
    public string? AccessMode { get; init; }
    /// <summary>When the person marked the thread done (Unix ms), or null.</summary>
    public long? SettledAt { get; init; }
    /// <summary>When the person archived the thread (Unix ms), or null. An archived thread keeps its session; the app lists it apart.</summary>
    public long? ArchivedAt { get; init; }
    /// <summary>Decision 0022: the harness running this thread (<c>pisharp</c>, <c>antigravity</c>, <c>codex</c> or <c>claude</c>).</summary>
    public string Harness { get; init; } = PiSharp.Harnesses.HarnessIds.PiSharp;
    /// <summary>Decision 0022: persisted title for an external harness thread.</summary>
    public string? Name { get; init; }
    /// <summary>Decision 0022: persisted working directory for an external harness thread.</summary>
    public string? Cwd { get; init; }
    /// <summary>Decision 0022: persisted creation timestamp (Unix ms) for an external harness thread.</summary>
    public long? CreatedAt { get; init; }
    /// <summary>Decision 0022: persisted model provider/id and effort level for an external harness thread.</summary>
    public string? ModelProvider { get; init; }
    public string? ModelId { get; init; }
    public string? ThinkingLevel { get; init; }
    /// <summary>Decision 0022: persisted plan mode flag for an external harness thread.</summary>
    public bool? PlanMode { get; init; }
    /// <summary>Decision 0022: the external harness's native session/thread id for resumption.</summary>
    public string? ExternalSessionId { get; init; }
}

/// <summary>The workspace modes.</summary>
internal static class DeskWorkspace
{
    public const string InPlace = "in-place";
    public const string Worktree = "worktree";
}

/// <summary>desk.json.</summary>
internal sealed class DeskStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string path;
    private readonly Lock gate = new();
    private Document document;

    public DeskStore(string path)
    {
        this.path = path;
        document = Load(path);
    }

    /// <summary>Every project, oldest first.</summary>
    public IReadOnlyList<ProjectRecord> Projects()
    {
        lock (gate) return [.. document.Projects];
    }

    /// <summary>The project <paramref name="id"/>, or null.</summary>
    public ProjectRecord? Project(string id)
    {
        lock (gate) return document.Projects.FirstOrDefault(project => project.Id == id);
    }

    /// <summary>Adds a project; a folder that already is one returns that one.</summary>
    public ProjectRecord AddProject(string folder, string? name, long now)
    {
        lock (gate)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (document.Projects.FirstOrDefault(project => string.Equals(project.Path, folder, comparison)) is { } existing) return existing;
            var label = string.IsNullOrWhiteSpace(name) ? System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(folder)) : name.Trim();
            if (string.IsNullOrEmpty(label)) label = folder;
            var project = new ProjectRecord("p_" + Guid.NewGuid().ToString("N")[..12], label, folder, now);
            Save(document with { Projects = [.. document.Projects, project] });
            return project;
        }
    }

    /// <summary>Removes a project; false when there is none.</summary>
    public bool RemoveProject(string id)
    {
        lock (gate)
        {
            if (!document.Projects.Any(project => project.Id == id)) return false;
            Save(document with { Projects = [.. document.Projects.Where(project => project.Id != id)] });
            return true;
        }
    }

    /// <summary>The record of thread <paramref name="sessionId"/>, or null.</summary>
    public ThreadRecord? Thread(string sessionId)
    {
        lock (gate) return document.Threads.TryGetValue(sessionId, out var record) ? record : null;
    }

    /// <summary>All thread records keyed by session id.</summary>
    public IReadOnlyDictionary<string, ThreadRecord> AllThreads()
    {
        lock (gate) return new Dictionary<string, ThreadRecord>(document.Threads, StringComparer.Ordinal);
    }

    /// <summary>Stores the record of thread <paramref name="sessionId"/>.</summary>
    public void SetThread(string sessionId, ThreadRecord record)
    {
        lock (gate) Save(document with { Threads = new Dictionary<string, ThreadRecord>(document.Threads, StringComparer.Ordinal) { [sessionId] = record } });
    }

    /// <summary>Removes the record of thread <paramref name="sessionId"/>.</summary>
    public void RemoveThread(string sessionId)
    {
        lock (gate)
        {
            if (!document.Threads.ContainsKey(sessionId)) return;
            var threads = new Dictionary<string, ThreadRecord>(document.Threads, StringComparer.Ordinal);
            threads.Remove(sessionId);
            Save(document with { Threads = threads });
        }
    }

    private void Save(Document next)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(next, Json));
        File.Move(temporary, path, overwrite: true);
        document = next;
    }

    private static Document Load(string path)
    {
        if (!File.Exists(path)) return new Document();
        try
        {
            var loaded = JsonSerializer.Deserialize<Document>(File.ReadAllText(path), Json) ?? new Document();
            return loaded with { Threads = new Dictionary<string, ThreadRecord>(loaded.Threads, StringComparer.Ordinal) };
        }
        catch (JsonException failure)
        {
            throw new InvalidDataException($"{path} is not valid: {failure.Message}", failure);
        }
    }

    private sealed record Document
    {
        public int Version { get; init; } = 1;
        public IReadOnlyList<ProjectRecord> Projects { get; init; } = [];
        public IReadOnlyDictionary<string, ThreadRecord> Threads { get; init; } = new Dictionary<string, ThreadRecord>(StringComparer.Ordinal);
    }
}
