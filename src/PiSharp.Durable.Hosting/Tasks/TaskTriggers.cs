// PiSharp-only (Decision 0019, P4): the file-change and git-commit triggers of Agent Tasks. A file-change trigger watches its task's cwd
// (FileSystemWatcher); a matching change sets the trigger due after its debounce, and the next pass scans the matching files and compares
// their write times and sizes with the last ones it saw, which the catalog keeps. A device that starts (or a task that is resumed) scans at
// once, so a change made while it was off still fires. A git-commit trigger reads its ref from the repository's files (loose refs, then
// packed-refs; `git rev-parse` only when neither has it) every pollSeconds and fires when the commit changes. The first look of a trigger
// only records what it saw. Trigger runs are deduplicated by what they saw: the same change or commit never starts two runs.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PiSharp.Durable.Hosting;

public sealed partial class DurableDeviceHost
{
    /// <summary>The most files a file-change trigger tracks.</summary>
    private const int MaxTrackedFiles = 50_000;

    private readonly ConcurrentDictionary<string, long> gitPolledAt = new(StringComparer.Ordinal);

    /// <summary>Whether a file-change trigger of the task has seen a change it has not scanned yet (tests).</summary>
    internal bool FileChangePending(string taskId) => taskWatchers?.Pending(taskId) == true;

    // Admits the runs the task's triggers are due for; true when the task's trigger state changed.
    private bool AdmitTriggers(AgentTaskDefinition task, JsonObject state, long now)
    {
        if (task.Triggers.Count == 0) return false;
        var seen = state["triggers"] as JsonObject;
        var changed = false;
        if (seen is null)
        {
            seen = [];
            state["triggers"] = seen;
            changed = true;
        }
        for (var index = 0; index < task.Triggers.Count; index++)
        {
            var trigger = task.Triggers[index];
            if (trigger.Kind == "file-change")
            {
                var key = "files:" + index;
                // A trigger with no first look yet takes it now, without waiting for the watcher (and clears what the watcher had due).
                var due = taskWatchers?.TakeDue(task.Id, index, now) == true;
                if (seen[key] is not null && !due) continue;
                var current = ScanFiles(task.Cwd, trigger.Globs ?? []);
                if (seen[key] is JsonObject before)
                {
                    var files = before.Select(pair => pair.Key).Union(current.Keys, StringComparer.Ordinal)
                        .Where(path => before[path]?.GetValue<string>() != current.GetValueOrDefault(path)).Order(StringComparer.Ordinal).ToList();
                    if (files.Count > 0)
                    {
                        var identity = string.Join('\n', files.Select(path => path + "=" + current.GetValueOrDefault(path, "deleted")));
                        var detail = string.Join('\n', files.Take(50)) + (files.Count > 50 ? $"\n… and {files.Count - 50} more" : "");
                        Admit(task, new TaskRunReason("file-change", detail), 0, DerivedRunId(task.Id, "file-change:" + Hash(identity)));
                    }
                    else continue;
                }
                seen[key] = new JsonObject([.. current.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value))]);
                changed = true;
            }
            else if (trigger.Kind == "git-commit")
            {
                var key = "git:" + index;
                var polled = task.Id + ":" + index;
                if (seen[key] is not null && now < gitPolledAt.GetValueOrDefault(polled) + (trigger.PollSeconds ?? 60) * 1000L) continue;
                gitPolledAt[polled] = now;
                if (GitRefs.Read(task.Cwd, trigger.Ref!) is not { } commit) continue;
                if (seen[key]?.GetValue<string>() is { } before && before == commit) continue;
                if (seen[key] is not null) Admit(task, new TaskRunReason("git-commit", commit), 0, DerivedRunId(task.Id, $"git-commit:{trigger.Ref}:{commit}"));
                seen[key] = commit;
                changed = true;
            }
        }
        return changed;
    }

    // The write time and size of every file under cwd that a glob matches, by relative path with '/'.
    private static Dictionary<string, string> ScanFiles(string cwd, IReadOnlyList<string> globs)
    {
        var patterns = globs.Select(TaskGlobs.ToRegex).ToList();
        var roots = globs.Select(TaskGlobs.LiteralRoot).ToList();
        if (roots.Contains("")) roots = [""];
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var root in roots.Distinct(StringComparer.Ordinal).Where(root => !roots.Any(other => other.Length > 0 && root.StartsWith(other + "/", StringComparison.Ordinal))))
        {
            var directory = Path.Join(cwd, root);
            if (!Directory.Exists(directory)) continue;
            var entries = new FileSystemEnumerable<(string Path, long Ticks, long Length)>(directory,
                (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.LastWriteTimeUtc.UtcTicks, entry.Length),
                new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory,
                ShouldRecursePredicate = (ref FileSystemEntry entry) => !entry.FileName.Equals(".git", StringComparison.OrdinalIgnoreCase),
            };
            foreach (var (path, ticks, length) in entries)
            {
                var relative = Path.GetRelativePath(cwd, path).Replace('\\', '/');
                if (patterns.Any(pattern => pattern.IsMatch(relative))) result[relative] = $"{ticks}:{length}";
                if (result.Count >= MaxTrackedFiles) return result;
            }
        }
        return result;
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
}

