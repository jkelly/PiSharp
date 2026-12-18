// Security review 2026-12-17 (L2): how an approval prompt shows the text the person approves. Prompts cut long commands to a few thousand
// characters with only an ellipsis, so the part that does the harm could sit past the cut, and bidirectional or invisible characters could
// make a command read differently from what runs. Head cuts without hiding that it cut (the view says how much is left and offers the
// rest); Visible writes every character that changes how text reads, or hides text, as a visible [U+XXXX] mark.
using System.Globalization;
using System.Text;

namespace PiSharp.WebAgent.Chat;

/// <summary>Text of an approval prompt: cut visibly, with hidden and direction-changing characters shown as marks.</summary>
public static class ApprovalDisplay
{
    /// <summary>The characters a prompt shows before "show all".</summary>
    public const int PreviewLength = 4000;

    /// <summary>The most characters a page carries for "show all"; a longer text says how much more there is.</summary>
    public const int FullLength = 200_000;

    /// <summary>The first <paramref name="length"/> characters of <paramref name="text"/> (a surrogate pair is never split), and how many
    /// characters are left after them (Left).</summary>
    public static (string Head, int Left) Head(string? text, int length)
    {
        text ??= "";
        if (length < 0) length = 0;
        if (text.Length <= length) return (text, 0);
        var end = length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length;
        return (text[..end], text.Length - end);
    }

    /// <summary><paramref name="text"/> with each bidirectional control, invisible format character (zero-width space, joiners, BOM),
    /// control character other than a tab or a line break, line or paragraph separator, and lone surrogate written as <c>[U+XXXX]</c>.
    /// A lone carriage return is shown too (it can hide what comes before it in a terminal); <c>\r\n</c> is a line break.</summary>
    public static string Visible(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        StringBuilder? builder = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var pair = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
            var code = pair ? char.ConvertToUtf32(c, text[i + 1]) : c;
            var mark = c switch
            {
                '\n' or '\t' => false,
                '\r' => i + 1 >= text.Length || text[i + 1] != '\n',
                _ when pair => Hidden(code),
                _ when char.IsSurrogate(c) => true,
                _ => Hidden(c),
            };
            if (mark)
            {
                builder ??= new StringBuilder(text.Length + 16).Append(text, 0, i);
                builder.Append(CultureInfo.InvariantCulture, $"[U+{code:X4}]");
            }
            else if (builder is not null)
            {
                builder.Append(c);
                if (pair) builder.Append(text[i + 1]);
            }
            if (pair) i++;
        }
        return builder?.ToString() ?? text;
    }

    /// <summary>Whether <paramref name="text"/> holds a character <see cref="Visible"/> marks.</summary>
    public static bool HasHidden(string? text) => !string.IsNullOrEmpty(text) && !ReferenceEquals(Visible(text), text);

    private static bool Hidden(int code)
    {
        var category = CharUnicodeInfo.GetUnicodeCategory(code);
        return category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
            // Not Format in every Unicode version, but invisible or direction-changing: Hangul fillers, the Mongolian vowel separator.
            || code is 0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x180E;
    }
}
