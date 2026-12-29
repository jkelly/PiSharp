// Pi faac585884ae2c013a6b1400f3e9e77f10b34bac (MIT): packages/tui/src/tui.ts.
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace PiSharp.Tui.Pi;

public enum TuiMouseEventType { Press, Release, Move, Drag, Click, Wheel }
public enum TuiMouseButton { Left, Middle, Right, None }

/// <summary>A normalized cell-based mouse event; coordinates are zero-based.</summary>
public sealed record TuiMouseEvent(TuiMouseEventType Type, TuiMouseButton Button, int X, int Y, int ScreenX, int ScreenY, int Width, int Height,
    bool Shift = false, bool Alt = false, bool Ctrl = false, int? WheelDelta = null, int? ClickCount = null);

public record TuiMouseEventResult(bool Handled = false, bool Capture = false, bool Focus = false, bool? Render = null);

public sealed record TuiMouseDispatchTarget(IComponent Component, int OriginX, int OriginY, int Width, int Height);
public sealed record TuiMouseDispatchResult(TuiMouseDispatchTarget Target, bool Capture = false, bool Focus = false, bool? Render = null, IComponent? FocusTarget = null)
    : TuiMouseEventResult(true, Capture, Focus, Render);

/// <summary>Everything rendered by the TUI: lines for a width, and invalidation of cached state.</summary>
public interface IComponent
{
    /// <summary>Lines to draw. Components may return a cached list (as <see cref="Container"/>, <see cref="Box"/>, <see cref="Text"/> and
    /// <see cref="Markdown"/> do while nothing changed): callers must not modify it, and a component whose output changed must
    /// return a new list rather than the earlier one with different contents. Copy before modifying, for example
    /// <c>[.. base.Render(width)]</c>.</summary>
    IReadOnlyList<string> Render(int width);
    void Invalidate();
    /// <summary>While focused, fullscreen viewport keys (<c>tui.altScreen.*</c> scrolling and prompt jumps) go to this component
    /// instead of scrolling the transcript, as they do for a focused overlay. Default is false.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("PISHARP_TUI001")]
    bool CapturesViewportInput => false;
}
/// <summary>Keyboard input for the focused component.</summary>
public interface IInputHandler
{
    void HandleInput(string data);
    /// <summary>Receive Kitty key release events (filtered out otherwise).</summary>
    bool WantsKeyRelease => false;
}
public interface IMouseHandler { TuiMouseEventResult? HandleMouse(TuiMouseEvent mouseEvent); }
/// <summary>A component that shows the hardware cursor: when focused it emits <see cref="Tui.CursorMarker"/> at the cursor.</summary>
public interface IFocusable { bool Focused { get; set; } }
public interface IDisposableComponent { void Dispose(); }

public static class Mouse
{
    /// <summary>Dispatches to a component, retaining the exact target and coordinate transform.</summary>
    public static TuiMouseDispatchResult? Dispatch(IComponent component, TuiMouseEvent mouseEvent)
    {
        if (component is not IMouseHandler handler) return null;
        var result = handler.HandleMouse(mouseEvent);
        if (result is null) return null;
        if (result is TuiMouseDispatchResult forwarded)
            return forwarded.Focus && component is IInputHandler ? forwarded with { FocusTarget = component } : forwarded;
        if (!result.Handled && !result.Capture && !result.Focus) return null;
        return new(new(component, mouseEvent.ScreenX - mouseEvent.X, mouseEvent.ScreenY - mouseEvent.Y, mouseEvent.Width, mouseEvent.Height),
            result.Capture, result.Focus, result.Render, result.Focus ? component : null);
    }
    public static TuiMouseEvent Retarget(TuiMouseEvent mouseEvent, TuiMouseDispatchTarget target) => mouseEvent with
    { X = mouseEvent.ScreenX - target.OriginX, Y = mouseEvent.ScreenY - target.OriginY, Width = target.Width, Height = target.Height };
}

/// <summary>Location in a container's output that survives width rewrapping.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("PISHARP_TUI001")]
public sealed record ChildLinesAnchor(IReadOnlyList<int> Path, IComponent Component, int TextBefore, bool IsBlank, int BlankRowsAbove);

/// <summary>Concatenated child output of a container, kept across frames. Joined lazily on first read.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("PISHARP_TUI001")]
public sealed class ChildLines
{
    internal readonly record struct Entry(IReadOnlyList<string>? Lines, ChildLines? Nested)
    {
        public int Height => Nested is { } nested ? nested.Height : Lines!.Count;
    }

    public int Width { get; }
    public IReadOnlyList<IComponent> Children { get; }
    internal Entry[] Entries { get; }
    public int Height { get; }
    private IReadOnlyList<string>[]? parts;
    private string[]? joined;
    public IReadOnlyList<IReadOnlyList<string>> Parts => parts ??= Entries.Select(e => e.Nested is { } nested ? nested.JoinLines() : e.Lines!).ToArray();
    public IReadOnlyList<string> Lines => JoinLines();

    private ChildLines(int width, IComponent[] children, Entry[] entries, int height)
    { Width = width; Children = children; Entries = entries; Height = height; }

    public IReadOnlyList<string> JoinLines()
    {
        if (joined is not null) return joined;
        var lines = new string[Height];
        AppendEntries(Entries, lines, 0);
        joined = lines;
        return lines;
    }

    private static int AppendEntries(Entry[] entries, string[] into, int at)
    {
        foreach (var entry in entries)
        {
            if (entry.Nested is { } nested) { at = AppendEntries(nested.Entries, into, at); continue; }
            var part = entry.Lines!;
            for (var index = 0; index < part.Count; index++) into[at++] = part[index];
        }
        return at;
    }

    private static bool SameLines(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (var index = 0; index < a.Count; index++) if (!string.Equals(a[index], b[index], StringComparison.Ordinal)) return false;
        return true;
    }

    private static int CountText(string line)
    {
        var count = 0;
        for (var index = 0; index < line.Length; index++)
        {
            var code = line[index];
            if (code == '\u001b')
            {
                var len = TextUtils.AnsiCodeLength(line, index);
                if (len > 0) index += len - 1;
            }
            else if (code > 0x20 && code != 0xA0 && (code < 0x2500 || code > 0x259F))
            {
                count++;
            }
        }
        return count;
    }

    public ChildLinesAnchor? AnchorAt(int row)
    {
        if (row < 0) return null;
        var path = new List<int>();
        var current = this;
        var offset = row;
        while (true)
        {
            var index = 0;
            while (index < current.Entries.Length && offset >= current.Entries[index].Height)
            {
                offset -= current.Entries[index].Height;
                index++;
            }
            if (index >= current.Entries.Length) return null;
            var entry = current.Entries[index];
            path.Add(index);
            if (entry.Nested is { } nested) { current = nested; continue; }
            var lines = entry.Lines!;
            if (offset < 0 || offset >= lines.Count) return null;
            var textBefore = 0;
            for (var line = 0; line < offset; line++) textBefore += CountText(lines[line]);
            var blankRowsAbove = 0;
            var isBlank = CountText(lines[offset]) == 0;
            if (isBlank)
                while (blankRowsAbove < offset && CountText(lines[offset - blankRowsAbove - 1]) == 0)
                    blankRowsAbove++;
            return new ChildLinesAnchor(path, current.Children[index], textBefore, isBlank, blankRowsAbove);
        }
    }

