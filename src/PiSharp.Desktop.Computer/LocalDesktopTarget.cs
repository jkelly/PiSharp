// Decision 0021: the person's own Windows desktop as an IComputerTarget, through plain Win32 (see Native.cs). Every call runs with the thread's
// DPI awareness set to per-monitor v2 (and put back afterwards), so every coordinate is a physical pixel of the virtual desk. Capture is GDI
// (StretchBlt with HALFTONE into a top-down 32-bit DIB, CAPTUREBLT so layered windows show; nothing is excluded here: the app's own banner
// excludes itself with WDA_EXCLUDEFROMCAPTURE). Input is SendInput, every event tagged with InjectedTag in dwExtraInfo. The arithmetic and
// event planning are in DesktopMath.cs, where the tests reach them without touching the screen.
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static PiSharp.Desktop.Computer.Native;

namespace PiSharp.Desktop.Computer;

/// <summary>This Windows desktop: its monitors, windows, screen, mouse and keyboard.</summary>
[SupportedOSPlatform("windows")]
public sealed class LocalDesktopTarget : IComputerTarget
{
    /// <summary>The dwExtraInfo every event this target injects carries ("PiSh").</summary>
    public const long InjectedTag = 0x50695368;

    private const uint MouseMove = 0x0001, LeftDown = 0x0002, LeftUp = 0x0004, RightDown = 0x0008, RightUp = 0x0010, MiddleDown = 0x0020,
        MiddleUp = 0x0040, Wheel = 0x0800, HWheel = 0x1000, VirtualDesk = 0x4000, Absolute = 0x8000;
    private const int WheelDelta = 120, ClickGapMs = 60, DragSteps = 10, DragMs = 300, TypeGapMs = 5;

    private const string ElevatedMessage =
        "Windows blocked the input: the window in front belongs to an administrator app, which a normal app can't control.";

    private readonly PersonInputClock clock;
    private readonly Lazy<bool> selfElevated = new(() => ProcessElevated(GetCurrentProcess()) == true);

    public LocalDesktopTarget() => clock = new PersonInputClock(LastInputTick() ?? unchecked((uint)Environment.TickCount));

    public string Kind => "local";

    public unsafe IReadOnlyList<DisplayInfo> Displays() => PerMonitor(() =>
    {
        var monitors = new List<nint>();
        var handle = GCHandle.Alloc(monitors);
        try { EnumDisplayMonitors(0, null, &CollectMonitor, GCHandle.ToIntPtr(handle)); }
        finally { handle.Free(); }
        var found = new List<(ScreenRect Bounds, bool Primary, double Scale)>();
        foreach (var monitor in monitors)
        {
            var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
            if (GetMonitorInfo(monitor, &info) == 0) continue;
            var scale = GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX > 0 ? dpiX / 96.0 : 1.0;
            found.Add((Rect(info.rcMonitor), (info.dwFlags & MONITORINFOF_PRIMARY) != 0, scale));
        }
        return (IReadOnlyList<DisplayInfo>)[.. found.OrderByDescending(m => m.Primary).ThenBy(m => m.Bounds.X).ThenBy(m => m.Bounds.Y)
            .Select((m, index) => new DisplayInfo(index, m.Bounds, m.Primary, m.Scale))];
    });

