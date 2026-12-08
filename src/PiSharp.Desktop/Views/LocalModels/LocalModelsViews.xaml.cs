// Code-behind for Settings › Local models and its overlay dialogs.
using System.Windows;
using System.Windows.Controls;
using PiSharp.Desktop.Views.Tasks;

namespace PiSharp.Desktop.Views.LocalModels;

public partial class LocalModelsView : UserControl
{
    public LocalModelsView() => InitializeComponent();

    private void OnMenu(object sender, RoutedEventArgs e) => MenuButton.Open(sender);
}

public partial class LocalModelEditorDialog : UserControl
{
    public LocalModelEditorDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => { if (First.IsEnabled) First.Focus(); };
    }
}

public partial class LocalModelLogsDialog : UserControl
{
    public LocalModelLogsDialog() => InitializeComponent();

    private void OnText(object sender, TextChangedEventArgs e) => Scroller.ScrollToEnd();
}