    public int? RowOf(ChildLinesAnchor anchor)
    {
        var found = FollowPath(this, anchor.Path, anchor.Component);
        if (found is null) return null;
        var (baseRow, lines) = found.Value;
        var index = 0;
        var count = 0;
        if (!anchor.IsBlank)
        {
            while (index < lines.Count && count + CountText(lines[index]) <= anchor.TextBefore)
            {
                count += CountText(lines[index]);
                index++;
            }
        }
        else
        {
            while (index < lines.Count && count < anchor.TextBefore) count += CountText(lines[index++]);
            for (var blank = 0; blank < anchor.BlankRowsAbove && index + 1 < lines.Count; blank++)
            {
                if (CountText(lines[index + 1]) > 0) break;
                index++;
            }
        }
        return baseRow + Math.Min(index, Math.Max(0, lines.Count - 1));
    }

    private static (int Row, IReadOnlyList<string> Lines)? FollowPath(ChildLines childLines, IReadOnlyList<int> path, IComponent component)
    {
        var current = childLines;
        var row = 0;
        for (var depth = 0; depth < path.Count; depth++)
        {
            var index = path[depth];
            if (index < 0 || index >= current.Entries.Length) return null;
            for (var prev = 0; prev < index; prev++) row += current.Entries[prev].Height;
            var entry = current.Entries[index];
            if (depth == path.Count - 1)
                return entry.Nested is null && ReferenceEquals(current.Children[index], component) ? (row, entry.Lines!) : null;
            if (entry.Nested is not { } nested) return null;
            current = nested;
        }
        return null;
    }

    private static Entry RenderEntry(IComponent child, int width, Entry? previous)
    {
        if (child is Container container && child.GetType() == typeof(Container))
        {
            var nested = container.RenderChildLines(width);
            return previous is { Nested: { } prevNested } && ReferenceEquals(prevNested, nested)
                ? previous.Value
                : new Entry(null, nested);
        }
        var lines = child.Render(width);
        return previous is { Lines: { } prevLines } && ReferenceEquals(prevLines, lines)
            ? previous.Value
            : new Entry(lines, null);
    }

    /// <summary>Renders children and keeps their output without eagerly joining lines.</summary>
    public static ChildLines Render(IReadOnlyList<IComponent> children, int width, ChildLines? previous)
    {
        // A snapshot: a child's render may add or remove siblings.
        var rendered = new IComponent[children.Count];
        for (var index = 0; index < rendered.Length; index++) rendered[index] = children[index];
        var reusable = previous is not null && previous.Width == width && previous.Children.Count == rendered.Length ? previous : null;
        Entry[]? entries = reusable is null ? new Entry[rendered.Length] : null;
        var height = 0;
        for (var index = 0; index < rendered.Length; index++)
        {
            var child = rendered[index];
            var entry = RenderEntry(child, width, reusable is not null && ReferenceEquals(reusable.Children[index], child) ? reusable.Entries[index] : null);
            height += entry.Height;
            if (entries is not null) { entries[index] = entry; continue; }
            var previousEntry = reusable!.Entries[index];
            if (entry.Nested is not null && previousEntry.Nested is not null && ReferenceEquals(entry.Nested, previousEntry.Nested)) continue;
            if (entry.Lines is not null && previousEntry.Lines is not null)
            {
                if (ReferenceEquals(entry.Lines, previousEntry.Lines)) continue;
                if (ReferenceEquals(child, reusable.Children[index]) && SameLines(entry.Lines, previousEntry.Lines))
                { reusable.Entries[index] = entry; continue; }
            }
            entries = new Entry[rendered.Length];
            for (var copy = 0; copy < index; copy++) entries[copy] = reusable.Entries[copy];
            entries[index] = entry;
        }
        if (entries is null) return reusable!;
        return new ChildLines(width, rendered, entries, height);
    }

    /// <summary>Dispatches a mouse event to the child of a vertical child layout that covers its row.</summary>
    public TuiMouseDispatchResult? DispatchMouse(TuiMouseEvent mouseEvent)
    {
        var childY = 0;
        for (var index = 0; index < Children.Count; index++)
        {
            var height = Entries[index].Height;
            if (mouseEvent.Y >= childY && mouseEvent.Y < childY + height)
                return Mouse.Dispatch(Children[index], mouseEvent with { Y = mouseEvent.Y - childY, Height = height });
            childY += height;
        }
        return null;
    }
}

/// <summary>A component that stacks its children vertically.</summary>
public class Container : IComponent, IMouseHandler
{
    public List<IComponent> Children { get; protected set; } = [];
    private ChildLines? childLines;
    internal ChildLines? RenderedChildLines => childLines;
    public virtual void AddChild(IComponent component) => Children.Add(component);
    public virtual void RemoveChild(IComponent component) => Children.Remove(component);
    public virtual void Clear() => Children = [];
    public virtual void Invalidate() { foreach (var child in Children.ToArray()) child.Invalidate(); }
    public virtual TuiMouseEventResult? HandleMouse(TuiMouseEvent mouseEvent)
    {
        if (mouseEvent.Y < 0 || mouseEvent.Y >= mouseEvent.Height) return null;
        var layout = childLines is { } cached && cached.Width == mouseEvent.Width ? cached : ChildLines.Render(Children, mouseEvent.Width, null);
        var result = layout.DispatchMouse(mouseEvent);
        if (result is { Focus: true } && this is IInputHandler) return result with { FocusTarget = this };
        return result;
    }
    internal ChildLines RenderChildLines(int width)
    {
        childLines = ChildLines.Render(Children, width, childLines);
        return childLines;
    }
    /// <summary>The children's lines, stacked. Returns the same cached list while the children and their output are unchanged;
    /// a subclass that modifies the result must copy it first.</summary>
    public virtual IReadOnlyList<string> Render(int width) => RenderChildLines(width).JoinLines();
}

