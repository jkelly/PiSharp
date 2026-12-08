// Decision 0019 (PiSharp Desktop): what view models need from the outside world, behind small seams so the tests can run them without WPF:
// the UI thread, notifications, files and folders, and the app's own preferences (theme, defaults for new threads).
using System.Text.Json;

namespace PiSharp.Desktop.Services;

/// <summary>Runs work on the UI thread.</summary>
public interface IUiDispatcher
{
    void Post(Action action);
}

/// <summary>Runs work at once, on the calling thread (tests).</summary>
public sealed class InlineDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
}

/// <summary>Toasts and the tray.</summary>
public interface INotifier
{
    /// <summary>Shows a notification; <paramref name="onClick"/> runs when the person clicks it.</summary>
    void Notify(string title, string text, Action? onClick = null);
}

/// <summary>A notifier that records what it was asked to show (tests, and before the tray exists).</summary>
public sealed class RecordingNotifier : INotifier
{
    public List<(string Title, string Text)> Shown { get; } = [];

    /// <summary>The click action of each notification in <see cref="Shown"/>.</summary>
    public List<Action?> Clicks { get; } = [];

    public void Notify(string title, string text, Action? onClick = null)
    {
        lock (Shown)
        {
            Shown.Add((title, text));
            Clicks.Add(onClick);
        }
    }
}

/// <summary>Pickers and the shell.</summary>
public interface IShell
{
    string? PickFolder(string? start);
    IReadOnlyList<string> PickFiles();
    string? PickFile(string title, string filter, string? initialDirectory = null);
    string? SaveFile(string suggestedName, string filter);
    void Open(string pathOrUrl);
    bool Confirm(string title, string text);
    void Copy(string text);
    /// <summary>The clipboard's text, or null.</summary>
    string? PasteText();
}

/// <summary>A shell that picks nothing and confirms everything (tests).</summary>
public sealed class NullShell : IShell
{
    public List<string> Opened { get; } = [];
    public string? PickFolder(string? start) => null;
    public IReadOnlyList<string> PickFiles() => [];
    public string? PickedFile { get; set; }
    public string? PickFile(string title, string filter, string? initialDirectory = null) => PickedFile;
    public string? SaveFile(string suggestedName, string filter) => null;
    public void Open(string pathOrUrl) => Opened.Add(pathOrUrl);
    public bool Confirm(string title, string text)
    {
        Confirmed.Add(title);
        return Confirms;
    }

    /// <summary>What <see cref="Confirm"/> answers.</summary>
    public bool Confirms { get; set; } = true;
    /// <summary>The titles of the confirmations asked.</summary>
    public List<string> Confirmed { get; } = [];
    public List<string> Copied { get; } = [];
    public void Copy(string text) => Copied.Add(text);
    /// <summary>What <see cref="PasteText"/> answers.</summary>
    public string? Clipboard { get; set; }
    public string? PasteText() => Clipboard;
}

/// <summary>Decision 0021: the banner shown while an agent uses the computer, and the global stop hotkey.</summary>
public interface IComputerOverlay
{
    /// <summary>Shows the banner with <paramref name="text"/>, or hides it when null.</summary>
    void ShowBanner(string? text);

    /// <summary>Registers <paramref name="chord"/> (<c>ctrl+alt+escape</c>) as the system-wide stop hotkey, replacing the last one; null
    /// unregisters. Answers null, or why it could not be registered (another app holds it, or it can't be parsed).</summary>
    string? SetStopHotkey(string? chord, Action onStop);
}

/// <summary>An overlay that records what it was asked (tests).</summary>
public sealed class RecordingComputerOverlay : IComputerOverlay
{
    public string? Banner { get; private set; }
    public string? Hotkey { get; private set; }
    public Action? OnStop { get; private set; }
    /// <summary>What <see cref="SetStopHotkey"/> answers.</summary>
    public string? HotkeyError { get; set; }

    public void ShowBanner(string? text) => Banner = text;

    public string? SetStopHotkey(string? chord, Action onStop)
    {
        Hotkey = chord;
        OnStop = onStop;
        return HotkeyError;
    }
}

/// <summary>The app's own settings, in <c>desktop-app.json</c> in the data folder.</summary>
public sealed class AppPreferences
{
    public string Theme { get; set; } = "dark";
    public string? DefaultProvider { get; set; }
    public string? DefaultModel { get; set; }
    public string DefaultThinking { get; set; } = "medium";
    public string DefaultAccess { get; set; } = "ask";
    public string DefaultWorkspace { get; set; } = "worktree";
    public bool NotifyApprovals { get; set; } = true;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static AppPreferences Load(string? path)
    {
        if (path is null || !File.Exists(path)) return new AppPreferences();
        try { return JsonSerializer.Deserialize<AppPreferences>(File.ReadAllText(path), Json) ?? new AppPreferences(); }
        catch (Exception failure) when (failure is JsonException or IOException or UnauthorizedAccessException) { return new AppPreferences(); }
    }

    public void Save(string? path)
    {
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, Json).Replace("\r\n", "\n", StringComparison.Ordinal));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // Preferences are a convenience; a read-only folder keeps the defaults.
        }
    }
}

/// <summary>Everything a view model may use.</summary>
public sealed class AppServices
{
    public required HostConnection Host { get; init; }
    public required IUiDispatcher Ui { get; init; }
    public INotifier Notifier { get; set; } = new RecordingNotifier();
    public IShell Shell { get; init; } = new NullShell();
    public IComputerOverlay Computer { get; init; } = new RecordingComputerOverlay();
    public AppPreferences Preferences { get; init; } = new();
    /// <summary>Where <see cref="Preferences"/> is saved; null keeps them in memory.</summary>
    public string? PreferencesPath { get; init; }

    public void SavePreferences() => Preferences.Save(PreferencesPath);
}
