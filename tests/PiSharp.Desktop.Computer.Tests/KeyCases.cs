using PiSharp.Desktop.Computer;

// KeyChord.Parse: modifiers, aliases, function keys, the literal plus and the refusals.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> KeyCases()
    {
        yield return Case("key.ctrl-shift-s", () =>
        {
            var chord = KeyChord.Parse("ctrl+shift+s");
            Sequence([KeyChord.Control, KeyChord.Shift], chord.Modifiers, "modifiers in order");
            Equal((ushort?)'S', chord.Key, "key");
            Equal("ctrl+shift+s", chord.ToString(), "text");
        });
        yield return Case("key.case-and-spaces", () =>
        {
            var chord = KeyChord.Parse("  CTRL + Alt + Delete ");
            Sequence([KeyChord.Control, KeyChord.Alt], chord.Modifiers, "modifiers");
            Equal((ushort?)0x2E, chord.Key, "delete");
            Equal("CTRL + Alt + Delete", chord.Text, "trimmed text");
        });
        yield return Case("key.aliases", () =>
        {
            Sequence([KeyChord.Windows], KeyChord.Parse("cmd+c").Modifiers, "cmd");
            Sequence([KeyChord.Windows], KeyChord.Parse("super+e").Modifiers, "super");
            Sequence([KeyChord.Windows], KeyChord.Parse("meta+r").Modifiers, "meta");
            Sequence([KeyChord.Alt], KeyChord.Parse("option+x").Modifiers, "option");
            Sequence([KeyChord.Control], KeyChord.Parse("control+z").Modifiers, "control");
            Equal((ushort?)0x0D, KeyChord.Parse("Enter").Key, "enter");
            Equal((ushort?)0x0D, KeyChord.Parse("return").Key, "return");
            Equal((ushort?)0x1B, KeyChord.Parse("esc").Key, "esc");
            Equal((ushort?)0x22, KeyChord.Parse("pgdn").Key, "pgdn");
            Equal((ushort?)0x25, KeyChord.Parse("arrowleft").Key, "arrowleft");
            Equal((ushort?)0x20, KeyChord.Parse("space").Key, "space");
            Equal((ushort?)'7', KeyChord.Parse("7").Key, "digit");
            Equal((ushort?)0xBD, KeyChord.Parse("ctrl+-").Key, "minus");
        });
        yield return Case("key.f-keys", () =>
        {
            Equal((ushort?)0x70, KeyChord.Parse("f1").Key, "f1");
            Equal((ushort?)0x7B, KeyChord.Parse("F12").Key, "F12");
            Equal((ushort?)0x87, KeyChord.Parse("f24").Key, "f24");
            var altF4 = KeyChord.Parse("alt+f4");
            Sequence([KeyChord.Alt], altF4.Modifiers, "alt+f4 modifiers");
            Equal((ushort?)0x73, altF4.Key, "f4");
            Throws("invalid", () => KeyChord.Parse("f25"), "f25");
            Throws("invalid", () => KeyChord.Parse("f0"), "f0");
            Throws("invalid", () => KeyChord.Parse("f-1"), "f-1");
            Throws("invalid", () => KeyChord.Parse("f 1"), "f 1 (inner space)");
        });
        yield return Case("key.plus", () =>
        {
            var chord = KeyChord.Parse("ctrl++");
            Sequence([KeyChord.Control], chord.Modifiers, "ctrl++ modifiers");
            Equal((ushort?)0xBB, chord.Key, "ctrl++ key");
            Equal((ushort?)0xBB, KeyChord.Parse("+").Key, "+ alone");
            Equal(0, KeyChord.Parse("+").Modifiers.Count, "+ alone has no modifiers");
            Equal((ushort?)0xBB, KeyChord.Parse("ctrl+plus").Key, "ctrl+plus");
            var shifted = KeyChord.Parse("ctrl+shift++");
            Sequence([KeyChord.Control, KeyChord.Shift], shifted.Modifiers, "ctrl+shift++ modifiers");
        });
        yield return Case("key.modifiers-only", () =>
        {
            var chord = KeyChord.Parse("shift");
            Sequence([KeyChord.Shift], chord.Modifiers, "shift");
            Equal((ushort?)null, chord.Key, "no key");
            Sequence([KeyChord.Control], KeyChord.Parse("ctrl+control+a").Modifiers, "a repeated modifier counts once");
        });
        yield return Case("key.errors", () =>
        {
            Throws("invalid", () => KeyChord.Parse(""), "empty");
            Throws("invalid", () => KeyChord.Parse("   "), "blank");
            Throws("invalid", () => KeyChord.Parse("ctrl+"), "trailing plus");
            Throws("invalid", () => KeyChord.Parse("+ctrl"), "leading plus");
            Throws("invalid", () => KeyChord.Parse("ctrl++a"), "empty key between pluses");
            Throws("invalid", () => KeyChord.Parse("a+b"), "two keys");
            Throws("invalid", () => KeyChord.Parse("ctrl+nope"), "unknown key");
            Throws("invalid", () => KeyChord.Parse("ctrl+é"), "non-ASCII letter");
        });
        yield return Case("key.extended", () =>
        {
            Check(KeyChord.IsExtended(0x2E), "delete is extended");
            Check(KeyChord.IsExtended(0x26), "up is extended");
            Check(KeyChord.IsExtended(0x5B), "the Windows key is extended");
            Check(!KeyChord.IsExtended('A'), "A is not extended");
            Check(!KeyChord.IsExtended(0x0D), "enter is not extended");
            Check(!KeyChord.IsExtended(KeyChord.Control), "left control is not extended");
        });
    }
}
