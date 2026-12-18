// Decision 0019 (PiSharp Desktop): the overlays of the main window, as in the mockups: New thread (project, in place or a new git worktree,
// base branch and new branch, provider → model, thinking, first message; POST /v1/desk/threads), Add project (folder, git and AGENTS.md
// checks, display name; POST /v1/desk/projects) and the command palette (Ctrl K: threads, tasks and commands, filtered as you type).
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels;

/// <summary>An overlay: closing it clears the main window's overlay slot.</summary>
public abstract partial class OverlayViewModel : ObservableObject
{
    /// <summary>Set by the main view model.</summary>
    public Action? Close { get; set; }

    [RelayCommand]
    private void Cancel() => Close?.Invoke();
}

/// <summary>New thread.</summary>
public sealed partial class NewThreadViewModel : OverlayViewModel
{
    private readonly AppServices services;
    private readonly Action<DeskThread> created;
    private string preferredThinking;
    private bool clampingThinking;

    public NewThreadViewModel(AppServices services, IReadOnlyList<DeskProject> projects, DeskModelCatalog catalog, DeskProject? project,
        Action<DeskThread> created)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
        this.created = created;
        foreach (var each in projects) Projects.Add(each);
        var prefs = services.Preferences;
        Picker.Load(catalog, prefs.DefaultProvider is { } provider && prefs.DefaultModel is { } model ? new ModelRef(provider, model) : null);
        preferredThinking = prefs.DefaultThinking;
        thinkingChoices = Choices.ThinkingFor(Picker.Model);
        thinking = Choices.ClampThinking(preferredThinking, thinkingChoices);
        Picker.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(ModelPicker.Provider) or nameof(ModelPicker.IsExternalHarness) or nameof(ModelPicker.HasProviders))
            {
                OnPropertyChanged(nameof(IsBuiltInHarness));
                OnPropertyChanged(nameof(IsExternalHarness));
                OnPropertyChanged(nameof(HarnessNote));
                OnPropertyChanged(nameof(Hint));
                StartCommand.NotifyCanExecuteChanged();
            }
            if (args.PropertyName is nameof(ModelPicker.Model) or nameof(ModelPicker.HasThinkingChoices))
            {
                OnPropertyChanged(nameof(ShowThinking));
                SyncThinkingChoices();
            }
        };
        access = Choices.AccessOf(prefs.DefaultAccess);
        useWorktree = prefs.DefaultWorkspace == "worktree";
        SelectedProject = project ?? Projects.FirstOrDefault();
    }

    public ObservableCollection<DeskProject> Projects { get; } = [];
    public ModelPicker Picker { get; } = new();
    /// <summary>Updates the model picker when the catalog refreshes, preserving the selected model and updating its thinking levels.</summary>
    public void RefreshCatalog(DeskModelCatalog catalog)
    {
        Picker.Reload(catalog);
        SyncThinkingChoices();
        OnPropertyChanged(nameof(ShowThinking));
        OnPropertyChanged(nameof(IsBuiltInHarness));
        OnPropertyChanged(nameof(IsExternalHarness));
        OnPropertyChanged(nameof(HarnessNote));
        OnPropertyChanged(nameof(Hint));
        StartCommand.NotifyCanExecuteChanged();
    }

    [ObservableProperty] private IReadOnlyList<Choice> thinkingChoices;
    public IReadOnlyList<Choice> AccessChoices => Choices.Access;
    public bool ShowThinking => Picker.HasThinkingChoices;

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(StartCommand))] private DeskProject? selectedProject;
    [ObservableProperty] private bool useWorktree;
    [ObservableProperty] private string baseBranch = "";
    [ObservableProperty] private string branch = "";
    [ObservableProperty] private Choice thinking;
    [ObservableProperty] private Choice access;
    [ObservableProperty] private bool planMode;
    [ObservableProperty] private string firstMessage = "";
    [ObservableProperty] private string? error;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(StartCommand))] private bool busy;

    public bool IsExternalHarness => Picker.IsExternalHarness;
    public bool IsBuiltInHarness => !Picker.IsExternalHarness;
    public string? HarnessNote => Picker.Provider is { IsExternalHarness: true } ext
        ? $"Runs via {ext.Name} ({ext.Protocol}) using your local CLI login."
        : !Picker.HasProviders ? "No connected providers or harnesses. Add an account or check Settings › Harnesses." : null;
    public bool CanUseWorktree => SelectedProject?.IsGitRepository ?? false;
    public string InPlaceText => SelectedProject?.Branch is { } current
        ? $"Edits land in your working copy on branch {current}."
        : "Edits land in your working copy.";
    public string Hint => Picker.Provider is { IsExternalHarness: true } ext
        ? $"Harness: {ext.Name} ({ext.Protocol}) · Access: {Access.Label}"
        : $"Access: {Access.Label} · Plan mode {(PlanMode ? "on" : "off")}";

    partial void OnSelectedProjectChanged(DeskProject? value)
    {
        OnPropertyChanged(nameof(CanUseWorktree));
        OnPropertyChanged(nameof(InPlaceText));
        if (value is { IsGitRepository: false }) UseWorktree = false;
        BaseBranch = value?.Branch ?? "";
    }

    partial void OnThinkingChanged(Choice value)
    {
        if (!clampingThinking && value is not null) preferredThinking = value.Value;
    }

    private void SyncThinkingChoices()
    {
        var next = Choices.ThinkingFor(Picker.Model);
        var target = Choices.ClampThinking(preferredThinking, next);
        clampingThinking = true;
        try
        {
            ThinkingChoices = next;
            Thinking = target;
        }
        finally { clampingThinking = false; }
    }

    partial void OnAccessChanged(Choice value) => OnPropertyChanged(nameof(Hint));
    partial void OnPlanModeChanged(bool value) => OnPropertyChanged(nameof(Hint));

    partial void OnFirstMessageChanged(string value)
    {
        if (UseWorktree && (Branch.Length == 0 || Branch.StartsWith("desk/", StringComparison.Ordinal))) Branch = Slug(value);
    }

    /// <summary>"desk/add-cron-schedules" from a first message.</summary>
    public static string Slug(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var words = new string([.. text.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : ' ')])
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(5);
        var slug = string.Join('-', words);
        return slug.Length == 0 ? "" : "desk/" + (slug.Length > 40 ? slug[..40].TrimEnd('-') : slug);
    }

    /// <summary>The request the dialog sends.</summary>
    public NewThreadRequest Request() => new()
    {
        ProjectId = SelectedProject?.Id ?? "",
        Harness = Picker.Provider?.IsExternalHarness == true ? Picker.Provider.Harness : null,
        Workspace = UseWorktree && CanUseWorktree ? "worktree" : "in-place",
        BaseBranch = UseWorktree && BaseBranch.Trim().Length > 0 ? BaseBranch.Trim() : null,
        Branch = UseWorktree && Branch.Trim().Length > 0 ? Branch.Trim() : null,
        Model = Picker.Selected,
        ThinkingLevel = ShowThinking ? (Thinking?.Value ?? preferredThinking) : null,
        AccessMode = Access.Value,
        PlanMode = PlanMode ? true : null,
        FirstMessage = FirstMessage.Trim().Length > 0 ? FirstMessage.Trim() : null,
    };

    private bool CanStart() => SelectedProject is not null && Picker.HasProviders && !Busy;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task Start()
    {
        Busy = true;
        Error = null;
        try
        {
            var request = Request();
            // Security review 2026-12-17 (M8): an external harness starts only in a folder the person trusted.
            if (request.Harness is { } harness &&
                !await HarnessTrustPrompt.EnsureAsync(services, request.ProjectId, Picker.Provider?.Name is { Length: > 0 } name ? name : harness).ConfigureAwait(true))
            {
                Error = HarnessTrustPrompt.Declined;
                return;
            }
            var thread = await services.Host.Desk.CreateThreadAsync(request).ConfigureAwait(true);
            Close?.Invoke();
            created(thread);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally { Busy = false; }
    }
}

