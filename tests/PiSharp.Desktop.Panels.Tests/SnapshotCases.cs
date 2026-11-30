using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using PiSharp.Desktop.Panels.Diff;
using PiSharp.Desktop.Panels.Git;
using PiSharp.Desktop.Panels.Terminal;
using PiSharp.Desktop.Panels.Themes;

// Pictures of the three panels (dark and light) for comparing with the mockups, written only when PISHARP_PANELS_SNAPSHOTS names a folder;
// otherwise the case does nothing.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> SnapshotCases() =>
    [
        Case("snapshots.panels", () => Environment.GetEnvironmentVariable("PISHARP_PANELS_SNAPSHOTS") is { Length: > 0 } folder ? Sta(() => SnapshotsAsync(folder)) : Task.CompletedTask),
    ];

    private static async Task SnapshotsAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var (_, clone) = await NewRemote("snap");
        Write(clone, "src/Tasks/TaskSchedule.cs", "namespace Tasks;\n\npublic abstract record TaskSchedule\n{\n    public sealed record Cron(string Expression) : TaskSchedule;\n}\n");
        Write(clone, "a.txt", "one\nTWO and a much longer line than before\nthree\nfour\n");
        Write(clone, "src/b.txt", "1\n2\n4\n5\nsix\n");
        await RunGit(clone, "commit", "-q", "-am", "Earlier work on the scheduler");
        Write(clone, "src/b.txt", "1\n2\n3\n4\n5\nsix\nseven\n");
        foreach (var light in (bool[])[false, true])
        {
            var suffix = light ? "light" : "dark";
            foreach (var (name, element) in (ValueTuple<string, FrameworkElement>[])[
                ("diff-unified", new DiffPanel { WorkingDirectory = clone }),
                ("diff-split", new DiffPanel { WorkingDirectory = clone, ViewMode = DiffViewMode.SideBySide }),
                ("git", new GitPanel { WorkingDirectory = clone })])
            {
                if (light) element.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = PanelBrushes.LightDictionary });
                var window = new Window { Content = element, Width = 460, Height = 640, Left = -20000, Top = 0, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
                window.Show();
                await Task.Delay(1500);
                Save(element, Path.Join(folder, $"{name}-{suffix}.png"));
                window.Close();
            }
            var terminal = new TerminalPanel { WorkingDirectory = clone, UserDataFolder = Path.Join(Temp("snap-webview2"), "data") };
            if (light) terminal.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = PanelBrushes.LightDictionary });
            var host = new Window { Content = terminal, Width = 460, Height = 400, Left = -20000, Top = 0, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
            host.Show();
            await Until(() => terminal.IsPageReady && terminal.Tabs.Count == 1, "the terminal", 60);
            terminal.Tabs[0].Session.Write("git status --short\r");
            await Task.Delay(2500);
            var view = (WebView2)terminal.Host.Child;
            using (var png = File.Create(Path.Join(folder, $"terminal-{suffix}.png")))
                await view.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, png);
            Save(terminal, Path.Join(folder, $"terminal-chrome-{suffix}.png"));
            host.Close();
            terminal.Dispose();
        }
    }

    private static void Save(FrameworkElement element, string path)
    {
        var bitmap = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }
}
