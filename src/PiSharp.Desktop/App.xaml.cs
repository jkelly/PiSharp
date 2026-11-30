// Decision 0019 (PiSharp Desktop): start-up. One app per user (a second start brings the first one's window forward); the data folder is
// %LOCALAPPDATA%\PiSharpDesktop or PISHARP_DESKTOP_DATA; the main window opens at once in its "starting host" state while HostConnection
// finds or starts the host. Closing the window keeps the app in the tray; the tray's Quit ends it (the host keeps running).
using System.IO;
using System.Threading;
using System.Windows;
using PiSharp.Desktop.Services;
using PiSharp.Desktop.ViewModels;

namespace PiSharp.Desktop;

public partial class App : Application
{
    private const string ShowEventName = "PiSharpDesktop.Show";
    private Mutex? single;
    private EventWaitHandle? showSignal;
    private TrayIcon? tray;
    private MainViewModel? main;
    private HostConnection? host;
    private ComputerOverlay? overlay;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var user = Environment.UserName;
        single = new Mutex(true, $"Local\\PiSharpDesktop-{user}", out var first);
        if (!first)
        {
            try { EventWaitHandle.OpenExisting($"{ShowEventName}-{user}").Set(); }
            catch (WaitHandleCannotBeOpenedException) { /* The other app is still starting. */ }
            Shutdown(0);
            return;
        }
        showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, $"{ShowEventName}-{user}");

        host = new HostConnection();
        var preferences = Path.Combine(host.DataDirectory, "desktop-app.json");
        var services = new AppServices
        {
            Host = host,
            Ui = new WpfDispatcher(Dispatcher),
            Shell = new WpfShell(),
            Computer = overlay = new ComputerOverlay(),
            Preferences = AppPreferences.Load(preferences),
            PreferencesPath = preferences,
        };
        ThemeManager.Apply(services.Preferences.Theme);
        PanelFactory.Install(services.Shell, host.DataDirectory);
        main =new MainViewModel(services, ThemeManager.Apply);
        var window = new MainWindow { DataContext = main };
        MainWindow = window;
        tray = new TrayIcon(main, () => window.Bring());
        services.Notifier = tray;
        main.ActivateRequested += () => window.Bring();
        main.QuitRequested += Quit;
        window.Show();

        var watcher = new Thread(() =>
        {
            while (showSignal.WaitOne())
                Dispatcher.BeginInvoke(() => window.Bring());
        }) { IsBackground = true, Name = "PiSharp Desktop show signal" };
        watcher.Start();

        _ = main.StartAsync(startIfMissing: !e.Args.Contains("--no-host-start"));
    }

    private void Quit()
    {
        if (MainWindow is MainWindow window) window.AllowClose = true;
        MainWindow?.Close();
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        tray?.Dispose();
        overlay?.Dispose();
        main?.Dispose();
        host?.Dispose();
        showSignal?.Dispose();
        single?.Dispose();
        base.OnExit(e);
    }
}