/// <summary>The watchers of the file-change triggers of enabled tasks, and when each trigger is due for a scan.</summary>
internal sealed class TaskTriggerWatchers(Func<long> now, Action<Exception> report) : IDisposable
{
    private readonly Dictionary<string, Watch> watches = new(StringComparer.Ordinal);

    /// <summary>Keeps a watcher for each task with file-change triggers, rebuilt when its cwd or triggers change; a new one is due at once
    /// (the catch-up scan of a restart or a resume).</summary>
    public void Reconcile(IReadOnlyList<AgentTaskDefinition> tasks)
    {
        var wanted = tasks.Where(task => task.HasTrigger("file-change")).ToDictionary(task => task.Id, StringComparer.Ordinal);
        lock (watches)
        {
            foreach (var id in watches.Keys.Where(id => !wanted.ContainsKey(id)).ToList())
            {
                watches[id].Dispose();
                watches.Remove(id);
            }
            foreach (var task in wanted.Values)
            {
                var signature = task.Cwd + "\n" + string.Join("\n", task.Triggers.Select(trigger => trigger.ToJson().ToJsonString()));
                if (watches.TryGetValue(task.Id, out var existing))
                {
                    if (existing.Signature == signature) continue;
                    existing.Dispose();
                }
                watches[task.Id] = new Watch(task, signature, now, report);
            }
        }
    }

    /// <summary>Whether the trigger is due for a scan; a due trigger is no longer due until the next change.</summary>
    public bool TakeDue(string taskId, int index, long at)
    {
        lock (watches) return watches.TryGetValue(taskId, out var watch) && watch.TakeDue(index, at);
    }

    /// <summary>Whether any file-change trigger of the task has a change waiting for its scan.</summary>
    public bool Pending(string taskId)
    {
        lock (watches) return watches.TryGetValue(taskId, out var watch) && watch.Pending;
    }

    public void Dispose()
    {
        lock (watches)
        {
            foreach (var watch in watches.Values) watch.Dispose();
            watches.Clear();
        }
    }

    private sealed class Watch : IDisposable
    {
        private readonly ConcurrentDictionary<int, long> due = new();
        private readonly List<(int Index, Regex[] Globs, long Debounce)> triggers = [];
        private readonly FileSystemWatcher? watcher;
        private readonly Func<long> now;

        public Watch(AgentTaskDefinition task, string signature, Func<long> now, Action<Exception> report)
        {
            Signature = signature;
            this.now = now;
            for (var index = 0; index < task.Triggers.Count; index++)
            {
                if (task.Triggers[index] is not { Kind: "file-change" } trigger) continue;
                triggers.Add((index, [.. (trigger.Globs ?? []).Select(TaskGlobs.ToRegex)], (trigger.DebounceSeconds ?? 30) * 1000L));
                due[index] = now();
            }
            try
            {
                watcher = new FileSystemWatcher(task.Cwd)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024,
                };
                watcher.Changed += (_, change) => Changed(task.Cwd, change.FullPath);
                watcher.Created += (_, change) => Changed(task.Cwd, change.FullPath);
                watcher.Deleted += (_, change) => Changed(task.Cwd, change.FullPath);
                watcher.Renamed += (_, change) => { Changed(task.Cwd, change.OldFullPath); Changed(task.Cwd, change.FullPath); };
                // Lost events (a full buffer): scan every trigger after its debounce.
                watcher.Error += (_, _) => { foreach (var (index, _, debounce) in triggers) due[index] = now() + debounce; };
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                watcher?.Dispose();
                watcher = null;
                report(new IOException($"Cannot watch {task.Cwd} for task {task.Name}: {error.Message}", error));
            }
        }

        public string Signature { get; }

        public bool Pending => !due.IsEmpty;

        public bool TakeDue(int index, long at) => due.TryGetValue(index, out var when) && when <= at && due.TryRemove(KeyValuePair.Create(index, when));

        private void Changed(string cwd, string path)
        {
            var relative = Path.GetRelativePath(cwd, path).Replace('\\', '/');
            if (relative.StartsWith("../", StringComparison.Ordinal) || relative.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)) return;
            foreach (var (index, globs, debounce) in triggers)
            {
                // A directory event (a folder renamed or deleted) may hide the files under it: it counts for every trigger.
                if (globs.Any(glob => glob.IsMatch(relative)) || Directory.Exists(path) || !Path.HasExtension(relative)) due[index] = now() + debounce;
            }
        }

        public void Dispose() => watcher?.Dispose();
    }
}

/// <summary>Globs of file-change triggers, relative to the task's cwd with '/': <c>**</c> crosses folders, <c>*</c> and <c>?</c> do not.</summary>
internal static class TaskGlobs
{
    private static readonly ConcurrentDictionary<string, Regex> Cache = new(StringComparer.Ordinal);

