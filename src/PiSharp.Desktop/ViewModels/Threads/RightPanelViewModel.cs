// Decision 0019 (PiSharp Desktop): the slot for the thread's right panel (Diff, Terminal, Git). PiSharp.Desktop.Panels, built separately,
// provides DiffPanel, TerminalPanel and GitPanel UserControls that take a working directory; the app sets ContentFactory to create them
// and shows the placeholder below until then. The view binds a ContentControl to Content, so the panels drop in without a view change.
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PiSharp.Desktop.ViewModels.Threads;

/// <summary>The panel shown before PiSharp.Desktop.Panels is wired in.</summary>
public sealed record PanelPlaceholder(string Tab, string Title, string Text, string WorkingDirectory);

/// <summary>The right panel of a thread.</summary>
public sealed partial class RightPanelViewModel : ObservableObject
{
    public const string Diff = "diff";
    public const string Terminal = "terminal";
    public const string Git = "git";

    /// <summary>Creates a panel's content for a tab and a working directory; null shows <see cref="PanelPlaceholder"/>.</summary>
    public static Func<string, string, object?>? ContentFactory { get; set; }

    private readonly Dictionary<string, object> created = new(StringComparer.Ordinal);

    public RightPanelViewModel(string workingDirectory)
    {
        WorkingDirectory = workingDirectory;
        content = Create(Diff);
    }

    public string WorkingDirectory { get; }

    [ObservableProperty] private bool isOpen = true;
    [ObservableProperty] private bool isWide;
    [ObservableProperty] private string selectedTab = Diff;
    [ObservableProperty] private object? content;

    partial void OnSelectedTabChanged(string value) => Content = Create(value);

    [RelayCommand] private void Select(string tab) => SelectedTab = tab;
    [RelayCommand] private void Toggle() => IsOpen = !IsOpen;
    [RelayCommand] private void ToggleWide() => IsWide = !IsWide;

    private object Create(string tab)
    {
        if (created.TryGetValue(tab, out var existing)) return existing;
        var made = ContentFactory?.Invoke(tab, WorkingDirectory) ?? tab switch
        {
            Terminal => new PanelPlaceholder(tab, "Terminal", "Terminal tabs in the thread's working folder will show here. Agent commands show in the transcript.", WorkingDirectory),
            Git => new PanelPlaceholder(tab, "Git", "Commit, push, pull request, merge or discard the worktree will show here.", WorkingDirectory),
            _ => new PanelPlaceholder(tab, "Diff", "The changes in the thread's working folder will show here, unified or split.", WorkingDirectory),
        };
        created[tab] = made;
        return made;
    }
}
