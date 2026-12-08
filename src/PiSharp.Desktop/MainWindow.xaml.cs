// Decision 0019 (PiSharp Desktop): the window's chrome: caption buttons, the maximized inset (WindowChrome lets a maximized window overhang
// the screen by its resize border), the window icon, and closing to the tray.
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PiSharp.Desktop.Controls;
using PiSharp.Desktop.ViewModels;

namespace PiSharp.Desktop;

public partial class MainWindow : Window
{
    private bool hintedTray;

    public MainWindow()
    {
        InitializeComponent();
        Icon = AppMark.Render(64);
        StateChanged += (_, _) => UpdateState();
    }

    /// <summary>When true, Close really closes; otherwise the window hides to the tray.</summary>
    public bool AllowClose { get; set; }

    private void UpdateState()
    {
        var maximized = WindowState == WindowState.Maximized;
        Root.Margin = maximized ? new Thickness(7) : new Thickness(0);
        MaxButton.Content = maximized ? "" : "";
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnHostMenu(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel main || sender is not Button anchor) return;
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom, MinWidth = 260 };

        var localItem = new MenuItem { Header = main.IsRemoteHost ? "This PC (Local)" : "✓ This PC (Local)" };
        localItem.Click += (_, _) => _ = main.SwitchHostAsync(null);
        menu.Items.Add(localItem);

        if (main.NetworkPeers.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var peer in main.NetworkPeers)
            {
                var p = peer;
                var active = main.Services.Host.ActivePeerId == p.Id;
                var kind = p.Kind == "durable-device" ? "CLI" : "Desktop";
                var status = p.Status.Online ? "online" : "offline";
                var gpu = !string.IsNullOrWhiteSpace(p.Status.GpuSummary) ? $" · {p.Status.GpuSummary}" : "";
                var item = new MenuItem
                {
                    Header = $"{(active ? "✓ " : "")}{p.Name} ({kind}, {status}){gpu}",
                    IsEnabled = p.Status.Online || active,
                };
                item.Click += (_, _) => _ = main.SwitchHostAsync(p.Id, p.Name, p.Kind);
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new Separator());
        var networkSettings = new MenuItem { Header = "Network & peers settings…" };
        networkSettings.Click += (_, _) => main.OpenNetworkSettingsCommand.Execute(null);
        menu.Items.Add(networkSettings);

        var hostSettings = new MenuItem { Header = "Host settings…" };
        hostSettings.Click += (_, _) => main.NavigateCommand.Execute("settings");
        menu.Items.Add(hostSettings);

        menu.IsOpen = true;
    }

    private void OnOverlayBackground(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel main) main.CloseOverlayCommand.Execute(null);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            Hide();
            if (!hintedTray && DataContext is MainViewModel main)
            {
                hintedTray = true;
                main.Services.Notifier.Notify("PiSharp Desktop is still running", "Threads and tasks keep running in the host. Open the app from the tray icon.");
            }
        }
        base.OnClosing(e);
    }
}
