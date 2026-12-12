// Pi 23b38e60d3506a7fefc2b31db65e680f4d7a8350 (MIT): v1.10.0 TUI Greek/Cyrillic ASCII-width segmentation,
// TuiMainScreen RestoreRenderState image redraw sentinel, ShowHardwareCursor row invalidation, and frame row reuse.
using PiSharp.Tui;
using PiSharp.Tui.Pi;

internal static class Sync1100TuiTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> Cases()
    {
        yield return ("sync1100.text.greek-and-cyrillic-standalone-ascii-width", Run(GreekAndCyrillicWidth));
        yield return ("sync1100.tui-main-screen.restore-state-image-redraw-and-hardware-cursor", Run(RestoreStateAndHardwareCursor));
    }

    private static Func<Task> Run(Action action) => () => { action(); return Task.CompletedTask; };
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what}: expected <{expected}>, actual <{actual}>.");
    }

    private static void GreekAndCyrillicWidth()
    {
        // Greek (U+0370..U+03FF) and Cyrillic (U+0400..U+052F excluding combining marks U+0483..U+0489) render at width 1 per char.
        Equal(6, TextUtils.VisibleWidth("привет"), "cyrillic");
        Equal(3, TextUtils.VisibleWidth("αβγ"), "greek");
        Equal("пр\u001b[0m..\u001b[0m", TextUtils.TruncateToWidth("привет", 4, "..", false), "cyrillic truncate");
        Equal(2, TextUtils.VisibleWidth("а\u0483б"), "cyrillic combining mark U+0483 does not inflate width");
    }

    private static void RestoreStateAndHardwareCursor()
    {
        var terminal = new RecordingTerminal();
        var tui = new TuiMainScreen(terminal, UiLoop.CreateManual());
        var lines = new Lines("row-0", "\x1b_Ga=T,f=100;AAAA\x1b\\", "row-2");
        tui.AddChild(lines);
        tui.Start();
        try
        {
            tui.RenderNow();
            var saved = tui.CaptureRenderState();
            var restored = new TuiMainScreen(terminal, UiLoop.CreateManual());
            restored.AddChild(new Lines("row-0", "", "row-2"));
            restored.RestoreRenderState(saved);
            terminal.Writes.Clear();
            restored.RenderNow();
            var output = string.Concat(terminal.Writes);
            // Image row replaced with empty row must trigger a redraw/clear rather than leaving stale image cells.
            Check(output.Contains("\x1b[2K", StringComparison.Ordinal), "restored image row cleared: " + output);

            // Toggling ShowHardwareCursor invalidates previousPureRows and emits cursor visibility transitions.
            terminal.Writes.Clear();
            tui.ShowHardwareCursor = !tui.ShowHardwareCursor;
            tui.RenderNow();
            var cursorOut = string.Concat(terminal.Writes);
            Check(cursorOut.Contains("\x1b[?25", StringComparison.Ordinal), "hardware cursor toggle emits DECTCEM: " + cursorOut);
        }
        finally { tui.Stop(); }
    }

    private sealed class Lines(params string[] lines) : IComponent
    {
        public List<string> Values { get; } = [.. lines];
        public IReadOnlyList<string> Render(int width) => [.. Values];
        public void Invalidate() { }
    }

    private sealed class RecordingTerminal : ITerminal
    {
        public List<string> Writes { get; } = [];
        public int Columns => 40;
        public int Rows => 12;
        public bool KittyProtocolActive => false;
        public void Start(Action<string> onInput, Action onResize) { }
        public void Stop() { }
        public Task DrainInputAsync(int maxMs = 1000, int idleMs = 50) => Task.CompletedTask;
        public void Write(string data) => Writes.Add(data);
        public void HideCursor() => Writes.Add("\x1b[?25l");
        public void ShowCursor() => Writes.Add("\x1b[?25h");
        public void ClearLine() => Writes.Add("\x1b[2K");
        public void ClearFromCursor() => Writes.Add("\x1b[0J");
        public void ClearScreen() => Writes.Add("\x1b[2J\x1b[H");
        public void MoveBy(int lines) { }
        public void SetTitle(string title) { }
        public void SetProgress(bool active) { }
        public void SetProgramStatus(ProgramStatus status) { }
    }
}
