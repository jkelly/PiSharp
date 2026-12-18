// Decision 0021: the screen the host's tests drive computer use against, chosen with PISHARP_DESKTOP_COMPUTER_FAKE=<a JSON file> (tests
// only; it never touches the real mouse, keyboard or screen). The file is read at every call, so a test changes the foreground window or the
// person's last input by rewriting it: { displays: [{x, y, width, height}], windows: [{handle, app, title, x, y, width, height, foreground?,
// fullScreen?, elevated?, minimized?}], lastInputMsAgo }. Each action is appended to <file>.log as one JSON line ({action, ...}), and a
// screenshot is a plain grey PNG of the requested size. For typing (security review 2026-12-17, L8): foregroundAfterType: <handle> brings that
// window to the front after the first type action, and inputAfterType: true makes the person's last input "now" after it.
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Desktop.Computer;

namespace PiSharp.Desktop.Host;

internal sealed class FakeComputerTarget(string file) : IComputerTarget
{
    /// <summary>The environment variable that selects this target.</summary>
    public const string Variable = "PISHARP_DESKTOP_COMPUTER_FAKE";

    private readonly Lock gate = new();
    private long? foregroundAfterType;
    private DateTimeOffset? inputAfterType;

    public string Kind => "fake";

    private JsonObject Read()
    {
        try { return JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? []; }
        catch (Exception error) when (error is IOException or JsonException) { return []; }
    }

    public IReadOnlyList<DisplayInfo> Displays()
    {
        var displays = (Read()["displays"] as JsonArray ?? [])
            .OfType<JsonObject>().Select((item, index) => new DisplayInfo(index, Rect(item), index == 0, 1.0)).ToList();
        return displays.Count > 0 ? displays : [new DisplayInfo(0, new ScreenRect(0, 0, 1920, 1080), true, 1.0)];
    }

    public IReadOnlyList<WindowInfo> Windows() => [.. (Read()["windows"] as JsonArray ?? []).OfType<JsonObject>().Select(item => new WindowInfo(
        (long?)item["handle"] ?? 0, ComputerSettings.App((string?)item["app"]), (int?)item["processId"] ?? 100, (string?)item["title"] ?? "",
        Rect(item), (bool?)item["minimized"] ?? false,
        foregroundAfterType is { } switched ? (long?)item["handle"] == switched : (bool?)item["foreground"] ?? false,
        (bool?)item["fullScreen"] ?? false, (bool?)item["elevated"] ?? false))];

    public WindowInfo? Foreground() => Windows().FirstOrDefault(window => window.Foreground);

    public Task<ScreenImage> CaptureAsync(ScreenRect area, int maxLongEdge, CancellationToken cancellationToken)
    {
        var scale = Math.Min(1.0, (double)maxLongEdge / Math.Max(area.Width, area.Height));
        var width = Math.Max(1, (int)Math.Round(area.Width * scale));
        var height = Math.Max(1, (int)Math.Round(area.Height * scale));
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)0x80);
        Log(new JsonObject { ["action"] = "capture", ["x"] = area.X, ["y"] = area.Y, ["width"] = area.Width, ["height"] = area.Height });
        return Task.FromResult(new ScreenImage(Png.Encode(pixels, width, height), area, width, height));
    }

    public Task FocusAsync(long handle, CancellationToken cancellationToken)
    {
        if (Windows().All(window => window.Handle != handle)) throw new ComputerException("not_found", $"No window {handle}.");
        return Act(new JsonObject { ["action"] = "focus", ["handle"] = handle });
    }

    public Task MoveAsync(int x, int y, CancellationToken cancellationToken) => Act(new JsonObject { ["action"] = "move", ["x"] = x, ["y"] = y });

    public Task ClickAsync(int x, int y, MouseButton button, int count, CancellationToken cancellationToken) =>
        Act(new JsonObject { ["action"] = "click", ["x"] = x, ["y"] = y, ["button"] = button.ToString().ToLowerInvariant(), ["count"] = count });

    public Task DragAsync((int X, int Y) from, (int X, int Y) to, CancellationToken cancellationToken) =>
        Act(new JsonObject { ["action"] = "drag", ["fromX"] = from.X, ["fromY"] = from.Y, ["toX"] = to.X, ["toY"] = to.Y });

    public Task ScrollAsync(int x, int y, int dx, int dy, CancellationToken cancellationToken) =>
        Act(new JsonObject { ["action"] = "scroll", ["x"] = x, ["y"] = y, ["dx"] = dx, ["dy"] = dy });

    public async Task TypeAsync(string text, CancellationToken cancellationToken)
    {
        await Act(new JsonObject { ["action"] = "type", ["text"] = text }).ConfigureAwait(false);
        var file = Read();
        if ((long?)file["foregroundAfterType"] is { } handle) foregroundAfterType = handle;
        if ((bool?)file["inputAfterType"] == true) inputAfterType = DateTimeOffset.UtcNow;
    }

    public Task KeyAsync(KeyChord chord, CancellationToken cancellationToken) => Act(new JsonObject { ["action"] = "key", ["keys"] = chord.Text });

    public DateTimeOffset LastPersonInputAt() =>
        inputAfterType ?? DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds((double?)Read()["lastInputMsAgo"] ?? 3_600_000);

    private Task Act(JsonObject entry)
    {
        if (Foreground() is { Elevated: true }) throw new ComputerException("elevated", "Windows blocked the input: the window in front belongs to an administrator app.");
        Log(entry);
        return Task.CompletedTask;
    }

    private void Log(JsonObject entry)
    {
        lock (gate) File.AppendAllText(file + ".log", entry.ToJsonString() + "\n");
    }

    private static ScreenRect Rect(JsonObject item) =>
        new((int?)item["x"] ?? 0, (int?)item["y"] ?? 0, (int?)item["width"] ?? 1920, (int?)item["height"] ?? 1080);
}
