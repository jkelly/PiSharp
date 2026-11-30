// Decision 0021: a key chord the computer_key tool presses, parsed from text such as "ctrl+shift+s", "Enter", "alt+f4" or "cmd+c" (cmd,
// win, super and meta are the Windows key). Names are case-insensitive; "+" joins keys, and a literal plus is "plus". Exactly one non-modifier
// key is required, except that a chord of modifiers alone ("shift") presses them. Keys are Win32 virtual-key codes.
namespace PiSharp.Desktop.Computer;

/// <summary>A key chord: modifiers held (in order) and one key pressed, as Win32 virtual-key codes.</summary>
public sealed record KeyChord(IReadOnlyList<ushort> Modifiers, ushort? Key, string Text)
{
    public const ushort Shift = 0x10, Control = 0x11, Alt = 0x12, Windows = 0x5B;

    private static readonly Dictionary<string, ushort> ModifierNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = Control, ["control"] = Control, ["shift"] = Shift, ["alt"] = Alt, ["option"] = Alt,
        ["win"] = Windows, ["windows"] = Windows, ["cmd"] = Windows, ["command"] = Windows, ["super"] = Windows, ["meta"] = Windows,
    };

    private static readonly Dictionary<string, ushort> KeyNames = Build();

    /// <summary>Whether <paramref name="code"/> is an extended key (SendInput needs KEYEVENTF_EXTENDEDKEY for it).</summary>
    public static bool IsExtended(ushort code) => code is >= 0x21 and <= 0x2E or 0x5B or 0x5C or 0x5D or 0x6F or 0x90 or 0xA3 or 0xA5;

    /// <summary>Parses <paramref name="text"/>.</summary>
    /// <exception cref="ComputerException"><c>invalid</c>: an unknown key name, or more than one non-modifier key.</exception>
    public static KeyChord Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ComputerException("invalid", "keys is empty; give a chord such as \"ctrl+s\" or \"enter\".");
        var trimmed = text.Trim();
        // "ctrl++" is ctrl and plus; "+" alone is plus.
        var parts = trimmed == "+" ? ["plus"] : trimmed.EndsWith("++", StringComparison.Ordinal)
            ? [.. trimmed[..^2].Split('+', StringSplitOptions.TrimEntries), "plus"]
            : trimmed.Split('+', StringSplitOptions.TrimEntries);
        var modifiers = new List<ushort>(); ushort? key = null;
        foreach (var part in parts)
        {
            if (part.Length == 0) throw new ComputerException("invalid", $"\"{text}\" has an empty key between two '+'.");
            if (ModifierNames.TryGetValue(part, out var modifier))
            {
                if (!modifiers.Contains(modifier)) modifiers.Add(modifier);
                continue;
            }
            if (key is not null) throw new ComputerException("invalid", $"\"{text}\" names more than one key; press one key with modifiers per call.");
            key = Lookup(part) ?? throw new ComputerException("invalid", $"Unknown key \"{part}\" in \"{text}\". Use names such as enter, tab, escape, backspace, delete, up, down, left, right, home, end, pageup, pagedown, f1-f24, a-z, 0-9 or space.");
        }
        return new KeyChord(modifiers, key, trimmed);
    }

    private static ushort? Lookup(string name)
    {
        if (KeyNames.TryGetValue(name, out var code)) return code;
        if (name.Length == 1)
        {
            var c = char.ToUpperInvariant(name[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') return c;
        }
        if (name.Length is 2 or 3 && (name[0] is 'f' or 'F') && int.TryParse(name.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var f) && f is >= 1 and <= 24) return (ushort)(0x70 + f - 1);
        return null;
    }

    private static Dictionary<string, ushort> Build()
    {
        var names = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
        {
            ["enter"] = 0x0D, ["return"] = 0x0D, ["tab"] = 0x09, ["escape"] = 0x1B, ["esc"] = 0x1B, ["space"] = 0x20, ["backspace"] = 0x08,
            ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["ins"] = 0x2D, ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pgup"] = 0x21,
            ["pagedown"] = 0x22, ["pgdn"] = 0x22, ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
            ["arrowup"] = 0x26, ["arrowdown"] = 0x28, ["arrowleft"] = 0x25, ["arrowright"] = 0x27,
            ["capslock"] = 0x14, ["numlock"] = 0x90, ["scrolllock"] = 0x91, ["printscreen"] = 0x2C, ["prtsc"] = 0x2C, ["pause"] = 0x13,
            ["menu"] = 0x5D, ["apps"] = 0x5D, ["contextmenu"] = 0x5D,
            ["plus"] = 0xBB, ["minus"] = 0xBD, ["comma"] = 0xBC, ["period"] = 0xBE, ["semicolon"] = 0xBA, ["slash"] = 0xBF, ["backslash"] = 0xDC,
            ["quote"] = 0xDE, ["backquote"] = 0xC0, ["bracketleft"] = 0xDB, ["bracketright"] = 0xDD, ["equals"] = 0xBB,
            ["-"] = 0xBD, [","] = 0xBC, ["."] = 0xBE, [";"] = 0xBA, ["/"] = 0xBF, ["\\"] = 0xDC, ["'"] = 0xDE, ["`"] = 0xC0, ["["] = 0xDB, ["]"] = 0xDD, ["="] = 0xBB,
            ["volumeup"] = 0xAF, ["volumedown"] = 0xAE, ["volumemute"] = 0xAD,
        };
        return names;
    }

    public override string ToString() => Text;
}
