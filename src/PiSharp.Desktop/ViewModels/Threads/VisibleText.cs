// Security review 2026-12-17 (L2): the text an approval card shows. Bidirectional controls and invisible characters can make a command read
// differently from what runs, so each one shows as a [U+XXXX] mark. The same rule as the Web Agent's ApprovalDisplay.Visible
// (PiSharp.Agents.Workbench, which the app does not reference).
using System.Globalization;
using System.Text;

namespace PiSharp.Desktop.ViewModels.Threads;

/// <summary>Text with its hidden and direction-changing characters shown as marks.</summary>
public static class VisibleText
{
    /// <summary><paramref name="text"/> with each bidirectional control, invisible format character, control character other than a tab
    /// or a line break, line or paragraph separator, lone carriage return and lone surrogate written as <c>[U+XXXX]</c>.</summary>
    public static string Of(string? text)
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

    private static bool Hidden(int code) =>
        CharUnicodeInfo.GetUnicodeCategory(code) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator
        || code is 0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x180E;
}
