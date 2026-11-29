// Decision 0019 (PiSharp Desktop): code-behind of the Tasks, Runs and Inbox lists: each loads when it is shown.
using System.Windows.Controls;
using PiSharp.Desktop.ViewModels.Tasks;

namespace PiSharp.Desktop.Views.Tasks;

public partial class TasksView : UserControl
{
    public TasksView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => _ = (DataContext as TasksViewModel)?.LoadAsync();
    }
}

public partial class RunsView : UserControl
{
    public RunsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => _ = (DataContext as RunsViewModel)?.LoadAsync();
    }
}

public partial class InboxView : UserControl
{
    public InboxView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => _ = (DataContext as InboxViewModel)?.LoadAsync();
    }
}
