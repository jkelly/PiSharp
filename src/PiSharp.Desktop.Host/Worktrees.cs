// Decision 0019: a thread (or a task run) in "worktree" mode works in its own git worktree under <data>\worktrees\<name>, on a new branch made
// from its base branch (default the project's current HEAD). Git runs through the Workbench's GitCommand, so no shell interprets a path, the
// user's GIT_DIR family is cleared, prompts are off, and none of the repository's hooks or fsmonitor commands run. A failed add leaves no
// folder behind. Removing a worktree (DELETE ...?removeWorktree=true) runs `git worktree remove --force`; the branch is kept. A task run's
// changes (its files and diff) are read with `git diff <start>` and `git ls-files --others` (nothing is staged or written).
using System.Text.RegularExpressions;
using PiSharp.WebAgent.AgentCompare.Workspaces;

namespace PiSharp.Desktop.Host;

/// <summary>A worktree that was made.</summary>
internal sealed record WorktreeInfo(string Path, string Branch, string BaseBranch);

/// <summary>Git facts and worktrees for projects.</summary>
internal sealed partial class Worktrees(string root)
{
    private readonly GitCommand git = new(new WorkspaceManagerOptions { Root = root });

    /// <summary>The folder worktrees are made in.</summary>
    public string Root { get; } = Path.GetFullPath(root);

    /// <summary>Whether <paramref name="folder"/> is inside a git work tree, and its current branch (null when detached or not git).</summary>
    public async Task<(bool IsGit, string? Branch)> InspectAsync(string folder, CancellationToken cancellationToken = default)
    {
        try
        {
            var inside = await git.RunAsync(folder, ["rev-parse", "--is-inside-work-tree"], cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!inside.Ok || inside.Line != "true") return (false, null);
            var branch = await git.RunAsync(folder, ["symbolic-ref", "--short", "-q", "HEAD"], cancellationToken: cancellationToken).ConfigureAwait(false);
            return (true, branch.Ok && branch.Line.Length > 0 ? branch.Line : null);
        }
        catch (WorkspaceException)
        {
            return (false, null);
        }
    }

