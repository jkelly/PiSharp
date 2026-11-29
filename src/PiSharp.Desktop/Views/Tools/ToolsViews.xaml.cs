// Decision 0020 (PiSharp Desktop tools): code-behind of Settings › Tools & MCP and its dialogs. The views only open a "…" or policy menu on a
// left click, move a secret between its password box and its row, focus the first field and keep the log scrolled to its end. Nothing here
// opens Explorer or a process: the skill folder opens only through its button's command.
using System.Windows;
using System.Windows.Controls;
using PiSharp.Desktop.ViewModels.Tools;
using PiSharp.Desktop.Views.Tasks;

namespace PiSharp.Desktop.Views.Tools;

public partial class ToolsSettingsView : UserControl
{
    public ToolsSettingsView() => InitializeComponent();

    private void OnMenu(object sender, RoutedEventArgs e) => MenuButton.Open(sender);
}

public partial class McpServerDialog : UserControl
{
    public McpServerDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => { if (First.IsEnabled) First.Focus(); };
    }

    /// <summary>The typed secret goes to its row; it is sent to the host once, on Save.</summary>
    private void OnSecretChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox { DataContext: McpValueRow row } box && row.Value != box.Password) row.Value = box.Password;
    }

    /// <summary>A value typed before the Secret toggle was turned on moves into the password box.</summary>
    private void OnSecretVisible(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is PasswordBox { DataContext: McpValueRow row } box && box.Password != row.Value) box.Password = row.Value;
    }
}

public partial class McpImportDialog : UserControl
{
    public McpImportDialog() => InitializeComponent();
}

public partial class McpLogsDialog : UserControl
{
    public McpLogsDialog() => InitializeComponent();

    private void OnText(object sender, TextChangedEventArgs e) => Scroller.ScrollToEnd();
}