public enum OverlayAnchor { Center, TopLeft, TopRight, BottomLeft, BottomRight, TopCenter, BottomCenter, LeftCenter, RightCenter }
/// <summary>An absolute number of cells or a percentage of the reference size (<c>"50%"</c>).</summary>
public readonly record struct SizeValue(double Value, bool Percent)
{
    public static implicit operator SizeValue(int value) => new(value, false);
    public static SizeValue Pct(double percent) => new(percent, true);
    public int? Resolve(int reference) => Percent ? (int)Math.Floor(reference * Value / 100) : (int)Value;
}
public sealed record OverlayMargin(int Top = 0, int Right = 0, int Bottom = 0, int Left = 0)
{
    public static OverlayMargin All(int value) => new(value, value, value, value);
}
public sealed record OverlayOptions
{
    public SizeValue? Width { get; init; }
    public int? MinWidth { get; init; }
    public SizeValue? MaxHeight { get; init; }
    public OverlayAnchor? Anchor { get; init; }
    public int? OffsetX { get; init; }
    public int? OffsetY { get; init; }
    public SizeValue? Row { get; init; }
    public SizeValue? Col { get; init; }
    public OverlayMargin? Margin { get; init; }
    public Func<int, int, bool>? Visible { get; init; }
    public bool NonCapturing { get; init; }
}
public sealed record OverlayBounds(int Row, int Col, int Width, int Height);
public sealed record OverlaySnapshot(bool Hidden, bool Focused, OverlayBounds? Bounds);
public interface IOverlayHandle
{
    void Hide();
    void SetHidden(bool hidden);
    bool IsHidden { get; }
    void Focus();
    /// <summary>Releases focus to the next capturing overlay or the previous target; with <paramref name="hasTarget"/>, to <paramref name="target"/>.</summary>
    void Unfocus(IComponent? target = null, bool hasTarget = false);
    bool IsFocused { get; }
    OverlayBounds? GetBounds();
    /// <summary>Captures last-rendered state without evaluating a user visibility callback.</summary>
    OverlaySnapshot CaptureSnapshot()
    {
        return new OverlaySnapshot(IsHidden, IsFocused, GetBounds());
    }
}

public enum TuiMode { Regular, Fullscreen }
public sealed record TuiInputListenerResult(bool Consume = false, string? Data = null);

/// <summary>The terminal UI a component may talk to.</summary>
public interface ITui
{
    TuiMode Mode { get; }
    ITerminal Terminal { get; }
    UiLoop Loop { get; }
    int FullRedraws { get; }
    List<IComponent> Children { get; }
    void AddChild(IComponent component);
    void RemoveChild(IComponent component);
    void Clear();
    bool ShowHardwareCursor { get; set; }
    bool ClearOnShrink { get; set; }
    IComponent? FocusedComponent { get; }
    void SetFocus(IComponent? component);
    IOverlayHandle ShowOverlay(IComponent component, OverlayOptions? options = null);
    void HideOverlay();
    bool HasOverlay();
    void Start();
    void Stop(bool preserveScreen = false);
    void RenderNow(bool force = false);
    void RequestRender(bool force = false);
    Action AddInputListener(Func<string, TuiInputListenerResult?> listener);
    Action OnTerminalColorSchemeChange(Action<TerminalColorScheme> listener);
    void SetTerminalColorSchemeNotifications(bool enabled);
    /// <summary>Sets the handler called on SIGTSTP while this TUI owns the terminal (from <see cref="Start"/> until
    /// <see cref="Stop"/>), or clears it with null. The listener is removed on <see cref="Stop"/>, so a child that owns the terminal
    /// afterwards is suspended normally. Windows has no SIGTSTP: the handler is stored and never called there.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("PISHARP_TUI001")]
    void SetSuspendSignalHandler(Action? handler);
    Task<TerminalColors> QueryTerminalColors(int timeoutMs, Action<TerminalColors>? onLateReply = null);
    Action? OnDebug { get; set; }
    void Invalidate();
}

/// <summary>A TUI that lays out a single root in a fixed viewport (the fullscreen renderer).</summary>
public interface IViewportTui : ITui { void SetLayoutRoot(IComponent? component); }