    /// <summary>Makes a worktree of <paramref name="project"/> named after <paramref name="name"/> on a new <paramref name="branch"/> (default
    /// <c>desk/&lt;name&gt;</c>) from <paramref name="baseBranch"/> (default the project's HEAD).</summary>
    /// <exception cref="WorkspaceException">Not a git repository with a commit, a bad branch name, or git failed.</exception>
    public async Task<WorktreeInfo> AddAsync(string project, string name, string? branch, string? baseBranch, CancellationToken cancellationToken = default)
    {
        var (isGit, current) = await InspectAsync(project, cancellationToken).ConfigureAwait(false);
        if (!isGit) throw new WorkspaceException(WorkspaceException.NotGit, "The project is not a git repository, so a thread can't get a worktree.");
        var start = string.IsNullOrWhiteSpace(baseBranch) ? current ?? "HEAD" : baseBranch.Trim();
        var target = string.IsNullOrWhiteSpace(branch) ? "desk/" + name : branch.Trim();
        foreach (var reference in new[] { start, target })
        {
            if (!SafeRef().IsMatch(reference) || reference.Contains("..", StringComparison.Ordinal))
                throw new WorkspaceException(WorkspaceException.Invalid, $"\"{reference}\" is not a branch name a worktree can use.");
        }
        var check = await git.RunAsync(project, ["rev-parse", "--verify", "--quiet", start + "^{commit}"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!check.Ok) throw new WorkspaceException(WorkspaceException.NotGit, $"The project has no commit at \"{start}\".");
        Directory.CreateDirectory(Root);
        var path = Path.Join(Root, name);
        if (Directory.Exists(path)) throw new WorkspaceException(WorkspaceException.Exists, $"The worktree folder {name} already exists.");
        try
        {
            await git.RequireAsync(project, ["worktree", "add", "--quiet", "-b", target, path, start], cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (Directory.Exists(path))
            {
                try { Directory.Delete(path, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Left for the user. */ }
            }
            throw;
        }
        return new WorktreeInfo(path, target, start);
    }

    /// <summary>The worktree <paramref name="name"/> of <paramref name="project"/> on <paramref name="branch"/>: the existing folder when it
    /// is there, else a new worktree of the branch (made from the project's HEAD when the branch does not exist yet). Agent Tasks'
    /// <c>reuse-worktree</c> mode.</summary>
    /// <exception cref="WorkspaceException">Not a git repository, a bad branch name, or git failed.</exception>
    public async Task<WorktreeInfo> ReuseAsync(string project, string name, string branch, CancellationToken cancellationToken = default)
    {
        var path = Path.Join(Root, name);
        if (Directory.Exists(path)) return new WorktreeInfo(path, branch, branch);
        var (isGit, _) = await InspectAsync(project, cancellationToken).ConfigureAwait(false);
        if (!isGit) throw new WorkspaceException(WorkspaceException.NotGit, "The project is not a git repository, so a task can't get a worktree.");
        if (!SafeRef().IsMatch(branch) || branch.Contains("..", StringComparison.Ordinal))
            throw new WorkspaceException(WorkspaceException.Invalid, $"\"{branch}\" is not a branch name a worktree can use.");
        var exists = await git.RunAsync(project, ["rev-parse", "--verify", "--quiet", "refs/heads/" + branch], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!exists.Ok) return await AddAsync(project, name, branch, null, cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(Root);
        await git.RequireAsync(project, ["worktree", "add", "--quiet", path, branch], cancellationToken: cancellationToken).ConfigureAwait(false);
        return new WorktreeInfo(path, branch, branch);
    }

    /// <summary>Removes the worktree at <paramref name="path"/> of <paramref name="project"/>; its branch stays.</summary>
    public async Task RemoveAsync(string project, string path, CancellationToken cancellationToken = default)
    {
        var where = Directory.Exists(project) ? project : Root;
        var removed = await git.RunAsync(where, ["worktree", "remove", "--force", path], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!removed.Ok && Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
            await git.RunAsync(where, ["worktree", "prune"], cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The commit <paramref name="reference"/> (default HEAD) names in <paramref name="folder"/>, or null when it is not a git work tree
    /// or has no such commit.</summary>
    public async Task<string?> CommitAsync(string folder, string reference = "HEAD", CancellationToken cancellationToken = default)
    {
        try
        {
            var head = await git.RunAsync(folder, ["rev-parse", "--verify", "--quiet", reference + "^{commit}"], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            return head.Ok && head.Line.Length > 0 ? head.Line : null;
        }
        catch (WorkspaceException)
        {
            return null;
        }
    }

    /// <summary>What <paramref name="folder"/> changed since commit <paramref name="start"/>: the paths that differ (committed or not, deleted
    /// ones too) and untracked files, and the diff (git's diff of the tracked files, then each untracked text file as a new file), cut to
    /// <paramref name="maxDiff"/> characters. Null when the folder is not a git work tree.</summary>
    public async Task<(IReadOnlyList<string> Files, string Diff)?> ChangesAsync(string folder, string start, int maxDiff = 100_000,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var names = await git.RunAsync(folder, ["diff", "--name-only", "--no-renames", "-z", start, "--"], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (!names.Ok) return null;
            var untracked = await git.RunAsync(folder, ["ls-files", "--others", "--exclude-standard", "-z"], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var added = untracked.Ok ? untracked.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries) : [];
            var files = names.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries).Concat(added).Distinct(StringComparer.Ordinal).ToList();
            var diff = await git.RunAsync(folder, ["diff", "--no-color", "--no-ext-diff", "--no-renames", start, "--"], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var text = new System.Text.StringBuilder(diff.Ok ? diff.Text : "");
            foreach (var file in added)
            {
                if (text.Length >= maxDiff) break;
                var path = Path.Join(folder, file);
                string content;
                try
                {
                    if (new FileInfo(path).Length > maxDiff) continue;
                    content = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
                if (content.Contains('\0', StringComparison.Ordinal)) continue;
                var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
                if (lines.Length > 0 && lines[^1].Length == 0) lines = lines[..^1];
                text.Append("diff --git a/").Append(file).Append(" b/").Append(file).Append("\nnew file mode 100644\n--- /dev/null\n+++ b/").Append(file)
                    .Append("\n@@ -0,0 +1,").Append(lines.Length).Append(" @@\n");
                foreach (var line in lines) text.Append('+').Append(line).Append('\n');
            }
            var all = text.ToString();
            return (files, all.Length > maxDiff ? all[..maxDiff] : all);
        }
        catch (WorkspaceException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._/\-]{0,199}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeRef();
}
