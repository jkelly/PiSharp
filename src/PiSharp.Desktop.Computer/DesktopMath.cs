// Decision 0021: the parts of LocalDesktopTarget that are plain arithmetic or planning, kept apart from the Win32 calls so the tests can check
// them without touching the screen, the mouse or the keyboard.
namespace PiSharp.Desktop.Computer;

internal static class DesktopGeometry
{
    /// <summary>The size of a capture of an <paramref name="areaWidth"/> by <paramref name="areaHeight"/> area whose longer side is at most
    /// <paramref name="maxLongEdge"/>: the aspect kept, never scaled up, at least 1 pixel each way.</summary>
    public static (int Width, int Height) OutputSize(int areaWidth, int areaHeight, int maxLongEdge)
    {
        if (areaWidth <= 0 || areaHeight <= 0) throw new ComputerException("invalid", $"The capture area is {areaWidth} by {areaHeight}; it must be at least 1 by 1.");
        if (maxLongEdge <= 0) throw new ComputerException("invalid", $"maxLongEdge is {maxLongEdge}; it must be at least 1.");
        var longEdge = Math.Max(areaWidth, areaHeight);
        if (longEdge <= maxLongEdge) return (areaWidth, areaHeight);
        var scale = (double)maxLongEdge / longEdge;
        return areaWidth >= areaHeight
            ? (maxLongEdge, Math.Clamp((int)Math.Round(areaHeight * scale), 1, maxLongEdge))
            : (Math.Clamp((int)Math.Round(areaWidth * scale), 1, maxLongEdge), maxLongEdge);
    }

    /// <summary>The SendInput MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK coordinates (0 to 65535) of physical point (<paramref name="x"/>,
    /// <paramref name="y"/>) on virtual desk <paramref name="virtualDesk"/>.</summary>
    /// <remarks>Windows maps an absolute coordinate n back to the pixel <c>origin + (n * size) / 65536</c> (rounded down). This picks n in the
    /// middle of the range that maps to the pixel, floor((2p + 1) * 32768 / size), so every pixel round-trips exactly (for sizes up to 32768)
    /// and a rounding difference on the other side can't move it to a neighbour. The first and last pixels map to just inside 0 and 65535
    /// rather than to them exactly. A point off the desk is clamped to its edge.</remarks>
    public static (int X, int Y) NormalizeAbsolute(int x, int y, ScreenRect virtualDesk) =>
        (Normalize(x - virtualDesk.X, virtualDesk.Width), Normalize(y - virtualDesk.Y, virtualDesk.Height));

    /// <summary>The pixel Windows moves to for absolute coordinate <paramref name="n"/> (the inverse of <see cref="NormalizeAbsolute"/>).</summary>
    public static int Denormalize(int n, int origin, int size) => origin + (int)((long)n * size >> 16);

    private static int Normalize(int offset, int size)
    {
        if (size <= 1) return 0;
        offset = Math.Clamp(offset, 0, size - 1);
        return (int)Math.Min(65535, (2L * offset + 1) * 32768 / size);
    }

    /// <summary>Whether a window with bounds <paramref name="window"/> is full screen on a monitor with bounds <paramref name="monitor"/>:
    /// it covers the whole monitor and either has no caption or matches the monitor exactly (a maximized captioned window overhangs it by its
    /// borders, so it doesn't count).</summary>
    public static bool IsFullScreen(ScreenRect window, ScreenRect monitor, bool hasCaption)
    {
        if (monitor.Width <= 0 || monitor.Height <= 0) return false;
        var covers = window.X <= monitor.X && window.Y <= monitor.Y && window.Right >= monitor.Right && window.Bottom >= monitor.Bottom;
        return covers && (!hasCaption || window == monitor);
    }
}

/// <summary>One keyboard event SendInput gets: a virtual key (0 for a Unicode character), a scan code or UTF-16 unit, and KEYEVENTF flags.</summary>
internal readonly record struct KeyEvent(ushort VirtualKey, ushort Scan, uint Flags)
{
    public const uint ExtendedKey = 0x0001, KeyUp = 0x0002, Unicode = 0x0004, ScanCode = 0x0008;
    public bool Up => (Flags & KeyUp) != 0;
}

internal static class InputPlan
{
    public const ushort Return = 0x0D, Tab = 0x09;

