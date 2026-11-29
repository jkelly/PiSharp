// Decision 0019 (PiSharp Desktop): makes the right panel's controls from PiSharp.Desktop.Panels for a thread: DiffPanel (against the
// worktree's base branch; its file count is the Diff tab's badge), TerminalPanel (WebView2 data under the app's data folder) and GitPanel.
// The panels' confirmations (revert, discard, push, ...) are answered with the app's confirm dialog.
using System.Windows;
using PiSharp.Desktop.Panels.Common;
using PiSharp.Desktop.Panels.Diff;
using PiSharp.Desktop.Panels.Git;
using PiSharp.Desktop.Panels.Terminal;
using PiSharp.Desktop.ViewModels.Threads;

namespace PiSharp.Desktop.Services;

internal static class PanelFactory
{
    public static void Install(IShell shell, string dataDirectory)
    {
        RightPanelViewModel.ContentFactory = (tab, panel) =>
        {
            void Confirm(object? sender, ConfirmRequestEventArgs e) => e.Confirmed = shell.Confirm(e.Title, e.Message);
            switch (tab)
            {
                case RightPanelViewModel.Terminal:
                    return new TerminalPanel { WorkingDirectory = panel.WorkingDirectory, UserDataFolder = Path.Combine(dataDirectory, "WebView2") };
                case RightPanelViewModel.Git:
                {
                    var git = new GitPanel { WorkingDirectory = panel.WorkingDirectory };
                    git.ConfirmRequested += Confirm;
                    return git;
                }
                default:
                {
                    var diff = new DiffPanel { WorkingDirectory = panel.WorkingDirectory, BaseBranch = panel.BaseBranch };
                    diff.ConfirmRequested += Confirm;
                    diff.ChangesLoaded += (_, _) => panel.DiffCount = diff.FileCount;
                    return diff;
                }
            }
        };
    }

    /// <summary>The panels' theme dictionary for a theme.</summary>
    public static ResourceDictionary Brushes(bool light) =>
        new() { Source = light ? Panels.Themes.PanelBrushes.LightDictionary : Panels.Themes.PanelBrushes.DarkDictionary };
}
