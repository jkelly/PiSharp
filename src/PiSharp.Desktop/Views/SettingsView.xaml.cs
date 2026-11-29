// Decision 0019 (PiSharp Desktop): Settings code-behind. The API key goes from the PasswordBox straight to the host and is cleared; it is
// never bound, logged or kept.
using System.Windows;
using System.Windows.Controls;
using PiSharp.Desktop.ViewModels;

namespace PiSharp.Desktop.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => _ = Settings?.LoadAsync();
    }

    private SettingsViewModel? Settings => DataContext as SettingsViewModel;

    private async void OnAddKey(object sender, RoutedEventArgs e)
    {
        if (Settings is not { } settings) return;
        var key = KeyBox.Password;
        KeyBox.Clear();
        await settings.AddKeyAsync(key).ConfigureAwait(true);
    }

    private void OnAccessChecked(object sender, RoutedEventArgs e)
    {
        if (Settings is { } settings && sender is FrameworkElement { Tag: Choice choice }) settings.DefaultAccess = choice;
    }

    private void OnApprovalChecked(object sender, RoutedEventArgs e)
    {
        if (Settings is { } settings && sender is FrameworkElement { Tag: Choice choice } && settings.ApprovalMode?.Value != choice.Value)
            settings.ApprovalMode = choice;
    }
}
