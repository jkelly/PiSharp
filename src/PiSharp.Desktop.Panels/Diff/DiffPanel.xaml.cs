// Decision 0019 (P7): the Diff tab. The host sets WorkingDirectory (and BaseBranch for a worktree thread); the panel loads when it is
// shown, on Refresh, and after the working tree changes (a DebouncedWatcher, RefreshDelay of quiet). Revert raises ConfirmRequested first.
// The selected file is drawn in AvalonEdit: one editor for the unified view, two with linked scrolling for the side-by-side view.
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using PiSharp.Desktop.Panels.Common;

namespace PiSharp.Desktop.Panels.Diff;

/// <summary>The diff panel.</summary>
public partial class DiffPanel : UserControl
{
    /// <summary>The folder whose repository is shown.</summary>
    public static readonly DependencyProperty WorkingDirectoryProperty = DependencyProperty.Register(nameof(WorkingDirectory), typeof(string), typeof(DiffPanel),
        new PropertyMetadata(null, (owner, e) => ((DiffPanel)owner).OnWorkingDirectoryChanged((string?)e.NewValue)));

    /// <summary>A base branch to offer and select (a worktree thread's base), or null.</summary>
    public static readonly DependencyProperty BaseBranchProperty = DependencyProperty.Register(nameof(BaseBranch), typeof(string), typeof(DiffPanel),
        new PropertyMetadata(null, (owner, e) => ((DiffPanel)owner).Model.BaseBranch = (string?)e.NewValue));

    /// <summary>Unified or side by side.</summary>
    public static readonly DependencyProperty ViewModeProperty = DependencyProperty.Register(nameof(ViewMode), typeof(DiffViewMode), typeof(DiffPanel),
        new FrameworkPropertyMetadata(DiffViewMode.Unified, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (owner, e) => ((DiffPanel)owner).Model.ViewMode = (DiffViewMode)e.NewValue));

    /// <summary>Refresh when files change (default true).</summary>
    public static readonly DependencyProperty AutoRefreshProperty = DependencyProperty.Register(nameof(AutoRefresh), typeof(bool), typeof(DiffPanel),
        new PropertyMetadata(true, (owner, _) => ((DiffPanel)owner).Watch()));

    /// <summary>The quiet time after a file change before the panel reloads (default 500 ms).</summary>
    public static readonly DependencyProperty RefreshDelayProperty = DependencyProperty.Register(nameof(RefreshDelay), typeof(TimeSpan), typeof(DiffPanel),
        new PropertyMetadata(TimeSpan.FromMilliseconds(500), (owner, _) => ((DiffPanel)owner).Watch()));

    private static readonly DependencyPropertyKey FileCountKey = DependencyProperty.RegisterReadOnly(nameof(FileCount), typeof(int), typeof(DiffPanel), new PropertyMetadata(0));

    /// <summary>How many files changed (for the tab's count badge).</summary>
    public static readonly DependencyProperty FileCountProperty = FileCountKey.DependencyProperty;

    private DebouncedWatcher? watcher;
    private bool linking;

    /// <summary>A panel on <see cref="Git.PanelGit.Default"/>.</summary>
    public DiffPanel() : this(new DiffPanelViewModel()) { }

