using PiSharp.Desktop.Computer;

// The keyboard event planner (what TypeAsync and KeyAsync would send, without sending it) and the person-input heuristic.
internal static partial class Program
{
    private const uint Up = KeyEvent.KeyUp, Uni = KeyEvent.Unicode, Ext = KeyEvent.ExtendedKey;

    private static IEnumerable<(string, Func<Task>)> InputCases()
    {
        yield return Case("input.text-newline", () => Sequence(
            [new KeyEvent(0, 'a', Uni), new KeyEvent(0, 'a', Uni | Up), new KeyEvent(0x0D, 0, 0), new KeyEvent(0x0D, 0, Up),
             new KeyEvent(0, 'b', Uni), new KeyEvent(0, 'b', Uni | Up)],
            InputPlan.Text("a\nb"), "a\\nb"));
        yield return Case("input.text-crlf-tab", () =>
        {
            Sequence(
                [new KeyEvent(0, 'x', Uni), new KeyEvent(0, 'x', Uni | Up), new KeyEvent(0x0D, 0, 0), new KeyEvent(0x0D, 0, Up),
                 new KeyEvent(0x09, 0, 0), new KeyEvent(0x09, 0, Up), new KeyEvent(0, 'y', Uni), new KeyEvent(0, 'y', Uni | Up)],
                InputPlan.Text("x\r\n\ty"), "x\\r\\n\\ty");
            Equal(0, InputPlan.Text("\r\r").Count, "a lone \\r types nothing");
            Equal(0, InputPlan.Text("").Count, "empty text");
        });
        yield return Case("input.text-surrogates", () =>
        {
            var text = "\U0001F600";
            Equal(2, text.Length, "a surrogate pair");
            Sequence(
                [new KeyEvent(0, 0xD83D, Uni), new KeyEvent(0, 0xD83D, Uni | Up), new KeyEvent(0, 0xDE00, Uni), new KeyEvent(0, 0xDE00, Uni | Up)],
                InputPlan.Text(text), "both halves, high first");
            Sequence([new KeyEvent(0, 'é', Uni), new KeyEvent(0, 'é', Uni | Up)], InputPlan.Text("é"), "a BMP character is one unit");
        });
        yield return Case("input.batches", () =>
        {
            var text = new string('a', 120);
            Sequence([50, 50, 20], InputPlan.Batches(text).Select(batch => batch.Length).ToList(), "120 characters");
            var straddling = new string('a', 49) + "\U0001F600" + "bc";
            var batches = InputPlan.Batches(straddling);
            Sequence([49, 4], batches.Select(batch => batch.Length).ToList(), "a pair at the boundary moves to the next batch");
            Equal(straddling, string.Concat(batches), "batches rejoin to the text");
            Equal(0, InputPlan.Batches("").Count, "empty text has no batches");
            var pairs = string.Concat(Enumerable.Repeat("\U0001F600", 40));
            var pairBatches = InputPlan.Batches(pairs);
            Check(pairBatches.All(batch => !char.IsHighSurrogate(batch[^1])), "no batch ends in a high surrogate");
            Equal(pairs, string.Concat(pairBatches), "pairs rejoin");
            // TypeAsync types one key at a time: a pair is one key.
            var keys = InputPlan.Batches("a\U0001F600b", 1);
            Sequence([1, 2, 1], keys.Select(key => key.Length).ToList(), "one unit per key, a pair as one key");
            Equal("a\U0001F600b", string.Concat(keys), "keys rejoin");
        });
        yield return Case("input.chord-order", () => Sequence(
            [new KeyEvent(KeyChord.Control, 0, 0), new KeyEvent(KeyChord.Shift, 0, 0), new KeyEvent('S', 0, 0), new KeyEvent('S', 0, Up),
             new KeyEvent(KeyChord.Shift, 0, Up), new KeyEvent(KeyChord.Control, 0, Up)],
            InputPlan.Chord(KeyChord.Parse("ctrl+shift+s")), "ctrl+shift+s"));
        yield return Case("input.chord-extended", () =>
        {
            Sequence(
                [new KeyEvent(KeyChord.Control, 0, 0), new KeyEvent(KeyChord.Alt, 0, 0), new KeyEvent(0x2E, 0, Ext), new KeyEvent(0x2E, 0, Ext | Up),
                 new KeyEvent(KeyChord.Alt, 0, Up), new KeyEvent(KeyChord.Control, 0, Up)],
                InputPlan.Chord(KeyChord.Parse("ctrl+alt+delete")), "delete is extended");
            Sequence(
                [new KeyEvent(KeyChord.Windows, 0, Ext), new KeyEvent('E', 0, 0), new KeyEvent('E', 0, Up), new KeyEvent(KeyChord.Windows, 0, Ext | Up)],
                InputPlan.Chord(KeyChord.Parse("win+e")), "the Windows key is extended");
            Sequence([new KeyEvent(KeyChord.Shift, 0, 0), new KeyEvent(KeyChord.Shift, 0, Up)], InputPlan.Chord(KeyChord.Parse("shift")), "modifiers alone");
            Sequence([new KeyEvent(0x0D, 0, 0), new KeyEvent(0x0D, 0, Up)], InputPlan.Chord(KeyChord.Parse("enter")), "a key alone");
        });
        yield return Case("input.person-clock", () =>
        {
            var clock = new PersonInputClock(1000);
            Equal(1000u, clock.Observe(1000), "the starting tick");
            Equal(2000u, clock.Observe(2000), "the person types");
            clock.Injecting(3000);
            Equal(2000u, clock.Observe(3000), "our own input, at once");
            Equal(2000u, clock.Observe(3000 + PersonInputClock.Window), "our own input, at the window's end");
            Equal(3151u, clock.Observe(3151), "after the window it is the person's");
            Equal(3151u, clock.Observe(3100), "an older tick does not move it back");
            Equal(3151u, clock.Person, "the tracked tick");
        });
        yield return Case("input.person-clock-wrap", () =>
        {
            var clock = new PersonInputClock(0xFFFFFF00);
            clock.Injecting(0xFFFFFFF0);
            Equal(0xFFFFFF00u, clock.Observe(0x00000050), "our input across the tick wrap");
            Equal(0x00000200u, clock.Observe(0x00000200), "the person's input after the wrap");
            var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
            Equal(now - TimeSpan.FromSeconds(2), PersonInputClock.ToTime(1000, 3000, now), "ticks to time");
            Equal(now - TimeSpan.FromMilliseconds(512), PersonInputClock.ToTime(0xFFFFFF00, 0x100, now), "ticks to time across the wrap");
        });
    }
}