/// <summary>Shared state of Pi's TUI renderers: focus, overlays, input routing, render scheduling and terminal queries.</summary>
public abstract partial class TuiBase : Container, ITui
{
    public const string CursorMarker = "\u001b_pi:c\u0007";
    /// <summary>Fake cursor markers: zero-width APC sequences around the text drawn as the cursor. See <see cref="ResolveFakeCursors"/>.</summary>
    public const string FakeCursorStart = "\u001b_pi:fc\u0007";
    public const string FakeCursorEnd = "\u001b_pi:/fc\u0007";
    // CursorMarker + FakeCursorStart + text + FakeCursorEnd. Truncating the line right after the cursor cell drops the end.
    private static readonly Regex FocusedFakeCursor = new("(\u001b_pi:c\u0007)\u001b_pi:fc\u0007(.*?)(?:\u001b_pi:/fc\u0007|$)",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>Wraps text in fake cursor markers. The TUI draws it in reverse video, or omits it after <see cref="CursorMarker"/>
    /// when <see cref="ShowHardwareCursor"/> is enabled. Code that renders components outside a TUI must strip the markers, for
    /// example with <see cref="TextUtils.StripTerminalSequences"/>.</summary>
    public static string RenderFakeCursor(string text) => FakeCursorStart + text + FakeCursorEnd;
    public const string SegmentReset = "\u001b[0m\u001b]8;;\u0007";
    public abstract TuiMode Mode { get; }
    public ITerminal Terminal { get; }
    public UiLoop Loop { get; }
    private IComponent? focusedComponent;
    private readonly List<Func<string, TuiInputListenerResult?>> inputListeners = [];
    public Action? OnDebug { get; set; }
    private Action? suspendSignalHandler;
    // From Start() until Stop(). Unlike `stopped`, false before the first Start().
    private bool ownsTerminal;
    private IDisposable? suspendSignalRegistration;
    private bool suspendSignalListening;
    private bool renderRequested, immediateRenderScheduled;
    // Whether a render request since the last frame may have changed component output. Only RequestViewRender() leaves it clear,
    // so a renderer may reuse the previous frame's output. An int so a request from another thread is never lost to a frame.
    private int contentChanged = 1;
    private IDisposable? renderTimer;
    private long lastRenderAt;
    private const int MinRenderIntervalMs = 16;
    private const int MaxRenderIntervalMs = 100;
    private const int FrameCostSamples = 5;
    private readonly double[] frameCosts = new double[FrameCostSamples];
    private int frameCostCount, frameCostIndex;
    private bool viewChangeRequested;
    private bool showHardwareCursor;
    public bool ClearOnShrink { get; set; }
    protected int fullRedrawCount;
    protected bool stopped;
    protected readonly string? LogDirectory;
    private readonly List<PendingColorQuery> pendingColorQueries = [];
    private readonly List<Action<TerminalColorScheme>> schemeListeners = [];
    private bool schemeNotifications;
    private int focusOrderCounter;
    private readonly List<OverlayEntry> overlayStack = [];
    private List<(OverlayEntry Entry, int Row, int Col, int Width, int Height)> renderedOverlayLayouts = [];
    private FocusRestore overlayFocusRestore = FocusRestore.Inactive;
    public bool HasOverlayEntries => overlayStack.Count > 0;

    private sealed class OverlayEntry
    {
        public required IComponent Component;
        public OverlayOptions? Options;
        public IComponent? PreFocus;
        public bool Hidden;
        public int FocusOrder;
        public OverlayBounds? Bounds;
        public OverlayBounds? LastRenderedBounds;
    }
    private sealed record FocusRestore(string Status, OverlayEntry? Overlay = null, IComponent? BlockedBy = null, bool ResumeRestoreOverlay = true, IComponent? ResumeTarget = null)
    {
        public static FocusRestore Inactive { get; } = new("inactive");
    }
    private sealed class PendingColorQuery
    {
        public RgbColor? Foreground, Background;
        public RgbColor?[] Palette = new RgbColor?[16];
        public HashSet<string> Replied = [];
        public Action<TerminalColors>? Deliver;
        public IDisposable? Timer;
    }

    protected TuiBase(ITerminal terminal, UiLoop loop, bool? showHardwareCursor = null, string? logDirectory = null)
    {
        Terminal = terminal; Loop = loop; LogDirectory = logDirectory;
        if (showHardwareCursor is { } value) this.showHardwareCursor = value;
    }

    protected abstract void DoRender();
    protected virtual void ResetRenderState() { }
    protected virtual void BeforeTerminalStart() { }
    protected virtual void AfterTerminalStart() { }
    protected virtual void BeforeTerminalStop(bool preserveScreen) { }
    protected virtual void AfterTerminalStop(bool preserveScreen) { }

    /// <summary>Mode resets written before the terminal's own resets when the process exits without <see cref="Stop"/>.</summary>
    protected virtual string GetExitRestorePrefix() => (schemeNotifications ? "\u001b[?2031l" : "") + "\u001b[?25h";
    /// <summary>Mode resets written after the terminal's own resets when the process exits without <see cref="Stop"/>.</summary>
    protected virtual string GetExitRestoreSuffix() => "";

    // Last-resort restore for exit paths that skip Stop(), e.g. a direct Environment.Exit(). ProcessExit, like Node's "exit" event,
    // does not run on a hard kill or Environment.FailFast, which cannot be covered.
    private void RestoreTerminalOnExit(object? sender, EventArgs e)
    {
        if (stopped) return;
        try { Terminal.RestoreOnExit(GetExitRestorePrefix(), GetExitRestoreSuffix()); }
        catch { /* Never throw from an exit handler. */ }
    }

    public int FullRedraws => fullRedrawCount;

    public virtual bool ShowHardwareCursor
    {
        get => showHardwareCursor;
        set
        {
            if (showHardwareCursor == value) return;
            showHardwareCursor = value;
            if (!value) HideTerminalCursor();
            RequestRender();
        }
    }

    public IComponent? FocusedComponent => focusedComponent;
    public void SetFocus(IComponent? component) => SetFocusInternal(component, clearRestore: true);

    private void SetFocusInternal(IComponent? component, bool clearRestore)
    {
        // Focused components draw a cursor, so a focus change must not reuse earlier output.
        MarkContentChanged();
        var previous = focusedComponent; var next = component;
        var previousOverlay = previous is null ? null : overlayStack.FirstOrDefault(entry => entry.Component == previous && IsOverlayVisible(entry));
        var nextIsOverlay = next is not null && overlayStack.Any(entry => entry.Component == next);
        var restore = VisibleFocusRestore();
        if (next is not null && !nextIsOverlay)
        {
            if (restore.Status == "blocked" && restore.BlockedBy == previous)
            {
                if (!restore.ResumeRestoreOverlay || !IsMounted(restore.BlockedBy!)) next = ResolveBlocked(restore);
                else overlayFocusRestore = restore with { BlockedBy = next };
            }
            else if (previousOverlay is not null && restore.Status != "inactive" && restore.Overlay == previousOverlay && !IsFocusAncestor(previousOverlay, next))
                overlayFocusRestore = new("blocked", previousOverlay, next, true, null);
        }
        else if (next is null)
        {
            if (restore.Status == "blocked" && restore.BlockedBy == previous) next = ResolveBlocked(restore);
            else if (clearRestore) overlayFocusRestore = FocusRestore.Inactive;
        }
        if (focusedComponent is IFocusable oldFocusable) oldFocusable.Focused = false;
        focusedComponent = next;
        if (next is IFocusable newFocusable) newFocusable.Focused = true;
        var focusedOverlay = next is null ? null : overlayStack.FirstOrDefault(entry => entry.Component == next && IsOverlayVisible(entry));
        if (focusedOverlay is not null) overlayFocusRestore = new("eligible", focusedOverlay);
    }

    private void ClearRestoreFor(OverlayEntry overlay) { if (overlayFocusRestore.Status != "inactive" && overlayFocusRestore.Overlay == overlay) overlayFocusRestore = FocusRestore.Inactive; }
    private IComponent? ResolveBlocked(FocusRestore restore)
    {
        if (restore.ResumeRestoreOverlay) return restore.Overlay!.Component;
        overlayFocusRestore = FocusRestore.Inactive;
        return restore.ResumeTarget;
    }
    private FocusRestore VisibleFocusRestore()
    {
        var restore = overlayFocusRestore;
        if (restore.Status == "inactive") return restore;
        return !overlayStack.Contains(restore.Overlay!) || !IsOverlayVisible(restore.Overlay!) ? FocusRestore.Inactive : restore;
    }
    private bool IsFocusAncestor(OverlayEntry entry, IComponent component)
    {
        var visited = new HashSet<IComponent>(ReferenceEqualityComparer.Instance); var current = entry.PreFocus;
        while (current is not null && visited.Add(current))
        {
            if (current == component) return true;
            current = overlayStack.FirstOrDefault(overlay => overlay.Component == current)?.PreFocus;
        }
        return false;
    }
    private void RetargetPreFocus(OverlayEntry removed)
    {
        foreach (var overlay in overlayStack) if (overlay != removed && overlay.PreFocus == removed.Component) overlay.PreFocus = removed.PreFocus;
    }
    protected virtual IReadOnlyList<IComponent> GetMountedRoots() => Children;
    private bool IsMounted(IComponent component) => GetMountedRoots().Any(child => Contains(child, component));
    protected static bool Contains(IComponent root, IComponent target) => root == target || root is Container container && container.Children.Any(child => Contains(child, target));

    public IOverlayHandle ShowOverlay(IComponent component, OverlayOptions? options = null)
    {
        var entry = new OverlayEntry { Component = component, Options = options, PreFocus = focusedComponent, FocusOrder = ++focusOrderCounter };
        overlayStack.Add(entry);
        if (options?.NonCapturing != true && IsOverlayVisible(entry)) SetFocus(component);
        HideTerminalCursor();
        RequestRender();
        return new OverlayHandle(this, entry);
    }

    private sealed class OverlayHandle(TuiBase tui, OverlayEntry entry) : IOverlayHandle
    {
        public void Hide()
        {
            if (!tui.overlayStack.Contains(entry)) return;
            tui.ClearRestoreFor(entry); tui.RetargetPreFocus(entry); tui.overlayStack.Remove(entry);
            if (tui.focusedComponent == entry.Component) tui.SetFocus(tui.TopmostVisibleOverlay()?.Component ?? entry.PreFocus);
            if (tui.overlayStack.Count == 0) tui.HideTerminalCursor();
            tui.RequestRender();
        }
        public void SetHidden(bool hidden)
        {
            if (entry.Hidden == hidden) return;
            entry.Hidden = hidden;
            if (hidden)
            {
                tui.ClearRestoreFor(entry);
                if (tui.focusedComponent == entry.Component) tui.SetFocus(tui.TopmostVisibleOverlay()?.Component ?? entry.PreFocus);
            }
            else if (entry.Options?.NonCapturing != true && tui.IsOverlayVisible(entry))
            { entry.FocusOrder = ++tui.focusOrderCounter; tui.SetFocus(entry.Component); }
            tui.RequestRender();
        }
        public bool IsHidden => entry.Hidden;
        public void Focus()
        {
            if (!tui.overlayStack.Contains(entry) || !tui.IsOverlayVisible(entry)) return;
            entry.FocusOrder = ++tui.focusOrderCounter; tui.SetFocus(entry.Component); tui.RequestRender();
        }
        public void Unfocus(IComponent? target = null, bool hasTarget = false)
        {
            var isFocused = tui.focusedComponent == entry.Component;
            var restore = tui.overlayFocusRestore;
            var pending = restore.Status != "inactive" && restore.Overlay == entry;
            if (!isFocused && !pending) return;
            if (restore.Status == "blocked" && restore.Overlay == entry && tui.focusedComponent == restore.BlockedBy)
            {
                tui.overlayFocusRestore = hasTarget ? restore with { ResumeRestoreOverlay = false, ResumeTarget = target } : FocusRestore.Inactive;
                tui.RequestRender(); return;
            }
            tui.ClearRestoreFor(entry);
            if (isFocused || hasTarget)
            {
                var top = tui.TopmostVisibleOverlay();
                var fallback = top is not null && top != entry ? top.Component : entry.PreFocus;
                tui.SetFocus(hasTarget ? target : fallback);
            }
            tui.RequestRender();
        }
        public bool IsFocused => tui.focusedComponent == entry.Component;
        public OverlayBounds? GetBounds() => !tui.overlayStack.Contains(entry) || !tui.IsOverlayVisible(entry) ? null : entry.Bounds;
        public OverlaySnapshot CaptureSnapshot()
        {
            if (!tui.overlayStack.Contains(entry)) return new OverlaySnapshot(true, false, null);
            OverlayBounds? bounds = entry.Hidden ? null : entry.LastRenderedBounds;
            return new OverlaySnapshot(entry.Hidden, IsFocused, bounds);
        }
    }

    public void HideOverlay()
    {
        if (overlayStack.Count == 0) return;
        var overlay = overlayStack[^1];
        ClearRestoreFor(overlay); RetargetPreFocus(overlay); overlayStack.RemoveAt(overlayStack.Count - 1);
        if (focusedComponent == overlay.Component) SetFocus(TopmostVisibleOverlay()?.Component ?? overlay.PreFocus);
        if (overlayStack.Count == 0) HideTerminalCursor();
        RequestRender();
    }

    private void HideTerminalCursor() { if (!stopped) Terminal.HideCursor(); }
    public bool HasOverlay() => overlayStack.Any(IsOverlayVisible);
    protected bool IsOverlayFocused() => overlayStack.Any(entry => entry.Component == focusedComponent && IsOverlayVisible(entry));
    protected IComponent ResolveMouseFocusTarget(IComponent component)
    {
        for (var index = overlayStack.Count - 1; index >= 0; index--)
            if (IsOverlayVisible(overlayStack[index]) && Contains(overlayStack[index].Component, component)) return overlayStack[index].Component;
        return component;
    }
    protected (bool Hit, TuiMouseDispatchResult? Result) DispatchMouseToOverlay(TuiMouseEvent mouseEvent)
    {
        for (var index = renderedOverlayLayouts.Count - 1; index >= 0; index--)
        {
            var layout = renderedOverlayLayouts[index];
            if (mouseEvent.ScreenX < layout.Col || mouseEvent.ScreenX >= layout.Col + layout.Width || mouseEvent.ScreenY < layout.Row || mouseEvent.ScreenY >= layout.Row + layout.Height) continue;
            var result = Mouse.Dispatch(layout.Entry.Component, mouseEvent with
            { X = mouseEvent.ScreenX - layout.Col, Y = mouseEvent.ScreenY - layout.Row, Width = layout.Width, Height = layout.Height });
            return (true, result is null ? null : result.Focus ? result with { FocusTarget = layout.Entry.Component } : result);
        }
        return (false, null);
    }
    private bool IsOverlayVisible(OverlayEntry entry) => !entry.Hidden && (entry.Options?.Visible is not { } visible || visible(Terminal.Columns, Terminal.Rows));
    private OverlayEntry? TopmostVisibleOverlay()
    {
        OverlayEntry? top = null;
        foreach (var overlay in overlayStack)
        {
            if (overlay.Options?.NonCapturing == true || !IsOverlayVisible(overlay)) continue;
            if (top is null || overlay.FocusOrder > top.FocusOrder) top = overlay;
        }
        return top;
    }

    public override void Invalidate()
    {
        foreach (var root in GetMountedRoots().ToArray()) root.Invalidate();
        foreach (var overlay in overlayStack.ToArray()) overlay.Component.Invalidate();
    }

    public void Start()
    {
        stopped = false;
        AppDomain.CurrentDomain.ProcessExit -= RestoreTerminalOnExit;
        AppDomain.CurrentDomain.ProcessExit += RestoreTerminalOnExit;
        ownsTerminal = true;
        UpdateSuspendSignalListener();
        BeforeTerminalStart();
        Terminal.Start(data => HandleTerminalInput(data), () => RequestRender());
        AfterTerminalStart();
        Terminal.HideCursor();
        if (schemeNotifications) Terminal.Write("\u001b[?2031h");
        QueryCellSize();
        RequestRender();
    }

    public Action AddInputListener(Func<string, TuiInputListenerResult?> listener)
    {
        inputListeners.Add(listener);
        return () => inputListeners.Remove(listener);
    }
    public void RemoveInputListener(Func<string, TuiInputListenerResult?> listener) => inputListeners.Remove(listener);
    public Action OnTerminalColorSchemeChange(Action<TerminalColorScheme> listener)
    {
        schemeListeners.Add(listener);
        return () => schemeListeners.Remove(listener);
    }
    public void SetTerminalColorSchemeNotifications(bool enabled)
    {
        if (schemeNotifications == enabled) return;
        schemeNotifications = enabled;
        if (!stopped) Terminal.Write(enabled ? "\u001b[?2031h" : "\u001b[?2031l");
    }
    /// <summary>Registers a SIGTSTP listener and returns its registration, or null where the platform has no SIGTSTP. The default
    /// uses <see cref="PosixSignalRegistration"/> and returns null on Windows; tests substitute it.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("PISHARP_TUI001")]
    public static Func<Action, IDisposable?> SuspendSignalRegistrar { get; set; } = RegisterPosixSuspendSignal;

    private static IDisposable? RegisterPosixSuspendSignal(Action listener)
    {
        // Windows has no job-control stop signal; PosixSignalRegistration rejects SIGTSTP there.
        if (OperatingSystem.IsWindows()) return null;
        try
        {
            // Cancel the default action: like a Node listener, a registration replaces the stop.
            return PosixSignalRegistration.Create(PosixSignal.SIGTSTP, context => { context.Cancel = true; listener(); });
        }
        catch (PlatformNotSupportedException) { return null; }
    }

    [System.Diagnostics.CodeAnalysis.Experimental("PISHARP_TUI001")]
    public void SetSuspendSignalHandler(Action? handler)
    {
        suspendSignalHandler = handler;
        UpdateSuspendSignalListener();
    }

    // Listen only while the TUI owns the terminal. After Stop(), a child (external editor, interactive command) owns it, and a
    // listener would keep SIGTSTP from stopping the process. Only real changes touch the registration: disposing the last one
    // restores the default action, so a dispose/create pair would let a SIGTSTP in between stop the process with the TUI running.
    private void UpdateSuspendSignalListener()
    {
        var listen = ownsTerminal && suspendSignalHandler is not null;
        if (listen == suspendSignalListening) return;
        suspendSignalListening = listen;
        if (listen) suspendSignalRegistration = SuspendSignalRegistrar(OnSuspendSignal);
        else { suspendSignalRegistration?.Dispose(); suspendSignalRegistration = null; }
    }

    // Signals arrive on a runtime thread; the handler touches TUI state, so it runs on the loop like a Node signal listener.
    private void OnSuspendSignal() => Loop.Post(() => { if (suspendSignalListening) suspendSignalHandler?.Invoke(); });

    private void QueryCellSize() { if (TerminalImage.GetCapabilities().Images != ImageProtocol.None) Terminal.Write("\u001b[16t"); }

    public void Stop(bool preserveScreen = false)
    {
        stopped = true;
        AppDomain.CurrentDomain.ProcessExit -= RestoreTerminalOnExit;
        CancelRenderTimer();
        if (schemeNotifications) Terminal.Write("\u001b[?2031l");
        BeforeTerminalStop(preserveScreen);
        Terminal.ShowCursor();
        Terminal.Stop();
        AfterTerminalStop(preserveScreen);
        // Last, so a SIGTSTP during the restore above is caught (and dropped when the listener goes) instead of stopping the
        // process with the terminal half restored.
        ownsTerminal = false;
        UpdateSuspendSignalListener();
    }

    private void MarkContentChanged() => Volatile.Write(ref contentChanged, 1);
    /// <summary>Whether component output may have changed since the last frame; clears the flag for the frame being rendered.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("PISHARP_TUI001")]
    protected bool ConsumeContentChanged() => Interlocked.Exchange(ref contentChanged, 0) != 0;

    public void RenderNow(bool force = false)
    {
        if (force) ResetRenderState();
        MarkContentChanged();
        renderRequested = false; CancelRenderTimer();
        RenderFrame();
    }

    public void RequestRender(bool force = false)
    {
        if (force) { ResetRenderState(); RequestImmediateRender(); return; }
        MarkContentChanged();
        RequestFrame();
    }

    /// <summary>Requests a frame for a change that leaves component output unchanged, such as a scroll position.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("PISHARP_TUI001")]
    protected void RequestViewRender()
    {
        viewChangeRequested = true;
        if (renderTimer is not null)
        {
            CancelRenderTimer();
            ScheduleRender();
            return;
        }
        RequestFrame();
    }

    private void RequestFrame()
    {
        if (renderRequested) return;
        renderRequested = true;
        Loop.NextTick(ScheduleRender);
    }

    private void RenderFrame()
    {
        var measured = Volatile.Read(ref contentChanged) != 0;
        viewChangeRequested = false;
        var started = Stopwatch.GetTimestamp();
        lastRenderAt = started;
        DoRender();
        if (!measured) return;
        frameCosts[frameCostIndex] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        frameCostIndex = (frameCostIndex + 1) % FrameCostSamples;
        if (frameCostCount < FrameCostSamples) frameCostCount++;
    }

    private double GetRenderIntervalMs()
    {
        if (viewChangeRequested || frameCostCount == 0) return MinRenderIntervalMs;
        var sorted = new double[frameCostCount];
        Array.Copy(frameCosts, sorted, frameCostCount);
        Array.Sort(sorted);
        var interval = 2 * sorted[frameCostCount / 2];
        return Math.Min(MaxRenderIntervalMs, Math.Max(MinRenderIntervalMs, interval));
    }

    private void RequestImmediateRender()
    {
        MarkContentChanged();
        CancelRenderTimer();
        renderRequested = true;
        if (immediateRenderScheduled) return;
        immediateRenderScheduled = true;
        Loop.NextTick(() =>
        {
            immediateRenderScheduled = false;
            if (stopped || !renderRequested) return;
            CancelRenderTimer();
            renderRequested = false;
            RenderFrame();
        });
    }

    private void CancelRenderTimer() { renderTimer?.Dispose(); renderTimer = null; }

    private void ScheduleRender()
    {
        if (stopped || renderTimer is not null || !renderRequested) return;
        var elapsed = Stopwatch.GetElapsedTime(lastRenderAt).TotalMilliseconds;
        var delay = Math.Max(0, GetRenderIntervalMs() - elapsed);
        renderTimer = Loop.SetTimeout(() =>
        {
            renderTimer = null;
            if (stopped || !renderRequested) return;
            renderRequested = false;
            RenderFrame();
            if (renderRequested) ScheduleRender();
        }, lastRenderAt == 0 ? 0 : delay);
    }

    /// <summary>Routes one input sequence: terminal replies first, then input listeners, then the focused component.</summary>
    protected virtual void HandleTerminalInput(string data)
    {
        if (ConsumeColorResponse(data)) return;
        if (ConsumeSchemeReport(data)) return;
        if (inputListeners.Count > 0)
        {
            var current = data;
            foreach (var listener in inputListeners.ToArray())
            {
                var result = listener(current);
                if (result?.Consume == true) return;
                if (result?.Data is { } replaced) current = replaced;
            }
            if (current.Length == 0) return;
            data = current;
        }
        if (ConsumeCellSizeResponse(data)) return;
        if (Keys.Matches(data, "shift+ctrl+d") && OnDebug is { } debug) { debug(); return; }
        DispatchKeyboardInput(data);
    }

    protected void DispatchKeyboardInput(string data)
    {
        var focusedOverlay = overlayStack.FirstOrDefault(overlay => overlay.Component == focusedComponent);
        if (focusedOverlay is not null && !IsOverlayVisible(focusedOverlay))
        {
            var top = TopmostVisibleOverlay();
            if (top is not null) SetFocus(top.Component);
            else SetFocusInternal(focusedOverlay.PreFocus, clearRestore: false);
        }
        if (!overlayStack.Any(overlay => overlay.Component == focusedComponent))
        {
            var restore = VisibleFocusRestore();
            if (restore.Status == "eligible") SetFocus(restore.Overlay!.Component);
            else if (restore.Status == "blocked" && restore.BlockedBy != focusedComponent)
            {
                if (restore.ResumeRestoreOverlay) SetFocus(restore.Overlay!.Component);
                else { overlayFocusRestore = FocusRestore.Inactive; SetFocus(restore.ResumeTarget); }
            }
        }
        if (focusedComponent is IInputHandler handler)
        {
            if (Keys.IsKeyRelease(data) && !handler.WantsKeyRelease) return;
            handler.HandleInput(data);
            RequestImmediateRender();
        }
    }

    [GeneratedRegex(@"^\x1b\[\?[\d;]*c$")] private static partial Regex DeviceAttributes();
    [GeneratedRegex(@"^\x1b\[6;(\d+);(\d+)t$")] private static partial Regex CellSizeReply();

    private bool ConsumeColorResponse(string data)
    {
        if (pendingColorQueries.Count == 0) return false;
        var query = pendingColorQueries[0];
        if (DeviceAttributes().IsMatch(data)) { pendingColorQueries.RemoveAt(0); CompleteColorQuery(query); return true; }
        if (TerminalColorParsing.ParseOscColorResponse(data) is not { } response) return false;
        var key = response.Target.ToString()!;
        if (query.Deliver is null || !query.Replied.Add(key)) return true;
        if (response.Target is "foreground") query.Foreground = response.Rgb;
        else if (response.Target is "background") query.Background = response.Rgb;
        else if (response.Target is int index && index < 16) query.Palette[index] = response.Rgb;
        if (query.Replied.Count == 18) CompleteColorQuery(query);
        return true;
    }
    private static TerminalColors ColorResult(PendingColorQuery query) =>
        new(query.Foreground, query.Background, query.Palette.All(color => color is not null) ? query.Palette.Select(color => color!.Value).ToArray() : null);
    private static void CompleteColorQuery(PendingColorQuery query)
    {
        var deliver = query.Deliver; query.Deliver = null; query.Timer?.Dispose();
        deliver?.Invoke(ColorResult(query));
    }
    private bool ConsumeSchemeReport(string data)
    {
        if (TerminalColorParsing.ParseTerminalColorSchemeReport(data) is not { } scheme) return false;
        foreach (var listener in schemeListeners.ToArray()) listener(scheme);
        return true;
    }
    private bool ConsumeCellSizeResponse(string data)
    {
        var match = CellSizeReply().Match(data);
        if (!match.Success) return false;
        var heightPx = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture); var widthPx = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        if (heightPx <= 0 || widthPx <= 0) return true;
        TerminalImage.SetCellDimensions(new(widthPx, heightPx));
        Invalidate(); RequestRender();
        return true;
    }

