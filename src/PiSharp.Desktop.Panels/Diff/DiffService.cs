// Decision 0019 (P7): loads the diff panel's changes and reverts or stages one file. The user's index is never written by a load: the
// working tree is staged into a private copy of it (GIT_INDEX_FILE in %TEMP%, a copy so git keeps its stat cache and does not rehash every
// file), the way the Workbench's WorkspaceManager.Diff stages a worktree slot, and `git diff --cached <base>` (or, for the index base, `git
// diff` after `git add -N` of the untracked files) gives one patch with new, deleted, modified and binary files. The patch is parsed by
// the Workbench's UnifiedDiff. Every diff is made with --no-renames, --no-ext-diff and --no-textconv, so the user's diff drivers cannot
// change what is shown. Paths are passed with GIT_LITERAL_PATHSPECS=1; a revert deletes a file only inside the repository root.
using System.Text;
using PiSharp.Desktop.Panels.Git;
using PiSharp.WebAgent.AgentCompare.Workspaces;

namespace PiSharp.Desktop.Panels.Diff;

/// <summary>Reads and changes a repository's working tree for the diff panel.</summary>
/// <param name="git">The git runner.</param>
public sealed class DiffService(PanelGit git)
{
    /// <summary>The empty tree's id, the base of a repository with no commit yet.</summary>
    public const string EmptyTree = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";

    private static readonly string[] DiffOptions =
        ["--no-renames", "--no-color", "--no-ext-diff", "--no-textconv", "-U3", "--src-prefix=a/", "--dst-prefix=b/"];

    /// <summary>A service on <see cref="PanelGit.Default"/>.</summary>
    public DiffService() : this(PanelGit.Default) { }

    /// <summary>The git runner.</summary>
    public PanelGit Git { get; } = git;

