// Decision 0021 (docs/desktop-host-api.md, section 6): what Tools/Computer keeps, in <data>\computer.json: the settings (the default approval
// mode, blocked apps, full-screen apps the person allows, how long after the person's own input actions wait, the stop hotkey the app
// registers, the screenshot size, whether actions return a screenshot) and which threads and Agent Tasks use computer use, each with an
// optional mode of its own. Computer use is off for every thread and task until the person turns it on. A missing or broken file is the
// defaults. Writes are atomic (a temporary file, then a move). The per-app grants are not here: they live in memory and end with the host.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiSharp.Desktop.Host;

/// <summary>How computer actions ask (decision 0021).</summary>
internal static class ComputerModes
{
    /// <summary>Every screenshot and action asks.</summary>
    public const string EveryAction = "everyAction";
    /// <summary>Seeing the screen asks once per thread; acting in an app asks once per thread and app.</summary>
    public const string PerApp = "perApp";
    /// <summary>Nothing asks (the guards still hold).</summary>
    public const string Auto = "auto";

    public static readonly string[] All = [EveryAction, PerApp, Auto];

    public static string Check(string? mode) => mode is not null && All.Contains(mode, StringComparer.Ordinal)
        ? mode : throw new DeskException("invalid", $"mode must be {EveryAction}, {PerApp} or {Auto}, not \"{mode}\".");
}

/// <summary>Settings › Computer use.</summary>
internal sealed record ComputerSettings
{
    /// <summary>The apps blocked by default: PiSharp Desktop itself (an agent must never answer its own approvals), Windows' credential and
    /// elevation prompts, and common password managers.</summary>
    public static readonly string[] DefaultBlocked =
    [
        "pisharp.desktop", "pisharp.desktop.host", "consent", "credentialuibroker", "logonui", "lockapp",
        "1password", "bitwarden", "keepass", "keepassxc", "lastpass", "dashlane", "nordpass", "enpass", "roboform",
    ];

    public string Mode { get; init; } = ComputerModes.PerApp;
    public IReadOnlyList<string> BlockedApps { get; init; } = DefaultBlocked;
    public IReadOnlyList<string> FullScreenApps { get; init; } = [];
    public int IdleSeconds { get; init; } = 5;
    public string StopHotkey { get; init; } = "ctrl+alt+escape";
    public int ScreenshotLongEdge { get; init; } = 1568;
    public bool ScreenshotAfterActions { get; init; } = true;

    /// <summary>This settings object with every value checked and app names normalised (lower case, without ".exe").</summary>
    public ComputerSettings Checked()
    {
        ComputerModes.Check(Mode);
        if (IdleSeconds is < 0 or > 600) throw new DeskException("invalid", "idleSeconds must be 0 to 600.");
        if (ScreenshotLongEdge is < 320 or > 4096) throw new DeskException("invalid", "screenshotLongEdge must be 320 to 4096.");
        if (string.IsNullOrWhiteSpace(StopHotkey)) throw new DeskException("invalid", "stopHotkey is required.");
        try { _ = Computer.KeyChord.Parse(StopHotkey); }
        catch (Computer.ComputerException error) { throw new DeskException("invalid", "stopHotkey: " + error.Message); }
        return this with { BlockedApps = Apps(BlockedApps), FullScreenApps = Apps(FullScreenApps) };
    }

    /// <summary>App names as the target reports them: trimmed, lower case, without ".exe"; empty ones dropped, duplicates removed.</summary>
    public static string[] Apps(IEnumerable<string>? names) => [.. (names ?? []).Select(App).Where(name => name.Length > 0).Distinct(StringComparer.Ordinal)];

    public static string App(string? name)
    {
        var text = (name ?? "").Trim().ToLowerInvariant();
        return text.EndsWith(".exe", StringComparison.Ordinal) ? text[..^4] : text;
    }
}

/// <summary>Whether a thread or Agent Task uses computer use, and its own mode (null: the settings' mode).</summary>
internal sealed record ComputerChoice(bool Enabled, string? Mode = null);

/// <summary>computer.json.</summary>
internal sealed class ComputerStore(string path)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly Lock gate = new();
    private Document? document;

    public string Path => path;

    public ComputerSettings Settings() { lock (gate) return Load().Settings; }

    public ComputerSettings SaveSettings(ComputerSettings settings)
    {
        var checkedSettings = settings.Checked();
        lock (gate) Save(Load() with { Settings = checkedSettings });
        return checkedSettings;
    }

    public ComputerChoice Thread(string sessionId) { lock (gate) return Load().Threads.GetValueOrDefault(sessionId) ?? new(false); }

    public ComputerChoice Task(string taskId) { lock (gate) return Load().Tasks.GetValueOrDefault(taskId) ?? new(false); }

    public ComputerChoice SetThread(string sessionId, ComputerChoice choice) => Set(sessionId, choice, tasks: false);

    public ComputerChoice SetTask(string taskId, ComputerChoice choice) => Set(taskId, choice, tasks: true);

    /// <summary>The threads that have computer use on.</summary>
    public IReadOnlyList<string> EnabledThreads() { lock (gate) return [.. Load().Threads.Where(pair => pair.Value.Enabled).Select(pair => pair.Key)]; }

    private ComputerChoice Set(string id, ComputerChoice choice, bool tasks)
    {
        if (choice.Mode is not null) ComputerModes.Check(choice.Mode);
        lock (gate)
        {
            var current = Load();
            var map = new Dictionary<string, ComputerChoice>(tasks ? current.Tasks : current.Threads, StringComparer.Ordinal);
            if (!choice.Enabled && choice.Mode is null) map.Remove(id); else map[id] = choice;
            Save(tasks ? current with { Tasks = map } : current with { Threads = map });
        }
        return choice;
    }

    private Document Load()
    {
        if (document is not null) return document;
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<Document>(File.ReadAllText(path), Json) is { } loaded)
            {
                ComputerSettings settings;
                try { settings = (loaded.Settings ?? new()).Checked(); }
                catch (DeskException) { settings = new(); }
                return document = new Document(settings, Clean(loaded.Threads), Clean(loaded.Tasks));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { /* A broken file is the defaults. */ }
        return document = new Document(new(), new Dictionary<string, ComputerChoice>(StringComparer.Ordinal), new Dictionary<string, ComputerChoice>(StringComparer.Ordinal));
    }

    private static Dictionary<string, ComputerChoice> Clean(Dictionary<string, ComputerChoice>? map) =>
        (map ?? []).Where(pair => pair.Value is not null && (pair.Value.Mode is null || ComputerModes.All.Contains(pair.Value.Mode, StringComparer.Ordinal)))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    private void Save(Document next)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(next, Json));
        File.Move(temporary, path, overwrite: true);
        document = next;
    }

    private sealed record Document(ComputerSettings Settings, Dictionary<string, ComputerChoice> Threads, Dictionary<string, ComputerChoice> Tasks);
}
