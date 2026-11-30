// Decision 0019 (PiSharp Desktop): the window's chrome: caption buttons, the maximized inset (WindowChrome lets a maximized window overhang
// the screen by its resize border), the window icon, and closing to the tray.
using System.ComponentModel;
using System.Windows;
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
