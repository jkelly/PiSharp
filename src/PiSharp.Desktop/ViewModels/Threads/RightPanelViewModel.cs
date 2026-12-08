// Decision 0019 (PiSharp Desktop): the thread's right panel (Diff, Terminal, Git). The app sets ContentFactory (Services/PanelFactory.cs) to
// create PiSharp.Desktop.Panels' DiffPanel, TerminalPanel and GitPanel for the thread's working folder; without a factory (the tests) each tab
// shows a PanelPlaceholder. The view binds a ContentControl to Content. Each tab's content is made once and disposed when the thread closes.
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PiSharp.Desktop.ViewModels.Threads;

/// <summary>A tab's content when no panel factory is set.</summary>
public sealed record PanelPlaceholder(string Tab, string Title, string Text, string WorkingDirectory);

/// <summary>The right panel of a thread.</summary>
public sealed partial class RightPanelViewModel : ObservableObject, IDisposable
{
    public const string Diff = "diff";
    public const string Terminal = "terminal";
    public const string Git = "git";

    /// <summary>Creates a tab's content for a panel; null shows <see cref="PanelPlaceholder"/>.</summary>
    public static Func<string, RightPanelViewModel, object?>? ContentFactory { get; set; }

    private readonly Dictionary<string, object> created = new(StringComparer.Ordinal);
    private readonly bool isRemote;
    private readonly string? remoteHostName;

    public RightPanelViewModel(string workingDirectory, string? baseBranch = null, bool isRemote = false, string? remoteHostName = null)
    {
        WorkingDirectory = workingDirectory;
        BaseBranch = baseBranch;
        this.isRemote = isRemote;
        this.remoteHostName = remoteHostName;
        content = Create(Diff);
    }

    public string WorkingDirectory { get; }
    public bool IsRemote => isRemote;
    /// <summary>The branch a worktree thread started from: the diff compares against it.</summary>
    public string? BaseBranch { get; }

    [ObservableProperty] private bool isOpen = true;
    [ObservableProperty] private bool isWide;
    [ObservableProperty] private string selectedTab = Diff;
    [ObservableProperty] private object? content;
    /// <summary>The Diff tab's badge: changed files.</summary>
    [ObservableProperty] private int diffCount;

    partial void OnSelectedTabChanged(string value) => Content = Create(value);

    [RelayCommand] private void Select(string tab) => SelectedTab = tab;
    [RelayCommand] private void Toggle() => IsOpen = !IsOpen;
    [RelayCommand] private void ToggleWide() => IsWide = !IsWide;

    private object Create(string tab)
    {
        if (created.TryGetValue(tab, out var existing)) return existing;
        object made;
        if (isRemote)
        {
            var hostLabel = string.IsNullOrWhiteSpace(remoteHostName) ? "remote host" : remoteHostName;
            made = new PanelPlaceholder(tab, $"Remote workspace ({hostLabel})",
                "Local Diff, Terminal, and Git panels are disabled while viewing a remote host. Transcript, composer, approvals, and Agent Tasks remain live.",
                WorkingDirectory);
        }
        else
        {
            made = ContentFactory?.Invoke(tab, this) ?? tab switch
            {
                Terminal => new PanelPlaceholder(tab, "Terminal", "Terminal tabs in the thread's working folder will show here. Agent commands show in the transcript.", WorkingDirectory),
                Git => new PanelPlaceholder(tab, "Git", "Commit, push, pull request, merge or discard the worktree will show here.", WorkingDirectory),
                _ => new PanelPlaceholder(tab, "Diff", "The changes in the thread's working folder will show here, unified or split.", WorkingDirectory),
            };
        }
        created[tab] = made;
        return made;
    }

    /// <summary>Disposes the panels (the terminal's shells and WebView2).</summary>
    public void Dispose()
    {
        foreach (var made in created.Values) (made as IDisposable)?.Dispose();
        created.Clear();
    }
}