    public Task<TerminalColors> QueryTerminalColors(int timeoutMs, Action<TerminalColors>? onLateReply = null)
    {
        var done = new TaskCompletionSource<TerminalColors>(TaskCreationOptions.RunContinuationsAsynchronously);
        var query = new PendingColorQuery();
        query.Deliver = colors => done.TrySetResult(colors);
        query.Timer = Loop.SetTimeout(() => { query.Deliver = onLateReply; done.TrySetResult(ColorResult(query)); }, timeoutMs);
        pendingColorQueries.Add(query);
        Terminal.Write("\u001b]10;?\u0007\u001b]11;?\u0007" + string.Concat(Enumerable.Range(0, 16).Select(index => "\u001b]4;" + index.ToString(CultureInfo.InvariantCulture) + ";?\u0007")) + "\u001b[c");
        return done.Task;
    }

    private (int Width, int Row, int Col, int? MaxHeight) ResolveOverlayLayout(OverlayOptions? options, int overlayHeight, int termWidth, int termHeight)
    {
        var opt = options ?? new OverlayOptions();
        var margin = opt.Margin ?? new OverlayMargin();
        int marginTop = Math.Max(0, margin.Top), marginRight = Math.Max(0, margin.Right), marginBottom = Math.Max(0, margin.Bottom), marginLeft = Math.Max(0, margin.Left);
        var availWidth = Math.Max(1, termWidth - marginLeft - marginRight);
        var availHeight = Math.Max(1, termHeight - marginTop - marginBottom);
        var width = opt.Width?.Resolve(termWidth) ?? Math.Min(80, availWidth);
        if (opt.MinWidth is { } minWidth) width = Math.Max(width, minWidth);
        width = Math.Max(1, Math.Min(width, availWidth));
        var maxHeight = opt.MaxHeight?.Resolve(termHeight);
        if (maxHeight is { } mh) maxHeight = Math.Max(1, Math.Min(mh, availHeight));
        var effectiveHeight = maxHeight is { } limit ? Math.Min(overlayHeight, limit) : overlayHeight;
        int row, col;
        if (opt.Row is { } rowValue)
            row = rowValue.Percent ? marginTop + (int)Math.Floor(Math.Max(0, availHeight - effectiveHeight) * rowValue.Value / 100) : (int)rowValue.Value;
        else row = AnchorRow(opt.Anchor ?? OverlayAnchor.Center, effectiveHeight, availHeight, marginTop);
        if (opt.Col is { } colValue)
            col = colValue.Percent ? marginLeft + (int)Math.Floor(Math.Max(0, availWidth - width) * colValue.Value / 100) : (int)colValue.Value;
        else col = AnchorCol(opt.Anchor ?? OverlayAnchor.Center, width, availWidth, marginLeft);
        if (opt.OffsetY is { } offsetY) row += offsetY;
        if (opt.OffsetX is { } offsetX) col += offsetX;
        row = Math.Max(marginTop, Math.Min(row, termHeight - marginBottom - effectiveHeight));
        col = Math.Max(marginLeft, Math.Min(col, termWidth - marginRight - width));
        return (width, row, col, maxHeight);
    }
    private static int AnchorRow(OverlayAnchor anchor, int height, int availHeight, int marginTop) => anchor switch
    {
        OverlayAnchor.TopLeft or OverlayAnchor.TopCenter or OverlayAnchor.TopRight => marginTop,
        OverlayAnchor.BottomLeft or OverlayAnchor.BottomCenter or OverlayAnchor.BottomRight => marginTop + availHeight - height,
        _ => marginTop + (int)Math.Floor((availHeight - height) / 2.0)
    };
    private static int AnchorCol(OverlayAnchor anchor, int width, int availWidth, int marginLeft) => anchor switch
    {
        OverlayAnchor.TopLeft or OverlayAnchor.LeftCenter or OverlayAnchor.BottomLeft => marginLeft,
        OverlayAnchor.TopRight or OverlayAnchor.RightCenter or OverlayAnchor.BottomRight => marginLeft + availWidth - width,
        _ => marginLeft + (int)Math.Floor((availWidth - width) / 2.0)
    };

