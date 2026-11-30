// Decision 0019 (P7): what the diff panel shows. A DiffBase says what the working tree is compared with; a DiffSnapshot is one load of it,
// with one ChangedFile per path (the Workbench's WorkspaceFileDiff plus whether the user's index already holds the change).
using PiSharp.WebAgent.AgentCompare.Workspaces;

namespace PiSharp.Desktop.Panels.Diff;

/// <summary>What the working tree is compared with.</summary>
public enum DiffBaseKind
{
    /// <summary>Every uncommitted change, staged or not, untracked files included: the working tree against <c>HEAD</c>.</summary>
    Head,

    /// <summary>Only the changes not staged yet: the working tree against the index (untracked files included).</summary>
    Index,

    /// <summary>Everything since the branch left a base branch: the working tree against <c>merge-base HEAD &lt;branch&gt;</c> (a
    /// worktree thread against the branch it was cut from).</summary>
    Branch,
}

/// <summary>A diff base.</summary>
/// <param name="Kind">What is compared.</param>
/// <param name="BranchName">The base branch, for <see cref="DiffBaseKind.Branch"/>.</param>
public sealed record DiffBase(DiffBaseKind Kind, string? BranchName = null)
{
    /// <summary>Against HEAD.</summary>
    public static DiffBase Head { get; } = new(DiffBaseKind.Head);

    /// <summary>Against the index.</summary>
    public static DiffBase Index { get; } = new(DiffBaseKind.Index);

    /// <summary>Against the merge base with <paramref name="name"/>.</summary>
    public static DiffBase Branch(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new DiffBase(DiffBaseKind.Branch, name.Trim());
    }

    /// <summary>The selector's text.</summary>
    public string Label => Kind switch
    {
        DiffBaseKind.Head => "Uncommitted (vs HEAD)",
        DiffBaseKind.Index => "Unstaged (vs index)",
        _ => "vs " + BranchName,
    };

    /// <inheritdoc/>
    public override string ToString() => Label;
}

/// <summary>One changed file.</summary>
public sealed record ChangedFile
{
    /// <summary>Relative to the repository root, '/' separators.</summary>
    public required string Path { get; init; }

    /// <summary>The parsed diff (hunks, counts, binary).</summary>
    public required WorkspaceFileDiff Diff { get; init; }

    /// <summary>Added, deleted or modified.</summary>
    public WorkspaceFileChange Change => Diff.Change;

    /// <summary>A, D or M.</summary>
    public string Letter => Change switch { WorkspaceFileChange.Added => "A", WorkspaceFileChange.Deleted => "D", _ => "M" };

    /// <summary>Added lines.</summary>
    public int Added => Diff.Added;

    /// <summary>Removed lines.</summary>
    public int Removed => Diff.Removed;

    /// <summary>Whether git treats it as binary.</summary>
    public bool Binary => Diff.Binary;

    /// <summary>The file is not in the user's index at all (git status <c>??</c>).</summary>
    public bool Untracked { get; init; }

    /// <summary>The index holds the whole change: nothing left to stage.</summary>
    public bool Staged { get; init; }

    /// <summary>The index holds part of the change.</summary>
    public bool PartlyStaged { get; init; }

    /// <summary>The file name.</summary>
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];
}

/// <summary>One load of the diff.</summary>
public sealed record DiffSnapshot
{
    /// <summary>No repository: the folder is missing or not in a git work tree.</summary>
    public static DiffSnapshot NotARepository(DiffBase diffBase) => new() { Base = diffBase, RepositoryRoot = null, Files = [], BaseCommit = null };

    /// <summary>The base.</summary>
    public required DiffBase Base { get; init; }

    /// <summary>The repository's top folder; null when there is none.</summary>
    public required string? RepositoryRoot { get; init; }

    /// <summary>The commit (or the empty tree) compared with; null for the index base.</summary>
    public required string? BaseCommit { get; init; }

    /// <summary>The changed files in path order.</summary>
    public required IReadOnlyList<ChangedFile> Files { get; init; }

    /// <summary>Whether there is a repository.</summary>
    public bool IsRepository => RepositoryRoot is not null;

    /// <summary>Added lines over all files.</summary>
    public int Added => Files.Sum(file => file.Added);

    /// <summary>Removed lines over all files.</summary>
    public int Removed => Files.Sum(file => file.Removed);
}