    public unsafe IReadOnlyList<WindowInfo> Windows() => PerMonitor(() =>
    {
        var handles = new List<nint>();
        var handle = GCHandle.Alloc(handles);
        try { EnumWindows(&CollectWindow, GCHandle.ToIntPtr(handle)); }
        finally { handle.Free(); }
        var foreground = GetForegroundWindow();
        var processes = new Dictionary<uint, (string App, bool Elevated)>();
        var windows = new List<WindowInfo>();
        foreach (var hwnd in handles)
        {
            if (IsWindowVisible(hwnd) == 0 || IsCloaked(hwnd)) continue;
            if (((long)GetWindowLongPtr(hwnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) continue;
            if (Describe(hwnd, foreground, processes) is { } window) windows.Add(window);
        }
        return (IReadOnlyList<WindowInfo>)windows;
    });

    public WindowInfo? Foreground() => PerMonitor(() =>
    {
        var foreground = GetForegroundWindow();
        if (foreground == 0 || foreground == GetDesktopWindow() || foreground == GetShellWindow()) return null;
        return Describe(foreground, foreground, [], requireTitle: false);
    });

    public Task<ScreenImage> CaptureAsync(ScreenRect area, int maxLongEdge, CancellationToken cancellationToken)
    {
        var (width, height) = DesktopGeometry.OutputSize(area.Width, area.Height, maxLongEdge);
        return Task.Run(() => PerMonitor(() => Capture(area, width, height)), cancellationToken);
    }

    public async Task FocusAsync(long handle, CancellationToken cancellationToken)
    {
        var hwnd = (nint)handle;
        PerMonitor(() =>
        {
            if (IsWindow(hwnd) == 0) throw new ComputerException("not_found", $"No window has handle {handle}; list the windows again.");
            if (IsIconic(hwnd) != 0) ShowWindow(hwnd, SW_RESTORE);
            if (SetForegroundWindow(hwnd) != 0 && GetForegroundWindow() == hwnd) return 0;
            // Windows refuses SetForegroundWindow from a process that isn't in front; sharing the foreground thread's input state lifts that.
            var current = GetCurrentThreadId();
            var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
            var attached = foregroundThread != 0 && foregroundThread != current && AttachThreadInput(current, foregroundThread, 1) != 0;
            try
            {
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached) AttachThreadInput(current, foregroundThread, 0);
            }
            return 0;
        });
        for (var i = 0; i < 10; i++)
        {
            if (GetForegroundWindow() == hwnd) return;
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
        if (GetForegroundWindow() != hwnd)
            throw new ComputerException("failed", $"Windows did not bring window {handle} to the front; it may be refusing focus right now.");
    }

    public Task MoveAsync(int x, int y, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Send([MoveTo(x, y)]);
        return Task.CompletedTask;
    }

    public async Task ClickAsync(int x, int y, MouseButton button, int count, CancellationToken cancellationToken)
    {
        if (count is < 1 or > 3) throw new ComputerException("invalid", $"count is {count}; click 1 to 3 times.");
        cancellationToken.ThrowIfCancellationRequested();
        var (down, up) = button switch
        {
            MouseButton.Left => (LeftDown, LeftUp),
            MouseButton.Right => (RightDown, RightUp),
            MouseButton.Middle => (MiddleDown, MiddleUp),
            _ => throw new ComputerException("invalid", $"Unknown mouse button {button}."),
        };
        Send([MoveTo(x, y)]);
        for (var i = 0; i < count; i++)
        {
            if (i > 0) await Task.Delay(ClickGapMs, cancellationToken).ConfigureAwait(false);
            Send([Mouse(0, 0, 0, down), Mouse(0, 0, 0, up)]);
        }
    }

    public async Task DragAsync((int X, int Y) from, (int X, int Y) to, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Send([MoveTo(from.X, from.Y), Mouse(0, 0, 0, LeftDown)]);
        try
        {
            for (var step = 1; step <= DragSteps; step++)
            {
                await Task.Delay(DragMs / DragSteps, cancellationToken).ConfigureAwait(false);
                var x = from.X + (int)Math.Round((to.X - from.X) * (double)step / DragSteps);
                var y = from.Y + (int)Math.Round((to.Y - from.Y) * (double)step / DragSteps);
                Send([MoveTo(x, y)]);
            }
        }
        finally
        {
            // Released even when cancelled, so the button is never left held down.
            Send([Mouse(0, 0, 0, LeftUp)]);
        }
    }

    public Task ScrollAsync(int x, int y, int dx, int dy, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var events = new List<INPUT> { MoveTo(x, y) };
        if (dy != 0) events.Add(Mouse(0, 0, unchecked((uint)(-WheelDelta * dy)), Wheel));
        if (dx != 0) events.Add(Mouse(0, 0, unchecked((uint)(WheelDelta * dx)), HWheel));
        Send([.. events]);
        return Task.CompletedTask;
    }

    // One character per SendInput call, a few milliseconds apart. Windows 11 Notepad turns a burst of KEYEVENTF_UNICODE events into dots
    // after the first word ("PiSharp ..................."), in one call or in back-to-back calls; a 2 ms gap was enough on the C6 run, so
    // TypeGapMs leaves room. A surrogate pair stays in one call. Thread.Sleep, not Task.Delay, because Task.Delay waits a timer tick (~15 ms).
    public Task TypeAsync(string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Task.Run(() =>
        {
            foreach (var key in InputPlan.Batches(text, 1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var events = InputPlan.Text(key);
                if (events.Count == 0) continue;
                Send([.. events.Select(Keyboard)]);
                Thread.Sleep(TypeGapMs);
            }
        }, cancellationToken);
    }

    public Task KeyAsync(KeyChord chord, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chord);
        cancellationToken.ThrowIfCancellationRequested();
        var events = InputPlan.Chord(chord);
        if (events.Count > 0) Send([.. events.Select(Keyboard)]);
        return Task.CompletedTask;
    }

    public DateTimeOffset LastPersonInputAt()
    {
        var now = DateTimeOffset.UtcNow;
        var nowTick = unchecked((uint)Environment.TickCount);
        var person = LastInputTick() is { } tick ? clock.Observe(tick) : clock.Person;
        return PersonInputClock.ToTime(person, nowTick, now);
    }

    // Runs body with the thread's DPI awareness set to per-monitor v2, then puts the old awareness back.
    private static T PerMonitor<T>(Func<T> body)
    {
        var previous = SetThreadDpiAwarenessContext(DpiAwarenessPerMonitorV2);
        try { return body(); }
        finally { if (previous != 0) SetThreadDpiAwarenessContext(previous); }
    }

    private static unsafe ScreenImage Capture(ScreenRect area, int width, int height)
    {
        var screen = GetDC(0);
        if (screen == 0) throw new ComputerException("unavailable", "The screen can't be captured: there is no interactive desktop (it may be locked).");
        nint memory = 0, bitmap = 0, old = 0;
        try
        {
            memory = CreateCompatibleDC(screen);
            if (memory == 0) throw new ComputerException("failed", "Windows could not create a drawing context for the screenshot.");
            var header = new BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = width, biHeight = -height, biPlanes = 1, biBitCount = 32, biCompression = 0,
            };
            void* bits;
            bitmap = CreateDIBSection(memory, &header, 0, &bits, 0, 0);
            if (bitmap == 0 || bits == null) throw new ComputerException("failed", $"Windows could not create a {width} by {height} screenshot bitmap.");
            old = SelectObject(memory, bitmap);
            int copied;
            if (width == area.Width && height == area.Height)
                copied = BitBlt(memory, 0, 0, width, height, screen, area.X, area.Y, SRCCOPY | CAPTUREBLT);
            else
            {
                SetStretchBltMode(memory, HALFTONE);
                SetBrushOrgEx(memory, 0, 0, null);
                copied = StretchBlt(memory, 0, 0, width, height, screen, area.X, area.Y, area.Width, area.Height, SRCCOPY | CAPTUREBLT);
            }
            if (copied == 0) throw new ComputerException("unavailable", "The screen can't be captured right now (a locked or secure desktop).");
            GdiFlush();
            var png = Png.Encode(new ReadOnlySpan<byte>(bits, checked(width * height * 4)), width, height);
            return new ScreenImage(png, area, width, height);
        }
        finally
        {
            if (old != 0) SelectObject(memory, old);
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
            ReleaseDC(0, screen);
        }
    }

    private static unsafe WindowInfo? Describe(nint hwnd, nint foreground, Dictionary<uint, (string App, bool Elevated)> processes,
        bool requireTitle = true)
    {
        var length = GetWindowTextLength(hwnd);
        var title = "";
        if (length > 0)
        {
            var buffer = new char[length + 1];
            int copied;
            fixed (char* text = buffer) copied = GetWindowText(hwnd, text, buffer.Length);
            title = new string(buffer, 0, Math.Max(0, copied));
        }
        if (requireTitle && title.Length == 0) return null;
        GetWindowThreadProcessId(hwnd, out var processId);
        if (!processes.TryGetValue(processId, out var process)) processes[processId] = process = Process(processId);
        var bounds = Bounds(hwnd);
        var minimized = IsIconic(hwnd) != 0;
        var fullScreen = false;
        if (!minimized)
        {
            var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
            var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (monitor != 0 && GetMonitorInfo(monitor, &info) != 0)
                fullScreen = DesktopGeometry.IsFullScreen(bounds, Rect(info.rcMonitor), ((long)GetWindowLongPtr(hwnd, GWL_STYLE) & WS_CAPTION) == WS_CAPTION);
        }
        return new WindowInfo(hwnd, process.App, (int)processId, title, bounds, minimized, hwnd == foreground, fullScreen, process.Elevated);
    }

    private static unsafe ScreenRect Bounds(nint hwnd)
    {
        RECT rect = default;
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, &rect, sizeof(RECT)) != 0 && GetWindowRect(hwnd, &rect) == 0) return default;
        return Rect(rect);
    }

    private static unsafe bool IsCloaked(nint hwnd)
    {
        int cloaked = 0;
        return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, &cloaked, sizeof(int)) == 0 && cloaked != 0;
    }

    // The process's name (lower case, no ".exe"; "" when it can't be read) and whether it runs elevated. A process this one may not even
    // open for limited query (access denied) is taken as elevated; one that can't be opened for another reason is not.
    private static unsafe (string App, bool Elevated) Process(uint processId)
    {
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, processId);
        if (process == 0) return ("", Marshal.GetLastPInvokeError() == ERROR_ACCESS_DENIED);
        try
        {
            var app = "";
            var buffer = stackalloc char[1024];
            var size = 1024u;
            if (QueryFullProcessImageName(process, 0, buffer, ref size) != 0 && size > 0)
                app = Path.GetFileNameWithoutExtension(new string(buffer, 0, (int)size)).ToLowerInvariant();
            return (app, ProcessElevated(process) ?? false);
        }
        finally { CloseHandle(process); }
    }

    // TokenElevation of an open process: true, false, or null when it can't be read (access denied to the token counts as elevated).
    private static unsafe bool? ProcessElevated(nint process)
    {
        if (OpenProcessToken(process, TOKEN_QUERY, out var token) == 0) return Marshal.GetLastPInvokeError() == ERROR_ACCESS_DENIED ? true : null;
        try
        {
            uint elevation = 0;
            return GetTokenInformation(token, TokenElevation, &elevation, sizeof(uint), out _) != 0 ? elevation != 0 : null;
        }
        finally { CloseHandle(token); }
    }

    private bool ForegroundElevated()
    {
        var foreground = GetForegroundWindow();
        if (foreground == 0) return false;
        GetWindowThreadProcessId(foreground, out var processId);
        return processId != 0 && Process(processId).Elevated;
    }

    // Sends events, tagged and timed for the person-input heuristic. Before sending, an elevated window in front of a non-elevated app is
    // refused up front (UIPI drops such input, and SendInput doesn't always say so); after, a short count is refused the same way.
    private unsafe void Send(INPUT[] events)
    {
        if (events.Length == 0) return;
        if (!selfElevated.Value && ForegroundElevated()) throw new ComputerException("elevated", ElevatedMessage);
        for (var i = 0; i < events.Length; i++)
        {
            if (events[i].type == INPUT_MOUSE) events[i].u.mi.dwExtraInfo = (nint)InjectedTag;
            else events[i].u.ki.dwExtraInfo = (nint)InjectedTag;
        }
        clock.Injecting(unchecked((uint)Environment.TickCount));
        uint sent;
        fixed (INPUT* inputs = events) sent = SendInput((uint)events.Length, inputs, sizeof(INPUT));
        clock.Injecting(unchecked((uint)Environment.TickCount));
        if (sent < events.Length)
        {
            if (ForegroundElevated()) throw new ComputerException("elevated", ElevatedMessage);
            throw new ComputerException("failed", $"Windows accepted {sent} of {events.Length} input events (error {Marshal.GetLastSystemError()}).");
        }
    }

    private static INPUT MoveTo(int x, int y)
    {
        var desk = PerMonitor(() => new ScreenRect(GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN),
            GetSystemMetrics(SM_CXVIRTUALSCREEN), GetSystemMetrics(SM_CYVIRTUALSCREEN)));
        if (!desk.Contains(x, y)) throw new ComputerException("invalid", $"({x}, {y}) is off the screen, which spans {desk.X},{desk.Y} to {desk.Right - 1},{desk.Bottom - 1}.");
        var (nx, ny) = DesktopGeometry.NormalizeAbsolute(x, y, desk);
        return Mouse(nx, ny, 0, MouseMove | Absolute | VirtualDesk);
    }

    private static INPUT Mouse(int dx, int dy, uint data, uint flags) =>
        new() { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } } };

    private static INPUT Keyboard(KeyEvent key)
    {
        var scan = key.Scan;
        if ((key.Flags & KeyEvent.Unicode) == 0 && scan == 0) scan = (ushort)MapVirtualKey(key.VirtualKey, MAPVK_VK_TO_VSC);
        return new() { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = key.VirtualKey, wScan = scan, dwFlags = key.Flags } } };
    }

    private static unsafe uint? LastInputTick()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)sizeof(LASTINPUTINFO) };
        return GetLastInputInfo(&info) != 0 ? info.dwTime : null;
    }

    private static ScreenRect Rect(RECT rect) => new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);

    [UnmanagedCallersOnly]
    private static unsafe int CollectMonitor(nint monitor, nint hdc, RECT* clip, nint data)
    {
        ((List<nint>)GCHandle.FromIntPtr(data).Target!).Add(monitor);
        return 1;
    }

    [UnmanagedCallersOnly]
    private static unsafe int CollectWindow(nint hwnd, nint data)
    {
        ((List<nint>)GCHandle.FromIntPtr(data).Target!).Add(hwnd);
        return 1;
    }
}
