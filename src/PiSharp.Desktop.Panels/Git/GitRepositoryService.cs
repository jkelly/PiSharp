// Decision 0019 (P7): the git panel's reads and commands. Status is the Workbench's GitStatus parser; ahead/behind is `git rev-list
// --left-right --count @{u}...HEAD`; recent commits come from `git log` with unit-separator fields. A commit message goes through stdin
// (`commit -F -`), never the command line. Commit, push and pull run with the repository's own hooks (PanelGit.UserHooksAsync). Pull is
// --ff-only, so it never makes a merge commit or stops in a conflict; a branch that has diverged says so instead. Push sets the upstream
// on a branch's first push. Create PR is `gh pr create --fill` in the repository root, only when gh is on PATH.
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using PiSharp.WebAgent.AgentCompare.Workspaces;

namespace PiSharp.Desktop.Panels.Git;

/// <summary>One uncommitted change.</summary>
/// <param name="Path">Relative to the root.</param>
/// <param name="Status">git status's word ("modified", "untracked", …).</param>
public sealed record GitChange(string Path, string Status)
{
    /// <summary>A, D, M, R, U or ?.</summary>
    public string Letter => Status switch
    {
        "added" => "A",
        "untracked" => "A",
        "deleted" => "D",
        "renamed" => "R",
        "copied" => "C",
        "unmerged" => "U",
        _ => "M",
    };
}

/// <summary>One commit of the recent list.</summary>
/// <param name="Sha">The full id.</param>
/// <param name="Author">The author's name.</param>
/// <param name="When">The author date.</param>
/// <param name="Subject">The first line of the message.</param>
public sealed record GitCommitInfo(string Sha, string Author, DateTimeOffset When, string Subject)
{
    /// <summary>The first 7 characters.</summary>
    public string ShortSha => Sha.Length > 7 ? Sha[..7] : Sha;
}

/// <summary>A repository's state for the git panel.</summary>
public sealed record GitRepositoryState
{
    /// <summary>Not a repository.</summary>
    public static GitRepositoryState None { get; } = new() { Root = null };

    /// <summary>The top folder; null when not a repository.</summary>
    public required string? Root { get; init; }

    /// <summary>The branch, or the short commit id when HEAD is detached; null before the first commit on an unborn branch is named.</summary>
    public string? Branch { get; init; }

    /// <summary>HEAD is detached.</summary>
    public bool Detached { get; init; }

    /// <summary>The upstream ("origin/main"), or null.</summary>
    public string? Upstream { get; init; }

    /// <summary>Commits on HEAD the upstream lacks.</summary>
    public int Ahead { get; init; }

    /// <summary>Commits on the upstream HEAD lacks.</summary>
    public int Behind { get; init; }

    /// <summary>A linked worktree (not the main one).</summary>
    public bool IsWorktree { get; init; }

    /// <summary>The remotes.</summary>
    public IReadOnlyList<string> Remotes { get; init; } = [];

    /// <summary>The uncommitted changes.</summary>
    public IReadOnlyList<GitChange> Changes { get; init; } = [];

    /// <summary>The newest commits.</summary>
    public IReadOnlyList<GitCommitInfo> RecentCommits { get; init; } = [];

    /// <summary>Whether there is a repository.</summary>
    public bool IsRepository => Root is not null;
}

/// <summary>The result of a git panel command.</summary>
/// <param name="Ok">It succeeded.</param>
/// <param name="Message">What to show: git's last useful line, a PR URL, or the error.</param>
public sealed record GitActionResult(bool Ok, string Message);

/// <summary>Reads and changes a repository for the git panel.</summary>
/// <param name="git">The git runner.</param>
public sealed class GitRepositoryService(PanelGit git)
{
    /// <summary>A service on <see cref="PanelGit.Default"/>.</summary>
    public GitRepositoryService() : this(PanelGit.Default) { }

    /// <summary>The git runner.</summary>
    public PanelGit Git { get; } = git;

    /// <summary>The GitHub CLI executable; null when it is not on PATH.</summary>
    public string? GhExecutable { get; init; } = PanelGit.FindOnPath("gh");

