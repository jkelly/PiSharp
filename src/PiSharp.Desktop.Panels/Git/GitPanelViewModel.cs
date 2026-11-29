// Decision 0019 (P7): the git panel's state, free of WPF controls so tests drive it directly. Commit, push and create PR ask first
// (Confirm); pull does not (it is --ff-only, so it never rewrites or merges). Every command refreshes the state after it runs.
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using PiSharp.Desktop.Panels.Common;
using PiSharp.WebAgent.AgentCompare.Workspaces;

namespace PiSharp.Desktop.Panels.Git;

/// <summary>The git panel's view model.</summary>
public sealed class GitPanelViewModel : Observable
{
    private readonly GitRepositoryService service;
    private string? workingDirectory;
    private GitRepositoryState state = GitRepositoryState.None;
    private string commitMessage = "";
    private bool stageAll = true;
    private bool busy;
    private string? message;
    private bool failed;

    /// <summary>A view model on <paramref name="service"/>.</summary>
    public GitPanelViewModel(GitRepositoryService service)
    {
        this.service = service;
        CodeExecutable = FindCode();
        RefreshCommand = new PanelCommand(_ => RefreshAsync());
        CommitCommand = new PanelCommand(_ => CommitAsync(push: false), _ => CanCommit);
        CommitAndPushCommand = new PanelCommand(_ => CommitAsync(push: true), _ => CanCommit);
        PushCommand = new PanelCommand(_ => PushAsync(), _ => state.IsRepository && !busy);
        PullCommand = new PanelCommand(_ => PullAsync(), _ => state is { IsRepository: true, Upstream: not null } && !busy);
        FetchCommand = new PanelCommand(_ => FetchAsync(), _ => state is { IsRepository: true, Remotes.Count: > 0 } && !busy);
        CreatePullRequestCommand = new PanelCommand(_ => CreatePullRequestAsync(), _ => GhAvailable && state.IsRepository && !busy);
        OpenInExplorerCommand = new PanelCommand(_ => OpenInExplorer(), _ => Directory.Exists(Folder));
        OpenInCodeCommand = new PanelCommand(_ => OpenInCode(), _ => CodeAvailable && Directory.Exists(Folder));
    }

    /// <summary>A view model on <see cref="PanelGit.Default"/>.</summary>
    public GitPanelViewModel() : this(new GitRepositoryService()) { }

    /// <summary>Asks before commit, push and create PR; the control sets it. Null answers no.</summary>
    public ConfirmAsync? Confirm { get; set; }

    /// <summary>The folder whose repository is shown.</summary>
    public string? WorkingDirectory
    {
        get => workingDirectory;
        set
        {
            if (!Set(ref workingDirectory, value)) return;
            OpenInExplorerCommand.Refresh();
            OpenInCodeCommand.Refresh();
        }
    }

    /// <summary>The last state read.</summary>
    public GitRepositoryState State
    {
        get => state;
        private set
        {
            if (!Set(ref state, value)) return;
            foreach (var name in (string[])[nameof(IsRepository), nameof(Branch), nameof(Upstream), nameof(Ahead), nameof(Behind), nameof(IsWorktree), nameof(SyncText), nameof(ChangesText)])
                Raise(name);
            RefreshCommands();
        }
    }

    /// <summary>Whether the folder is in a repository.</summary>
    public bool IsRepository => state.IsRepository;

    /// <summary>The branch (or short commit id when detached).</summary>
    public string? Branch => state.Branch;

    /// <summary>The upstream branch.</summary>
    public string? Upstream => state.Upstream;

    /// <summary>Commits not pushed.</summary>
    public int Ahead => state.Ahead;

    /// <summary>Commits not pulled.</summary>
    public int Behind => state.Behind;

    /// <summary>A linked worktree.</summary>
    public bool IsWorktree => state.IsWorktree;

    /// <summary>"Worktree · 2 ahead · 1 behind origin/main", "not pushed".</summary>
    public string SyncText
    {
        get
        {
            if (!state.IsRepository) return "Not a git repository";
            var parts = new List<string>();
            if (state.IsWorktree) parts.Add("Worktree");
            if (state.Detached) parts.Add("detached HEAD");
            else if (state.Upstream is null) parts.Add("not pushed");
            else if (state.Ahead == 0 && state.Behind == 0) parts.Add("up to date with " + state.Upstream);
            else
            {
                if (state.Ahead > 0) parts.Add($"{state.Ahead} ahead");
                if (state.Behind > 0) parts.Add($"{state.Behind} behind");
                parts[^1] += " " + state.Upstream;
            }
            return string.Join(" · ", parts);
        }
    }

