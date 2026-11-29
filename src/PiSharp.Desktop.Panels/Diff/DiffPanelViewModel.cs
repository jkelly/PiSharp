// Decision 0019 (P7): the diff panel's state, free of WPF controls so tests drive it directly. A refresh that is asked for while one runs
// is folded into one more run after it. The selected file is kept across refreshes by path. Revert asks first (Confirm); stage does not
// (it only moves a change into the index, and Unstage takes it back).
using System.Collections.ObjectModel;
using PiSharp.Desktop.Panels.Common;
using PiSharp.WebAgent.AgentCompare.Workspaces;

namespace PiSharp.Desktop.Panels.Diff;

/// <summary>Unified or side by side.</summary>
public enum DiffViewMode
{
    /// <summary>One column with old and new line numbers.</summary>
    Unified,

    /// <summary>Old on the left, new on the right.</summary>
    SideBySide,
}

/// <summary>The diff panel's view model.</summary>
public sealed class DiffPanelViewModel : Observable
{
    private readonly DiffService service;
    private string? workingDirectory;
    private string? baseBranch;
    private DiffBase selectedBase = DiffBase.Head;
    private DiffSnapshot snapshot = DiffSnapshot.NotARepository(DiffBase.Head);
    private ChangedFile? selectedFile;
    private DiffViewMode viewMode;
    private bool busy;
    private string? message;
    private Task? running;
    private bool again;

    /// <summary>A view model on <paramref name="service"/>.</summary>
    public DiffPanelViewModel(DiffService service)
    {
        this.service = service;
        Bases.Add(DiffBase.Head);
        Bases.Add(DiffBase.Index);
        RefreshCommand = new PanelCommand(_ => RefreshAsync());
        RevertAllCommand = new PanelCommand(_ => RevertAllAsync(), _ => snapshot.Files.Count > 0);
        RevertCommand = new PanelCommand(file => file is ChangedFile changed ? RevertAsync(changed) : Task.CompletedTask, file => file is ChangedFile);
        StageCommand = new PanelCommand(file => file is ChangedFile changed ? StageAsync(changed) : Task.CompletedTask, file => file is ChangedFile { Staged: false });
        UnstageCommand = new PanelCommand(file => file is ChangedFile changed ? UnstageAsync(changed) : Task.CompletedTask,
            file => file is ChangedFile { Staged: true } or ChangedFile { PartlyStaged: true });
    }

    /// <summary>A view model on <see cref="Git.PanelGit.Default"/>.</summary>
    public DiffPanelViewModel() : this(new DiffService()) { }

    /// <summary>Asks before a revert; the control sets it. Null answers no.</summary>
    public ConfirmAsync? Confirm { get; set; }

    /// <summary>The folder whose repository is shown.</summary>
    public string? WorkingDirectory
    {
        get => workingDirectory;
        set => Set(ref workingDirectory, value);
    }

    /// <summary>A base branch to offer (a worktree's branch point), or null.</summary>
    public string? BaseBranch
    {
        get => baseBranch;
        set
        {
            if (!Set(ref baseBranch, string.IsNullOrWhiteSpace(value) ? null : value.Trim())) return;
            foreach (var old in Bases.Where(item => item.Kind == DiffBaseKind.Branch).ToList()) Bases.Remove(old);
            if (baseBranch is not null)
            {
                var branch = DiffBase.Branch(baseBranch);
                Bases.Add(branch);
                SelectedBase = branch;
            }
            else if (selectedBase.Kind == DiffBaseKind.Branch) SelectedBase = DiffBase.Head;
        }
    }

    /// <summary>The bases the selector offers.</summary>
    public ObservableCollection<DiffBase> Bases { get; } = [];

    /// <summary>The selected base.</summary>
    public DiffBase SelectedBase
    {
        get => selectedBase;
        set => Set(ref selectedBase, value ?? DiffBase.Head);
    }

    /// <summary>The last load.</summary>
    public DiffSnapshot Snapshot
    {
        get => snapshot;
        private set
        {
            if (!Set(ref snapshot, value)) return;
            Raise(nameof(Files));
            Raise(nameof(FileCount));
            Raise(nameof(Summary));
            Raise(nameof(IsRepository));
        }
    }

    /// <summary>The changed files.</summary>
    public IReadOnlyList<ChangedFile> Files => snapshot.Files;

    /// <summary>The changed-file tree's top rows.</summary>
    public ObservableCollection<FileTreeNode> Tree { get; } = [];

    /// <summary>How many files changed.</summary>
    public int FileCount => snapshot.Files.Count;

    /// <summary>"3 files · +86 −12".</summary>
    public string Summary => WorkspaceText.Summary(snapshot.Files.Count, snapshot.Added, snapshot.Removed);

    /// <summary>Whether the folder is in a repository.</summary>
    public bool IsRepository => snapshot.IsRepository;

