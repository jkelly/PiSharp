// Decision 0021 (docs/desktop-host-api.md, section 6.1): the desk.computer extension's tools. They run in the host against the computer
// target (the person's desktop, or the tests' fake). The model works in the last screenshot's pixels: computer_screenshot sets a thread's
// scale, and every coordinate after it is mapped through that scale (a point outside the screenshot is refused). Every action returns a short
// text and, unless Settings › Computer use turns it off, a new screenshot, so the model sees what happened.
//
// Before every action the guards hold, in every approval mode: the action waits for nobody and is refused when the person used the mouse or
// keyboard in the last idleSeconds, when the window in front is a blocked app, a full-screen app the person has not allowed, or an
// administrator window, and (in perApp mode) when the app in front is not one this thread may control. Actions run one at a time across the
// host: there is only one mouse. Blocked apps are also kept out of screenshots, and typing re-checks the window in front between chunks
// (security review 2026-12-17, L8; ComputerGuards.cs).
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Desktop.Computer;
using PiSharp.Durable;
using Chord = PiSharp.Durable.Chord;

namespace PiSharp.Desktop.Host;

internal static class ComputerTools
{
    /// <summary>The extension's name.</summary>
    public const string Name = "desk.computer";

    /// <summary>The prompt section's name.</summary>
    public const string SectionName = "computer";

    private const string Point = """{"type":"number","description":"In the last screenshot's pixels."}""";

    /// <summary>Every computer tool: its name, description, schema and whether it acts on the screen (an action).</summary>
    public static IReadOnlyList<(string Name, string Description, string Schema, bool Acts)> Specs { get; } =
    [
        ("computer_screenshot", "Take a screenshot of the user's screen: the display the window in front is on, another display, or one window. Coordinates for the other computer_* tools are in this screenshot's pixels, so take one before acting and again whenever the screen may have changed.",
            """{"type":"object","properties":{"display":{"type":"integer","minimum":0,"description":"A display index (0 is the primary display)."},"window":{"type":"integer","description":"A window handle from computer_windows: only that window."}}}""", false),
        ("computer_windows", "List the open windows, front first: handle, app, title, whether it is minimized or full-screen, and its box in the last screenshot's pixels when it is visible there.",
            """{"type":"object","properties":{}}""", false),
        ("computer_focus", "Bring a window to the front (restoring it when minimized). Give its handle from computer_windows, or words of its title.",
            """{"type":"object","required":["window"],"properties":{"window":{"type":["integer","string"],"description":"A handle, or part of a title."}}}""", true),
        ("computer_click", "Click at a point of the last screenshot.",
            """{"type":"object","required":["x","y"],"properties":{"x":@P@,"y":@P@,"button":{"type":"string","enum":["left","right","middle"],"description":"Default left."},"count":{"type":"integer","minimum":1,"maximum":3,"description":"2 for a double click. Default 1."}}}""".Replace("@P@", Point), true),
        ("computer_move", "Move the pointer to a point of the last screenshot (to hover).",
            """{"type":"object","required":["x","y"],"properties":{"x":@P@,"y":@P@}}""".Replace("@P@", Point), true),
        ("computer_drag", "Drag with the left button from one point of the last screenshot to another.",
            """{"type":"object","required":["fromX","fromY","toX","toY"],"properties":{"fromX":@P@,"fromY":@P@,"toX":@P@,"toY":@P@}}""".Replace("@P@", Point), true),
        ("computer_scroll", "Scroll at a point of the last screenshot: dy notches down (negative: up), dx notches right (negative: left).",
            """{"type":"object","required":["x","y"],"properties":{"x":@P@,"y":@P@,"dx":{"type":"integer","minimum":-50,"maximum":50},"dy":{"type":"integer","minimum":-50,"maximum":50}}}""".Replace("@P@", Point), true),
        ("computer_type", "Type text into the window in front, as if typed on the keyboard. New lines press Enter.",
            """{"type":"object","required":["text"],"properties":{"text":{"type":"string","maxLength":4000}}}""", true),
        ("computer_key", "Press a key or a key chord in the window in front, such as \"enter\", \"ctrl+s\", \"alt+tab\", \"ctrl+shift+t\" or \"f5\".",
            """{"type":"object","required":["keys"],"properties":{"keys":{"type":"string"}}}""", true),
        ("computer_wait", "Wait before looking again (for a page or an app to load), up to 10 seconds, then take a screenshot.",
            """{"type":"object","properties":{"ms":{"type":"integer","minimum":0,"maximum":10000,"description":"Default 1000."}}}""", false),
    ];

