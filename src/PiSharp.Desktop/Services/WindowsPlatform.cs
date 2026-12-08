// Decision 0019 (PiSharp Desktop): the Windows side of the app's seams: the WPF dispatcher, file and folder pickers and the shell, the theme
// switch (Fluent ThemeMode plus the token dictionary), and the tray icon. The tray uses Windows Forms' NotifyIcon, so the app needs no WinRT
// target framework; its notifications are NotifyIcon balloons, which Windows 10 and 11 show as toast notifications in the notification
// centre. Its menu is a WPF ContextMenu in the app's own theme, as tray.html draws it.
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PiSharp.Desktop.Controls;
using PiSharp.Desktop.ViewModels;

namespace PiSharp.Desktop.Services;

/// <summary>Posts to a WPF dispatcher.</summary>
public sealed class WpfDispatcher(Dispatcher dispatcher) : IUiDispatcher
{
    public void Post(Action action)
    {
        if (dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }
}

/// <summary>Pickers and the shell on Windows.</summary>
public sealed class WpfShell : IShell
{
    public string? PickFolder(string? start)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a project folder" };
        if (start is not null && Directory.Exists(start)) dialog.InitialDirectory = start;
        return dialog.ShowDialog(Application.Current?.MainWindow) == true ? dialog.FolderName : null;
    }

