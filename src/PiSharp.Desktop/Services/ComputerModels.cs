// Decision 0021 (PiSharp Desktop computer use): the wire types of docs/desktop-host-api.md section 6: Settings › Computer use, a thread's or
// task's switch and mode, and the status the banner shows; and the computer_* tools for the app's tool list.
namespace PiSharp.Desktop.Services;

/// <summary>The approval modes.</summary>
public static class ComputerModes
{
    public const string EveryAction = "everyAction";
    public const string PerApp = "perApp";
    public const string Auto = "auto";

    /// <summary>The modes with their labels, in the pickers' order.</summary>
    public static IReadOnlyList<ComputerModeOption> Options { get; } =
    [
        new(PerApp, "Ask once per app", "Seeing the screen asks once per thread; acting in an app asks once per thread and app."),
        new(EveryAction, "Ask every time", "Every screenshot and every action asks."),
        new(Auto, "Don't ask", "Nothing asks. The blocked apps, the idle wait and the stop hotkey still hold."),
    ];

    public static string Label(string? mode) => Options.FirstOrDefault(option => option.Mode == mode)?.Label ?? mode ?? "";
}

/// <summary>A mode in a picker; <see cref="Mode"/> null is "Use the default".</summary>
public sealed record ComputerModeOption(string? Mode, string Label, string Description);

/// <summary><c>GET /v1/desk/computer/settings</c>.</summary>
public sealed record ComputerSettingsInfo
{
    public string Mode { get; init; } = ComputerModes.PerApp;
    public IReadOnlyList<string> BlockedApps { get; init; } = [];
    public IReadOnlyList<string> FullScreenApps { get; init; } = [];
    public int IdleSeconds { get; init; } = 5;
    public string StopHotkey { get; init; } = "ctrl+alt+escape";
    public int ScreenshotLongEdge { get; init; } = 1568;
    public bool ScreenshotAfterActions { get; init; } = true;
}

/// <summary>A thread's or task's computer use (<c>GET /v1/desk/computer/threads/{id}</c>).</summary>
public sealed record ComputerChoiceInfo
{
    public bool Enabled { get; init; }
    /// <summary>The thread's own mode, or null for the settings' mode.</summary>
    public string? Mode { get; init; }
    public string EffectiveMode { get; init; } = ComputerModes.PerApp;
    /// <summary>A thread's grants: <c>screen</c> and app names.</summary>
    public IReadOnlyList<string> Grants { get; init; } = [];
}

/// <summary><c>GET /v1/desk/computer/status</c>.</summary>
public sealed record ComputerStatusInfo
{
    public bool Available { get; init; }
    /// <summary><c>local</c> (the person's desktop) or <c>fake</c> (tests).</summary>
    public string? Target { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<ComputerUseInfo> Active { get; init; } = [];
    /// <summary>The threads with computer use on.</summary>
    public IReadOnlyList<string> Threads { get; init; } = [];
}

/// <summary>A thread that used the computer in the last minute, or is acting now.</summary>
public sealed record ComputerUseInfo
{
    public required string SessionId { get; init; }
    public string? App { get; init; }
    public bool Acting { get; init; }
    public double Since { get; init; }
    public double Last { get; init; }
}

/// <summary>The computer_* tools (section 6), for Settings › Tools &amp; MCP.</summary>
public static class ComputerToolCatalog
{
    public static IReadOnlyList<AppToolInfo> Tools { get; } =
    [
        new("computer_screenshot", "screen", "A screenshot of a display or a window."),
        new("computer_windows", "screen", "The open windows: app, title, place."),
        new("computer_focus", "acts", "Brings a window to the front."),
        new("computer_click", "acts", "Clicks at a point of the last screenshot."),
        new("computer_move", "acts", "Moves the mouse."),
        new("computer_drag", "acts", "Drags from one point to another."),
        new("computer_scroll", "acts", "Scrolls at a point."),
        new("computer_type", "acts", "Types text."),
        new("computer_key", "acts", "Presses a key or a chord such as ctrl+s."),
        new("computer_wait", "read", "Waits up to 10 seconds."),
    ];

    public static bool IsComputerTool(string? tool) => tool is not null && tool.StartsWith("computer_", StringComparison.Ordinal);
}