    /// <summary>"3 changed files", "No changes".</summary>
    public string ChangesText => state.Changes.Count switch { 0 => "No changes", 1 => "1 changed file", var count => $"{count} changed files" };

    /// <summary>The uncommitted changes.</summary>
    public ObservableCollection<GitChange> Changes { get; } = [];

    /// <summary>The newest commits.</summary>
    public ObservableCollection<GitCommitInfo> RecentCommits { get; } = [];

    /// <summary>The commit message box.</summary>
    public string CommitMessage
    {
        get => commitMessage;
        set
        {
            if (Set(ref commitMessage, value ?? "")) RefreshCommands();
        }
    }

    /// <summary>Stage every change before committing (default on).</summary>
    public bool StageAll
    {
        get => stageAll;
        set => Set(ref stageAll, value);
    }

    /// <summary>A command is running.</summary>
    public bool IsBusy
    {
        get => busy;
        private set
        {
            if (Set(ref busy, value)) RefreshCommands();
        }
    }

    /// <summary>The last command's result or error.</summary>
    public string? Message
    {
        get => message;
        private set => Set(ref message, value);
    }

    /// <summary>Whether <see cref="Message"/> is an error.</summary>
    public bool HasError
    {
        get => failed;
        private set => Set(ref failed, value);
    }

    /// <summary>Whether <c>gh</c> is on PATH (Create PR is disabled otherwise).</summary>
    public bool GhAvailable => service.GhExecutable is not null;

    /// <summary>The tooltip of Create PR.</summary>
    public string CreatePullRequestTip => GhAvailable ? "gh pr create --fill: title and body from the commits" : "Install the GitHub CLI (gh) to create pull requests from here.";

    /// <summary>VS Code's executable, when found.</summary>
    public string? CodeExecutable { get; }

    /// <summary>Whether VS Code was found.</summary>
    public bool CodeAvailable => CodeExecutable is not null;

    /// <summary>Reads the state again.</summary>
    public PanelCommand RefreshCommand { get; }

    /// <summary>Commits (asks first).</summary>
    public PanelCommand CommitCommand { get; }

    /// <summary>Commits, then pushes (asks once).</summary>
    public PanelCommand CommitAndPushCommand { get; }

    /// <summary>Pushes (asks first).</summary>
    public PanelCommand PushCommand { get; }

    /// <summary>Pulls (fast-forward only).</summary>
    public PanelCommand PullCommand { get; }

    /// <summary>Fetches every remote (updates ahead/behind).</summary>
    public PanelCommand FetchCommand { get; }

    /// <summary>Creates a pull request (asks first).</summary>
    public PanelCommand CreatePullRequestCommand { get; }

    /// <summary>Opens the folder in Explorer.</summary>
    public PanelCommand OpenInExplorerCommand { get; }

    /// <summary>Opens the folder in VS Code.</summary>
    public PanelCommand OpenInCodeCommand { get; }

    private bool CanCommit => state.IsRepository && !busy && commitMessage.Trim().Length > 0;

    private string? Folder => state.Root ?? workingDirectory;

    /// <summary>Reads the state.</summary>
    public async Task RefreshAsync()
    {
        try
        {
            var loaded = await service.LoadAsync(workingDirectory);
            State = loaded;
            Changes.Clear();
            foreach (var change in loaded.Changes) Changes.Add(change);
            RecentCommits.Clear();
            foreach (var commit in loaded.RecentCommits) RecentCommits.Add(commit);
        }
        catch (WorkspaceException error)
        {
            Show(false, error.Message);
        }
    }