    /// <summary>Drops image placements that intersect an overlay rectangle (<paramref name="overlay"/>'s row is viewport-relative).
    /// Terminals draw images above text, so an overlay cannot paint over them. The renderers delete a placement once its line
    /// changes and draw it again when the overlay no longer covers it. Images beside the overlay stay; on the row holding such an
    /// image's sequence the overlay is not drawn, because <see cref="CompositeLine"/> passes image lines through.</summary>
    private static void HideImagesUnderOverlay(List<string> lines, OverlayBounds overlay, int viewportStart)
    {
        if (overlay.Height == 0) return;
        // Kitty images extend downward, so an image line above the viewport can still reach into it.
        for (var index = Math.Max(0, viewportStart - TerminalImage.GetMaxKittyImageRows()); index < lines.Count; index++)
        {
            var line = lines[index];
            if (TerminalImage.GetImageLineExtent(line) is not { } extent) continue;
            var firstRow = index + extent.FirstRow - viewportStart;
            var lastRow = index + extent.LastRow - viewportStart;
            if (firstRow < overlay.Row + overlay.Height && lastRow >= overlay.Row && extent.StartCol < overlay.Col + overlay.Width && extent.EndCol > overlay.Col)
                lines[index] = TerminalImage.StripImageSequences(line);
        }
    }

