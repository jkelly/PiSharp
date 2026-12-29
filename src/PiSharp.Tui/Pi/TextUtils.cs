// Pi 145f6b3a1f9239e82e587ad60a17290227ae1b55 (MIT): packages/tui/src/utils.ts.
using System.Text;
using System.Text.RegularExpressions;
using PiSharp.Tui.Input;

namespace PiSharp.Tui.Pi;

/// <summary>Terminal text measurement and manipulation that keeps ANSI, OSC 8 and APC sequences intact.</summary>
public static partial class TextUtils
{
    /// <summary>Grapheme clusters of plain text (Intl.Segmenter "grapheme" with the pinned Indic conjunct rule).</summary>
    public static IEnumerable<string> Graphemes(string text) => text.Length == 0 ? [] : TerminalSourceGraphemeSegmenter.Elements(text);

    private static bool IsPrintableAscii(string value)
    {
        foreach (var c in value) if (c < 0x20 || c > 0x7e) return false;
        return true;
    }

    /// <summary>Whether a UTF-16 unit always forms a grapheme cluster on its own: printable ASCII, Latin, Greek, Cyrillic,
    /// punctuation, arrows, box drawing, symbols, kana, CJK ideographs and fullwidth forms. These ranges hold no combining marks,
    /// joiners, variation selectors, Hangul jamo or surrogates, so no Unicode grapheme rule can join two of them.</summary>
    private static bool IsStandaloneGraphemeUnit(char code)
    {
        if (code is >= '\u0020' and <= '\u007e') return true;
        if (code is >= '\u00a0' and <= '\u02ff') return code != '\u00ad';
        // Greek and Cyrillic, without the Cyrillic combining marks U+0483..U+0489.
        if (code is >= '\u0370' and <= '\u052f') return code is < '\u0483' or > '\u0489';
        if (code is >= '\u2010' and <= '\u2bff')
        {
            // Line and bidi controls, invisible operators and combining marks for symbols.
            return code is not (>= '\u2028' and <= '\u202e') and not (>= '\u2060' and <= '\u206f') and not (>= '\u20d0' and <= '\u20ff');
        }
        return code is (>= '\u3040' and <= '\u3096') or (>= '\u30a0' and <= '\u30ff') or (>= '\u4e00' and <= '\u9fff') or (>= '\uff01' and <= '\uff60');
    }

    private static bool IsStandaloneGraphemeRun(string text)
    {
        foreach (var c in text) if (!IsStandaloneGraphemeUnit(c)) return false;
        return true;
    }