    /// <summary>The state of <paramref name="workingDirectory"/>'s repository.</summary>
    public async Task<GitRepositoryState> LoadAsync(string? workingDirectory, int recentCommits = 20, CancellationToken cancellationToken = default)
    {
        var root = await Git.RepositoryRootAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        if (root is null) return GitRepositoryState.None;

        var symbolic = await Git.RunAsync(root, ["symbolic-ref", "--short", "-q", "HEAD"], cancellationToken: cancellationToken).ConfigureAwait(false);
        string? branch = symbolic.Ok ? symbolic.Line : null;
        var detached = false;
        if (branch is null)
        {
            var head = await Git.RunAsync(root, ["rev-parse", "--short", "HEAD"], cancellationToken: cancellationToken).ConfigureAwait(false);
            branch = head.Ok ? head.Line : null;
            detached = head.Ok;
        }

        string? upstream = null;
        int ahead = 0, behind = 0;
        if (!detached)
        {
            var tracking = await Git.RunAsync(root, ["rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}"], cancellationToken: cancellationToken).ConfigureAwait(false);
            if (tracking.Ok && tracking.Line.Length > 0)
            {
                upstream = tracking.Line;
                var counts = await Git.RunAsync(root, ["rev-list", "--left-right", "--count", "@{u}...HEAD"], cancellationToken: cancellationToken).ConfigureAwait(false);
                var parts = counts.Line.Split('\t', ' ');
                if (counts.Ok && parts.Length >= 2)
                {
                    behind = int.Parse(parts[0], CultureInfo.InvariantCulture);
                    ahead = int.Parse(parts[^1], CultureInfo.InvariantCulture);
                }
            }
        }

        var gitDir = await Git.RunAsync(root, ["rev-parse", "--path-format=absolute", "--git-dir", "--git-common-dir"], cancellationToken: cancellationToken).ConfigureAwait(false);
        var dirs = gitDir.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var isWorktree = gitDir.Ok && dirs.Length == 2 && !string.Equals(Path.GetFullPath(dirs[0]), Path.GetFullPath(dirs[1]), StringComparison.OrdinalIgnoreCase);

        var remotes = await Git.RunAsync(root, ["remote"], cancellationToken: cancellationToken).ConfigureAwait(false);
        var status = await Git.RequireAsync(root, GitStatus.Arguments, cancellationToken: cancellationToken).ConfigureAwait(false);
        var log = await Git.RunAsync(root, ["log", "-n", recentCommits.ToString(CultureInfo.InvariantCulture), "--no-color", "--format=%H%x1f%an%x1f%at%x1f%s%x1e"],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return new GitRepositoryState
        {
            Root = root,
            Branch = branch,
            Detached = detached,
            Upstream = upstream,
            Ahead = ahead,
            Behind = behind,
            IsWorktree = isWorktree,
            Remotes = remotes.Ok ? [.. remotes.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)] : [],
            Changes = [.. GitStatus.Parse(status.Output).Select(change => new GitChange(change.Path, change.Status))],
            RecentCommits = log.Ok ? ParseLog(log.Text) : [],
        };
    }

    /// <summary>Commits with <paramref name="message"/>; with <paramref name="stageAll"/>, every change is staged first (<c>git add -A</c>).</summary>
    public async Task<GitActionResult> CommitAsync(string workingDirectory, string message, bool stageAll, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(message)) return new GitActionResult(false, "Write a commit message first.");
        var root = await RootAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        if (stageAll) await Git.RequireAsync(root, ["-c", "core.safecrlf=false", "add", "-A"], cancellationToken: cancellationToken).ConfigureAwait(false);
        var hooks = await Git.UserHooksAsync(root, cancellationToken).ConfigureAwait(false);
        var result = await Git.RunAsync(root, [.. hooks, "commit", "-F", "-", "--cleanup=strip"], input: Encoding.UTF8.GetBytes(message.Replace("\r\n", "\n")),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return Outcome(result, "Committed.");
    }

    /// <summary>Pushes the branch; the first push sets its upstream on <c>origin</c> (or the only remote).</summary>
    public async Task<GitActionResult> PushAsync(string workingDirectory, CancellationToken cancellationToken = default)
    {
        var state = await LoadAsync(workingDirectory, 0, cancellationToken).ConfigureAwait(false);
        if (!state.IsRepository) return new GitActionResult(false, "This folder isn't in a git repository.");
        if (state.Detached || state.Branch is null) return new GitActionResult(false, "HEAD isn't on a branch, so there is nothing to push.");
        var hooks = await Git.UserHooksAsync(state.Root!, cancellationToken).ConfigureAwait(false);
        string[] arguments;
        if (state.Upstream is not null) arguments = [.. hooks, "push"];
        else
        {
            var remote = state.Remotes.Contains("origin") ? "origin" : state.Remotes.Count == 1 ? state.Remotes[0] : null;
            if (remote is null) return new GitActionResult(false, state.Remotes.Count == 0 ? "This repository has no remote to push to." : "Several remotes and no upstream: push from a terminal.");
            arguments = [.. hooks, "push", "--set-upstream", remote, "HEAD:refs/heads/" + state.Branch];
        }
        var result = await Git.RunAsync(state.Root!, arguments, timeout: Git.NetworkTimeout, cancellationToken: cancellationToken).ConfigureAwait(false);
        return Outcome(result, "Pushed.");
    }

