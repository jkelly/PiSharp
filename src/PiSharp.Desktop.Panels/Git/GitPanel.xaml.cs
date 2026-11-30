// Decision 0019 (P7): the Git tab. The host sets WorkingDirectory; the panel reads the repository when it is shown, on Refresh, after each
// command and after the working tree or refs change (DebouncedWatcher). Commit, push and create PR raise ConfirmRequested first.
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using PiSharp.Desktop.Panels.Common;
using PiSharp.Desktop.Panels.Themes;

namespace PiSharp.Desktop.Panels.Git;

/// <summary>The git panel.</summary>
public partial class GitPanel : UserControl
{
    /// <summary>The folder whose repository is shown.</summary>
    public static readonly DependencyProperty WorkingDirectoryProperty = DependencyProperty.Register(nameof(WorkingDirectory), typeof(string), typeof(GitPanel),
        new PropertyMetadata(null, (owner, e) => ((GitPanel)owner).OnWorkingDirectoryChanged((string?)e.NewValue)));

    /// <summary>Refresh when files or refs change (default true).</summary>
    public static readonly DependencyProperty AutoRefreshProperty = DependencyProperty.Register(nameof(AutoRefresh), typeof(bool), typeof(GitPanel),
        new PropertyMetadata(true, (owner, _) => ((GitPanel)owner).Watch()));

    /// <summary>The quiet time after a change before the panel reloads (default 800 ms).</summary>
    public static readonly DependencyProperty RefreshDelayProperty = DependencyProperty.Register(nameof(RefreshDelay), typeof(TimeSpan), typeof(GitPanel),
        new PropertyMetadata(TimeSpan.FromMilliseconds(800), (owner, _) => ((GitPanel)owner).Watch()));

    private DebouncedWatcher? watcher;

    /// <summary>A panel on <see cref="PanelGit.Default"/>.</summary>
    public GitPanel() : this(new GitPanelViewModel()) { }

    /// <summary>A panel on <paramref name="model"/>.</summary>
    public GitPanel(GitPanelViewModel model)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        Model.Confirm = request => PanelConfirm.AskAsync(this, ConfirmRequested, request);
        Model.PropertyChanged += OnModelChanged;
        InitializeComponent();
        DataContext = Model;
        Loaded += (_, _) =>
        {
            Watch();
            _ = Model.RefreshAsync();
        };
        Unloaded += (_, _) => StopWatching();
        ShowMessageColour();
    }

    /// <summary>Raised before commit, push and create PR; set <see cref="ConfirmRequestEventArgs.Confirmed"/> or call Respond.
    /// Unanswered: a MessageBox asks.</summary>
    public event EventHandler<ConfirmRequestEventArgs>? ConfirmRequested;

    /// <summary>The view model.</summary>
    public GitPanelViewModel Model { get; }

    /// <summary>The folder whose repository is shown.</summary>
    public string? WorkingDirectory { get => (string?)GetValue(WorkingDirectoryProperty); set => SetValue(WorkingDirectoryProperty, value); }

    /// <summary>Refresh when files or refs change.</summary>
    public bool AutoRefresh { get => (bool)GetValue(AutoRefreshProperty); set => SetValue(AutoRefreshProperty, value); }

    /// <summary>The quiet time before an automatic reload.</summary>
    public TimeSpan RefreshDelay { get => (TimeSpan)GetValue(RefreshDelayProperty); set => SetValue(RefreshDelayProperty, value); }

    /// <summary>Reads the repository again.</summary>
    public Task RefreshAsync() => Model.RefreshAsync();

    private void OnWorkingDirectoryChanged(string? value)
    {
        Model.WorkingDirectory = value;
        Watch();
        if (IsLoaded) _ = Model.RefreshAsync();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GitPanelViewModel.HasError)) ShowMessageColour();
    }

    private void ShowMessageColour() =>
        MessageText.SetResourceReference(TextBlock.ForegroundProperty, Model.HasError ? PanelBrushes.Danger : PanelBrushes.Ok);

    private void Watch()
    {
        StopWatching();
        if (!IsLoaded || !AutoRefresh || WorkingDirectory is not { Length: > 0 } folder || !Directory.Exists(folder)) return;
        try
        {
            watcher = new DebouncedWatcher(folder, RefreshDelay);
            watcher.Changed += (_, _) => Dispatcher.BeginInvoke(() => { if (!Model.IsBusy) _ = Model.RefreshAsync(); });
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        {
            watcher = null;
        }
    }

    private void StopWatching()
    {
        watcher?.Dispose();
        watcher = null;
    }
}
