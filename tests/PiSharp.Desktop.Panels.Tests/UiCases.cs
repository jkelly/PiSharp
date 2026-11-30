using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Wpf;
using PiSharp.Desktop.Panels.Common;
using PiSharp.Desktop.Panels.Diff;
using PiSharp.Desktop.Panels.Git;
using PiSharp.Desktop.Panels.Terminal;
using PiSharp.Desktop.Panels.Themes;

// The controls on an STA thread: each one is made (catching XAML errors), the theme keys resolve with no app dictionary (the assembly's
// Generic.xaml) and both theme dictionaries define every key; then each panel is shown in an off-screen window on a temp repository, and
// the terminal's xterm.js page renders a real shell's output.
internal static partial class Program
{
    private static Window OffScreen(UIElement content) => new()
    {
        Content = content,
        Width = 760,
        Height = 560,
        Left = -20000,
        Top = -20000,
        ShowActivated = false,
        ShowInTaskbar = false,
        WindowStyle = WindowStyle.None,
    };

    private static void Layout(FrameworkElement element)
    {
        element.Measure(new Size(600, 500));
        element.Arrange(new Rect(0, 0, 600, 500));
        element.UpdateLayout();
    }

    private static IEnumerable<(string, Func<Task>)> UiCases() =>
    [
        Case("ui.controls-instantiate", () => Sta(() =>
        {
            var diff = new DiffPanel();
            var git = new GitPanel();
            var terminal = new TerminalPanel { AutoStart = false };
            foreach (var control in (FrameworkElement[])[diff, git, terminal]) Layout(control);
            Equal(0, diff.FileCount, "no files before a load");
            Check(git.Model is not null && diff.Model is not null, "view models");
            terminal.Dispose();
            return Task.CompletedTask;
        })),
        Case("ui.theme-keys", () => Sta(() =>
        {
            _ = System.IO.Packaging.PackUriHelper.UriSchemePack; // registers pack://
            var probe = new Border();
            foreach (var key in PanelBrushes.All)
                Check(probe.TryFindResource(key) is not null, "the theme fallback defines " + key.ResourceId);
            Check(probe.TryFindResource(PanelBrushes.DiffAddedBackground) is SolidColorBrush { Color.A: 0x24 }, "the dark default is the fallback");
            foreach (var source in (Uri[])[PanelBrushes.DarkDictionary, PanelBrushes.LightDictionary])
            {
                var dictionary = new ResourceDictionary { Source = source };
                foreach (var key in PanelBrushes.All) Check(dictionary.Contains(key), $"{source.Segments[^1]} defines {key.ResourceId}");
            }
            // An app-level override wins over the fallback.
            var panel = new DiffPanel();
            var host = new Border { Child = panel };
            host.Resources[PanelBrushes.Background] = Brushes.Magenta;
            Layout(host);
            Equal(Brushes.Magenta, panel.Background, "the host's brush is used");
            return Task.CompletedTask;
        })),
        Case("ui.diff-panel-window", () => Sta(async () =>
        {
            var root = await NewRepo("ui-diff");
            Write(root, "a.txt", "one\nTWO\nthree\n");
            Write(root, "src/new.txt", "n1\nn2\n");
            var panel = new DiffPanel { WorkingDirectory = root, RefreshDelay = TimeSpan.FromMilliseconds(150) };
            var asked = 0;
            panel.ConfirmRequested += (_, request) => { asked++; request.Confirmed = false; };
            var window = OffScreen(panel);
            window.Show();
            try
            {
                await Until(() => panel.FileCount == 2, "two changed files");
                Equal("a.txt", panel.Model.SelectedFile?.Path, "the first file is shown");
                Equal(5, panel.UnifiedEditor.Lines.Count, "hunk + three lines + one added (unified)");
                panel.ViewMode = DiffViewMode.SideBySide;
                Equal(panel.LeftEditor.Lines.Count, panel.RightEditor.Lines.Count, "both sides have the same rows");
                Check(panel.SplitView.Visibility == Visibility.Visible && panel.UnifiedEditor.Visibility != Visibility.Visible, "the split view shows");
                Write(root, "docs/c.md", "# c\nmore\n");
                await Until(() => panel.FileCount == 3, "the watcher's refresh to see the third file");
                panel.Model.RevertCommand.Execute(panel.Model.SelectedFile);
                await Until(() => asked == 1, "the confirm event");
                Equal("one\nTWO\nthree\n", Read(root, "a.txt"), "a no reverts nothing");
            }
            finally
            {
                window.Close();
            }
        })),
        Case("ui.git-panel-window", () => Sta(async () =>
        {
            var (_, clone) = await NewRemote("ui-git");
            Write(clone, "a.txt", "changed\n");
            var panel = new GitPanel { WorkingDirectory = clone };
            var window = OffScreen(panel);
            window.Show();
            try
            {
                await Until(() => panel.Model.Branch == "main" && panel.Model.Changes.Count == 1, "the branch and the change");
                Equal("origin/main", panel.Model.Upstream, "upstream");
                Equal(1, panel.Model.RecentCommits.Count, "one commit listed");
            }
            finally
            {
                window.Close();
            }
        })),
        Case("ui.terminal-webview-xterm", () => Sta(async () =>
        {
            var folder = Temp("ui-term");
            var panel = new TerminalPanel
            {
                WorkingDirectory = folder,
                ShellCommandLine = Cmd + " /Q /K prompt $G",
                UserDataFolder = Path.Join(Temp("ui-term-webview2"), "data"),
            };
            var window = OffScreen(panel);
            window.Show();
            try
            {
                await Until(() => panel.IsPageReady && panel.Tabs.Count == 1, "the xterm.js page and the first terminal", 60);
                var tab = panel.Tabs[0];
                Equal("cmd", tab.Title, "the tab is named after the shell");
                tab.Session.Write("echo hello from xterm\r");
                var view = (WebView2)panel.Host.Child;
                string screen = "";
                await Until(() =>
                {
                    _ = ReadScreen(view, tab.Id).ContinueWith(task => { if (task.IsCompletedSuccessfully) screen = task.Result; }, TaskScheduler.Current);
                    return Count(screen, "hello from xterm") >= 2;
                }, "xterm.js to show the shell's output", 30);
                await Until(() => tab.Session.Columns != 120 || tab.Session.Rows != 30, "the page's fit to resize the pseudo console", 20);
                var second = panel.NewTerminal();
                Check(second is not null && panel.Tabs.Count == 2, "a second tab");
                panel.CloseTerminal(second!);
                Equal(1, panel.Tabs.Count, "closed");
            }
            finally
            {
                window.Close();
                panel.Dispose();
            }
        })),
        Case("ui.terminal-survives-tab-switch", () => Sta(async () =>
        {
            // The host swaps panels in a ContentControl per tab: the terminal leaves the visual tree and comes back.
            var panel = new TerminalPanel { WorkingDirectory = Temp("ui-term-switch"), ShellCommandLine = Cmd + " /Q /K prompt $G", UserDataFolder = Path.Join(Temp("ui-term-switch-webview2"), "data") };
            var slot = new ContentControl { Content = panel };
            var window = OffScreen(slot);
            window.Show();
            try
            {
                await Until(() => panel.IsPageReady && panel.Tabs.Count == 1, "the first terminal", 60);
                var tab = panel.Tabs[0];
                tab.Session.Write("echo before switch\r");
                await Until(() => Count(tab.TakeScrollbackCopy(), "before switch") >= 2, "the output before the switch");
                slot.Content = new TextBlock { Text = "another tab" };
                await Task.Delay(500);
                slot.Content = panel;
                await Until(() => panel.IsPageReady, "the page after the switch", 60);
                Equal(1, panel.Tabs.Count, "the shell is kept");
                Check(!tab.Session.HasExited, "the shell is still running");
                tab.Session.Write("echo after switch\r");
                string screen = "";
                await Until(() =>
                {
                    if (panel.Host.Child is WebView2 view)
                        _ = ReadScreen(view, tab.Id).ContinueWith(task => { if (task.IsCompletedSuccessfully) screen = task.Result; }, TaskScheduler.Current);
                    return Count(screen, "after switch") >= 2 && screen.Contains("before switch", StringComparison.Ordinal);
                }, "the screen to show output from before and after the switch", 30);
            }
            finally
            {
                window.Close();
                panel.Dispose();
            }
        })),
    ];

    // The text of an xterm.js terminal's buffer.
    private static async Task<string> ReadScreen(WebView2 view, int id)
    {
        var script = "(() => { const t = terms.get(" + id + "); if (!t) return ''; const b = t.term.buffer.active; let s = '';" +
            " for (let i = 0; i < b.length; i++) s += b.getLine(i).translateToString(true) + '\\n'; return s; })()";
        var json = await view.CoreWebView2.ExecuteScriptAsync(script);
        return JsonSerializer.Deserialize<string>(json) ?? "";
    }
}