    public static Regex ToRegex(string glob) => Cache.GetOrAdd(glob, static text =>
    {
        var pattern = new StringBuilder("^");
        for (var i = 0; i < text.Length; i++)
        {
            if (text.AsSpan(i).StartsWith("**/")) { pattern.Append("(?:.*/)?"); i += 2; }
            else if (text.AsSpan(i).StartsWith("**")) { pattern.Append(".*"); i++; }
            else if (text[i] == '*') pattern.Append("[^/]*");
            else if (text[i] == '?') pattern.Append("[^/]");
            else pattern.Append(Regex.Escape(text[i].ToString()));
        }
        pattern.Append('$');
        return new Regex(pattern.ToString(), RegexOptions.CultureInvariant | (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? RegexOptions.IgnoreCase : RegexOptions.None));
    });

    /// <summary>The folder a glob cannot match outside of: its leading literal segments, without the last one.</summary>
    public static string LiteralRoot(string glob)
    {
        var segments = glob.Split('/');
        var literal = segments.TakeWhile(segment => segment.IndexOfAny(['*', '?', '[']) < 0).ToList();
        if (literal.Count == segments.Length) literal.RemoveAt(literal.Count - 1);
        return string.Join('/', literal);
    }
}

/// <summary>Reads a git ref from a repository's files, as git resolves a ref name, without running git (which is a fallback).</summary>
public static class GitRefs
{
    /// <summary>The commit <paramref name="gitRef"/> names in the repository at or above <paramref name="cwd"/>, or null.</summary>
    public static string? Read(string cwd, string gitRef)
    {
        ArgumentNullException.ThrowIfNull(cwd);
        ArgumentNullException.ThrowIfNull(gitRef);
        try
        {
            if (Locate(cwd) is { } repository && FromFiles(repository.GitDir, repository.CommonDir, gitRef) is { } sha) return sha;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Fall back to git. */ }
        return FromGit(cwd, gitRef);
    }

    private static (string GitDir, string CommonDir)? Locate(string cwd)
    {
        for (var directory = new DirectoryInfo(cwd); directory is not null; directory = directory.Parent)
        {
            var dotGit = Path.Join(directory.FullName, ".git");
            string gitDir;
            if (Directory.Exists(dotGit)) gitDir = dotGit;
            else if (File.Exists(dotGit) && File.ReadAllText(dotGit).Trim() is var text && text.StartsWith("gitdir:", StringComparison.Ordinal))
                gitDir = Path.GetFullPath(Path.Join(directory.FullName, text[7..].Trim()));
            else continue;
            var common = Path.Join(gitDir, "commondir");
            var commonDir = File.Exists(common) ? Path.GetFullPath(Path.Join(gitDir, File.ReadAllText(common).Trim())) : gitDir;
            return (gitDir, commonDir);
        }
        return null;
    }

    private static string? FromFiles(string gitDir, string commonDir, string gitRef)
    {
        if (IsCommit(gitRef)) return gitRef.ToLowerInvariant();
        IEnumerable<string> candidates = gitRef.StartsWith("refs/", StringComparison.Ordinal) || gitRef == "HEAD"
            ? [gitRef]
            : [gitRef, "refs/" + gitRef, "refs/tags/" + gitRef, "refs/heads/" + gitRef, "refs/remotes/" + gitRef, "refs/remotes/" + gitRef + "/HEAD"];
        foreach (var candidate in candidates)
            if (Resolve(gitDir, commonDir, candidate, 0) is { } sha) return sha;
        return null;
    }

    private static string? Resolve(string gitDir, string commonDir, string name, int depth)
    {
        if (depth > 5) return null;
        foreach (var root in gitDir == commonDir ? [gitDir] : new[] { gitDir, commonDir })
        {
            var path = Path.Join(root, name.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) continue;
            var text = File.ReadAllText(path).Trim();
            if (text.StartsWith("ref:", StringComparison.Ordinal)) return Resolve(gitDir, commonDir, text[4..].Trim(), depth + 1);
            if (IsCommit(text)) return text.ToLowerInvariant();
        }
        var packed = Path.Join(commonDir, "packed-refs");
        if (!File.Exists(packed)) return null;
        foreach (var line in File.ReadLines(packed))
        {
            if (line.Length == 0 || line[0] is '#' or '^') continue;
            var space = line.IndexOf(' ', StringComparison.Ordinal);
            if (space > 0 && line.AsSpan(space + 1).Trim().SequenceEqual(name) && IsCommit(line[..space])) return line[..space].ToLowerInvariant();
        }
        return null;
    }

    private static string? FromGit(string cwd, string gitRef)
    {
        try
        {
            // Security review 2026-12-17 (H2): git from PATH, never a git.exe in the current (project) folder.
            using var process = Process.Start(new ProcessStartInfo(PiSharp.Internal.ExecutablePath.Require("git"))
            {
                ArgumentList = { "-C", cwd, "rev-parse", "--verify", "--quiet", gitRef + "^{commit}" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(10_000))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }
            var sha = output.GetAwaiter().GetResult().Trim();
            return process.ExitCode == 0 && IsCommit(sha) ? sha.ToLowerInvariant() : null;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    private static bool IsCommit(string text) => text.Length is 40 or 64 && text.All(char.IsAsciiHexDigit);
}