/// <summary>Add project.</summary>
public sealed partial class AddProjectViewModel : OverlayViewModel
{
    private readonly AppServices services;
    private readonly Action<DeskProject> added;

    public AddProjectViewModel(AppServices services, Action<DeskProject> added)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
        this.added = added;
    }

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(AddCommand))] private string path = "";
    [ObservableProperty] private string name = "";
    [ObservableProperty] private bool exists;
    [ObservableProperty] private bool isGit;
    [ObservableProperty] private string? gitBranch;
    [ObservableProperty] private bool hasAgents;
    [ObservableProperty] private string? error;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(AddCommand))] private bool busy;

    public bool Checked => Path.Trim().Length > 0;

    partial void OnPathChanged(string value)
    {
        var folder = value.Trim();
        Exists = folder.Length > 0 && Directory.Exists(folder);
        var git = Exists ? System.IO.Path.Combine(folder, ".git") : "";
        IsGit = Exists && (Directory.Exists(git) || File.Exists(git));
        GitBranch = IsGit ? ReadBranch(git) : null;
        HasAgents = Exists && (File.Exists(System.IO.Path.Combine(folder, "AGENTS.md")) || File.Exists(System.IO.Path.Combine(folder, "CLAUDE.md")));
        if (Exists && (Name.Length == 0 || Name == previousName)) Name = previousName = new DirectoryInfo(folder).Name;
        OnPropertyChanged(nameof(Checked));
    }

    private string previousName = "";

    private static string? ReadBranch(string git)
    {
        try
        {
            var head = Directory.Exists(git) ? System.IO.Path.Combine(git, "HEAD") : null;
            if (head is null || !File.Exists(head)) return null;
            var text = File.ReadAllText(head).Trim();
            return text.StartsWith("ref: refs/heads/", StringComparison.Ordinal) ? text["ref: refs/heads/".Length..] : null;
        }
        catch (IOException) { return null; }
    }

    [RelayCommand]
    private void Browse()
    {
        if (services.Shell.PickFolder(Path.Length > 0 ? Path : null) is { } folder) Path = folder;
    }

    private bool CanAdd() => Path.Trim().Length > 0 && !Busy;

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private async Task Add()
    {
        Busy = true;
        Error = null;
        try
        {
            var project = await services.Host.Desk.AddProjectAsync(Path.Trim(), Name.Trim()).ConfigureAwait(true);
            Close?.Invoke();
            added(project);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
        finally { Busy = false; }
    }
}