    /// <summary>A panel on <paramref name="model"/>.</summary>
    public DiffPanel(DiffPanelViewModel model)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        Model.Confirm = request => PanelConfirm.AskAsync(this, ConfirmRequested, request);
        Model.PropertyChanged += OnModelChanged;
        Model.Loaded += (_, _) =>
        {
            SetValue(FileCountKey, Model.FileCount);
            ChangesLoaded?.Invoke(this, EventArgs.Empty);
        };
        InitializeComponent();
        DataContext = Model;
        LeftEditor.TextArea.TextView.ScrollOffsetChanged += (_, _) => Link(LeftEditor, RightEditor);
        RightEditor.TextArea.TextView.ScrollOffsetChanged += (_, _) => Link(RightEditor, LeftEditor);
        Loaded += (_, _) =>
        {
            Watch();
            _ = Model.RefreshAsync();
        };
        Unloaded += (_, _) => StopWatching();
        Render();
    }

    /// <summary>Raised before a revert; set <see cref="ConfirmRequestEventArgs.Confirmed"/> or call Respond. Unanswered: a MessageBox asks.</summary>
    public event EventHandler<ConfirmRequestEventArgs>? ConfirmRequested;

    /// <summary>Raised after each load (see <see cref="FileCount"/> and <see cref="Model"/>).</summary>
    public event EventHandler? ChangesLoaded;

    /// <summary>The view model.</summary>
    public DiffPanelViewModel Model { get; }

    /// <summary>The folder whose repository is shown.</summary>
    public string? WorkingDirectory { get => (string?)GetValue(WorkingDirectoryProperty); set => SetValue(WorkingDirectoryProperty, value); }

    /// <summary>A base branch to offer and select, or null.</summary>
    public string? BaseBranch { get => (string?)GetValue(BaseBranchProperty); set => SetValue(BaseBranchProperty, value); }

    /// <summary>Unified or side by side.</summary>
    public DiffViewMode ViewMode { get => (DiffViewMode)GetValue(ViewModeProperty); set => SetValue(ViewModeProperty, value); }

    /// <summary>Refresh when files change.</summary>
    public bool AutoRefresh { get => (bool)GetValue(AutoRefreshProperty); set => SetValue(AutoRefreshProperty, value); }

    /// <summary>The quiet time before an automatic reload.</summary>
    public TimeSpan RefreshDelay { get => (TimeSpan)GetValue(RefreshDelayProperty); set => SetValue(RefreshDelayProperty, value); }

    /// <summary>How many files changed.</summary>
    public int FileCount => (int)GetValue(FileCountProperty);

    /// <summary>Loads the changes again.</summary>
    public Task RefreshAsync() => Model.RefreshAsync();

    private void OnWorkingDirectoryChanged(string? value)
    {
        Model.WorkingDirectory = value;
        Watch();
        if (IsLoaded) _ = Model.RefreshAsync();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DiffPanelViewModel.SelectedBase):
                if (IsLoaded) _ = Model.RefreshAsync();
                break;
            case nameof(DiffPanelViewModel.SelectedFile):
                Render();
                break;
            case nameof(DiffPanelViewModel.ViewMode):
                ViewMode = Model.ViewMode;
                UnifiedOption.IsChecked = Model.ViewMode == DiffViewMode.Unified;
                SplitOption.IsChecked = Model.ViewMode == DiffViewMode.SideBySide;
                Render();
                break;
            case nameof(DiffPanelViewModel.Snapshot):
                if (Model.SelectedFile is null) Render();
                break;
        }
    }

    private void OnModeChecked(object sender, RoutedEventArgs e)
    {
        if (Model is null) return; // during InitializeComponent
        Model.ViewMode = ReferenceEquals(sender, SplitOption) ? DiffViewMode.SideBySide : DiffViewMode.Unified;
    }

    private void OnTreeSelection(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is FileTreeNode { File: { } file }) Model.SelectedFile = file;
    }

    private void Render()
    {
        if (UnifiedEditor is null) return;
        var file = Model.SelectedFile;
        var split = Model.ViewMode == DiffViewMode.SideBySide;
        string? note = file switch
        {
            null => Model.IsRepository ? "No changes." : Model.Message ?? "Not a git repository.",
            { Binary: true } => "Binary file: no text diff.",
            { Diff.Hunks.Count: 0 } => "Only the file mode changed.",
            _ => null,
        };
        Placeholder.Text = note ?? "";
        Placeholder.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
        UnifiedEditor.Visibility = note is null && !split ? Visibility.Visible : Visibility.Collapsed;
        SplitView.Visibility = note is null && split ? Visibility.Visible : Visibility.Collapsed;
        if (note is not null || file is null)
        {
            UnifiedEditor.Show([]);
            LeftEditor.Show([]);
            RightEditor.Show([]);
            return;
        }
        if (split)
        {
            var rows = DiffRows.SideBySide(file.Diff);
            LeftEditor.Show(DiffLinesEditor.FromSide(rows, left: true));
            RightEditor.Show(DiffLinesEditor.FromSide(rows, left: false));
        }
        else UnifiedEditor.Show(DiffLinesEditor.FromUnified(DiffRows.Unified(file.Diff)));
    }

    // Side by side: both sides scroll together (rows are paired one to one).
    private void Link(DiffLinesEditor from, DiffLinesEditor to)
    {
        if (linking) return;
        linking = true;
        try
        {
            to.ScrollToVerticalOffset(from.VerticalOffset);
            to.ScrollToHorizontalOffset(from.HorizontalOffset);
        }
        finally
        {
            linking = false;
        }
    }

    private void Watch()
    {
        StopWatching();
        if (!IsLoaded || !AutoRefresh || WorkingDirectory is not { Length: > 0 } folder || !Directory.Exists(folder)) return;
        try
        {
            watcher = new DebouncedWatcher(folder, RefreshDelay);
            watcher.Changed += (_, _) => Dispatcher.BeginInvoke(() => Model.RefreshAsync());
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        {
            watcher = null; // refresh on demand still works
        }
    }

    private void StopWatching()
    {
        watcher?.Dispose();
        watcher = null;
    }
}
