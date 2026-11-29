// Decision 0019 (PiSharp Desktop): the thread view's keyboard and scrolling. Enter sends (steers while running), Shift+Enter is a new line,
// Alt+Enter queues, Shift+Tab toggles plan mode; the transcript follows new rows while it is scrolled to the bottom.
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PiSharp.Desktop.ViewModels.Threads;

namespace PiSharp.Desktop.Views;

public partial class ThreadView : UserControl
{
    private ThreadViewModel? bound;
    private bool follow = true;

    public ThreadView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Bind();
        Scroller.ScrollChanged += (_, e) =>
        {
            if (e.ExtentHeightChange == 0) follow = Scroller.VerticalOffset >= Scroller.ScrollableHeight - 24;
            else if (follow) Scroller.ScrollToEnd();
        };
        Loaded += (_, _) =>
        {
            Scroller.ScrollToEnd();
            Input.Focus();
        };
    }

    private void Bind()
    {
        if (bound is not null) bound.Rows.CollectionChanged -= OnRows;
        bound = DataContext as ThreadViewModel;
        if (bound is not null) bound.Rows.CollectionChanged += OnRows;
        follow = true;
    }

    private void OnRows(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (follow) Dispatcher.BeginInvoke(() => Scroller.ScrollToEnd(), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnComposerKey(object sender, KeyEventArgs e)
    {
        if (bound is null) return;
        var composer = bound.Composer;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Enter)
        {
            var mods = Keyboard.Modifiers;
            if (mods.HasFlag(ModifierKeys.Shift)) return;
            e.Handled = true;
            if (mods.HasFlag(ModifierKeys.Alt)) composer.QueueMessageCommand.Execute(null);
            else if (composer.SendCommand.CanExecute(null)) composer.SendCommand.Execute(null);
            follow = true;
        }
        else if (key == Key.Tab && Keyboard.Modifiers == ModifierKeys.Shift)
        {
            e.Handled = true;
            composer.TogglePlanCommand.Execute(null);
        }
    }

    private void OnRenameKey(object sender, KeyEventArgs e)
    {
        if (bound is null) return;
        if (e.Key == Key.Enter) bound.CommitRenameCommand.Execute(null);
        else if (e.Key == Key.Escape)
        {
            bound.CancelRenameCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnRenameVisible(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (RenameBox.IsVisible)
            Dispatcher.BeginInvoke(() =>
            {
                RenameBox.Focus();
                RenameBox.SelectAll();
            });
    }

    private void CloseMenu(object sender, RoutedEventArgs e) => MenuToggle.IsChecked = false;

    private void OnMenuClosed(object? sender, EventArgs e) => MenuToggle.IsChecked = false;
}