/// <summary>A palette entry.</summary>
public sealed record PaletteItem(string Group, string Glyph, string Label, string Detail, Action Run);

/// <summary>The command palette.</summary>
public sealed partial class CommandPaletteViewModel : OverlayViewModel
{
    private readonly IReadOnlyList<PaletteItem> all;

    public CommandPaletteViewModel(IReadOnlyList<PaletteItem> items)
    {
        all = items;
        Filter();
    }

    public ObservableCollection<PaletteItem> Items { get; } = [];

    [ObservableProperty] private string query = "";
    [ObservableProperty] private PaletteItem? selected;

    partial void OnQueryChanged(string value) => Filter();

    private void Filter()
    {
        var words = Query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Items.Clear();
        foreach (var item in all.Where(item => words.All(word =>
            item.Label.Contains(word, StringComparison.OrdinalIgnoreCase) || item.Detail.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            item.Group.Contains(word, StringComparison.OrdinalIgnoreCase))).Take(40))
            Items.Add(item);
        Selected = Items.FirstOrDefault();
    }

    [RelayCommand]
    private void Move(string direction)
    {
        if (Items.Count == 0) return;
        var at = Selected is null ? -1 : Items.IndexOf(Selected);
        at = direction == "up" ? Math.Max(0, at - 1) : Math.Min(Items.Count - 1, at + 1);
        Selected = Items[at];
    }

    [RelayCommand]
    private void Run(PaletteItem? item)
    {
        var chosen = item ?? Selected;
        if (chosen is null) return;
        Close?.Invoke();
        chosen.Run();
    }
}