    /// <summary>Grapheme clusters of a text run without ANSI codes, as (start, length) ranges. Standalone units are split per
    /// character: the segmenter costs far more than the slicing it serves, which made one non-ASCII character slow down every row
    /// of a fullscreen frame. In a run that also contains complex units, a standalone unit whose neighbours are standalone too is
    /// its own cluster, since no grapheme rule joins two standalone units. Only the stretches between such units go through the
    /// segmenter; cutting there is safe because both cut edges are boundaries.</summary>
    private static IEnumerable<(int Start, int Length)> GraphemeRanges(string text)
    {
        if (IsStandaloneGraphemeRun(text))
        {
            for (var i = 0; i < text.Length; i++) yield return (i, 1);
            yield break;
        }
        bool Standalone(int index) => index < 0 || index >= text.Length || IsStandaloneGraphemeUnit(text[index]);
        var complexStart = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var alone = i < text.Length && Standalone(i) && Standalone(i - 1) && Standalone(i + 1);
            if (i < text.Length && !alone) { if (complexStart < 0) complexStart = i; continue; }
            if (complexStart >= 0)
            {
                var offsets = TerminalSourceGraphemeSegmenter.GetOffsets(text[complexStart..i]);
                for (var at = 0; at < offsets.Length; at++)
                    yield return (complexStart + offsets[at], (at + 1 < offsets.Length ? offsets[at + 1] : i - complexStart) - offsets[at]);
                complexStart = -1;
            }
            if (alone) yield return (i, 1);
        }
    }

    // Widths of single UTF-16 units, stored as width + 1 (0 is "not measured"); bounded by the 64K code units. Racing writers store
    // the same value.
    private static readonly byte[] SingleUnitWidths = new byte[char.MaxValue + 1];

    private static int SingleUnitWidth(char code)
    {
        if (code is >= ' ' and <= '~') return 1;
        if (code == '\t') return 3;
        var cached = SingleUnitWidths[code];
        if (cached != 0) return cached - 1;
        var width = TerminalEditorSourceWidth.Grapheme(code.ToString());
        if (width is >= 0 and < byte.MaxValue) SingleUnitWidths[code] = (byte)(width + 1);
        return width;
    }

    private static int RangeWidth(string text, int start, int length) =>
        length == 1 ? SingleUnitWidth(text[start]) : TerminalEditorSourceWidth.Grapheme(text.Substring(start, length));

    /// <summary>The terminal width of one grapheme cluster.</summary>
    public static int GraphemeWidth(string segment) =>
        segment.Length == 1 ? SingleUnitWidth(segment[0]) : segment.Length == 0 ? 0 : TerminalEditorSourceWidth.Grapheme(segment);

    private static readonly Dictionary<string, int> WidthCache = new(StringComparer.Ordinal);
    private static readonly Queue<string> WidthOrder = new();
    private static readonly object WidthGate = new();

    /// <summary>The visible width of a string in terminal columns (tabs count three).</summary>
    public static int VisibleWidth(string str)
    {
        if (str.Length == 0) return 0;
        var simple = SimpleVisibleWidth(str);
        if (simple != -1) return simple;
        lock (WidthGate) if (WidthCache.TryGetValue(str, out var cached)) return cached;
        var clean = str.Contains('\t') ? str.Replace("\t", "   ", StringComparison.Ordinal) : str;
        if (clean.Contains('\u001b'))
        {
            var stripped = new StringBuilder(clean.Length); var copyFrom = 0; var escape = clean.IndexOf('\u001b');
            while (escape != -1)
            {
                var length = AnsiCodeLength(clean, escape);
                if (length > 0) { stripped.Append(clean, copyFrom, escape - copyFrom); escape += length; copyFrom = escape; }
                else escape++;
                escape = escape < clean.Length ? clean.IndexOf('\u001b', escape) : -1;
            }
            clean = stripped.Append(clean, copyFrom, clean.Length - copyFrom).ToString();
        }
        var width = 0;
        foreach (var (start, length) in GraphemeRanges(clean)) width += RangeWidth(clean, start, length);
        lock (WidthGate)
        {
            if (WidthCache.Count >= 4096 && WidthOrder.TryDequeue(out var oldest)) WidthCache.Remove(oldest);
            if (WidthCache.TryAdd(str, width)) WidthOrder.Enqueue(str);
        }
        return width;
    }

    private static int SimpleVisibleWidth(string str)
    {
        var width = 0; var i = 0;
        while (i < str.Length)
        {
            var code = str[i];
            if (code is >= ' ' and <= '~' or >= '\u2500' and <= '\u259f') { width++; i++; }
            else if (code == '\t') { width += 3; i++; }
            else if (code == '\u001b')
            {
                var length = AnsiCodeLength(str, i);
                if (length == 0) return -1;
                i += length;
            }
            else return -1;
        }
        return width;
    }

    /// <summary>Length of the CSI (m/G/K/H/J), OSC or APC sequence at <paramref name="pos"/>, or 0.</summary>
    public static int AnsiCodeLength(string str, int pos)
    {
        if (pos >= str.Length || str[pos] != '\u001b' || pos + 1 >= str.Length) return 0;
        var next = str[pos + 1];
        if (next == '[')
        {
            for (var j = pos + 2; j < str.Length; j++)
                if (str[j] is 'm' or 'G' or 'K' or 'H' or 'J') return j + 1 - pos;
            return 0;
        }
        if (next is ']' or '_')
        {
            for (var j = pos + 2; j < str.Length; j++)
            {
                if (str[j] == '\u0007') return j + 1 - pos;
                if (str[j] == '\u001b' && j + 1 < str.Length && str[j + 1] == '\\') return j + 2 - pos;
            }
            return 0;
        }
        return 0;
    }

    public static string? ExtractAnsiCode(string str, int pos)
    {
        var length = AnsiCodeLength(str, pos);
        return length > 0 ? str.Substring(pos, length) : null;
    }

    /// <summary>Removes ANSI, OSC and APC sequences.</summary>
    public static string StripTerminalSequences(string str)
    {
        if (!str.Contains('\u001b')) return str;
        var result = new StringBuilder(str.Length); var i = 0;
        while (i < str.Length)
        {
            var length = AnsiCodeLength(str, i);
            if (length > 0) { i += length; continue; }
            result.Append(str[i]); i++;
        }
        return result.ToString();
    }

    // The escape sequences of a string, in order, without its visible text.
    private static string ExtractAnsiCodes(string str)
    {
        var result = new StringBuilder(); var i = str.IndexOf('\u001b');
        while (i != -1)
        {
            var length = AnsiCodeLength(str, i);
            if (length > 0) { result.Append(str, i, length); i += length; }
            else i++;
            i = i < str.Length ? str.IndexOf('\u001b', i) : -1;
        }
        return result.ToString();
    }

    /// <summary>Whether a token's visible text is only whitespace. Codes closing a styled word attach to the following space,
    /// e.g. <c>"\x1b[22m "</c>, so they are skipped. A lone ESC is visible text.</summary>
    private static bool IsWhitespaceToken(string token)
    {
        var i = 0;
        while (i < token.Length)
        {
            var code = token[i];
            if (code == '\u001b')
            {
                var length = AnsiCodeLength(token, i);
                if (length == 0) return false;
                i += length;
            }
            else if (code == ' ' || code is >= '\t' and <= '\r') i++;
            else if (code < 0x80 || !IsJsWhitespace(code)) return false;
            else i++;
        }
        return true;
    }

    /// <summary>Whether <paramref name="c"/> is a control character a terminal may act on: C0 other than tab and newline (ESC, BEL,
    /// carriage return, backspace, ...), DEL, or C1 (CSI U+009B, OSC U+009D, DCS U+0090, APC U+009F, ...).</summary>
    public static bool IsTerminalControl(char c) => c < '\u0020' && c is not ('\n' or '\t') || c is >= '\u007f' and <= '\u009f';

    /// <summary>Whether <paramref name="str"/> holds any C0, DEL or C1 control character, newline and tab included.</summary>
    public static bool HasControlCharacters(string str)
    {
        foreach (var c in str) if (c < '\u0020' || c is >= '\u007f' and <= '\u009f') return true;
        return false;
    }

    /// <summary>
    /// Security review 2026-12-17 (M10): model- and tool-derived text with every terminal control character removed (see
    /// <see cref="IsTerminalControl"/>); newlines and tabs are kept. Text written to the terminal otherwise carries OSC 52 clipboard
    /// writes, cursor moves that overwrite what is on screen, OSC 8 links and image protocol commands. Apply it to the untrusted text
    /// before any styling is added, never to a styled line. Text without control characters is returned as is.
    /// </summary>
    public static string SanitizeUntrustedText(string str)
    {
        ArgumentNullException.ThrowIfNull(str);
        var first = -1;
        for (var i = 0; i < str.Length; i++) if (IsTerminalControl(str[i])) { first = i; break; }
        if (first < 0) return str;
        var result = new StringBuilder(str.Length).Append(str, 0, first);
        for (var i = first; i < str.Length; i++) if (!IsTerminalControl(str[i])) result.Append(str[i]);
        return result.ToString();
    }

    private static bool IsHiddenFormat(char c) => c is '\u061c' or '\u200b' or '\u200e' or '\u200f' or (>= '\u202a' and <= '\u202e') or
        (>= '\u2066' and <= '\u2069') or '\ufeff';

    /// <summary>
    /// Security review 2026-12-17 (M10): text shown for review (tool-call arguments such as a bash command, permission prompts) with
    /// every terminal control character and every invisible direction or zero-width mark written as a visible <c>\uXXXX</c> escape,
    /// so the text cannot move the cursor, overwrite itself or reorder what is shown. A CRLF pair becomes a newline; newlines and
    /// tabs are kept. Text without such characters is returned as is.
    /// </summary>
    public static string EscapeControlCharacters(string str)
    {
        ArgumentNullException.ThrowIfNull(str);
        var first = -1;
        for (var i = 0; i < str.Length; i++) if (IsTerminalControl(str[i]) || IsHiddenFormat(str[i])) { first = i; break; }
        if (first < 0) return str;
        var result = new StringBuilder(str.Length + 16).Append(str, 0, first);
        for (var i = first; i < str.Length; i++)
        {
            var c = str[i];
            if (c == '\r' && i + 1 < str.Length && str[i + 1] == '\n') continue;
            if (IsTerminalControl(c) || IsHiddenFormat(c)) result.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
            else result.Append(c);
        }
        return result.ToString();
    }

    [GeneratedRegex(@"[\u0000-\u001f\u007f-\u009f]+", RegexOptions.CultureInvariant)] private static partial Regex ControlCharacters();
    /// <summary>Replaces each run of C0 and C1 control characters (ESC, BEL, newlines, ...) with one space (<c>replaceControlCharacters</c>).</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("PISHARP_TUI001")]
    public static string ReplaceControlCharacters(string str) => ControlCharacters().Replace(str, " ");

    /// <summary>Iterates text runs between escape sequences: (isAnsi, value).</summary>
    private static IEnumerable<(bool Ansi, string Value)> Runs(string line)
    {
        var i = 0;
        while (i < line.Length)
        {
            var length = AnsiCodeLength(line, i);
            if (length > 0) { yield return (true, line.Substring(i, length)); i += length; continue; }
            var end = i;
            while (end < line.Length && AnsiCodeLength(line, end) == 0) end++;
            yield return (false, line[i..end]);
            i = end;
        }
    }

    /// <summary>The terminal-cell range occupied by the grapheme at a visible column.</summary>
    public static (int Start, int End)? GetGraphemeCellRange(string line, int column)
    {
        var current = 0;
        foreach (var (ansi, value) in Runs(line))
        {
            if (ansi) continue;
            // Printable ASCII is one cell per character.
            if (IsPrintableAscii(value))
            {
                if (column >= current && column < current + value.Length) return (column, column + 1);
                current += value.Length;
                continue;
            }
            foreach (var (start, length) in GraphemeRanges(value))
            {
                var width = RangeWidth(value, start, length);
                if (width > 0 && column >= current && column < current + width) return (current, current + width);
                current += width;
            }
        }
        return null;
    }

    [GeneratedRegex(@"^\x1b\]8;[^;]*;([^\x07\x1b]*)(?:\x07|\x1b\\)$")] private static partial Regex Osc8Link();
    /// <summary>The OSC 8 hyperlink covering a visible column.</summary>
    public static string? GetOsc8LinkAtColumn(string line, int column)
    {
        string? active = null; var current = 0;
        foreach (var (ansi, value) in Runs(line))
        {
            if (ansi)
            {
                var match = Osc8Link().Match(value);
                if (match.Success) active = match.Groups[1].Value.Length == 0 ? null : match.Groups[1].Value;
                continue;
            }
            foreach (var segment in Graphemes(value))
            {
                var width = segment == "\t" ? 3 : GraphemeWidth(segment);
                if (column >= current && column < current + width) return active;
                current += width;
            }
        }
        return null;
    }

    /// <summary>Output normalization: Thai/Lao AM vowels decomposed, visible tabs expanded to three spaces.</summary>
    public static string NormalizeTerminalOutput(string str)
    {
        var normalized = str;
        if (normalized.IndexOfAny(['ำ', 'ຳ']) >= 0)
            normalized = normalized.Replace("ำ", "ํา", StringComparison.Ordinal).Replace("ຳ", "ໍາ", StringComparison.Ordinal);
        if (!normalized.Contains('\t')) return normalized;
        var result = new StringBuilder(normalized.Length + 8); var i = 0;
        while (i < normalized.Length)
        {
            var length = AnsiCodeLength(normalized, i);
            if (length > 0) { result.Append(normalized, i, length); i += length; continue; }
            if (normalized[i] == '\t') result.Append("   "); else result.Append(normalized[i]);
            i++;
        }
        return result.ToString();
    }

    private sealed record Osc8(string Params, string Url, string Terminator);
    private static (bool IsOsc8, Osc8? Link) ParseOsc8(string code)
    {
        if (!code.StartsWith("\u001b]8;", StringComparison.Ordinal)) return (false, null);
        var terminator = code.EndsWith('\u0007') ? "\u0007" : "\u001b\\";
        var body = code[4..^terminator.Length];
        var separator = body.IndexOf(';');
        if (separator == -1) return (false, null);
        var url = body[(separator + 1)..];
        return url.Length == 0 ? (true, null) : (true, new(body[..separator], url, terminator));
    }
    private static string FormatOsc8(Osc8 link) => "\u001b]8;" + link.Params + ";" + link.Url + link.Terminator;
    private static string ActiveOsc8Close(string prefix)
    {
        if (!prefix.Contains("\u001b]8;", StringComparison.Ordinal)) return "";
        Osc8? active = null;
        foreach (var (ansi, value) in Runs(prefix))
            if (ansi) { var (isOsc8, link) = ParseOsc8(value); if (isOsc8) active = link; }
        return active is null ? "" : "\u001b]8;;" + active.Terminator;
    }

    /// <summary>Tracks active SGR attributes and the open OSC 8 link so styles survive line breaks.</summary>
    public sealed class AnsiCodeTracker
    {
        private bool bold, dim, italic, underline, blink, inverse, hidden, strikethrough;
        private string? fg, bg;
        private Osc8? link;
        public void Process(string code)
        {
            var (isOsc8, parsed) = ParseOsc8(code);
            if (isOsc8) { link = parsed; return; }
            if (!code.EndsWith('m') || code.Length < 3 || code[1] != '[') return;
            var parameters = code[2..^1];
            if (parameters.Any(c => c is not (>= '0' and <= '9' or ';'))) return;
            if (parameters is "" or "0") { Reset(); return; }
            var parts = parameters.Split(';');
            var i = 0;
            while (i < parts.Length)
            {
                var code0 = int.TryParse(parts[i], out var parsedCode) ? parsedCode : -1;
                if (code0 is 38 or 48)
                {
                    if (i + 2 < parts.Length && parts[i + 1] == "5")
                    {
                        var color = parts[i] + ";" + parts[i + 1] + ";" + parts[i + 2];
                        if (code0 == 38) fg = color; else bg = color;
                        i += 3; continue;
                    }
                    if (i + 4 < parts.Length && parts[i + 1] == "2")
                    {
                        var color = string.Join(';', parts[i..(i + 5)]);
                        if (code0 == 38) fg = color; else bg = color;
                        i += 5; continue;
                    }
                }
                switch (code0)
                {
                    case 0: Reset(); break;
                    case 1: bold = true; break;
                    case 2: dim = true; break;
                    case 3: italic = true; break;
                    case 4: underline = true; break;
                    case 5: blink = true; break;
                    case 7: inverse = true; break;
                    case 8: hidden = true; break;
                    case 9: strikethrough = true; break;
                    case 21: bold = false; break;
                    case 22: bold = false; dim = false; break;
                    case 23: italic = false; break;
                    case 24: underline = false; break;
                    case 25: blink = false; break;
                    case 27: inverse = false; break;
                    case 28: hidden = false; break;
                    case 29: strikethrough = false; break;
                    case 39: fg = null; break;
                    case 49: bg = null; break;
                    default:
                        if (code0 is >= 30 and <= 37 or >= 90 and <= 97) fg = code0.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        else if (code0 is >= 40 and <= 47 or >= 100 and <= 107) bg = code0.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        break;
                }
                i++;
            }
        }
        private void Reset() { bold = dim = italic = underline = blink = inverse = hidden = strikethrough = false; fg = bg = null; }
        public void Clear() { Reset(); link = null; }
        public string GetActiveCodes()
        {
            var codes = new List<string>();
            if (bold) codes.Add("1");
            if (dim) codes.Add("2");
            if (italic) codes.Add("3");
            if (underline) codes.Add("4");
            if (blink) codes.Add("5");
            if (inverse) codes.Add("7");
            if (hidden) codes.Add("8");
            if (strikethrough) codes.Add("9");
            if (fg is not null) codes.Add(fg);
            if (bg is not null) codes.Add(bg);
            var result = codes.Count > 0 ? "\u001b[" + string.Join(';', codes) + "m" : "";
            if (link is not null) result += FormatOsc8(link);
            return result;
        }
        public string GetActiveBackgroundCode() => bg is null ? "" : "\u001b[" + bg + "m";
        public bool HasActiveCodes => bold || dim || italic || underline || blink || inverse || hidden || strikethrough || fg is not null || bg is not null || link is not null;
        /// <summary>Underline and strikethrough are closed so they do not bleed into padding; an open OSC 8 link is closed and
        /// re-opened on the next line by <see cref="GetActiveCodes"/>.</summary>
        public string GetLineEndReset() => (underline ? "\u001b[24m" : "") + (strikethrough ? "\u001b[29m" : "") + (link is null ? "" : "\u001b]8;;" + link.Terminator);
    }

    private static void UpdateTracker(string text, AnsiCodeTracker tracker)
    {
        var i = text.IndexOf('\u001b');
        while (i != -1)
        {
            var length = AnsiCodeLength(text, i);
            if (length > 0) { tracker.Process(text.Substring(i, length)); i += length; }
            else i++;
            i = i < text.Length ? text.IndexOf('\u001b', i) : -1;
        }
    }

    /// <summary>The background color active at the end of a styled string.</summary>
    public static string GetActiveBackgroundAnsi(string text)
    {
        var tracker = new AnsiCodeTracker(); UpdateTracker(text, tracker);
        return tracker.GetActiveBackgroundCode();
    }

    /// <summary><c>cjkBreakRegex</c>: Han, Hiragana, Katakana, Hangul and Bopomofo script extensions (the pinned ranges).</summary>
    public static bool IsCjkBreak(string segment) => TerminalEditorSourceWidth.Cjk(segment);

    private static readonly HashSet<char> CjkFullPunctuation = ['，', '．', '：', '；', '！', '？', '（', '）', '［', '］', '｛', '｝', '“', '”', '‘', '’', '…', '—'];
    /// <summary>CJK punctuation separates prose from completions (<c>cjkPunctuationRegex</c>).</summary>
    public static bool IsCjkPunctuation(string ch) => ch.Length > 0 && (CjkFullPunctuation.Contains(ch[0]) ||
        System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch, 0) is System.Globalization.UnicodeCategory.ConnectorPunctuation or
            System.Globalization.UnicodeCategory.DashPunctuation or System.Globalization.UnicodeCategory.OpenPunctuation or System.Globalization.UnicodeCategory.ClosePunctuation or
            System.Globalization.UnicodeCategory.InitialQuotePunctuation or System.Globalization.UnicodeCategory.FinalQuotePunctuation or
            System.Globalization.UnicodeCategory.OtherPunctuation && IsCjkBreak(ch));
    /// <summary>Whitespace or CJK punctuation (<c>autocompleteSeparatorRegex</c>).</summary>
    public static bool IsAutocompleteSeparator(string ch) => ch.Length > 0 && (IsJsWhitespace(ch[0]) || IsCjkPunctuation(ch));

    /// <summary>ECMAScript <c>\s</c>.</summary>
    public static bool IsJsWhitespace(char c) => c is '\x09' or '\x0a' or '\x0b' or '\x0c' or '\x0d' or '\x20' or '\xa0' or '\x1680' or
        >= '\x2000' and <= '\x200a' or '\x2028' or '\x2029' or '\x202f' or '\x205f' or '\x3000' or '\xfeff';
    public static string JsTrim(string value) { var s = 0; var e = value.Length; while (s < e && IsJsWhitespace(value[s])) s++; while (e > s && IsJsWhitespace(value[e - 1])) e--; return value[s..e]; }
    public static string JsTrimEnd(string value) { var e = value.Length; while (e > 0 && IsJsWhitespace(value[e - 1])) e--; return value[..e]; }
    public static string JsTrimStart(string value) { var s = 0; while (s < value.Length && IsJsWhitespace(value[s])) s++; return value[s..]; }

    private static List<string> SplitIntoTokensWithAnsi(string text)
    {
        var tokens = new List<string>(); var current = new StringBuilder(); var pending = new StringBuilder();
        int? currentKind = null; // 0 space, 1 word
        void Flush() { if (current.Length == 0) return; tokens.Add(current.ToString()); current.Clear(); currentKind = null; }
        foreach (var (ansi, chunk) in Runs(text))
        {
            if (ansi) { pending.Append(chunk); continue; }
            var asciiChunk = IsPrintableAscii(chunk);
            IEnumerable<string> segments = asciiChunk ? chunk.Select(c => c.ToString()) : Graphemes(chunk);
            foreach (var segment in segments)
            {
                var isSpace = segment == " ";
                if (!asciiChunk && !isSpace && IsCjkBreak(segment))
                {
                    Flush();
                    tokens.Add(pending + segment); pending.Clear();
                    continue;
                }
                var kind = isSpace ? 0 : 1;
                if (current.Length > 0 && currentKind != kind) Flush();
                if (pending.Length > 0) { current.Append(pending); pending.Clear(); }
                currentKind = kind; current.Append(segment);
            }
        }
        if (pending.Length > 0)
        {
            if (current.Length > 0) current.Append(pending);
            else if (tokens.Count > 0) tokens[^1] += pending.ToString();
            else current.Append(pending);
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }

    /// <summary>Word-wraps styled text to <paramref name="width"/> columns; styles carry across lines. No padding.</summary>
    public static List<string> WrapTextWithAnsi(string text, int width)
    {
        if (string.IsNullOrEmpty(text)) return [""];
        var inputLines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var result = new List<string>(); var tracker = new AnsiCodeTracker();
        foreach (var inputLine in inputLines)
        {
            var prefix = result.Count > 0 ? tracker.GetActiveCodes() : "";
            result.AddRange(WrapSingleLine(prefix + inputLine, width));
            UpdateTracker(inputLine, tracker);
        }
        return result.Count > 0 ? result : [""];
    }

    private static List<string> WrapSingleLine(string line, int width)
    {
        if (line.Length == 0) return [""];
        if (VisibleWidth(line) <= width) return [line];
        var wrapped = new List<string>(); var tracker = new AnsiCodeTracker();
        var currentLine = ""; var currentWidth = 0;
        foreach (var token in SplitIntoTokensWithAnsi(line))
        {
            var tokenWidth = VisibleWidth(token);
            var whitespace = IsWhitespaceToken(token);
            if (tokenWidth > width && !whitespace)
            {
                if (currentLine.Length > 0)
                {
                    // Trim before adding the reset, which would otherwise block the final trim.
                    currentLine = JsTrimEnd(currentLine) + tracker.GetLineEndReset();
                    wrapped.Add(currentLine); currentLine = ""; currentWidth = 0;
                }
                var broken = BreakLongWord(token, width, tracker);
                for (var i = 0; i < broken.Count - 1; i++) wrapped.Add(broken[i]);
                currentLine = broken[^1]; currentWidth = VisibleWidth(currentLine);
                continue;
            }
            if (currentWidth + tokenWidth > width && currentWidth > 0)
            {
                var lineToWrap = JsTrimEnd(currentLine);
                if (whitespace)
                {
                    // The dropped space may carry codes (e.g. closing a styled word). Keep them on the wrapped line so the style ends
                    // there and is not re-opened on the next line.
                    lineToWrap += ExtractAnsiCodes(token);
                    UpdateTracker(token, tracker);
                }
                wrapped.Add(lineToWrap + tracker.GetLineEndReset());
                if (whitespace) { currentLine = tracker.GetActiveCodes(); currentWidth = 0; continue; }
                currentLine = tracker.GetActiveCodes() + token; currentWidth = tokenWidth;
            }
            // Whitespace wider than an empty line: plain spaces are trimmed at the end, but codes after them (e.g. a trailing reset)
            // would block that and leave the line wider than width. Keep only the codes.
            else if (whitespace && currentWidth + tokenWidth > width && token.Contains('\u001b')) currentLine += ExtractAnsiCodes(token);
            else { currentLine += token; currentWidth += tokenWidth; }
            UpdateTracker(token, tracker);
        }
        if (currentLine.Length > 0) wrapped.Add(currentLine);
        return wrapped.Count > 0 ? wrapped.Select(JsTrimEnd).ToList() : [""];
    }

    private static List<string> BreakLongWord(string word, int width, AnsiCodeTracker tracker)
    {
        var lines = new List<string>(); var currentLine = new StringBuilder(tracker.GetActiveCodes()); var currentWidth = 0;
        foreach (var (ansi, value) in Runs(word))
        {
            if (ansi) { currentLine.Append(value); tracker.Process(value); continue; }
            foreach (var grapheme in Graphemes(value))
            {
                if (grapheme.Length == 0) continue;
                var w = VisibleWidth(grapheme);
                if (currentWidth + w > width)
                {
                    currentLine.Append(tracker.GetLineEndReset());
                    lines.Add(currentLine.ToString());
                    currentLine.Clear().Append(tracker.GetActiveCodes()); currentWidth = 0;
                }
                currentLine.Append(grapheme); currentWidth += w;
            }
        }
        if (currentLine.Length > 0) lines.Add(currentLine.ToString());
        return lines.Count > 0 ? lines : [""];
    }

    public const string PunctuationChars = "(){}[]<>.,;:'\"!?+-=*/\\|&%^$#@~`";
    public static bool IsWhitespaceChar(string ch) => ch.Length > 0 && IsJsWhitespace(ch[0]);
    public static bool IsPunctuationChar(string ch) => ch.Length > 0 && PunctuationChars.Contains(ch[0]);

    /// <summary>Pads a line to <paramref name="width"/> and applies a background function to it.</summary>
    public static string ApplyBackgroundToLine(string line, int width, Func<string, string> bg) =>
        bg(line + new string(' ', Math.Max(0, width - VisibleWidth(line))));

    private static (string Text, int Width) TruncateFragment(string text, int maxWidth)
    {
        if (maxWidth <= 0 || text.Length == 0) return ("", 0);
        if (IsPrintableAscii(text)) { var clipped = text[..Math.Min(text.Length, maxWidth)]; return (clipped, clipped.Length); }
        var result = new StringBuilder(); var width = 0; var pending = new StringBuilder();
        foreach (var (ansi, value) in Runs(text))
        {
            if (ansi) { pending.Append(value); continue; }
            foreach (var segment in Graphemes(value))
            {
                var w = GraphemeWidth(segment);
                if (width + w > maxWidth) return (result.ToString(), width);
                if (pending.Length > 0) { result.Append(pending); pending.Clear(); }
                result.Append(segment); width += w;
            }
        }
        return (result.ToString(), width);
    }

    private static string FinalizeTruncated(string prefix, int prefixWidth, string ellipsis, int ellipsisWidth, int maxWidth, bool pad)
    {
        const string reset = "\u001b[0m";
        var close = ActiveOsc8Close(prefix);
        var result = ellipsis.Length > 0 ? prefix + close + reset + ellipsis + reset : prefix + close + reset;
        return pad ? result + new string(' ', Math.Max(0, maxWidth - (prefixWidth + ellipsisWidth))) : result;
    }

    /// <summary>Truncates styled text to <paramref name="maxWidth"/> columns with an ellipsis; optionally pads to exactly that width.</summary>
    public static string TruncateToWidth(string text, int maxWidth, string ellipsis = "...", bool pad = false)
    {
        if (maxWidth <= 0) return "";
        if (text.Length == 0) return pad ? new string(' ', maxWidth) : "";
        var ellipsisWidth = VisibleWidth(ellipsis);
        if (ellipsisWidth >= maxWidth)
        {
            var textWidth = VisibleWidth(text);
            if (textWidth <= maxWidth) return pad ? text + new string(' ', maxWidth - textWidth) : text;
            var clipped = TruncateFragment(ellipsis, maxWidth);
            if (clipped.Width == 0) return pad ? new string(' ', maxWidth) : "";
            return FinalizeTruncated("", 0, clipped.Text, clipped.Width, maxWidth, pad);
        }
        if (IsPrintableAscii(text))
        {
            if (text.Length <= maxWidth) return pad ? text + new string(' ', maxWidth - text.Length) : text;
            var target = maxWidth - ellipsisWidth;
            return FinalizeTruncated(text[..target], target, ellipsis, ellipsisWidth, maxWidth, pad);
        }
        var targetWidth = maxWidth - ellipsisWidth;
        var kept = new StringBuilder(); var pendingAnsi = new StringBuilder();
        int visibleSoFar = 0, keptWidth = 0; var keepPrefix = true; var overflowed = false; var exhausted = false;
        var i = 0;
        while (i < text.Length)
        {
            var length = AnsiCodeLength(text, i);
            if (length > 0) { pendingAnsi.Append(text, i, length); i += length; continue; }
            if (text[i] == '\t')
            {
                if (keepPrefix && keptWidth + 3 <= targetWidth) { kept.Append(pendingAnsi).Append('\t'); pendingAnsi.Clear(); keptWidth += 3; }
                else { keepPrefix = false; pendingAnsi.Clear(); }
                visibleSoFar += 3;
                if (visibleSoFar > maxWidth) { overflowed = true; break; }
                i++; continue;
            }
            var end = i;
            while (end < text.Length && text[end] != '\t' && AnsiCodeLength(text, end) == 0) end++;
            foreach (var segment in Graphemes(text[i..end]))
            {
                var w = GraphemeWidth(segment);
                if (keepPrefix && keptWidth + w <= targetWidth) { kept.Append(pendingAnsi).Append(segment); pendingAnsi.Clear(); keptWidth += w; }
                else { keepPrefix = false; pendingAnsi.Clear(); }
                visibleSoFar += w;
                if (visibleSoFar > maxWidth) { overflowed = true; break; }
            }
            if (overflowed) break;
            i = end;
        }
        exhausted = i >= text.Length;
        if (!overflowed && exhausted) return pad ? text + new string(' ', Math.Max(0, maxWidth - visibleSoFar)) : text;
        return FinalizeTruncated(kept.ToString(), keptWidth, ellipsis, ellipsisWidth, maxWidth, pad);
    }

    /// <summary>Extracts visible columns [start, start+length) of a styled line.</summary>
    public static string SliceByColumn(string line, int startCol, int length, bool strict = false) => SliceWithWidth(line, startCol, length, strict).Text;

    public static (string Text, int Width) SliceWithWidth(string line, int startCol, int length, bool strict = false)
    {
        if (length <= 0) return ("", 0);
        var endCol = startCol + length;
        var result = new StringBuilder(); var resultWidth = 0; var currentCol = 0; var pending = new StringBuilder();
        foreach (var (ansi, value) in Runs(line))
        {
            if (ansi)
            {
                if (currentCol >= startCol && currentCol < endCol) { result.Append(pending).Append(value); pending.Clear(); }
                // APC cursor sentinels are positional, unlike persistent SGR/OSC style state.
                else if (currentCol < startCol && !value.StartsWith("\u001b_", StringComparison.Ordinal)) pending.Append(value);
                continue;
            }
            // Printable ASCII is one cell per character.
            if (IsPrintableAscii(value))
            {
                var from = Math.Max(0, startCol - currentCol);
                var to = Math.Min(value.Length, endCol - currentCol);
                if (to > from) { result.Append(pending).Append(value, from, to - from); pending.Clear(); resultWidth += to - from; }
                currentCol += value.Length;
                if (currentCol >= endCol) break;
                continue;
            }
            foreach (var (start, segmentLength) in GraphemeRanges(value))
            {
                var w = RangeWidth(value, start, segmentLength);
                var inRange = currentCol >= startCol && currentCol < endCol;
                var fits = !strict || currentCol + w <= endCol;
                if (inRange && fits) { result.Append(pending).Append(value, start, segmentLength); pending.Clear(); resultWidth += w; }
                currentCol += w;
                if (currentCol >= endCol) break;
            }
            if (currentCol >= endCol) break;
        }
        return (result.ToString(), resultWidth);
    }

    /// <summary>The "before" and "after" segments around an overlay region; "after" inherits styles active before it.</summary>
    public static (string Before, int BeforeWidth, string After, int AfterWidth) ExtractSegments(string line, int beforeEnd, int afterStart, int afterLen, bool strictAfter = false)
    {
        var before = new StringBuilder(); var after = new StringBuilder(); int beforeWidth = 0, afterWidth = 0, currentCol = 0;
        var pendingBefore = new StringBuilder(); var afterStarted = false; var afterEnd = afterStart + afterLen;
        var tracker = new AnsiCodeTracker();
        bool Done() => afterLen <= 0 ? currentCol >= beforeEnd : currentCol >= afterEnd;
        foreach (var (ansi, value) in Runs(line))
        {
            if (ansi)
            {
                tracker.Process(value);
                if (currentCol < beforeEnd) pendingBefore.Append(value);
                // SGR codes are only included after "after" started (styling already prepended). Zero-width APC markers like
                // CursorMarker are not tracked styling, so keep them at the boundary too.
                else if (currentCol >= afterStart && currentCol < afterEnd && (afterStarted || value.StartsWith("\u001b_", StringComparison.Ordinal))) after.Append(value);
                continue;
            }
            foreach (var segment in Graphemes(value))
            {
                var w = GraphemeWidth(segment);
                if (currentCol < beforeEnd && currentCol + w <= beforeEnd)
                {
                    before.Append(pendingBefore).Append(segment); pendingBefore.Clear(); beforeWidth += w;
                }
                else if (currentCol >= afterStart && currentCol < afterEnd)
                {
                    if (!strictAfter || currentCol + w <= afterEnd)
                    {
                        if (!afterStarted) { after.Append(tracker.GetActiveCodes()); afterStarted = true; }
                        after.Append(segment); afterWidth += w;
                    }
                }
                currentCol += w;
                if (Done()) break;
            }
            if (Done()) break;
        }
        return (before.ToString(), beforeWidth, after.ToString(), afterWidth);
    }

    /// <summary>JavaScript <c>String.prototype.repeat</c> for a non-negative count.</summary>
    public static string Repeat(string value, int count) => count <= 0 ? "" : new StringBuilder(value.Length * count).Insert(0, value, count).ToString();
}
