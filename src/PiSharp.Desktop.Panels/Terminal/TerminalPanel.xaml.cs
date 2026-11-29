// Decision 0019 (P7): the Terminal tab: real shells in the working directory on Windows pseudo consoles (PseudoConsoleSession), rendered by
// xterm.js in one WebView2.
// Renderer choice (P7 spike): xterm.js 6.0.0 + @xterm/addon-fit 0.11.0 in a single WebView2 (Microsoft.Web.WebView2), not a native VT
// renderer. xterm.js already handles everything a shell such as pwsh, vim or a TUI sends (full VT/xterm sequences, 256 and true colour,
// alternate screen, mouse modes, wide and combining characters, selection, scrollback), which a WPF renderer would have to re-implement;
// the WebView2 runtime is part of Windows 11 (and the desktop app already needs it). One WebView2 hosts every tab (one xterm instance per
// tab, shown one at a time), so tabs cost a div each, not a browser process each. The files are embedded resources served to a private
// origin through WebResourceRequested; nothing is loaded from a CDN, and navigation anywhere else is cancelled.
// If the WebView2 runtime is missing the panel says so instead of rendering. The WebView2 is rebuilt when the panel comes back after
// leaving the visual tree (its window is destroyed then); each tab's scrollback (TerminalTab) is replayed into the new page.
// Sessions live until their tab is closed or the panel is disposed (Dispose, or the dispatcher shutting down), not when the panel is
// unloaded, so switching away from the Terminal tab keeps the shells.
using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using PiSharp.Desktop.Panels.Themes;

namespace PiSharp.Desktop.Panels.Terminal;

/// <summary>The terminal panel.</summary>
public partial class TerminalPanel : UserControl, IDisposable
{
    /// <summary>The private origin the page is served from.</summary>
    public const string Origin = "https://pisharp-terminal.invalid/";

    /// <summary>The folder new terminals start in.</summary>
    public static readonly DependencyProperty WorkingDirectoryProperty = DependencyProperty.Register(nameof(WorkingDirectory), typeof(string), typeof(TerminalPanel),
        new PropertyMetadata(null));

    /// <summary>The shell command line; null picks pwsh.exe, else Windows PowerShell, else cmd.exe.</summary>
    public static readonly DependencyProperty ShellCommandLineProperty = DependencyProperty.Register(nameof(ShellCommandLine), typeof(string), typeof(TerminalPanel),
        new PropertyMetadata(null));

    /// <summary>Start a terminal when the panel is first shown (default true).</summary>
    public static readonly DependencyProperty AutoStartProperty = DependencyProperty.Register(nameof(AutoStart), typeof(bool), typeof(TerminalPanel),
        new PropertyMetadata(true));

    /// <summary>The WebView2 user data folder; default %LOCALAPPDATA%\PiSharpDesktop\WebView2.</summary>
    public static readonly DependencyProperty UserDataFolderProperty = DependencyProperty.Register(nameof(UserDataFolder), typeof(string), typeof(TerminalPanel),
        new PropertyMetadata(null));

    /// <summary>The terminal font size in pixels (default 13).</summary>
    public static readonly DependencyProperty TerminalFontSizeProperty = DependencyProperty.Register(nameof(TerminalFontSize), typeof(double), typeof(TerminalPanel),
        new PropertyMetadata(13d, (owner, _) => ((TerminalPanel)owner).SendTheme()));

    private static readonly DependencyProperty TerminalBackgroundProperty = Themed("TerminalBackgroundBrush");
    private static readonly DependencyProperty TerminalForegroundProperty = Themed("TerminalForegroundBrush");
    private static readonly DependencyProperty TerminalSelectionProperty = Themed("TerminalSelectionBrush");
    private static readonly DependencyProperty MonoFontProperty = DependencyProperty.Register("MonoFontFamily", typeof(FontFamily), typeof(TerminalPanel),
        new PropertyMetadata(null, (owner, _) => ((TerminalPanel)owner).SendTheme()));

    private readonly Dictionary<int, TerminalTab> byId = [];
    private WebView2? view;
    private bool ready;
    private bool starting;
    private int nextId = 1;
    private int flushQueued;
    private bool disposed;