    /// <summary>The file shown.</summary>
    public ChangedFile? SelectedFile
    {
        get => selectedFile;
        set
        {
            if (!Set(ref selectedFile, value)) return;
            StageCommand.Refresh();
            UnstageCommand.Refresh();
            RevertCommand.Refresh();
        }
    }

    /// <summary>Unified or side by side.</summary>
    public DiffViewMode ViewMode
    {
        get => viewMode;
        set => Set(ref viewMode, value);
    }

    /// <summary>A load or an action is running.</summary>
    public bool IsBusy
    {
        get => busy;
        private set => Set(ref busy, value);
    }

    /// <summary>The last error, or a note ("Not a git repository."); null when there is nothing to say.</summary>
    public string? Message
    {
        get => message;
        private set => Set(ref message, value);
    }

    /// <summary>Raised after each load.</summary>
    public event EventHandler? Loaded;

    /// <summary>Reloads.</summary>
    public PanelCommand RefreshCommand { get; }

    /// <summary>Reverts every listed file (asks first).</summary>
    public PanelCommand RevertAllCommand { get; }

    /// <summary>Reverts the file given as the parameter (asks first).</summary>
    public PanelCommand RevertCommand { get; }

    /// <summary>Stages the file given as the parameter.</summary>
    public PanelCommand StageCommand { get; }

    /// <summary>Unstages the file given as the parameter.</summary>
    public PanelCommand UnstageCommand { get; }

    /// <summary>Loads the changes again. A call while a load runs makes one more load after it.</summary>
    public Task RefreshAsync()
    {
        if (running is { IsCompleted: false })
        {
            again = true;
            return running;
        }
        return running = LoopAsync();

        async Task LoopAsync()
        {
            do
            {
                again = false;
                await LoadOnceAsync();
            }
            while (again);
        }
    }

    /// <summary>Discards <paramref name="file"/>'s changes after a yes.</summary>
    /// <returns>Whether it was reverted.</returns>
    public async Task<bool> RevertAsync(ChangedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var what = selectedBase.Kind == DiffBaseKind.Index ? "unstaged changes to" : "uncommitted changes to";
        var detail = file.Untracked || (file.Change == WorkspaceFileChange.Added && selectedBase.Kind != DiffBaseKind.Index)
            ? $"{file.Path} is new, so it will be deleted."
            : $"This discards the {what} {file.Path}.";
        if (selectedBase.Kind == DiffBaseKind.Branch) detail += " Commits on the branch are kept.";
        if (!await AskAsync(new ConfirmRequestEventArgs(PanelAction.RevertFile, "Revert file?", detail + " This can't be undone.", "Revert", destructive: true)))
            return false;
        return await RunAsync(() => service.RevertAsync(workingDirectory!, file.Path, selectedBase));
    }

    /// <summary>Discards every listed file's changes after one yes.</summary>
    public async Task<bool> RevertAllAsync()
    {
        var files = snapshot.Files;
        if (files.Count == 0) return false;
        var detail = $"This discards the {(selectedBase.Kind == DiffBaseKind.Index ? "unstaged" : "uncommitted")} changes to {files.Count} file{(files.Count == 1 ? "" : "s")}" +
            " and deletes the new ones. This can't be undone.";
        if (!await AskAsync(new ConfirmRequestEventArgs(PanelAction.RevertAll, "Revert all changes?", detail, "Revert all", destructive: true))) return false;
        return await RunAsync(async () =>
        {
            foreach (var file in files) await service.RevertAsync(workingDirectory!, file.Path, selectedBase);
        });
    }

    /// <summary>Stages <paramref name="file"/> (accept).</summary>
    public Task<bool> StageAsync(ChangedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return RunAsync(() => service.StageAsync(workingDirectory!, file.Path));
    }

    /// <summary>Unstages <paramref name="file"/>.</summary>
    public Task<bool> UnstageAsync(ChangedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return RunAsync(() => service.UnstageAsync(workingDirectory!, file.Path));
    }

    private async Task<bool> AskAsync(ConfirmRequestEventArgs request) => Confirm is { } confirm && await confirm(request);

    private async Task<bool> RunAsync(Func<Task> action)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory)) return false;
        IsBusy = true;
        try
        {
            await action();
            Message = null;
            return true;
        }
        catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException)
        {
            Message = error.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
            await RefreshAsync();
        }
    }

    private async Task LoadOnceAsync()
    {
        IsBusy = true;
        try
        {
            var loaded = await service.LoadAsync(workingDirectory, selectedBase);
            Snapshot = loaded;
            var keep = selectedFile?.Path;
            Tree.Clear();
            foreach (var node in FileTreeNode.Build(loaded.Files)) Tree.Add(node);
            SelectedFile = loaded.Files.FirstOrDefault(file => file.Path == keep) ?? loaded.Files.FirstOrDefault();
            Message = loaded.IsRepository ? null : "Not a git repository.";
        }
        catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException)
        {
            Message = error.Message;
        }
        finally
        {
            IsBusy = false;
            RevertAllCommand.Refresh();
            Loaded?.Invoke(this, EventArgs.Empty);
        }
    }
}