    /// <summary>The changes in <paramref name="workingDirectory"/>'s repository against <paramref name="diffBase"/>.</summary>
    /// <exception cref="WorkspaceException">A git command failed (an unknown base branch, for one).</exception>
    public async Task<DiffSnapshot> LoadAsync(string? workingDirectory, DiffBase diffBase, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(diffBase);
        var root = await Git.RepositoryRootAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        if (root is null) return DiffSnapshot.NotARepository(diffBase);
        var head = await HeadAsync(root, cancellationToken).ConfigureAwait(false);
        string? baseCommit = diffBase.Kind switch
        {
            DiffBaseKind.Head => head ?? EmptyTree,
            DiffBaseKind.Branch => await MergeBaseAsync(root, head, diffBase.BranchName!, cancellationToken).ConfigureAwait(false),
            _ => null,
        };

        var index = Path.Join(Path.GetTempPath(), "pisharp-panels-" + Guid.NewGuid().ToString("N") + ".index");
        try
        {
            await CopyIndexAsync(root, index, cancellationToken).ConfigureAwait(false);
            var environment = new Dictionary<string, string?> { ["GIT_INDEX_FILE"] = index };
            byte[] patch;
            if (baseCommit is not null)
            {
                await Git.RequireAsync(root, ["-c", "core.safecrlf=false", "add", "-A"], environment: environment, cancellationToken: cancellationToken).ConfigureAwait(false);
                patch = (await Git.RequireAsync(root, ["diff", "--cached", .. DiffOptions, baseCommit, "--"], environment: environment,
                    cancellationToken: cancellationToken).ConfigureAwait(false)).Output;
            }
            else
            {
                var untracked = await UntrackedAsync(root, cancellationToken).ConfigureAwait(false);
                if (untracked.Count > 0)
                {
                    var add = new Dictionary<string, string?>(environment) { ["GIT_LITERAL_PATHSPECS"] = "1" };
                    await Git.RequireAsync(root, ["-c", "core.safecrlf=false", "add", "-N", "--pathspec-from-file=-", "--pathspec-file-nul"],
                        input: Encoding.UTF8.GetBytes(string.Join('\0', untracked) + "\0"), environment: add, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                patch = (await Git.RequireAsync(root, ["diff", .. DiffOptions, "--"], environment: environment, cancellationToken: cancellationToken).ConfigureAwait(false)).Output;
            }

            var staged = await NamesAsync(root, ["diff", "--cached", "--name-only", "-z", "--no-renames", head ?? EmptyTree, "--"], cancellationToken).ConfigureAwait(false);
            var unstaged = await NamesAsync(root, ["diff", "--name-only", "-z", "--no-renames", "--"], cancellationToken).ConfigureAwait(false);
            var others = (await UntrackedAsync(root, cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
            var files = UnifiedDiff.Parse(patch).OrderBy(file => file.Path, StringComparer.Ordinal).Select(file =>
            {
                var isStaged = staged.Contains(file.Path);
                var isUnstaged = unstaged.Contains(file.Path) || others.Contains(file.Path);
                return new ChangedFile
                {
                    Path = file.Path,
                    Diff = file,
                    Untracked = others.Contains(file.Path),
                    Staged = isStaged && !isUnstaged,
                    PartlyStaged = isStaged && isUnstaged,
                };
            }).ToList();
            return new DiffSnapshot { Base = diffBase, RepositoryRoot = root, BaseCommit = baseCommit, Files = files };
        }
        finally
        {
            TryDelete(index);
            TryDelete(index + ".lock");
        }
    }

    /// <summary>Discards the uncommitted changes to <paramref name="path"/>. Against the index base only the unstaged part goes (an untracked
    /// file is deleted); otherwise the file goes back to <c>HEAD</c>, staged changes too, and a file <c>HEAD</c> does not have is removed
    /// from the index and deleted. Commits are never touched.</summary>
    /// <param name="workingDirectory">A folder in the repository.</param>
    /// <param name="path">The file, relative to the repository root.</param>
    /// <param name="diffBase">The panel's base.</param>
    /// <param name="cancellationToken">Stops the commands.</param>
    public async Task RevertAsync(string workingDirectory, string path, DiffBase diffBase, CancellationToken cancellationToken = default)
    {
        var root = await RequireRootAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        var full = InsideRoot(root, path);
        var tracked = (await Git.RunAsync(root, ["ls-files", "--error-unmatch", "--", path], environment: PanelGit.Literal, cancellationToken: cancellationToken)
            .ConfigureAwait(false)).Ok;
        if (diffBase.Kind == DiffBaseKind.Index)
        {
            if (tracked) await Git.RequireAsync(root, ["restore", "--worktree", "--", path], environment: PanelGit.Literal, cancellationToken: cancellationToken).ConfigureAwait(false);
            else DeleteFile(full);
            return;
        }
        var head = await HeadAsync(root, cancellationToken).ConfigureAwait(false);
        var inHead = head is not null &&
            (await Git.RunAsync(root, ["cat-file", "-e", head + ":" + path], cancellationToken: cancellationToken).ConfigureAwait(false)).Ok;
        if (inHead)
        {
            await Git.RequireAsync(root, ["restore", "--source=HEAD", "--staged", "--worktree", "--", path], environment: PanelGit.Literal,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }
        if (tracked)
            await Git.RequireAsync(root, ["rm", "--cached", "-q", "--force", "--", path], environment: PanelGit.Literal, cancellationToken: cancellationToken).ConfigureAwait(false);
        DeleteFile(full);
    }

    /// <summary>Stages the whole change to <paramref name="path"/> (accept): <c>git add -A -- path</c>, so a deletion is staged too.</summary>
    public async Task StageAsync(string workingDirectory, string path, CancellationToken cancellationToken = default)
    {
        var root = await RequireRootAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        InsideRoot(root, path);
        await Git.RequireAsync(root, ["-c", "core.safecrlf=false", "add", "-A", "--", path], environment: PanelGit.Literal, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Takes <paramref name="path"/> out of the index again (its working-tree file is kept).</summary>
    public async Task UnstageAsync(string workingDirectory, string path, CancellationToken cancellationToken = default)
    {
        var root = await RequireRootAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        InsideRoot(root, path);
        if (await HeadAsync(root, cancellationToken).ConfigureAwait(false) is not null)
            await Git.RequireAsync(root, ["restore", "--staged", "--", path], environment: PanelGit.Literal, cancellationToken: cancellationToken).ConfigureAwait(false);
        else
            await Git.RequireAsync(root, ["rm", "--cached", "-q", "--", path], environment: PanelGit.Literal, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The local and remote-tracking branch names (for the base selector).</summary>
    public async Task<IReadOnlyList<string>> BranchesAsync(string? workingDirectory, CancellationToken cancellationToken = default)
    {
        var root = await Git.RepositoryRootAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        if (root is null) return [];
        var result = await Git.RunAsync(root, ["for-each-ref", "--format=%(refname:short)", "refs/heads", "refs/remotes"], cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.Ok ? [.. result.Text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0 && !line.EndsWith("/HEAD", StringComparison.Ordinal))] : [];
    }

    internal async Task<string?> HeadAsync(string root, CancellationToken cancellationToken)
    {
        var result = await Git.RunAsync(root, ["rev-parse", "--verify", "-q", "HEAD^{commit}"], cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.Ok && result.Line.Length > 0 ? result.Line : null;
    }

    private async Task<string> MergeBaseAsync(string root, string? head, string branch, CancellationToken cancellationToken)
    {
        if (branch.StartsWith('-')) throw new WorkspaceException(WorkspaceException.Invalid, "A branch name can't start with '-'.");
        var target = await Git.RunAsync(root, ["rev-parse", "--verify", "-q", branch + "^{commit}"], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!target.Ok) throw new WorkspaceException(WorkspaceException.NotFound, $"There is no branch or commit called {branch}.");
        if (head is null) return target.Line;
        var mergeBase = await Git.RunAsync(root, ["merge-base", head, target.Line], cancellationToken: cancellationToken).ConfigureAwait(false);
        return mergeBase.Ok && mergeBase.Line.Length > 0 ? mergeBase.Line : target.Line;
    }

    private async Task CopyIndexAsync(string root, string target, CancellationToken cancellationToken)
    {
        var path = await Git.RequireAsync(root, ["rev-parse", "--path-format=absolute", "--git-path", "index"], cancellationToken: cancellationToken).ConfigureAwait(false);
        var source = Path.GetFullPath(path.Line);
        if (File.Exists(source))
        {
            try { File.Copy(source, target, overwrite: true); }
            catch (IOException) { await Task.Delay(50, cancellationToken).ConfigureAwait(false); File.Copy(source, target, overwrite: true); }
        }
    }

    private async Task<List<string>> UntrackedAsync(string root, CancellationToken cancellationToken)
    {
        var others = await Git.RequireAsync(root, ["ls-files", "-z", "--others", "--exclude-standard"], cancellationToken: cancellationToken).ConfigureAwait(false);
        // A trailing '/' is a nested repository; git would add it as a link to another repository.
        return [.. others.Text.Split('\0').Where(file => file.Length > 0 && !file.EndsWith('/'))];
    }

    private async Task<HashSet<string>> NamesAsync(string root, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await Git.RunAsync(root, arguments, cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.Ok ? result.Text.Split('\0').Where(name => name.Length > 0).ToHashSet(StringComparer.Ordinal) : [];
    }

    private async Task<string> RequireRootAsync(string workingDirectory, CancellationToken cancellationToken) =>
        await Git.RepositoryRootAsync(workingDirectory, cancellationToken).ConfigureAwait(false) ??
        throw new WorkspaceException(WorkspaceException.NotGit, "This folder isn't in a git repository.");

    // The file's absolute path, which must be inside the repository root.
    private static string InsideRoot(string root, string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(Path.Join(root, path));
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new WorkspaceException(WorkspaceException.Invalid, "That path is outside the repository.");
        return full;
    }

    private static void DeleteFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return;
        if (info.IsReadOnly) info.IsReadOnly = false;
        info.Delete();
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