    /// <summary>Pulls with <c>--ff-only</c>.</summary>
    public async Task<GitActionResult> PullAsync(string workingDirectory, CancellationToken cancellationToken = default)
    {
        var root = await RootAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        var hooks = await Git.UserHooksAsync(root, cancellationToken).ConfigureAwait(false);
        var result = await Git.RunAsync(root, [.. hooks, "pull", "--ff-only"], timeout: Git.NetworkTimeout, cancellationToken: cancellationToken).ConfigureAwait(false);
        return Outcome(result, "Up to date.");
    }

    /// <summary>Fetches from every remote (for ahead/behind).</summary>
    public async Task<GitActionResult> FetchAsync(string workingDirectory, CancellationToken cancellationToken = default)
    {
        var root = await RootAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        var result = await Git.RunAsync(root, ["fetch", "--all", "--prune"], timeout: Git.NetworkTimeout, cancellationToken: cancellationToken).ConfigureAwait(false);
        return Outcome(result, "Fetched.");
    }

    /// <summary>Opens a pull request with <c>gh pr create --fill</c>; the message is the PR's URL.</summary>
    public async Task<GitActionResult> CreatePullRequestAsync(string workingDirectory, CancellationToken cancellationToken = default)
    {
        if (GhExecutable is null) return new GitActionResult(false, "The GitHub CLI (gh) isn't installed or isn't on PATH.");
        var root = await RootAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        var info = new ProcessStartInfo(GhExecutable)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in (string[])["pr", "create", "--fill"]) info.ArgumentList.Add(argument);
        info.Environment["GH_PROMPT_DISABLED"] = "1";
        info.Environment["NO_COLOR"] = "1";
        try
        {
            using var process = Process.Start(info)!;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(Git.NetworkTimeout);
            try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw;
            }
            var text = (await output.ConfigureAwait(false)).Trim();
            var problem = GitCommand.FirstLine(await error.ConfigureAwait(false));
            return process.ExitCode == 0
                ? new GitActionResult(true, text.Split('\n').LastOrDefault(line => line.StartsWith("http", StringComparison.OrdinalIgnoreCase))?.Trim() ?? "Pull request created.")
                : new GitActionResult(false, problem.Length > 0 ? problem : $"gh pr create failed (exit {process.ExitCode}).");
        }
        catch (Win32Exception error)
        {
            return new GitActionResult(false, "gh couldn't start: " + error.Message);
        }
    }

    internal static List<GitCommitInfo> ParseLog(string text) =>
    [
        .. text.Split('\x1e').Select(record => record.Trim('\n', '\r')).Where(record => record.Length > 0).Select(record => record.Split('\x1f')).Where(fields => fields.Length >= 4)
            .Select(fields => new GitCommitInfo(fields[0], fields[1],
                DateTimeOffset.FromUnixTimeSeconds(long.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) ? seconds : 0), fields[3])),
    ];

    private async Task<string> RootAsync(string workingDirectory, CancellationToken cancellationToken) =>
        await Git.RepositoryRootAsync(workingDirectory, cancellationToken).ConfigureAwait(false) ??
        throw new WorkspaceException(WorkspaceException.NotGit, "This folder isn't in a git repository.");

    // git writes its progress and results to stderr; the last meaningful line says what happened.
    private static GitActionResult Outcome(GitResult result, string success)
    {
        if (result.Ok) return new GitActionResult(true, success);
        var lines = (result.Error + "\n" + result.Text).Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0 && !line.StartsWith("hint:", StringComparison.Ordinal)).ToList();
        var line = lines.FirstOrDefault(item => item.StartsWith("fatal:", StringComparison.Ordinal) || item.StartsWith("error:", StringComparison.Ordinal)) ?? lines.LastOrDefault();
        return new GitActionResult(false, line ?? $"git failed (exit {result.ExitCode}).");
    }
}
