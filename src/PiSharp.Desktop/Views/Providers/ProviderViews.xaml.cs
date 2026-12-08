// Code-behind for Settings › Custom providers and its overlay dialogs. Keeps API key entry inside PasswordBox and clears it on unload.
using System.Windows;
using System.Windows.Controls;
using PiSharp.Desktop.ViewModels.Providers;
using PiSharp.Desktop.Views.Tasks;

namespace PiSharp.Desktop.Views.Providers;

public partial class CustomProvidersView : UserControl
{
    public CustomProvidersView() => InitializeComponent();

    private void OnMenu(object sender, RoutedEventArgs e) => MenuButton.Open(sender);
}

public partial class CustomProviderEditorDialog : UserControl
{
    public CustomProviderEditorDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => { if (First.IsEnabled) First.Focus(); };
        Unloaded += (_, _) =>
        {
            ApiKeyBox.Clear();
            if (DataContext is CustomProviderEditorViewModel vm) vm.TypedApiKey = "";
        };
    }

    private void OnApiKeyChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is CustomProviderEditorViewModel vm && sender is PasswordBox box && vm.TypedApiKey != box.Password)
            vm.TypedApiKey = box.Password;
    }
}

public partial class CustomProviderImportDialog : UserControl
{
    public CustomProviderImportDialog() => InitializeComponent();
}