    /// <summary>A panel.</summary>
    public TerminalPanel()
    {
        InitializeComponent();
        TabList.ItemsSource = Tabs;
        SetResourceReference(TerminalBackgroundProperty, PanelBrushes.TerminalBackground);
        SetResourceReference(TerminalForegroundProperty, PanelBrushes.TerminalForeground);
        SetResourceReference(TerminalSelectionProperty, PanelBrushes.TerminalSelection);
        SetResourceReference(MonoFontProperty, PanelBrushes.MonoFont);
        Loaded += OnLoaded;
        Dispatcher.ShutdownStarted += (_, _) => Dispose();
    }

    /// <summary>A shell exited (the tab stays open, marked exited).</summary>
    public event EventHandler<TerminalTab>? SessionExited;

    /// <summary>The open terminals.</summary>
    public ObservableCollection<TerminalTab> Tabs { get; } = [];

    /// <summary>Whether the xterm.js page has loaded and said it is ready (tests wait for it).</summary>
    internal bool IsPageReady => ready;

    /// <summary>The terminal shown.</summary>
    public TerminalTab? SelectedTab => TabList.SelectedItem as TerminalTab;

    /// <summary>The folder new terminals start in.</summary>
    public string? WorkingDirectory { get => (string?)GetValue(WorkingDirectoryProperty); set => SetValue(WorkingDirectoryProperty, value); }

    /// <summary>The shell command line, or null for the default shell.</summary>
    public string? ShellCommandLine { get => (string?)GetValue(ShellCommandLineProperty); set => SetValue(ShellCommandLineProperty, value); }

    /// <summary>Start a terminal when first shown.</summary>
    public bool AutoStart { get => (bool)GetValue(AutoStartProperty); set => SetValue(AutoStartProperty, value); }

    /// <summary>The WebView2 user data folder.</summary>
    public string? UserDataFolder { get => (string?)GetValue(UserDataFolderProperty); set => SetValue(UserDataFolderProperty, value); }

    /// <summary>The terminal font size.</summary>
    public double TerminalFontSize { get => (double)GetValue(TerminalFontSizeProperty); set => SetValue(TerminalFontSizeProperty, value); }