    /// <summary>Commits (and pushes) after a yes.</summary>
    /// <returns>Whether everything asked for succeeded.</returns>
    public async Task<bool> CommitAsync(bool push)
    {
        if (!CanCommit) return false;
        var files = stageAll ? state.Changes.Count : -1;
        var what = files >= 0 ? $"{files} file{(files == 1 ? "" : "s")}" : "the staged changes";
        var text = $"Commit {what} to {state.Branch ?? "the new branch"}{(push ? " and push it" : "")}?";
        if (!await AskAsync(new ConfirmRequestEventArgs(push ? PanelAction.Push : PanelAction.Commit, push ? "Commit and push?" : "Commit?", text,
            push ? "Commit and push" : "Commit", destructive: false))) return false;
        return await RunAsync(async () =>
        {
            var result = await service.CommitAsync(workingDirectory!, commitMessage, stageAll);
            if (result.Ok) CommitMessage = "";
            if (!result.Ok || !push) return result;
            return await service.PushAsync(workingDirectory!);
        });
    }

    /// <summary>Pushes after a yes.</summary>
    public async Task<bool> PushAsync()
    {
        if (!state.IsRepository) return false;
        var target = state.Upstream ?? (state.Remotes.Contains("origin") ? "origin" : state.Remotes.FirstOrDefault() ?? "the remote");
        var count = state.Upstream is null ? "the branch" : $"{state.Ahead} commit{(state.Ahead == 1 ? "" : "s")}";
        if (!await AskAsync(new ConfirmRequestEventArgs(PanelAction.Push, "Push?", $"Push {count} on {state.Branch} to {target}?", "Push", destructive: false)))
            return false;
        return await RunAsync(() => service.PushAsync(workingDirectory!));
    }

    /// <summary>Fetches every remote.</summary>
    public Task<bool> FetchAsync() => RunAsync(() => service.FetchAsync(workingDirectory!));

    /// <summary>Pulls (fast-forward only).</summary>
    public Task<bool> PullAsync() => RunAsync(() => service.PullAsync(workingDirectory!));

    /// <summary>Creates a pull request after a yes.</summary>
    public async Task<bool> CreatePullRequestAsync()
    {
        if (!GhAvailable || !state.IsRepository) return false;
        if (!await AskAsync(new ConfirmRequestEventArgs(PanelAction.CreatePullRequest, "Create pull request?",
            $"Run gh pr create --fill for {state.Branch}? Its title and body come from the commits; gh may push the branch first.", "Create", destructive: false)))
            return false;
        return await RunAsync(() => service.CreatePullRequestAsync(workingDirectory!));
    }

    private void OpenInExplorer()
    {
        if (Folder is { } folder && Directory.Exists(folder)) Start("explorer.exe", folder);
    }

    private void OpenInCode()
    {
        if (CodeExecutable is { } code && Folder is { } folder && Directory.Exists(folder)) Start(code, folder);
    }

    private void Start(string file, string argument)
    {
        try
        {
            var info = new ProcessStartInfo(file) { UseShellExecute = false, WorkingDirectory = argument };
            info.ArgumentList.Add(argument);
            using var _ = Process.Start(info);
        }
        catch (Win32Exception error)
        {
            Show(false, error.Message);
        }
    }

    private async Task<bool> AskAsync(ConfirmRequestEventArgs request) => Confirm is { } confirm && await confirm(request);

    private async Task<bool> RunAsync(Func<Task<GitActionResult>> action)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory)) return false;
        IsBusy = true;
        try
        {
            var result = await action();
            Show(result.Ok, result.Message);
            return result.Ok;
        }
        catch (Exception error) when (error is WorkspaceException or IOException)
        {
            Show(false, error.Message);
            return false;
        }
        finally
        {
            IsBusy = false;
            await RefreshAsync();
        }
    }

    private void Show(bool ok, string text)
    {
        HasError = !ok;
        Message = text;
    }

    private void RefreshCommands()
    {
        foreach (var command in (PanelCommand[])[CommitCommand, CommitAndPushCommand, PushCommand, PullCommand, FetchCommand, CreatePullRequestCommand, OpenInExplorerCommand, OpenInCodeCommand])
            command.Refresh();
    }

    // VS Code's bin\code.cmd is on PATH after a normal install; Code.exe is one folder up. Code.exe is started directly with the folder as
    // one argument, so no batch file parses a path.
    private static string? FindCode()
    {
        if (PanelGit.FindOnPath("code.cmd") is { } script && Path.GetDirectoryName(Path.GetDirectoryName(script)) is { } install)
        {
            foreach (var name in (string[])["Code.exe", "Code - Insiders.exe"])
                if (File.Exists(Path.Join(install, name))) return Path.Join(install, name);
        }
        var local = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Microsoft VS Code", "Code.exe");
        return File.Exists(local) ? local : null;
    }
}
