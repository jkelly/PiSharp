// Decision 0021 (PiSharp Desktop computer use): Settings › Tools & MCP › Computer use (GET and PUT /v1/desk/computer/settings). The default
// approval mode (switching to "Don't ask" confirms first), the blocked apps and the full-screen apps the person allows (one process name per
// line), how long actions wait after the person's own input, the stop hotkey, the screenshot size, and whether actions return a screenshot.
// Edits are kept until Save; the host checks and normalises them, and a bad value comes back as the page's error.
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;
using PiSharp.Durable.Client;

namespace PiSharp.Desktop.ViewModels.Tools;

/// <summary>Settings › Computer use.</summary>
public sealed partial class ComputerSettingsViewModel(AppServices services) : ObservableObject
{
    private ComputerSettingsInfo saved = new();
    private bool quiet;

    public IReadOnlyList<ComputerModeOption> Modes => ComputerModes.Options;
    public IReadOnlyList<AppToolInfo> Tools => ComputerToolCatalog.Tools;
    public ObservableCollection<ComputerUseInfo> Active { get; } = [];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsAuto))] private ComputerModeOption? mode;
    [ObservableProperty] private string blockedApps = "";
    [ObservableProperty] private string fullScreenApps = "";
    [ObservableProperty] private string idleSeconds = "5";
    [ObservableProperty] private string stopHotkey = "ctrl+alt+escape";
    [ObservableProperty] private string screenshotLongEdge = "1568";
    [ObservableProperty] private bool screenshotAfterActions = true;
    [ObservableProperty] private bool dirty;
    [ObservableProperty] private string? error;
    [ObservableProperty] private string? notice;
    [ObservableProperty] private string statusText = "";
    [ObservableProperty] private bool loaded;

    public bool IsAuto => Mode?.Mode == ComputerModes.Auto;

    partial void OnModeChanged(ComputerModeOption? oldValue, ComputerModeOption? newValue)
    {
        if (quiet || newValue is null) return;
        if (newValue.Mode == ComputerModes.Auto && oldValue?.Mode != ComputerModes.Auto &&
            !services.Shell.Confirm("Let agents use the computer without asking?",
                "With \"Don't ask\", a thread with computer use on can click and type in any app that isn't blocked, without asking you first. " +
                "The idle wait and the stop hotkey still hold. Use it only with agents you trust."))
        {
            quiet = true;
            try { Mode = oldValue; }
            finally { quiet = false; }
            return;
        }
        Dirty = true;
    }

    partial void OnBlockedAppsChanged(string value) => Touch();
    partial void OnFullScreenAppsChanged(string value) => Touch();
    partial void OnIdleSecondsChanged(string value) => Touch();
    partial void OnStopHotkeyChanged(string value) => Touch();
    partial void OnScreenshotLongEdgeChanged(string value) => Touch();
    partial void OnScreenshotAfterActionsChanged(bool value) => Touch();

    private void Touch()
    {
        if (!quiet) Dirty = true;
    }

    /// <summary>Reads the settings and the status.</summary>
    [RelayCommand]
    public async Task LoadAsync()
    {
        if (!services.Host.IsConnected) return;
        Error = null;
        try
        {
            Show(await services.Host.Desk.ComputerSettingsAsync().ConfigureAwait(true));
            await RefreshStatusAsync().ConfigureAwait(true);
            Loaded = true;
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    /// <summary>Shows <paramref name="settings"/> as the saved values.</summary>
    public void Show(ComputerSettingsInfo settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        saved = settings;
        quiet = true;
        try
        {
            Mode = Modes.FirstOrDefault(option => option.Mode == settings.Mode) ?? Modes[0];
            BlockedApps = string.Join(Environment.NewLine, settings.BlockedApps);
            FullScreenApps = string.Join(Environment.NewLine, settings.FullScreenApps);
            IdleSeconds = settings.IdleSeconds.ToString(CultureInfo.InvariantCulture);
            StopHotkey = settings.StopHotkey;
            ScreenshotLongEdge = settings.ScreenshotLongEdge.ToString(CultureInfo.InvariantCulture);
            ScreenshotAfterActions = settings.ScreenshotAfterActions;
            Dirty = false;
        }
        finally { quiet = false; }
    }

    /// <summary>Re-reads <c>/v1/desk/computer/status</c>.</summary>
    public async Task RefreshStatusAsync()
    {
        var status = await services.Host.Desk.ComputerStatusAsync().ConfigureAwait(true);
        Active.Clear();
        foreach (var use in status.Active) Active.Add(use);
        StatusText = !status.Available
            ? "Not available: " + (status.Error ?? "the host can't reach the desktop.")
            : $"{(status.Target == "local" ? "This PC's desktop" : status.Target)} · {Count(status.Threads.Count, "thread")} with computer use on";
    }

    private static string Count(int count, string what) => count == 1 ? "1 " + what : count.ToString(CultureInfo.InvariantCulture) + " " + what + "s";

    /// <summary>The edits as settings; throws <see cref="FormatException"/> for a number that isn't one.</summary>
    public ComputerSettingsInfo Edited() => saved with
    {
        Mode = Mode?.Mode ?? saved.Mode,
        BlockedApps = Lines(BlockedApps),
        FullScreenApps = Lines(FullScreenApps),
        IdleSeconds = Number(IdleSeconds, "The idle wait"),
        StopHotkey = StopHotkey.Trim(),
        ScreenshotLongEdge = Number(ScreenshotLongEdge, "The screenshot size"),
        ScreenshotAfterActions = ScreenshotAfterActions,
    };

    private static string[] Lines(string text) =>
        [.. text.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private static int Number(string text, string what) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : throw new FormatException(what + " must be a whole number.");

    /// <summary>Saves the edits.</summary>
    [RelayCommand]
    public async Task SaveAsync()
    {
        Error = null;
        Notice = null;
        try
        {
            Show(await services.Host.Desk.SetComputerSettingsAsync(Edited()).ConfigureAwait(true));
            Notice = "Saved.";
        }
        catch (FormatException failure) { Error = failure.Message; }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    /// <summary>Drops the edits.</summary>
    [RelayCommand]
    public void Revert()
    {
        Show(saved);
        Error = null;
    }

    /// <summary>Puts the blocked apps back to the host's list (an empty list saved with the others is "no apps blocked").</summary>
    [RelayCommand]
    public void ResetBlocked()
    {
        BlockedApps = string.Join(Environment.NewLine, DefaultBlocked);
    }

    /// <summary>The host's default blocked apps (docs/desktop-computer-use.md).</summary>
    public static IReadOnlyList<string> DefaultBlocked { get; } =
    [
        "pisharp.desktop", "pisharp.desktop.host", "consent", "credentialuibroker", "logonui", "lockapp",
        "1password", "bitwarden", "keepass", "keepassxc", "lastpass", "dashlane", "nordpass", "enpass", "roboform",
    ];

    /// <summary>Stops every computer-using run now (the same as the hotkey).</summary>
    [RelayCommand]
    public async Task StopAllAsync()
    {
        Error = null;
        try
        {
            var stopped = await services.Host.Desk.StopComputerAsync().ConfigureAwait(true);
            Notice = stopped.Count == 0 ? "Nothing was using the computer." : $"Stopped {Count(stopped.Count, "thread")}; computer use is off in each.";
            await RefreshStatusAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }

    /// <summary>A <c>computer</c> event: the status, and the settings when there are no edits.</summary>
    public async Task OnComputerChangedAsync()
    {
        if (!Loaded) return;
        try
        {
            if (!Dirty) Show(await services.Host.Desk.ComputerSettingsAsync().ConfigureAwait(true));
            await RefreshStatusAsync().ConfigureAwait(true);
        }
        catch (DurableApiException failure) { Error = failure.Message; }
    }
}