    /// <summary>The events that type <paramref name="text"/>: each UTF-16 unit (both halves of a surrogate pair, in order) pressed and released
    /// as a Unicode character; "\n" as Enter, "\t" as Tab, "\r" skipped (so "\r\n" is one Enter).</summary>
    public static List<KeyEvent> Text(ReadOnlySpan<char> text)
    {
        var events = new List<KeyEvent>(text.Length * 2);
        foreach (var unit in text)
        {
            switch (unit)
            {
                case '\r': break;
                case '\n': events.Add(new(Return, 0, 0)); events.Add(new(Return, 0, KeyEvent.KeyUp)); break;
                case '\t': events.Add(new(Tab, 0, 0)); events.Add(new(Tab, 0, KeyEvent.KeyUp)); break;
                default: events.Add(new(0, unit, KeyEvent.Unicode)); events.Add(new(0, unit, KeyEvent.Unicode | KeyEvent.KeyUp)); break;
            }
        }
        return events;
    }

    /// <summary>Splits <paramref name="text"/> into pieces of at most <paramref name="size"/> UTF-16 units, never between the halves of a
    /// surrogate pair.</summary>
    public static List<string> Batches(string text, int size = 50)
    {
        ArgumentNullException.ThrowIfNull(text);
        var batches = new List<string>();
        for (var start = 0; start < text.Length;)
        {
            var length = Math.Min(size, text.Length - start);
            // Don't end a piece on the first half of a pair: shorten it, or (a piece of one unit) take the second half too.
            if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1])) length += length > 1 ? -1 : 1;
            batches.Add(text.Substring(start, length));
            start += length;
        }
        return batches;
    }

    /// <summary>The events that press <paramref name="chord"/>: modifiers down in order, the key down and up, modifiers up in reverse order.
    /// Extended keys carry KEYEVENTF_EXTENDEDKEY.</summary>
    public static List<KeyEvent> Chord(KeyChord chord)
    {
        ArgumentNullException.ThrowIfNull(chord);
        var events = new List<KeyEvent>();
        foreach (var modifier in chord.Modifiers) events.Add(Key(modifier, up: false));
        if (chord.Key is { } key) { events.Add(Key(key, up: false)); events.Add(Key(key, up: true)); }
        for (var i = chord.Modifiers.Count - 1; i >= 0; i--) events.Add(Key(chord.Modifiers[i], up: true));
        return events;
    }

    private static KeyEvent Key(ushort code, bool up) =>
        new(code, 0, (KeyChord.IsExtended(code) ? KeyEvent.ExtendedKey : 0) | (up ? KeyEvent.KeyUp : 0));
}

/// <summary>Tells the person's input from the target's own, by time. GetLastInputInfo counts injected input too, so a last-input tick that
/// falls within <see cref="Window"/> milliseconds after the target's own last injection is taken as the target's, and the person's last input
/// stays what it was. A heuristic: the person's input inside that window is missed until they do something else.</summary>
internal sealed class PersonInputClock(uint initialTick)
{
    public const uint Window = 150;
    private readonly Lock gate = new();
    private uint person = initialTick;
    private uint? injected;

    /// <summary>The tick of the person's last input as last observed.</summary>
    public uint Person { get { lock (gate) return person; } }

    /// <summary>Records that the target is about to inject input at <paramref name="tick"/> (Environment.TickCount).</summary>
    public void Injecting(uint tick)
    {
        lock (gate) injected = tick;
    }

    /// <summary>The tick of the person's last input, given GetLastInputInfo's <paramref name="lastInputTick"/>.</summary>
    public uint Observe(uint lastInputTick)
    {
        lock (gate)
        {
            if (injected is { } ours && unchecked(lastInputTick - ours) <= Window) return person;
            // A tick before our own last injection is still a real newer reading only when it moved forward.
            if (unchecked((int)(lastInputTick - person)) > 0) person = lastInputTick;
            return person;
        }
    }

    /// <summary>The time of <paramref name="tick"/>, given the current tick <paramref name="nowTick"/> and time <paramref name="now"/>.</summary>
    public static DateTimeOffset ToTime(uint tick, uint nowTick, DateTimeOffset now) => now - TimeSpan.FromMilliseconds(unchecked(nowTick - tick));
}