    /// <summary>Composites visible overlays (by focus order) onto the rendered lines.</summary>
    protected List<string> CompositeOverlays(List<string> lines, int termWidth, int termHeight)
    {
        if (overlayStack.Count == 0) { renderedOverlayLayouts = []; return lines; }
        var result = new List<string>(lines);
        foreach (var entry in overlayStack) entry.Bounds = null;
        var rendered = new List<(OverlayEntry Entry, List<string> Lines, int Row, int Col, int Width)>();
        var minLines = result.Count;
        foreach (var entry in overlayStack.Where(IsOverlayVisible).OrderBy(entry => entry.FocusOrder).ToList())
        {
            var (width, _, _, maxHeight) = ResolveOverlayLayout(entry.Options, 0, termWidth, termHeight);
            var overlayLines = ResolveFakeCursors(entry.Component.Render(width));
            if (maxHeight is { } mh && overlayLines.Count > mh) overlayLines.RemoveRange(mh, overlayLines.Count - mh);
            var (_, row, col, _) = ResolveOverlayLayout(entry.Options, overlayLines.Count, termWidth, termHeight);
            entry.Bounds = new(row, col, width, overlayLines.Count);
            rendered.Add((entry, overlayLines, row, col, width));
            minLines = Math.Max(minLines, row + overlayLines.Count);
        }
        renderedOverlayLayouts = rendered.Select(r => (r.Entry, r.Row, r.Col, r.Width, r.Lines.Count)).ToList();
        var workingHeight = Math.Max(Math.Max(result.Count, termHeight), minLines);
        while (result.Count < workingHeight) result.Add("");
        var viewportStart = Math.Max(0, workingHeight - termHeight);
        // Composite each overlay, back to front. Hiding images per overlay also hides images drawn by overlays below it.
        foreach (var (_, overlayLines, row, col, w) in rendered)
        {
            HideImagesUnderOverlay(result, new(row, col, w, overlayLines.Count), viewportStart);
            for (var i = 0; i < overlayLines.Count; i++)
            {
                var index = viewportStart + row + i;
                if (index < 0 || index >= result.Count) continue;
                var line = TextUtils.VisibleWidth(overlayLines[i]) > w ? TextUtils.SliceByColumn(overlayLines[i], 0, w, true) : overlayLines[i];
                result[index] = CompositeLine(result[index], line, col, w, termWidth);
            }
        }
        // Remote snapshot reads can arrive while a component render/visibility callback is in flight. Keep the previous
        // completed layout stable until this composition commits, rather than exposing the temporary Bounds=null above.
        foreach (var entry in overlayStack) entry.LastRenderedBounds = entry.Bounds;
        return result;
    }

