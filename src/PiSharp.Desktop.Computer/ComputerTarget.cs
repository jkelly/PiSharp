// Decision 0021 (docs/desktop-host-api.md, section 6): what an agent's computer use acts on. IComputerTarget is the seam: LocalDesktopTarget
// is the person's own Windows desktop (GDI capture, SendInput, window enumeration); a later SandboxTarget (Windows Sandbox or a VM) implements
// the same calls. Every coordinate here is in physical screen pixels of the virtual desk (all monitors; the primary monitor's top-left is
// 0,0, so others may be negative). Scaling to and from the model's screenshot space is ScreenScale's job, not the target's.
namespace PiSharp.Desktop.Computer;

/// <summary>A rectangle in physical virtual-desk pixels.</summary>
public readonly record struct ScreenRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool Contains(int x, int y) => x >= X && y >= Y && x < Right && y < Bottom;
}

/// <summary>One monitor: its index (0 is the primary), bounds, and DPI scale (1.0 at 96 DPI).</summary>
public sealed record DisplayInfo(int Index, ScreenRect Bounds, bool Primary, double Scale);

/// <summary>A top-level window: its handle, owning process (name without ".exe", lower case) and id, title, bounds, and state.</summary>
public sealed record WindowInfo(long Handle, string App, int ProcessId, string Title, ScreenRect Bounds, bool Minimized, bool Foreground, bool FullScreen,
    bool Elevated);

/// <summary>A screenshot: a PNG, the screen area it shows, and its own pixel size (smaller than the area when it was scaled down).</summary>
public sealed record ScreenImage(byte[] Png, ScreenRect Area, int Width, int Height);

/// <summary>A mouse button.</summary>
public enum MouseButton { Left, Right, Middle }

/// <summary>Why a target refused an action.</summary>
public sealed class ComputerException(string code, string message) : Exception(message)
{
    /// <summary><c>elevated</c> (an administrator window ignores the input), <c>not_found</c> (no such window or display),
    /// <c>invalid</c> (bad arguments), <c>unavailable</c> (no interactive desktop, a locked screen) or <c>failed</c>.</summary>
    public string Code { get; } = code;
}

/// <summary>A screen an agent can see and act on.</summary>
public interface IComputerTarget
{
    /// <summary>The target's kind: <c>local</c> (this desktop), later <c>sandbox</c>.</summary>
    string Kind { get; }

    /// <summary>The monitors, primary first.</summary>
    IReadOnlyList<DisplayInfo> Displays();

    /// <summary>The visible top-level windows with a title, front to back.</summary>
    IReadOnlyList<WindowInfo> Windows();

    /// <summary>The foreground window, or null (the desktop, a locked screen).</summary>
    WindowInfo? Foreground();

    /// <summary>A screenshot of <paramref name="area"/>, scaled down so its longer side is at most <paramref name="maxLongEdge"/> pixels
    /// (never scaled up).</summary>
    Task<ScreenImage> CaptureAsync(ScreenRect area, int maxLongEdge, CancellationToken cancellationToken);

    /// <summary>Brings window <paramref name="handle"/> to the front (restoring it when minimized).</summary>
    Task FocusAsync(long handle, CancellationToken cancellationToken);

    /// <summary>Moves the pointer to (<paramref name="x"/>, <paramref name="y"/>).</summary>
    Task MoveAsync(int x, int y, CancellationToken cancellationToken);

    /// <summary>Clicks <paramref name="button"/> <paramref name="count"/> times (1 to 3) at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    Task ClickAsync(int x, int y, MouseButton button, int count, CancellationToken cancellationToken);

    /// <summary>Presses the left button at <paramref name="from"/>, moves to <paramref name="to"/> in steps, and releases it.</summary>
    Task DragAsync((int X, int Y) from, (int X, int Y) to, CancellationToken cancellationToken);

    /// <summary>Scrolls at (<paramref name="x"/>, <paramref name="y"/>): <paramref name="dy"/> notches down (negative: up) and
    /// <paramref name="dx"/> notches right (negative: left).</summary>
    Task ScrollAsync(int x, int y, int dx, int dy, CancellationToken cancellationToken);

    /// <summary>Types <paramref name="text"/> as Unicode characters (new lines as Enter).</summary>
    Task TypeAsync(string text, CancellationToken cancellationToken);

    /// <summary>Presses a key chord such as <c>ctrl+shift+s</c>, <c>enter</c> or <c>alt+f4</c> (<see cref="KeyChord.Parse"/>).</summary>
    Task KeyAsync(KeyChord chord, CancellationToken cancellationToken);

    /// <summary>When the person last used the mouse or keyboard (input the target sent itself not counted).</summary>
    DateTimeOffset LastPersonInputAt();
}