    public IReadOnlyList<string> PickFiles()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Attach files" };
        return dialog.ShowDialog(Application.Current?.MainWindow) == true ? dialog.FileNames : [];
    }

    public string? PickFile(string title, string filter, string? initialDirectory = null)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Multiselect = false, Title = title, Filter = filter };
        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
            dialog.InitialDirectory = initialDirectory;
        return dialog.ShowDialog(Application.Current?.MainWindow) == true ? dialog.FileName : null;
    }

    public string? SaveFile(string suggestedName, string filter)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = suggestedName, Filter = filter };
        return dialog.ShowDialog(Application.Current?.MainWindow) == true ? dialog.FileName : null;
    }

    public void Open(string pathOrUrl)
    {
        try { Process.Start(new ProcessStartInfo(pathOrUrl) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { /* Nothing is registered to open it. */ }
    }

    public bool Confirm(string title, string text) =>
        MessageBox.Show(Application.Current?.MainWindow!, text, title, MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK;

    public void Copy(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException) { /* Another app holds the clipboard. */ }
    }

    public string? PasteText()
    {
        try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
        catch (System.Runtime.InteropServices.COMException) { return null; }
    }
}

/// <summary>Switches between the dark and light themes.</summary>
public static class ThemeManager
{
    /// <summary>Applies <c>dark</c> or <c>light</c>: the Fluent theme mode and the token dictionary.</summary>
    public static void Apply(string theme)
    {
        var app = Application.Current;
        if (app is null) return;
        var light = theme == "light";
#pragma warning disable WPF0001
        app.ThemeMode = light ? ThemeMode.Light : ThemeMode.Dark;
#pragma warning restore WPF0001
        var dictionaries = app.Resources.MergedDictionaries;
        Swap(dictionaries, source => source.Contains("PiSharp.Desktop;component/Themes/", StringComparison.Ordinal),
            new ResourceDictionary { Source = new Uri($"pack://application:,,,/PiSharp.Desktop;component/Themes/{(light ? "Light" : "Dark")}.xaml") });
        Swap(dictionaries, source => source.Contains("PiSharp.Desktop.Panels;component/Themes/PanelBrushes", StringComparison.Ordinal), PanelFactory.Brushes(light));
    }

    private static void Swap(System.Collections.ObjectModel.Collection<ResourceDictionary> dictionaries, Func<string, bool> match, ResourceDictionary next)
    {
        var current = dictionaries.FirstOrDefault(d => d.Source is { } source && match(source.OriginalString) &&
            !source.OriginalString.EndsWith("Styles.xaml", StringComparison.Ordinal));
        if (current is null) dictionaries.Insert(0, next);
        else dictionaries[dictionaries.IndexOf(current)] = next;
    }
}

/// <summary>The tray icon, its menu and its notifications.</summary>
public sealed class TrayIcon : INotifier, IDisposable
{
    private readonly System.Windows.Forms.NotifyIcon icon;
    private readonly MainViewModel main;
    private readonly Action show;
    private readonly Window anchor;
    private Action? balloonClick;

    public TrayIcon(MainViewModel main, Action show)
    {
        this.main = main;
        this.show = show;
        icon = new System.Windows.Forms.NotifyIcon { Text = "PiSharp Desktop", Icon = MakeIcon(), Visible = true };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == System.Windows.Forms.MouseButtons.Right) ShowMenu();
            else if (e.Button == System.Windows.Forms.MouseButtons.Left) show();
        };
        icon.BalloonTipClicked += (_, _) =>
        {
            var click = balloonClick;
            balloonClick = null;
            if (click is not null) click();
            else show();
        };
        anchor = new Window
        {
            Width = 0,
            Height = 0,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            Left = -10000,
            Top = -10000,
        };
    }

    public void Notify(string title, string text, Action? onClick = null)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            balloonClick = onClick;
            icon.ShowBalloonTip(8000, title, text.Length > 250 ? text[..250] + "…" : text, System.Windows.Forms.ToolTipIcon.None);
        });
    }

    private void ShowMenu()
    {
        var menu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint, MinWidth = 260 };
        var header = new MenuItem
        {
            Header = $"PiSharp host · {main.HostPill}",
            IsEnabled = false,
        };
        menu.Items.Add(header);
        if (main.Status is { } status)
            menu.Items.Add(new MenuItem { Header = $"{status.ThreadsRunning} threads running · {status.ApprovalsWaiting} waiting", IsEnabled = false });
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Open PiSharp Desktop", "", show));
        menu.Items.Add(Item("New thread…", "", () => { show(); main.NewThreadCommand.Execute(null); }));
        menu.Items.Add(Item(main.InboxCount > 0 ? $"Inbox ({main.InboxCount})" : "Inbox", "", () => { show(); main.Navigate("inbox"); }));
        menu.Items.Add(new Separator());
        if (main.ComputerStatus is { Active.Count: > 0 })
            menu.Items.Add(Item("Stop computer use now", "", () => _ = main.StopComputerAsync()));
        menu.Items.Add(Item(main.Status?.TasksPaused == true ? "Resume all tasks" : "Pause all tasks", "", () => _ = main.PauseAllTasksAsync()));
        menu.Items.Add(Item("Settings", "", () => { show(); main.Navigate("settings"); }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Quit app (host keeps running)", "", () => main.QuitCommand.Execute(null)));
        menu.Items.Add(Item("Stop host and quit", "", () => main.StopHostAndQuitCommand.Execute(null)));
        if (!anchor.IsVisible) anchor.Show();
        anchor.Activate();
        menu.PlacementTarget = anchor;
        menu.Closed += (_, _) => anchor.Hide();
        menu.IsOpen = true;
    }

    private static MenuItem Item(string text, string glyph, Action run)
    {
        var item = new MenuItem
        {
            Header = text,
            Icon = new TextBlock { Text = glyph, FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 13 },
        };
        item.Click += (_, _) => run();
        return item;
    }

    private static System.Drawing.Icon MakeIcon()
    {
        var bitmap = AppMark.Render(32);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        stream.Position = 0;
        using var drawing = new System.Drawing.Bitmap(stream);
        var handle = drawing.GetHicon();
        return System.Drawing.Icon.FromHandle(handle);
    }

    public void Dispose()
    {
        icon.Visible = false;
        icon.Dispose();
        anchor.Close();
    }
}

/// <summary>Window helpers.</summary>
internal static class WindowExtensions
{
    /// <summary>Brings a window to the front, restoring it when minimized or hidden.</summary>
    public static void Bring(this Window window)
    {
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        var handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero) window.Topmost = window.Topmost;
    }
}
