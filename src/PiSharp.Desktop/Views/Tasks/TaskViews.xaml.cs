// Decision 0019 (PiSharp Desktop): code-behind of the Tasks, task editor, Runs and Inbox views. The main window loads each page when it
// navigates; the views only open a row's "…" menu on a left click and add a glob or a rule on Enter.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace PiSharp.Desktop.Views.Tasks;

/// <summary>Opens a button's context menu under it on a left click.</summary>
internal static class MenuButton
{
    public static void Open(object sender)
    {
        if (sender is not FrameworkElement { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.DataContext = button.DataContext;
        menu.IsOpen = true;
    }
}

public partial class TasksView : UserControl
{
    public TasksView() => InitializeComponent();

    private void OnMenu(object sender, RoutedEventArgs e) => MenuButton.Open(sender);
}

public partial class TaskEditorView : UserControl
{
    public TaskEditorView() => InitializeComponent();

    private void OnEnterRunsCommand(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not FrameworkElement { Tag: ICommand command }) return;
        if (command.CanExecute(null)) command.Execute(null);
        e.Handled = true;
    }
}

public partial class RunsView : UserControl
{
    public RunsView() => InitializeComponent();
}

public partial class InboxView : UserControl
{
    public InboxView() => InitializeComponent();
}
