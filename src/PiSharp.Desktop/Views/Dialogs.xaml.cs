// Decision 0019 (PiSharp Desktop): code-behind of the overlays and the simple pages: focus on open, and the palette's keys.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PiSharp.Desktop.ViewModels;

namespace PiSharp.Desktop.Views;

public partial class NewThreadDialog : UserControl
{
    public NewThreadDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => First.Focus();
    }
}

public partial class AddProjectDialog : UserControl
{
    public AddProjectDialog() => InitializeComponent();
}

public partial class WelcomeView : UserControl
{
    public WelcomeView() => InitializeComponent();
}

public partial class PaletteView : UserControl
{
    public PaletteView()
    {
        InitializeComponent();
        Loaded += (_, _) => Query.Focus();
    }

    private CommandPaletteViewModel? Palette => DataContext as CommandPaletteViewModel;

    private void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                Palette?.MoveCommand.Execute("down");
                List.ScrollIntoView(List.SelectedItem);
                e.Handled = true;
                break;
            case Key.Up:
                Palette?.MoveCommand.Execute("up");
                List.ScrollIntoView(List.SelectedItem);
                e.Handled = true;
                break;
            case Key.Enter:
                Palette?.RunCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void OnClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(List, source) is ListBoxItem { DataContext: PaletteItem item })
            Palette?.RunCommand.Execute(item);
    }
}