    /// <summary>The tools' names.</summary>
    public static IReadOnlySet<string> Names { get; } = Specs.Select(spec => spec.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>The tools that act on the screen (they need the app grant in perApp mode and the guards).</summary>
    public static IReadOnlySet<string> Actions { get; } = Specs.Where(spec => spec.Acts).Select(spec => spec.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>The tools that only look (they need the screen grant in perApp mode).</summary>
    public static IReadOnlySet<string> Looks { get; } = new HashSet<string>(StringComparer.Ordinal) { "computer_screenshot", "computer_windows" };

    public static Extension CreateExtension(Desk desk, ComputerState state, string sessionId) => Define.Extension(new Extension
    {
        Name = Name,
        Sections = [Define.Section(SectionName, (_, _) => ValueTask.FromResult<string?>(Section(state)))],
        Tools = [.. Specs.Select(spec => Define.Tool(new ToolRegistration
        {
            Name = spec.Name,
            Description = spec.Description,
            Parameters = (Chord.JsonObjectValue)Chord.JsonValue.Parse(spec.Schema),
            // An action must not happen twice after a restart; looking can.
            Replay = spec.Acts ? ToolReplay.Unsafe : ToolReplay.Safe,
            // The screen is one shared thing: a round's calls (ctrl+a, type, enter) must happen in the order the model gave them.
            ExecutionMode = ToolExecutionMode.Sequential,
            Execute = async (arguments, api, context) =>
            {
                var input = JsonNode.Parse(arguments.ToJson()) as JsonObject ?? [];
                try
                {
                    return await RunAsync(desk, state, sessionId, api.ConversationId.Value, spec.Name, input, context.CancellationToken).ConfigureAwait(false);
                }
                catch (ComputerException error) { return Text(error.Message, true); }
                catch (DeskException error) { return Text(error.Message, true); }
                catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
                {
                    return Text("Stopped: the person took back control of the computer.", true);
                }
            },
        }))],
    });

    private static string Section(ComputerState state)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# Computer use");
        builder.AppendLine("You can see and use the user's Windows desktop with the computer_* tools. The user is watching and can stop you at any time.");
        try
        {
            foreach (var display in state.Target.Displays())
                builder.AppendLine(CultureInfo.InvariantCulture, $"- Display {display.Index}{(display.Primary ? " (primary)" : "")}: {display.Bounds.Width}x{display.Bounds.Height}.");
        }
        catch (Exception error) when (error is ComputerException or InvalidOperationException) { builder.AppendLine("- The screen can't be read right now."); }
        builder.AppendLine(CultureInfo.InvariantCulture, $"Screenshots are scaled so their longer side is at most {state.Store.Settings().ScreenshotLongEdge} pixels; every coordinate you give is in the last screenshot's pixels.");
        builder.AppendLine("Take a screenshot first, act, and look again before the next step. Prefer keyboard shortcuts where they are reliable. Never type passwords or payment details, and never approve your own requests.");
        builder.AppendLine("If a tool says the user is using the computer, wait (computer_wait) and try again later; do not fight them for the mouse.");
        return builder.ToString().TrimEnd();
    }

    private static async Task<ToolExecutionResult> RunAsync(Desk desk, ComputerState state, string sessionId, long agentId, string tool, JsonObject input,
        CancellationToken cancellationToken)
    {
        var settings = state.Store.Settings();
        var target = state.Target;
        if (!state.EnabledFor(sessionId)) throw new DeskException("unavailable", "Computer use is off for this thread.");
        if (tool == "computer_wait")
        {
            var ms = Math.Clamp((int?)input["ms"] ?? 1000, 0, 10_000);
            await Task.Delay(ms, cancellationToken).ConfigureAwait(false);
            return await ScreenshotResultAsync(state, sessionId, $"Waited {ms} ms.", null, null, cancellationToken).ConfigureAwait(false);
        }
        if (tool == "computer_windows") return Text(WindowsText(state, sessionId, target.Windows()), false);
        if (tool == "computer_screenshot")
        {
            return await ScreenshotResultAsync(state, sessionId, null, (int?)input["display"], (long?)AsLong(input["window"]), cancellationToken).ConfigureAwait(false);
        }

        using var use = await state.BeginAsync(sessionId, agentId, cancellationToken).ConfigureAwait(false);
        var token = use.Token;
        var front = target.Foreground();
        var app = front?.App ?? "";
        if (tool == "computer_focus")
        {
            var window = FindWindow(target.Windows(), input["window"]);
            Guard(state, settings, sessionId, tool, window, focusing: true);
            use.App = window.App;
            await target.FocusAsync(window.Handle, token).ConfigureAwait(false);
            return await ScreenshotResultAsync(state, sessionId, $"{window.App} ({Trim(window.Title)}) is in front.", null, null, token).ConfigureAwait(false);
        }
        Guard(state, settings, sessionId, tool, front, focusing: false);
        use.App = app;
        var scale = state.ScaleOf(sessionId) ?? throw new DeskException("invalid", "Take a screenshot first: coordinates are in the last screenshot's pixels.");
        string done;
        switch (tool)
        {
            case "computer_click":
            {
                var (x, y) = scale.ToScreen(Number(input, "x"), Number(input, "y"));
                var button = ((string?)input["button"] ?? "left") switch
                {
                    "left" => MouseButton.Left, "right" => MouseButton.Right, "middle" => MouseButton.Middle,
                    var other => throw new DeskException("invalid", $"button must be left, right or middle, not \"{other}\"."),
                };
                var count = Math.Clamp((int?)input["count"] ?? 1, 1, 3);
                await target.ClickAsync(x, y, button, count, token).ConfigureAwait(false);
                done = $"Clicked {(count == 2 ? "twice " : count == 3 ? "three times " : "")}{(button == MouseButton.Left ? "" : button.ToString().ToLowerInvariant() + " ")}at ({Format(input["x"])}, {Format(input["y"])}) in {Describe(app)}.";
                break;
            }
            case "computer_move":
            {
                var (x, y) = scale.ToScreen(Number(input, "x"), Number(input, "y"));
                await target.MoveAsync(x, y, token).ConfigureAwait(false);
                done = $"Moved the pointer to ({Format(input["x"])}, {Format(input["y"])}).";
                break;
            }
            case "computer_drag":
            {
                var from = scale.ToScreen(Number(input, "fromX"), Number(input, "fromY"));
                var to = scale.ToScreen(Number(input, "toX"), Number(input, "toY"));
                await target.DragAsync(from, to, token).ConfigureAwait(false);
                done = $"Dragged from ({Format(input["fromX"])}, {Format(input["fromY"])}) to ({Format(input["toX"])}, {Format(input["toY"])}).";
                break;
            }
            case "computer_scroll":
            {
                var (x, y) = scale.ToScreen(Number(input, "x"), Number(input, "y"));
                var dx = Math.Clamp((int?)input["dx"] ?? 0, -50, 50); var dy = Math.Clamp((int?)input["dy"] ?? 0, -50, 50);
                if (dx == 0 && dy == 0) throw new DeskException("invalid", "Give dx or dy (notches to scroll).");
                await target.ScrollAsync(x, y, dx, dy, token).ConfigureAwait(false);
                done = $"Scrolled {(dy != 0 ? $"{Math.Abs(dy)} {(dy > 0 ? "down" : "up")}" : "")}{(dx != 0 && dy != 0 ? " and " : "")}{(dx != 0 ? $"{Math.Abs(dx)} {(dx > 0 ? "right" : "left")}" : "")}.";
                break;
            }
            case "computer_type":
            {
                var text = (string?)input["text"] ?? throw new DeskException("invalid", "text is required.");
                if (text.Length > 4000) throw new DeskException("invalid", "text is longer than 4,000 characters; type it in parts.");
                // L8: in chunks, stopping when another window comes to the front or the person takes over (ComputerGuards.cs).
                var since = DateTimeOffset.UtcNow;
                var typed = 0;
                foreach (var chunk in ComputerGuards.Chunks(text))
                {
                    if (typed > 0 && ComputerGuards.StopTyping(front, target.Foreground(), since,
                            settings.IdleSeconds > 0 ? target.LastPersonInputAt() : DateTimeOffset.MinValue) is { } reason)
                        throw new DeskException("interrupted", $"Stopped after typing {typed} of {text.Length} characters into {Describe(app)}: {reason}. Take a screenshot before going on.");
                    token.ThrowIfCancellationRequested();
                    await target.TypeAsync(chunk, token).ConfigureAwait(false);
                    typed += chunk.Length;
                }
                done = $"Typed {text.Length} character{(text.Length == 1 ? "" : "s")} into {Describe(app)}.";
                break;
            }
            case "computer_key":
            {
                var chord = KeyChord.Parse((string?)input["keys"] ?? "");
                await target.KeyAsync(chord, token).ConfigureAwait(false);
                done = $"Pressed {chord.Text} in {Describe(app)}.";
                break;
            }
            default: throw new DeskException("invalid", $"Unknown tool {tool}.");
        }
        if (!settings.ScreenshotAfterActions) return Text(done, false);
        await Task.Delay(state.SettleDelay, token).ConfigureAwait(false);
        return await ScreenshotResultAsync(state, sessionId, done, null, null, token).ConfigureAwait(false);
    }

    /// <summary>Refuses an action the guards don't let through (see the header).</summary>
    private static void Guard(ComputerState state, ComputerSettings settings, string sessionId, string tool, WindowInfo? window, bool focusing)
    {
        if (settings.IdleSeconds > 0)
        {
            var idle = DateTimeOffset.UtcNow - state.Target.LastPersonInputAt();
            if (idle < TimeSpan.FromSeconds(settings.IdleSeconds))
                throw new DeskException("busy", $"The person is using the computer (their last input was {Math.Max(0, idle.TotalSeconds):0.#} s ago). Wait with computer_wait and try again; don't fight them for the mouse.");
        }
        if (window is null) return;
        if (settings.BlockedApps.Contains(window.App, StringComparer.Ordinal))
            throw new DeskException("blocked", $"{Describe(window.App)} is blocked in Settings › Computer use, so the agent can't {(focusing ? "bring it to the front" : "act in it")}.");
        if (window.Elevated)
            throw new DeskException("elevated", $"{Describe(window.App)} runs as administrator; Windows doesn't let a normal app control it.");
        if (!focusing && window.FullScreen && !settings.FullScreenApps.Contains(window.App, StringComparer.Ordinal))
            throw new DeskException("full_screen", $"{Describe(window.App)} is full-screen (it may be a game). The person can allow it in Settings › Computer use.");
        if (state.ModeOf(sessionId) == ComputerModes.PerApp && !focusing && !state.MayControl(sessionId, tool, window.App))
            throw new DeskException("not_allowed", $"{Describe(window.App)} is now in front, and this thread may not control it yet. Call the tool again to ask the person.");
    }

    private static async Task<ToolExecutionResult> ScreenshotResultAsync(ComputerState state, string sessionId, string? done, int? display, long? window,
        CancellationToken cancellationToken)
    {
        var settings = state.Store.Settings();
        var target = state.Target;
        ScreenRect area;
        string what;
        if (window is { } handle)
        {
            var found = target.Windows().FirstOrDefault(item => item.Handle == handle) ?? throw new DeskException("not_found", $"No window {handle}; list them with computer_windows.");
            if (ComputerGuards.IsBlocked(settings, found.App))
                throw new DeskException("blocked", $"{Describe(found.App)} is blocked in Settings › Computer use, so the agent can't see it.");
            if (found.Minimized) throw new DeskException("invalid", $"{Describe(found.App)} is minimized; bring it to the front with computer_focus first.");
            area = found.Bounds;
            what = $"the window {Describe(found.App)} ({Trim(found.Title)})";
        }
        else
        {
            var displays = target.Displays();
            DisplayInfo chosen;
            if (display is { } index)
                chosen = displays.FirstOrDefault(item => item.Index == index) ?? throw new DeskException("not_found", $"No display {index}; there are {displays.Count}.");
            else
            {
                var front = target.Foreground();
                chosen = (front is null ? null : displays.FirstOrDefault(item => item.Bounds.Contains(front.Bounds.X + front.Bounds.Width / 2, front.Bounds.Y + front.Bounds.Height / 2)))
                    ?? displays.FirstOrDefault(item => item.Primary) ?? displays[0];
            }
            area = chosen.Bounds;
            what = $"display {chosen.Index}";
        }
        // L8: black out blocked apps' windows, as listed before and after the capture (ComputerGuards.cs).
        var before = target.Windows();
        var image = await target.CaptureAsync(area, settings.ScreenshotLongEdge, cancellationToken).ConfigureAwait(false);
        var windows = before.Concat(target.Windows()).ToList();
        var hidden = ComputerGuards.BlockedApps(windows, settings, area);
        if (hidden.Count > 0) image = ComputerGuards.Blank(image, ComputerGuards.BlockedRegions(windows, settings, area));
        state.SetScale(sessionId, ScreenScale.Of(image));
        var front2 = target.Foreground();
        var caption = (done is null ? "" : done + " ") + $"Screenshot of {what}, {image.Width}x{image.Height} pixels" +
            (front2 is null ? "." : ComputerGuards.IsBlocked(settings, front2.App) ? $"; in front: {Describe(front2.App)}." : $"; in front: {Describe(front2.App)} ({Trim(front2.Title)}).") +
            (hidden.Count == 0 ? "" : $" Blacked out (blocked in Settings › Computer use): {string.Join(", ", hidden)}.");
        return new ToolExecutionResult
        {
            Output = Chord.JsonValue.Array([
                Chord.JsonValue.Object([new("type", "text"), new("text", caption)]),
                Chord.JsonValue.Object([new("type", "image"), new("data", Convert.ToBase64String(image.Png)), new("mimeType", "image/png")]),
            ]),
        };
    }

    private static string WindowsText(ComputerState state, string sessionId, IReadOnlyList<WindowInfo> windows)
    {
        var scale = state.ScaleOf(sessionId);
        var settings = state.Store.Settings();
        var list = new JsonArray();
        foreach (var window in windows)
        {
            // L8: a blocked app's window title stays private too.
            var item = new JsonObject { ["handle"] = window.Handle, ["app"] = window.App, ["title"] = ComputerGuards.IsBlocked(settings, window.App) ? "" : Trim(window.Title) };
            if (ComputerGuards.IsBlocked(settings, window.App)) item["blocked"] = true;
            if (window.Foreground) item["foreground"] = true;
            if (window.Minimized) item["minimized"] = true;
            if (window.FullScreen) item["fullScreen"] = true;
            if (!window.Minimized && scale?.FromScreen(window.Bounds) is { } box)
                item["box"] = new JsonObject { ["x"] = box.X, ["y"] = box.Y, ["width"] = box.Width, ["height"] = box.Height };
            list.Add(item);
        }
        return list.ToJsonString();
    }

    private static WindowInfo FindWindow(IReadOnlyList<WindowInfo> windows, JsonNode? argument)
    {
        if (AsLong(argument) is { } handle)
            return windows.FirstOrDefault(window => window.Handle == handle) ?? throw new DeskException("not_found", $"No window {handle}; list them with computer_windows.");
        var words = ((string?)argument ?? "").Trim();
        if (words.Length == 0) throw new DeskException("invalid", "window is required: a handle or part of a title.");
        var matches = windows.Where(window => window.Title.Contains(words, StringComparison.OrdinalIgnoreCase) || window.App.Equals(words, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count switch
        {
            0 => throw new DeskException("not_found", $"No window's title contains \"{words}\"; list them with computer_windows."),
            1 => matches[0],
            _ => throw new DeskException("invalid", $"{matches.Count} windows match \"{words}\"; give a handle from computer_windows."),
        };
    }

    private static long? AsLong(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) ? number
        : node is JsonValue text && text.TryGetValue<string>(out var s) && long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static double Number(JsonObject input, string name) =>
        input[name] is JsonValue value && value.TryGetValue<double>(out var number) ? number : throw new DeskException("invalid", $"{name} is required (a number).");

    private static string Format(JsonNode? node) => node?.ToJsonString() ?? "?";

    internal static string Describe(string app) => app.Length == 0 ? "the desktop" : app;

    private static string Trim(string text) => text.Length <= 80 ? text : text[..80] + "…";

    private static ToolExecutionResult Text(string text, bool error) => new()
    {
        Output = Chord.JsonValue.Array([Chord.JsonValue.Object([new("type", "text"), new("text", text)])]),
        IsError = error,
    };
}