    /// <summary>Opens a new terminal in <see cref="WorkingDirectory"/> and shows it.</summary>
    /// <returns>The tab, or null when the shell could not start (the panel shows why).</returns>
    public TerminalTab? NewTerminal()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var (commandLine, name) = ShellCommandLine is { Length: > 0 } custom ? (custom, ShellName(custom)) : PseudoConsoleSession.DefaultShell();
        var session = new PseudoConsoleSession(new PseudoConsoleStartInfo
        {
            CommandLine = commandLine,
            WorkingDirectory = WorkingDirectory,
            Environment = new Dictionary<string, string?> { ["TERM_PROGRAM"] = "PiSharpDesktop", ["COLORTERM"] = "truecolor" },
        });
        var tab = new TerminalTab(nextId++, name, session);
        session.Output += (_, bytes) =>
        {
            if (tab.Append(bytes.Span)) QueueFlush();
        };
        session.Exited += (_, code) => Dispatcher.BeginInvoke(() => OnExited(tab, code));
        try
        {
            session.Start();
        }
        catch (Win32Exception error)
        {
            session.Dispose();
            ShowStatus("The shell couldn't start: " + error.Message);
            return null;
        }
        byId[tab.Id] = tab;
        Tabs.Add(tab);
        if (ready) Post(new { type = "create", id = tab.Id });
        TabList.SelectedItem = tab;
        UpdateStatus();
        return tab;
    }

    /// <summary>Closes <paramref name="tab"/> and ends its shell.</summary>
    public void CloseTerminal(TerminalTab tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (!byId.Remove(tab.Id)) return;
        var index = Tabs.IndexOf(tab);
        Tabs.Remove(tab);
        if (ready) Post(new { type = "dispose", id = tab.Id });
        _ = Task.Run(tab.Session.Dispose);
        if (Tabs.Count > 0) TabList.SelectedItem = Tabs[Math.Clamp(index, 0, Tabs.Count - 1)];
        UpdateStatus();
    }

    /// <summary>Ends every shell and frees the WebView2.</summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var tab in Tabs) tab.Session.Dispose();
        Tabs.Clear();
        byId.Clear();
        view?.Dispose();
        view = null;
        ready = false;
        GC.SuppressFinalize(this);
    }

    private static DependencyProperty Themed(string name) => DependencyProperty.Register(name, typeof(Brush), typeof(TerminalPanel),
        new PropertyMetadata(null, (owner, _) => ((TerminalPanel)owner).SendTheme()));

    private static string ShellName(string commandLine)
    {
        var program = commandLine.TrimStart().StartsWith('"') ? commandLine.TrimStart()[1..].Split('"')[0] : commandLine.TrimStart().Split(' ')[0];
        return Path.GetFileNameWithoutExtension(program);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (disposed) return;
        await EnsureViewAsync();
        if (AutoStart && Tabs.Count == 0 && !disposed) NewTerminal();
    }

    // Builds the WebView2 (again, when the old one was destroyed with its window).
    private async Task EnsureViewAsync()
    {
        if (starting) return;
        if (view is not null && Alive(view)) return;
        starting = true;
        ready = false;
        try
        {
            view?.Dispose();
            view = new WebView2 { DefaultBackgroundColor = ToDrawingColor(Brush(TerminalBackgroundProperty)) };
            Host.Child = view;
            var folder = UserDataFolder is { Length: > 0 } custom ? custom
                : Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiSharpDesktop", "WebView2");
            Directory.CreateDirectory(folder);
            var environment = await CoreWebView2Environment.CreateAsync(null, folder);
            await view.EnsureCoreWebView2Async(environment);
            var core = view.CoreWebView2;
            core.Settings.AreDevToolsEnabled = System.Diagnostics.Debugger.IsAttached;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.AddWebResourceRequestedFilter(Origin + "*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, request) => Serve(core, request);
            core.NavigationStarting += (_, navigation) => { if (!navigation.Uri.StartsWith(Origin, StringComparison.Ordinal)) navigation.Cancel = true; };
            core.NewWindowRequested += (_, window) => window.Handled = true;
            core.PermissionRequested += (_, permission) =>
            {
                if (permission.PermissionKind == CoreWebView2PermissionKind.ClipboardRead && permission.Uri.StartsWith(Origin, StringComparison.Ordinal))
                    permission.State = CoreWebView2PermissionState.Allow;
            };
            core.WebMessageReceived += OnMessage;
            core.Navigate(Origin + "terminal.html");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Host.Child = null;
            view = null;
            ShowStatus("The terminal needs the Microsoft Edge WebView2 Runtime, which isn't installed.");
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Host.Child = null;
            view = null;
            ShowStatus("The terminal view couldn't start: " + error.Message);
        }
        finally
        {
            starting = false;
        }
    }

    private static bool Alive(WebView2 control)
    {
        try { return control.CoreWebView2 is not null && PresentationSource.FromVisual(control) is not null; }
        catch (ObjectDisposedException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static void Serve(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs request)
    {
        var name = new Uri(request.Request.Uri).AbsolutePath.TrimStart('/');
        var stream = name.Length > 0 && !name.Contains('/') ? Assembly.GetExecutingAssembly().GetManifestResourceStream("PiSharp.Desktop.Panels.Terminal.web." + name) : null;
        if (stream is null)
        {
            request.Response = core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
            return;
        }
        var type = Path.GetExtension(name) switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            _ => "application/octet-stream",
        };
        request.Response = core.Environment.CreateWebResourceResponse(stream, 200, "OK", "Content-Type: " + type + "\r\nCache-Control: no-store");
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var document = JsonDocument.Parse(e.WebMessageAsJson);
            var root = document.RootElement;
            var type = root.GetProperty("type").GetString();
            if (type == "ready")
            {
                ready = true;
                SendTheme();
                foreach (var tab in Tabs)
                {
                    Post(new { type = "create", id = tab.Id });
                    var replay = tab.TakeScrollback();
                    if (replay.Length > 0) Post(new { type = "output", id = tab.Id, data = replay });
                }
                if (SelectedTab is { } selected) Post(new { type = "show", id = selected.Id });
                UpdateStatus();
                return;
            }
            if (!root.TryGetProperty("id", out var idValue) || !byId.TryGetValue(idValue.GetInt32(), out var target)) return;
            switch (type)
            {
                case "input":
                    target.Session.Write(root.GetProperty("data").GetString() ?? "");
                    break;
                case "resize":
                    var columns = root.GetProperty("cols").GetInt32();
                    var rows = root.GetProperty("rows").GetInt32();
                    if (columns > 0 && rows > 0) target.Session.Resize(columns, rows);
                    break;
            }
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or Win32Exception)
        {
            // A malformed message from the page is ignored.
        }
    }

    private void QueueFlush()
    {
        if (Interlocked.Exchange(ref flushQueued, 1) == 1) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, Flush);
    }

    private void Flush()
    {
        Volatile.Write(ref flushQueued, 0);
        if (!ready) return; // kept in the scrollback; the page's "ready" replays it
        foreach (var tab in Tabs)
        {
            var text = tab.TakePending();
            if (text.Length > 0) Post(new { type = "output", id = tab.Id, data = text });
        }
    }

    private void OnExited(TerminalTab tab, int code)
    {
        if (!byId.ContainsKey(tab.Id)) return;
        tab.HasExited = true;
        tab.Title += " (exited)";
        if (tab.Append($"\r\n\u001b[90m[The shell exited with code {code}.]\u001b[0m\r\n".AsSpan())) QueueFlush();
        SessionExited?.Invoke(this, tab);
    }

    private void OnTabSelected(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedTab is { } tab && ready) Post(new { type = "show", id = tab.Id });
    }

    private void OnNewTab(object sender, RoutedEventArgs e) => NewTerminal();

    private void OnCloseTab(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TerminalTab tab }) CloseTerminal(tab);
    }

    private void SendTheme()
    {
        if (!ready) return;
        Post(new
        {
            type = "theme",
            fontSize = TerminalFontSize,
            fontFamily = GetValue(MonoFontProperty) is FontFamily family ? string.Join(", ", family.Source.Split(',').Select(name => "\"" + name.Trim() + "\"")) + ", monospace" : null,
            theme = new
            {
                background = Css(Brush(TerminalBackgroundProperty), "#0c0c0c"),
                foreground = Css(Brush(TerminalForegroundProperty), "#cccccc"),
                cursor = Css(Brush(TerminalForegroundProperty), "#cccccc"),
                selectionBackground = Css(Brush(TerminalSelectionProperty), "rgba(255,255,255,0.25)"),
            },
        });
        if (view is not null) view.DefaultBackgroundColor = ToDrawingColor(Brush(TerminalBackgroundProperty));
    }

    private Brush? Brush(DependencyProperty property) => GetValue(property) as Brush;

    private static string Css(Brush? brush, string fallback) => brush is SolidColorBrush { Color: var c }
        ? $"rgba({c.R},{c.G},{c.B},{(c.A / 255d).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)})"
        : fallback;

    private static System.Drawing.Color ToDrawingColor(Brush? brush) => brush is SolidColorBrush { Color: var c }
        ? System.Drawing.Color.FromArgb(255, c.R, c.G, c.B)
        : System.Drawing.Color.FromArgb(255, 12, 12, 12);

    private void Post(object message)
    {
        try { view?.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message)); }
        catch (Exception error) when (error is InvalidOperationException or COMException or ObjectDisposedException) { ready = false; }
    }

    private void ShowStatus(string text)
    {
        Status.Text = text;
        Status.Visibility = Visibility.Visible;
        if (view is not null) view.Visibility = Visibility.Collapsed;
    }

    private void UpdateStatus()
    {
        if (view is null) return; // an error is shown
        var empty = Tabs.Count == 0;
        Status.Text = empty ? "No terminal open. Use + to start one." : "";
        Status.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        view.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }
}