    /// <summary>Resolves fake cursor markers to reverse video. When the hardware cursor is shown, a fake cursor directly after
    /// <see cref="CursorMarker"/> is dropped because the terminal cursor is drawn there. Fake cursors of components without focus
    /// have no <see cref="CursorMarker"/> and stay visible.</summary>
    protected List<string> ResolveFakeCursors(IReadOnlyList<string> lines)
    {
        var result = new List<string>(lines.Count);
        for (var index = 0; index < lines.Count; index++) result.Add(ResolveFakeCursor(lines[index]));
        return result;
    }

    /// <summary>Resolves fake cursor markers of one line; see <see cref="ResolveFakeCursors"/>.</summary>
    protected string ResolveFakeCursor(string line)
    {
        if (!line.Contains(FakeCursorStart, StringComparison.Ordinal)) return line;
        var resolved = showHardwareCursor ? FocusedFakeCursor.Replace(line, "$1$2", 1) : line;
        return resolved.Replace(FakeCursorStart, "\u001b[7m", StringComparison.Ordinal).Replace(FakeCursorEnd, "\u001b[27m", StringComparison.Ordinal);
    }

    protected static List<string> ApplyLineResets(List<string> lines)
    {
        for (var i = 0; i < lines.Count; i++)
            if (!TerminalImage.IsImageLine(lines[i])) lines[i] = PrepareTextLine(lines[i]) + SegmentReset;
        return lines;
    }

    /// <summary>Make a text line ready for the terminal except for the trailing <see cref="SegmentReset"/>: drop cursor markers and normalize it.</summary>
    protected static string PrepareTextLine(string line) =>
        TextUtils.NormalizeTerminalOutput(line.Contains(CursorMarker, StringComparison.Ordinal) ? line.Replace(CursorMarker, "", StringComparison.Ordinal) : line);

    /// <summary>Composites overlay content into a line at a fixed column.</summary>
    public static string CompositeLine(string baseLine, string overlayLine, int startCol, int overlayWidth, int totalWidth)
    {
        if (TerminalImage.IsImageLine(baseLine)) return baseLine;
        var afterStart = startCol + overlayWidth;
        var segments = TextUtils.ExtractSegments(baseLine, startCol, afterStart, totalWidth - afterStart, true);
        var overlay = TextUtils.SliceWithWidth(overlayLine, 0, overlayWidth, true);
        var beforePad = Math.Max(0, startCol - segments.BeforeWidth);
        var overlayPad = Math.Max(0, overlayWidth - overlay.Width);
        var actualBefore = Math.Max(startCol, segments.BeforeWidth);
        var actualOverlay = Math.Max(overlayWidth, overlay.Width);
        var afterTarget = Math.Max(0, totalWidth - actualBefore - actualOverlay);
        var afterPad = Math.Max(0, afterTarget - segments.AfterWidth);
        var result = segments.Before + new string(' ', beforePad) + SegmentReset + overlay.Text + new string(' ', overlayPad) + SegmentReset + segments.After + new string(' ', afterPad);
        return TextUtils.VisibleWidth(result) <= totalWidth ? result : TextUtils.SliceByColumn(result, 0, totalWidth, true);
    }

    /// <summary>Finds and strips the cursor marker in the visible viewport (bottom <paramref name="height"/> lines).</summary>
    protected static (int Row, int Col)? ExtractCursorPosition(List<string> lines, int height)
    {
        var top = Math.Max(0, lines.Count - height);
        for (var row = lines.Count - 1; row >= top; row--)
        {
            var line = lines[row]; var index = line.IndexOf(CursorMarker, StringComparison.Ordinal);
            if (index == -1) continue;
            var col = TextUtils.VisibleWidth(line[..index]);
            lines[row] = line.Replace(CursorMarker, "", StringComparison.Ordinal);
            return (row, col);
        }
        return null;
    }
}
