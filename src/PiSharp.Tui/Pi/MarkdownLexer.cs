// A Markdown lexer producing marked's token shapes (marked 18.0.11, MIT, the parser Pi's Markdown component uses), with Pi's
// tokenizer (strict strikethrough, bare URLs ending at CJK punctuation), CJK-friendly emphasis and LaTeX extensions
// (packages/tui/src/components/markdown.ts, Pi f9a26365568127461c47a07a37dcb42c140a3ac5).
// PiSharp has no marked dependency: this is an independent C# lexer over the same GFM rules, covering the block and inline
// constructs Pi renders (headings, paragraphs, fenced and indented code, lists with tasks, blockquotes, tables, rules, HTML,
// definitions, links, emphasis, code spans, strikethrough, breaks, autolinks, escapes and LaTeX).
using System.Text;
using System.Text.RegularExpressions;

namespace PiSharp.Tui.Pi;

/// <summary>A marked token: block and inline tokens share this shape.</summary>
public sealed class MarkdownToken
{
    public required string Type { get; set; }
    public string Raw { get; set; } = "";
    public string Text { get; set; } = "";
    public List<MarkdownToken>? Tokens { get; set; }
    public int Depth { get; set; }
    public string? Lang { get; set; }
    public bool Ordered { get; set; }
    public int? Start { get; set; }
    public bool Loose { get; set; }
    public List<MarkdownToken> Items { get; set; } = [];
    public bool Task { get; set; }
    public bool Checked { get; set; }
    public List<MarkdownToken> Header { get; set; } = [];
    public List<List<MarkdownToken>> Rows { get; set; } = [];
    public string Href { get; set; } = "";
    public string? Title { get; set; }
    public bool Pending { get; set; }
}

public static partial class MarkdownLexer
{
    [GeneratedRegex(@"^(?:[ \t]*(?:\n|$))+")] private static partial Regex Newline();
    [GeneratedRegex(@"^((?: {4}| {0,3}\t)[^\n]+(?:\n(?:[ \t]*(?:\n|$))*)?)+")] private static partial Regex IndentedCode();
    [GeneratedRegex(@"^ {0,3}(`{3,}(?=[^`\n]*(?:\n|$))|~{3,})([^\n]*)(?:\n|$)(?:|([\s\S]*?)(?:\n|$))(?: {0,3}\1[~`]* *(?=\n|$)|$)")] private static partial Regex Fences();
    [GeneratedRegex(@"^ {0,3}((?:-[\t ]*){3,}|(?:_[ \t]*){3,}|(?:\*[ \t]*){3,})(?:\n+|$)")] private static partial Regex Hr();
    [GeneratedRegex(@"^ {0,3}(#{1,6})(?=\s|$)(.*)(?:\n+|$)")] private static partial Regex Heading();
    [GeneratedRegex(@"^ {0,3}>")] private static partial Regex BlockquoteStart();
    [GeneratedRegex(@"^( {0,3})([*+-]|\d{1,9}[.)])([ \t][^\n]*|[ \t]*)(?:\n|$)")] private static partial Regex ListItemStart();
    [GeneratedRegex(@"^ {0,3}\[((?!\s*\])(?:\\.|[^\[\]\\])+)\]:[ \t]*(?:\n[ \t]*)?([^<\s][^\s]*|<.*?>)(?:(?:[ \t]+(?:\n[ \t]*)?|\n[ \t]*)(""(?:\\""?|[^""\\])*""|'[^'\n]*(?:\n[^'\n]+)*\n?'|\([^()]*\)))?[ \t]*(?:\n+|$)")] private static partial Regex Def();
    [GeneratedRegex(@"^ {0,3}(?:<(script|pre|style|textarea)[\s>][\s\S]*?(?:</\1>[^\n]*\n+|$)|<!--(?:-?>|[\s\S]*?(?:-->|$))[^\n]*(\n[ \t]*)*(?:\n|$)|</?(address|article|aside|blockquote|body|details|dialog|div|dl|figure|footer|form|h[1-6]|header|hr|html|li|main|nav|ol|p|section|summary|table|tbody|td|tfoot|th|thead|tr|ul)(?: +|\n|/?>)[\s\S]*?(?:(?:\n[ \t]*)+\n|$)|<(?!script|pre|style|textarea)([a-z][\w-]*)(?:\s+[a-zA-Z:_][\w.:-]*(?:\s*=\s*""[^""]*""|\s*=\s*'[^']*'|\s*=\s*[^\s""'=<>`]+)?)*?\s*/?>(?=[ \t]*(?:\n|$))[\s\S]*?(?:(?:\n[ \t]*)+\n|$))", RegexOptions.IgnoreCase)] private static partial Regex HtmlBlock();
    [GeneratedRegex(@"^ {0,3}(=+|-+) *(?:\n+|$)")] private static partial Regex SetextUnderline();
    [GeneratedRegex(@"^ {0,3}\|?(?: *:?-+:? *\|)*(?: *:?-+:? *)\|? *$")] private static partial Regex TableDelimiter();
    [GeneratedRegex(@"^ {0,3}(?:\$\$|\\\[)")] private static partial Regex LatexBlockStart();
    [GeneratedRegex(@"^ {0,3}\$\$[ \t]*(?:\n)?([\s\S]*?)\$\$[ \t]*(?:\n|$)")] private static partial Regex LatexDollarBlock();
    [GeneratedRegex(@"^ {0,3}\\\[[ \t]*(?:\n)?([\s\S]*?)\\\][ \t]*(?:\n|$)")] private static partial Regex LatexBracketBlock();
    [GeneratedRegex(@"^ {0,3}\\\[[ \t]*(?:\n)?([\s\S]*)$")] private static partial Regex LatexPendingBracket();
    [GeneratedRegex(@"^ {0,3}\$\$[ \t]*(?:\n)?([\s\S]*)$")] private static partial Regex LatexPendingDollar();
    [GeneratedRegex(@"\\[A-Za-z]+|[_^=+*/<>()[\]|±≤≥≠≈∈→⇒∞∫∑√-]")] private static partial Regex PendingMath();
    [GeneratedRegex(@"(?:^|\n) {0,3}(?:\$\$|\\\[)")] private static partial Regex LatexBlockStartAnywhere();
    [GeneratedRegex(@"\n[ \t]*\n")] private static partial Regex BlankLine();
    [GeneratedRegex(@"^ {0,3}\|?[ \t]*:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$")] private static partial Regex TableDelimiterRow();

    /// <summary>marked clips a top-level paragraph at the next block extension start found in <c>src.slice(1)</c> (the latexBlock
    /// extension's start: <c>$$</c> or <c>\[</c> at a line start, or right after the first character). Searching only up to the first
    /// blank line keeps lexing linear instead of rescanning the rest of the text per paragraph. Returns the clipped length.</summary>
    private static int ParagraphClip(string src)
    {
        if (src.Length <= 1) return src.Length;
        var span = src.AsSpan(1);
        var blank = BlankLine().EnumerateMatches(span);
        var search = blank.MoveNext() ? span[..blank.Current.Index] : span;
        var matches = LatexBlockStartAnywhere().EnumerateMatches(search);
        if (!matches.MoveNext()) return src.Length;
        var start = matches.Current.Index + (src[1 + matches.Current.Index] == '\n' ? 1 : 0);
        return start + 1;
    }

    // A GFM table starts with a header row followed by a delimiter row such as "|---|---|" or "| --- |". The header needs a "|"
    // only when the delimiter has none: a pipe-free delimiter without a pipe in the header is a thematic break, not a table.
    private static bool ContainsTableStart(string source)
    {
        var lines = source.Split('\n');
        for (var index = 0; index < lines.Length - 1; index++)
        {
            var delimiterRow = lines[index + 1];
            if ((delimiterRow.Contains('|') || lines[index].Contains('|')) && TableDelimiterRow().IsMatch(delimiterRow)) return true;
        }
        return false;
    }

    private static string FirstLine(string src) { var n = src.IndexOf('\n'); return n == -1 ? src : src[..n]; }
    private static bool IsBlank(string line) => line.All(c => c is ' ' or '\t');

    /// <summary>Lexes Markdown into marked-shaped block tokens with inline children.</summary>
    public static List<MarkdownToken> Lex(string markdown) => Lex(markdown, out _);

    /// <summary>Lexes Markdown; <paramref name="linkCount"/> is the number of reference link definitions (marked's <c>tokens.links</c>).</summary>
    internal static List<MarkdownToken> Lex(string markdown, out int linkCount) =>
        LexReusingInline(markdown, null, out _, out linkCount);

    /// <summary>Lexes Markdown as <see cref="Lex(string, out int)"/> does, reusing top-level blocks from <paramref name="previous"/>
    /// when their raw source is unchanged and no reference link definitions exist. The last block is never reused or recorded because
    /// <see cref="TrimPartialClosingFences"/> may rewrite it in place.</summary>
    internal static List<MarkdownToken> LexReusingInline(string markdown, IReadOnlyDictionary<string, MarkdownToken>? previous,
        out Dictionary<string, MarkdownToken>? reusable, out int linkCount)
    {
        var src = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var links = new Dictionary<string, (string Href, string? Title)>(StringComparer.OrdinalIgnoreCase);
        var tokens = BlockTokens(src, true, links);
        linkCount = links.Count;
        reusable = links.Count == 0 ? new Dictionary<string, MarkdownToken>(StringComparer.Ordinal) : null;
        for (var i = 0; i < tokens.Count; i++)
        {
            var isLast = i == tokens.Count - 1;
            if (reusable is not null && !isLast && previous is not null && previous.TryGetValue(tokens[i].Raw, out var cached))
                tokens[i] = cached;
            else
                Inline(tokens[i], links);
            if (reusable is not null && !isLast)
                reusable[tokens[i].Raw] = tokens[i];
        }
        return tokens;
    }

    private static void Inline(MarkdownToken token, Dictionary<string, (string, string?)> links)
    {
        switch (token.Type)
        {
            case "heading" or "paragraph" or "text" when token.Tokens is not null && token.Tokens.Count == 0:
                token.Tokens = InlineTokens(token.Text, links); break;
            case "blockquote": foreach (var child in token.Tokens ?? []) Inline(child, links); break;
            case "list": foreach (var item in token.Items) foreach (var child in item.Tokens ?? []) Inline(child, links); break;
            case "table":
                foreach (var cell in token.Header) cell.Tokens = InlineTokens(cell.Text, links);
                foreach (var row in token.Rows) foreach (var cell in row) cell.Tokens = InlineTokens(cell.Text, links);
                break;
        }
    }

    private static bool InterruptsParagraph(string line, string rest)
    {
        if (Hr().IsMatch(line) || Heading().IsMatch(line) || BlockquoteStart().IsMatch(line)) return true;
        if (Regex.IsMatch(line, @"^ {0,3}(`{3,}|~{3,})")) return true;
        var item = ListItemStart().Match(line);
        if (item.Success && item.Groups[3].Value.Trim().Length > 0 && (!char.IsDigit(item.Groups[2].Value[0]) || item.Groups[2].Value.StartsWith("1", StringComparison.Ordinal))) return true;
        if (HtmlBlock().IsMatch(rest) && Regex.IsMatch(line, @"^ {0,3}<(?:[a-zA-Z/!?])")) return Regex.IsMatch(line, @"^ {0,3}</?(address|article|aside|blockquote|body|details|dialog|div|dl|figure|footer|form|h[1-6]|header|hr|html|li|main|nav|ol|p|section|summary|table|tbody|td|tfoot|th|thead|tr|ul|script|pre|style|textarea)(?:\s|/?>|$)|^ {0,3}<!--", RegexOptions.IgnoreCase);
        return false;
    }

    private static List<MarkdownToken> BlockTokens(string src, bool top, Dictionary<string, (string, string?)> links)
    {
        var tokens = new List<MarkdownToken>();
        MarkdownToken? Last() => tokens.Count > 0 ? tokens[^1] : null;
        var lastParagraphClipped = false;
        while (src.Length > 0)
        {
            Match match;
            if ((match = Newline().Match(src)).Success && match.Length > 0)
            {
                src = src[match.Length..];
                // A single "\n" as a spacer terminates the last line, so it moves there; anything longer is a blank line.
                if (match.Value.Length == 1 && tokens.Count > 0) tokens[^1].Raw += "\n";
                else tokens.Add(new() { Type = "space", Raw = match.Value });
                continue;
            }
            if (LatexBlockStart().IsMatch(src) && LatexBlock(src) is { } latex) { src = src[latex.Raw.Length..]; tokens.Add(latex); continue; }
            if ((match = IndentedCode().Match(src)).Success)
            {
                src = src[match.Length..];
                if (Last() is { Type: "paragraph" or "text" } previous)
                {
                    previous.Raw += (previous.Raw.EndsWith('\n') ? "" : "\n") + match.Value;
                    previous.Text += "\n" + match.Value.TrimEnd('\n');
                }
                else
                {
                    var code = Regex.Replace(match.Value, @"^(?: {1,4}| {0,3}\t)", "", RegexOptions.Multiline);
                    tokens.Add(new() { Type = "code", Raw = match.Value, Text = code.TrimEnd('\n') });
                }
                continue;
            }
            if ((match = Fences().Match(src)).Success)
            {
                src = src[match.Length..];
                var raw = match.Value;
                var indent = Regex.Match(raw, @"^(\s+)(?:```)").Groups[1].Value.Length;
                var text = match.Groups[3].Success ? match.Groups[3].Value : "";
                if (indent > 0) text = string.Join('\n', text.Split('\n').Select(line =>
                { var leading = line.Length - line.TrimStart(' ').Length; return leading >= indent ? line[indent..] : line.TrimStart(' '); }));
                var info = match.Groups[2].Value.Trim();
                tokens.Add(new() { Type = "code", Raw = raw, Lang = info.Length > 0 ? Regex.Replace(info, @"\\([!-/:-@\[-`{-~])", "$1") : null, Text = text });
                continue;
            }
            if ((match = Heading().Match(src)).Success)
            {
                src = src[match.Length..];
                var text = match.Groups[2].Value.Trim();
                if (text.EndsWith('#'))
                {
                    var trimmed = text.TrimEnd('#');
                    if (trimmed.Length == 0 || trimmed.EndsWith(' ') || trimmed.EndsWith('\t')) text = trimmed.Trim();
                }
                tokens.Add(new() { Type = "heading", Raw = match.Value, Depth = match.Groups[1].Value.Length, Text = text, Tokens = [] });
                continue;
            }
            if ((match = Hr().Match(src)).Success) { src = src[match.Length..]; tokens.Add(new() { Type = "hr", Raw = match.Value }); continue; }
            if (BlockquoteStart().IsMatch(src)) { var quote = Blockquote(src, links); src = src[quote.Raw.Length..]; tokens.Add(quote); continue; }
            if (ListItemStart().IsMatch(src) && List(src, links) is { } list) { src = src[list.Raw.Length..]; tokens.Add(list); continue; }
            if ((match = HtmlBlock().Match(src)).Success) { src = src[match.Length..]; tokens.Add(new() { Type = "html", Raw = match.Value, Text = match.Value }); continue; }
            if (top && (match = Def().Match(src)).Success)
            {
                src = src[match.Length..];
                var label = Regex.Replace(match.Groups[1].Value.ToLowerInvariant(), @"\s+", " ");
                var href = match.Groups[2].Value; if (href.StartsWith('<')) href = href[1..^1];
                var title = match.Groups[3].Success && match.Groups[3].Value.Length > 0 ? match.Groups[3].Value[1..^1] : null;
                links.TryAdd(label, (href, title));
                continue;
            }
            if (Table(src) is { } table) { src = src[table.Raw.Length..]; tokens.Add(table); continue; }
            {
                // Setext heading or paragraph (top level), text (inside list items).
                (List<string> Lines, int Consumed, MarkdownToken? Setext) Collect(string source)
                {
                    var lines = new List<string>(); var consumed = 0; MarkdownToken? setext = null;
                    var remaining = source;
                    while (remaining.Length > 0)
                    {
                        var line = FirstLine(remaining);
                        if (IsBlank(line)) break;
                        if (lines.Count > 0)
                        {
                            var underline = SetextUnderline().Match(remaining);
                            if (underline.Success && top)
                            {
                                var raw = source[..consumed] + underline.Value;
                                setext = new() { Type = "heading", Raw = raw, Depth = underline.Groups[1].Value[0] == '=' ? 1 : 2, Text = string.Join('\n', lines).Trim(), Tokens = [] };
                                consumed += underline.Length; break;
                            }
                            if (InterruptsParagraph(line, remaining)) break;
                        }
                        lines.Add(line);
                        var advance = Math.Min(remaining.Length, line.Length + 1);
                        consumed += advance; remaining = remaining[advance..];
                        if (!top) break;
                    }
                    if (lines.Count == 0 && setext is null) { var line = FirstLine(source); lines.Add(line); consumed = Math.Min(source.Length, line.Length + 1); }
                    return (lines, consumed, setext);
                }
                var collected = Collect(src);
                if (collected.Setext is { } setextHeading) { src = src[collected.Consumed..]; tokens.Add(setextHeading); continue; }
                // A top-level paragraph stops where a block extension (display math) starts, as marked clips it; a paragraph lexed
                // right after a clipped one joins it.
                var clip = top ? ParagraphClip(src) : src.Length;
                if (clip < src.Length && clip < collected.Consumed) collected = Collect(src[..clip]);
                var (lines, consumed, _) = collected;
                // marked's paragraph and text rules stop before the line break that ends them. The newline rule above then moves a
                // single "\n" into this token's raw and turns a blank line into a space token, which is what puts the empty row
                // between a paragraph and a list and lets an indented line after a blank line start a code block.
                if (consumed > 1 && src[consumed - 1] == '\n') consumed--;
                var rawText = src[..consumed];
                var clipped = clip != src.Length;
                src = src[consumed..];
                var text = string.Join('\n', lines);
                if (top)
                {
                    var paragraph = text.EndsWith('\n') ? text[..^1] : text;
                    if (lastParagraphClipped && Last() is { Type: "paragraph" } clippedParagraph)
                    {
                        clippedParagraph.Raw += (clippedParagraph.Raw.EndsWith('\n') ? "" : "\n") + rawText;
                        clippedParagraph.Text += "\n" + paragraph;
                    }
                    else tokens.Add(new() { Type = "paragraph", Raw = rawText, Text = paragraph, Tokens = [] });
                    lastParagraphClipped = clipped;
                }
                else if (Last() is { Type: "text" } previousText)
                {
                    previousText.Raw += (previousText.Raw.EndsWith('\n') ? "" : "\n") + rawText;
                    previousText.Text += "\n" + text;
                }
                else tokens.Add(new() { Type = "text", Raw = rawText, Text = text, Tokens = [] });
            }
        }
        return tokens;
    }

    private static MarkdownToken? LatexBlock(string src)
    {
        // Display math never spans a table. Without this check, an unclosed "$$" or "\[" pairs with a later opener or stays
        // pending, swallowing the table (Pi #11159).
        var dollar = LatexDollarBlock().Match(src);
        if (dollar.Success && dollar.Groups[1].Value.Length > 0 && !ContainsTableStart(dollar.Groups[1].Value))
            return new() { Type = "latexBlock", Raw = dollar.Value, Text = dollar.Groups[1].Value.Trim() };
        var bracket = LatexBracketBlock().Match(src);
        if (bracket.Success && bracket.Groups[1].Value.Length > 0 && !ContainsTableStart(bracket.Groups[1].Value))
            return new() { Type = "latexBlock", Raw = bracket.Value, Text = bracket.Groups[1].Value.Trim() };
        var pendingBracket = LatexPendingBracket().Match(src);
        if (pendingBracket.Success && pendingBracket.Groups[1].Value.Length > 0 && !ContainsTableStart(pendingBracket.Groups[1].Value))
            return new() { Type = "latexBlock", Raw = pendingBracket.Value, Text = pendingBracket.Groups[1].Value, Pending = true };
        var pendingDollar = LatexPendingDollar().Match(src);
        if (pendingDollar.Success && pendingDollar.Groups[1].Value.Length > 0 && PendingMath().IsMatch(pendingDollar.Groups[1].Value) &&
            !ContainsTableStart(pendingDollar.Groups[1].Value))
            return new() { Type = "latexBlock", Raw = pendingDollar.Value, Text = pendingDollar.Groups[1].Value, Pending = true };
        return null;
    }

    private static MarkdownToken Blockquote(string src, Dictionary<string, (string, string?)> links)
    {
        var raw = new StringBuilder(); var content = new StringBuilder(); var remaining = src; var lazyAllowed = false;
        while (remaining.Length > 0)
        {
            var line = FirstLine(remaining);
            var advance = Math.Min(remaining.Length, line.Length + 1);
            var quote = Regex.Match(line, @"^ {0,3}> ?");
            if (quote.Success)
            {
                var inner = line[quote.Length..];
                content.Append(inner).Append('\n');
                lazyAllowed = !IsBlank(inner) && !Regex.IsMatch(inner, @"^ {0,3}(`{3,}|~{3,})");
            }
            else if (lazyAllowed && !IsBlank(line) && !InterruptsParagraph(line, remaining)) content.Append(line).Append('\n');
            else break;
            raw.Append(remaining, 0, advance);
            remaining = remaining[advance..];
        }
        var text = content.ToString().TrimEnd('\n');
        return new() { Type = "blockquote", Raw = raw.ToString(), Text = text, Tokens = BlockTokens(text, true, links) };
    }

    private static MarkdownToken? List(string src, Dictionary<string, (string, string?)> links)
    {
        var first = ListItemStart().Match(src);
        if (!first.Success) return null;
        var bullet = first.Groups[2].Value;
        var ordered = char.IsDigit(bullet[0]);
        var marker = ordered ? bullet[^1] : bullet[0];
        var list = new MarkdownToken { Type = "list", Ordered = ordered, Start = ordered ? int.Parse(bullet[..^1], System.Globalization.CultureInfo.InvariantCulture) : null };
        var raw = new StringBuilder(); var remaining = src; var endsWithBlank = false;
        while (remaining.Length > 0)
        {
            var match = ListItemStart().Match(remaining);
            if (!match.Success) break;
            var itemBullet = match.Groups[2].Value;
            if (char.IsDigit(itemBullet[0]) != ordered || (ordered ? itemBullet[^1] : itemBullet[0]) != marker) break;
            if (Hr().IsMatch(FirstLine(remaining)) && raw.Length > 0) break;
            var firstLineContent = match.Groups[3].Value;
            var contentStartsAfter = match.Groups[1].Length + itemBullet.Length;
            var spacing = firstLineContent.Length - firstLineContent.TrimStart(' ', '\t').Length;
            var blankFirst = IsBlank(firstLineContent);
            var indent = blankFirst ? contentStartsAfter + 1 : spacing > 4 ? contentStartsAfter + 1 : contentStartsAfter + spacing;
            var itemRaw = new StringBuilder(); var itemLines = new List<string>();
            var lineText = FirstLine(remaining);
            var advance = Math.Min(remaining.Length, lineText.Length + 1);
            itemRaw.Append(remaining, 0, advance);
            itemLines.Add(blankFirst ? "" : spacing > 4 ? firstLineContent[1..] : firstLineContent.TrimStart(' ', '\t'));
            remaining = remaining[advance..];
            var blankLines = 0; var lastWasBlank = blankFirst;
            while (remaining.Length > 0)
            {
                var line = FirstLine(remaining);
                var lineAdvance = Math.Min(remaining.Length, line.Length + 1);
                if (IsBlank(line))
                {
                    if (blankFirst && itemLines.Count == 1 && itemLines[0].Length == 0) break;
                    blankLines++; lastWasBlank = true;
                    itemLines.Add(""); itemRaw.Append(remaining, 0, lineAdvance); remaining = remaining[lineAdvance..];
                    continue;
                }
                var leading = line.Length - line.TrimStart(' ').Length;
                if (leading >= indent) { itemLines.Add(line[indent..]); lastWasBlank = false; itemRaw.Append(remaining, 0, lineAdvance); remaining = remaining[lineAdvance..]; continue; }
                if (lastWasBlank) break;
                // Lazy continuation of a paragraph.
                if (ListItemStart().IsMatch(line) || InterruptsParagraph(line, remaining)) break;
                itemLines.Add(line.TrimStart()); itemRaw.Append(remaining, 0, lineAdvance); remaining = remaining[lineAdvance..];
            }
            // Trailing blank lines belong between items, not to the item text.
            while (itemLines.Count > 1 && itemLines[^1].Length == 0) itemLines.RemoveAt(itemLines.Count - 1);
            var itemText = string.Join('\n', itemLines);
            var item = new MarkdownToken { Type = "list_item", Raw = itemRaw.ToString(), Text = itemText };
            var task = Regex.Match(itemText, @"^\[[ xX]\] +");
            if (task.Success) { item.Task = true; item.Checked = task.Value[1] != ' '; item.Text = itemText[task.Length..]; }
            if (endsWithBlank) list.Loose = true;
            endsWithBlank = itemRaw.ToString().EndsWith("\n\n", StringComparison.Ordinal) || Regex.IsMatch(itemRaw.ToString(), @"\n[ \t]*\n$");
            list.Items.Add(item); raw.Append(itemRaw);
        }
        if (list.Items.Count == 0) return null;
        // marked trims trailing whitespace from the last item's raw.
        var listRaw = raw.ToString();
        var lastItem = list.Items[^1];
        var trimmedLast = lastItem.Raw.TrimEnd();
        listRaw = listRaw[..^(lastItem.Raw.Length - trimmedLast.Length)];
        lastItem.Raw = trimmedLast;
        list.Raw = listRaw;
        foreach (var item in list.Items)
        {
            item.Tokens = BlockTokens(item.Text, false, links);
            if (!list.Loose && item.Tokens.Any(token => token.Type == "space" && Regex.IsMatch(token.Raw, @"\n.*\n", RegexOptions.Singleline))) list.Loose = true;
        }
        if (list.Loose)
            foreach (var item in list.Items)
            {
                item.Loose = true;
                item.Tokens = BlockTokens(item.Text, true, links);
            }
        return list;
    }

    private static List<string> SplitCells(string row, int? count = null)
    {
        var text = row.Trim();
        if (text.StartsWith('|')) text = text[1..];
        if (text.EndsWith('|') && !text.EndsWith("\\|", StringComparison.Ordinal)) text = text[..^1];
        var cells = new List<string>(); var current = new StringBuilder(); var inCode = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length && text[i + 1] == '|') { current.Append('|'); i++; continue; }
            if (c == '`') inCode = !inCode;
            if (c == '|' && !inCode) { cells.Add(current.ToString().Trim()); current.Clear(); continue; }
            current.Append(c);
        }
        cells.Add(current.ToString().Trim());
        if (count is { } n)
        {
            while (cells.Count < n) cells.Add("");
            if (cells.Count > n) cells = cells.Take(n).ToList();
        }
        return cells;
    }

    private static MarkdownToken? Table(string src)
    {
        var lines = src.Split('\n');
        if (lines.Length < 2 || !lines[0].Contains('|') && !lines[1].Contains('|')) return null;
        if (!TableDelimiter().IsMatch(lines[1]) || !lines[1].Contains('-')) return null;
        var header = SplitCells(lines[0]);
        var aligns = SplitCells(lines[1]);
        if (header.Count != aligns.Count) return null;
        var raw = new StringBuilder(lines[0]).Append('\n').Append(lines[1]);
        var rows = new List<List<MarkdownToken>>();
        var index = 2;
        for (; index < lines.Length; index++)
        {
            var line = lines[index];
            if (IsBlank(line) || Hr().IsMatch(line) || Heading().IsMatch(line) || BlockquoteStart().IsMatch(line) || Regex.IsMatch(line, @"^ {0,3}(`{3,}|~{3,})") || ListItemStart().IsMatch(line)) break;
            raw.Append('\n').Append(line);
            rows.Add(SplitCells(line, header.Count).Select(cell => new MarkdownToken { Type = "cell", Text = cell }).ToList());
        }
        if (index < lines.Length) raw.Append('\n');
        var rawText = raw.ToString();
        // Consume following blank lines as marked does (\n*).
        while (rawText.Length < src.Length && src[rawText.Length] == '\n' && index < lines.Length && lines[index].Length == 0) { rawText += "\n"; index++; }
        return new() { Type = "table", Raw = rawText, Header = header.Select(cell => new MarkdownToken { Type = "cell", Text = cell }).ToList(), Rows = rows };
    }

    // ---------------------------------------------------------------- inline

    [GeneratedRegex(@"^\\([!""#$%&'()*+,\-./:;<=>?@\[\]\\^_`{|}~])")] private static partial Regex Escape();
    [GeneratedRegex(@"^(`+)([^`]|[^`][\s\S]*?[^`])\1(?!`)")] private static partial Regex CodeSpan();
    [GeneratedRegex(@"^( {2,}|\\)\n(?!\s*$)")] private static partial Regex Break();
    [GeneratedRegex(@"^(~~)(?=[^\s~])((?:\\.|[^\\])*?(?:\\.|[^\s~\\]))\1(?=[^~]|$)")] private static partial Regex StrictDel();
    [GeneratedRegex(@"^<([a-zA-Z][a-zA-Z0-9+.-]{1,31}:[^\s\x00-\x1f<>]*|[a-zA-Z0-9.!#$%&'*+/=?^_`{|}~-]+@[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)+)>")] private static partial Regex Autolink();
    [GeneratedRegex(@"^(?:(?:ftp|https?)://|www\.)(?:[a-zA-Z0-9\-]+\.?)+[^\s<]*")] private static partial Regex Url();
    [GeneratedRegex(@"^[a-zA-Z0-9.!#$%&'*+/=?_`{|}~-]+@[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)*\.[a-zA-Z]{2,}(?![-_])")] private static partial Regex Email();
    [GeneratedRegex(@"^(?:<!--[\s\S]*?-->|</?[a-zA-Z][\w-]*(?:\s+[a-zA-Z:_][\w.:-]*(?:\s*=\s*""[^""]*""|\s*=\s*'[^']*'|\s*=\s*[^\s""'=<>`]+)?)*?\s*/?>)")] private static partial Regex InlineTag();
    [GeneratedRegex(@"^!?\[((?:\[(?:\\.|[^\[\]\\])*\]|\\.|`[^`]*`|[^\[\]\\`])*?)\]\(\s*(<(?:\\.|[^\n<>\\])+>|[^\s\x00-\x1f]*)(?:\s+(""(?:\\""?|[^""\\])*""|'(?:\\'?|[^'\\])*'|\((?:\\\)?|[^)\\])*\)))?\s*\)")] private static partial Regex Link();
    [GeneratedRegex(@"^!?\[((?:\[(?:\\.|[^\[\]\\])*\]|\\.|`[^`]*`|[^\[\]\\`])*?)\]\[((?!\s*\])(?:\\.|[^\[\]\\])+)\]")] private static partial Regex RefLink();
    [GeneratedRegex(@"^!?\[((?!\s*\])(?:\\.|[^\[\]\\])+)\](?:\[\])?")] private static partial Regex NoLink();

    private const string Punctuation = "!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~";
    private static bool IsPunct(char c) => Punctuation.Contains(c) || char.IsPunctuation(c) || char.IsSymbol(c);

    private static MarkdownToken? InlineLatex(string source)
    {
        string opening, closing;
        if (source.StartsWith("$$", StringComparison.Ordinal)) { opening = "$$"; closing = "$$"; }
        else if (source.StartsWith("\\(", StringComparison.Ordinal)) { opening = "\\("; closing = "\\)"; }
        else if (source.StartsWith("\\[", StringComparison.Ordinal)) { opening = "\\["; closing = "\\]"; }
        else if (source.StartsWith('$') && !Regex.IsMatch(source, @"^\$\s")) { opening = "$"; closing = "$"; }
        else return null;
        var closingIndex = FindClosing(source, closing, opening.Length);
        if (closingIndex >= 0 && opening == "$")
        {
            var inner = source[opening.Length..closingIndex]; var after = source[(closingIndex + 1)..];
            if (Regex.IsMatch(inner, @"\s$") || Regex.IsMatch(after, @"^\d") ||
                Regex.IsMatch(inner, @"^[A-Z_][A-Z0-9_]*(?:[^A-Za-z0-9_\s])?$") && Regex.IsMatch(after, "^[A-Za-z_][A-Za-z0-9_]*") || inner.Contains('`')) return null;
        }
        if (closingIndex < 0)
        {
            var pending = source[opening.Length..];
            if (opening.StartsWith('\\') || (pending.Length > 0 && !char.IsAsciiDigit(pending[0]) && !pending.Contains('\n') && PendingMath().IsMatch(pending))) return new() { Type = "latex", Raw = source, Text = pending, Pending = true };
            return null;
        }
        var text = source[opening.Length..closingIndex];
        if (text.Length == 0 || text.Contains('\n')) return null;
        return new() { Type = "latex", Raw = source[..(closingIndex + closing.Length)], Text = text };
    }

    private static int FindClosing(string source, string closing, int start)
    {
        var index = source.IndexOf(closing, start, StringComparison.Ordinal);
        while (index >= 0 && IsEscaped(source, index)) index = source.IndexOf(closing, index + closing.Length, StringComparison.Ordinal);
        return index;
    }
    private static bool IsEscaped(string source, int index)
    {
        var backslashes = 0;
        for (var position = index - 1; position >= 0 && source[position] == '\\'; position--) backslashes++;
        return backslashes % 2 == 1;
    }

    /// <summary>Lexes inline Markdown.</summary>
    public static List<MarkdownToken> InlineTokens(string src, Dictionary<string, (string Href, string? Title)>? links = null)
    {
        links ??= [];
        var tokens = new List<MarkdownToken>();
        var text = new StringBuilder();
        var position = 0;
        char previous = '\n';
        void FlushText()
        {
            if (text.Length == 0) return;
            var value = text.ToString(); text.Clear();
            if (tokens.Count > 0 && tokens[^1].Type == "text") { tokens[^1].Raw += value; tokens[^1].Text += value; }
            else tokens.Add(new() { Type = "text", Raw = value, Text = value });
        }
        void Add(MarkdownToken token) { FlushText(); tokens.Add(token); }
        while (position < src.Length)
        {
            // Plain text must not copy the entire remaining input for every character.
            // Only tokenizers that actually need a string materialize this suffix.
            string? rest = null;
            string Remaining() => rest ??= src[position..];
            Match match;
            var c = src[position];
            // marked tries inline extensions (latex) before its escape rule.
            if (c is '$' or '\\' && InlineLatex(Remaining()) is { } latex) { Add(latex); position += latex.Raw.Length; previous = latex.Raw[^1]; continue; }
            if (c == '\\' && (match = Escape().Match(Remaining())).Success) { Add(new() { Type = "escape", Raw = match.Value, Text = match.Groups[1].Value }); position += match.Length; previous = match.Value[^1]; continue; }
            if (c == '<')
            {
                if ((match = Autolink().Match(Remaining())).Success)
                {
                    var target = match.Groups[1].Value;
                    var href = target.Contains('@') && !target.Contains(':') ? "mailto:" + target : target;
                    Add(new() { Type = "link", Raw = match.Value, Text = target, Href = href, Tokens = [new() { Type = "text", Raw = target, Text = target }] });
                    position += match.Length; previous = '>'; continue;
                }
                if ((match = InlineTag().Match(Remaining())).Success) { Add(new() { Type = "html", Raw = match.Value, Text = match.Value }); position += match.Length; previous = '>'; continue; }
            }
            if (c is '[' or '!')
            {
                if ((match = Link().Match(Remaining())).Success)
                {
                    var image = match.Value[0] == '!';
                    var label = match.Groups[1].Value;
                    var href = match.Groups[2].Value.Trim();
                    if (href.StartsWith('<') && href.EndsWith('>')) href = href[1..^1];
                    href = Regex.Replace(href, @"\\([!-/:-@\[-`{-~])", "$1");
                    var title = match.Groups[3].Success && match.Groups[3].Value.Length > 0 ? match.Groups[3].Value[1..^1] : null;
                    Add(image ? new() { Type = "image", Raw = match.Value, Text = label, Href = href, Title = title }
                        : new() { Type = "link", Raw = match.Value, Text = label, Href = href, Title = title, Tokens = InlineTokens(label, links) });
                    position += match.Length; previous = ')'; continue;
                }
                var reference = RefLink().Match(Remaining());
                if (!reference.Success) reference = NoLink().Match(Remaining());
                if (reference.Success)
                {
                    var key = Regex.Replace((reference.Groups.Count > 2 && reference.Groups[2].Success ? reference.Groups[2].Value : reference.Groups[1].Value).ToLowerInvariant(), @"\s+", " ");
                    if (links.TryGetValue(key, out var definition))
                    {
                        var image = reference.Value[0] == '!';
                        var label = reference.Groups[1].Value;
                        Add(image ? new() { Type = "image", Raw = reference.Value, Text = label, Href = definition.Href, Title = definition.Title }
                            : new() { Type = "link", Raw = reference.Value, Text = label, Href = definition.Href, Title = definition.Title, Tokens = InlineTokens(label, links) });
                        position += reference.Length; previous = ']'; continue;
                    }
                }
            }
            if (c is '*' or '_' && EmStrong(src, position, previous, links) is { } emphasis) { Add(emphasis); position += emphasis.Raw.Length; previous = emphasis.Raw[^1]; continue; }
            if (c == '`' && (match = CodeSpan().Match(Remaining())).Success)
            {
                var code = match.Groups[2].Value.Replace('\n', ' ');
                if (code.Length > 2 && code[0] == ' ' && code[^1] == ' ' && code.Any(ch => ch != ' ')) code = code[1..^1];
                Add(new() { Type = "codespan", Raw = match.Value, Text = code });
                position += match.Length; previous = '`'; continue;
            }
            if (c is ' ' or '\\' && Break().IsMatch(src.AsSpan(position)) && (match = Break().Match(Remaining())).Success) { Add(new() { Type = "br", Raw = match.Value }); position += match.Length; previous = '\n'; continue; }
            if (c == '~' && (match = StrictDel().Match(Remaining())).Success)
            {
                Add(new() { Type = "del", Raw = match.Value, Text = match.Groups[2].Value, Tokens = InlineTokens(match.Groups[2].Value, links) });
                position += match.Length; previous = '~'; continue;
            }
            if ((c is 'h' or 'f' or 'w') && (position == 0 || !char.IsLetterOrDigit(previous)) && Url().IsMatch(src.AsSpan(position)) && (match = Url().Match(Remaining())).Success)
            {
                var url = TrimUrl(match.Value);
                // Bare URLs stop at CJK punctuation; explicit links and angle autolinks use separate tokenizers and keep it.
                var punctuation = CjkPunctuationIndex(url);
                if (punctuation >= 0) url = Url().Match(url[..punctuation]) is { Success: true } cut ? TrimUrl(cut.Value) : "";
                if (url.Length > 0)
                {
                    var href = url.StartsWith("www.", StringComparison.Ordinal) ? "http://" + url : url;
                    Add(new() { Type = "link", Raw = url, Text = url, Href = href, Tokens = [new() { Type = "text", Raw = url, Text = url }] });
                    position += url.Length; previous = url[^1]; continue;
                }
            }
            if (char.IsLetterOrDigit(c) && (position == 0 || !char.IsLetterOrDigit(previous) && previous is not ('.' or '+' or '-' or '_')) && Email().IsMatch(src.AsSpan(position)) && (match = Email().Match(Remaining())).Success)
            {
                Add(new() { Type = "link", Raw = match.Value, Text = match.Value, Href = "mailto:" + match.Value, Tokens = [new() { Type = "text", Raw = match.Value, Text = match.Value }] });
                position += match.Length; previous = match.Value[^1]; continue;
            }
            text.Append(c); previous = c; position++;
        }
        FlushText();
        return tokens;
    }

    /// <summary>The index of the first CJK punctuation character (<c>cjkPunctuationRegex</c>), or -1.</summary>
    private static int CjkPunctuationIndex(string text)
    {
        for (var i = 0; i < text.Length;)
        {
            var length = char.IsSurrogatePair(text, i) ? 2 : 1;
            if (TextUtils.IsCjkPunctuation(text.Substring(i, length))) return i;
            i += length;
        }
        return -1;
    }

    /// <summary>GFM extended autolink trailing punctuation and unbalanced parenthesis trimming.</summary>
    private static string TrimUrl(string url)
    {
        while (url.Length > 0)
        {
            var last = url[^1];
            if (last is '?' or '!' or '.' or ',' or ':' or '*' or '_' or '~' or '\'' or '"') { url = url[..^1]; continue; }
            if (last == ')' && url.Count(ch => ch == ')') > url.Count(ch => ch == '(')) { url = url[..^1]; continue; }
            if (last == ';' && Regex.IsMatch(url, @"&[a-zA-Z0-9]+;$")) { url = url[..url.LastIndexOf('&')]; continue; }
            break;
        }
        return url;
    }

    // CJK-friendly emphasis: Pi takes marked-cjk-friendly 0.1.2's emStrong tokenizer, which implements the markdown-cjk-friendly
    // specification's flanking rules, ported here from that specification. CJK characters (East Asian Width W, F or H that are not
    // emoji, or Hangul) and CJK punctuation next to a delimiter run no longer stop it from opening or closing emphasis; around other
    // text the CommonMark rules are unchanged.
    private enum Flank { Whitespace, NonCjkPunctuation, CjkPunctuation, Cjk, Other }

    private static bool IsCjk(int codePoint) =>
        (PiSharp.Tui.Input.TerminalEditorSourceWidth.EastAsianWideOrFull(codePoint) || IsHalfwidth(codePoint)) && !PiSharp.Tui.Input.TerminalEditorSourceWidth.RgiEmojiCodePoint(codePoint) ||
        IsHangul(codePoint);
    private static bool IsHalfwidth(int c) => c is 0x20a9 or >= 0xff61 and <= 0xffbe or >= 0xffc2 and <= 0xffc7 or >= 0xffca and <= 0xffcf or
        >= 0xffd2 and <= 0xffd7 or >= 0xffda and <= 0xffdc or >= 0xffe8 and <= 0xffee;
    private static bool IsHangul(int c) => c is >= 0x1100 and <= 0x11ff or 0x302e or 0x302f or >= 0x3131 and <= 0x318e or >= 0x3200 and <= 0x321e or
        >= 0x3260 and <= 0x327e or >= 0xa960 and <= 0xa97c or >= 0xac00 and <= 0xd7a3 or >= 0xd7b0 and <= 0xd7c6 or >= 0xd7cb and <= 0xd7fb or
        >= 0xffa0 and <= 0xffbe or >= 0xffc2 and <= 0xffc7 or >= 0xffca and <= 0xffcf or >= 0xffd2 and <= 0xffd7 or >= 0xffda and <= 0xffdc;

    private static Flank Classify(Rune rune)
    {
        if (Rune.IsWhiteSpace(rune)) return Flank.Whitespace;
        var punctuation = rune.IsBmp ? IsPunct((char)rune.Value) : Rune.IsPunctuation(rune) || Rune.IsSymbol(rune);
        var cjk = IsCjk(rune.Value);
        return punctuation ? cjk ? Flank.CjkPunctuation : Flank.NonCjkPunctuation : cjk ? Flank.Cjk : Flank.Other;
    }

    /// <summary>The character before <paramref name="index"/>: a non-emoji variation selector (U+FE00-U+FE0E) takes the class of the
    /// character it follows; an ideographic variation selector is reported as such. The start of the text is whitespace.</summary>
    private static (Flank Flank, bool Ivs) Before(string src, int index)
    {
        if (index <= 0 || Rune.DecodeLastFromUtf16(src.AsSpan(0, index), out var rune, out var length) != System.Buffers.OperationStatus.Done)
            return (index <= 0 ? Flank.Whitespace : Flank.Other, false);
        if (rune.Value is >= 0xe0100 and <= 0xe01ef) return (Flank.Other, true);
        if (rune.Value is >= 0xfe00 and <= 0xfe0e && index - length > 0 &&
            Rune.DecodeLastFromUtf16(src.AsSpan(0, index - length), out var baseRune, out _) == System.Buffers.OperationStatus.Done) return (Classify(baseRune), false);
        return (Classify(rune), false);
    }

    /// <summary>The character at <paramref name="index"/>; the end of the text is whitespace.</summary>
    private static Flank After(string src, int index) =>
        index >= src.Length ? Flank.Whitespace : Rune.DecodeFromUtf16(src.AsSpan(index), out var rune, out _) == System.Buffers.OperationStatus.Done ? Classify(rune) : Flank.Other;

    private static bool IsPunctuation(Flank flank) => flank is Flank.NonCjkPunctuation or Flank.CjkPunctuation;
    private static bool LeftFlanking((Flank Flank, bool Ivs) before, Flank after) => after != Flank.Whitespace &&
        (after != Flank.NonCjkPunctuation || before.Flank is Flank.Whitespace or Flank.NonCjkPunctuation or Flank.Cjk or Flank.CjkPunctuation || before.Ivs);
    private static bool RightFlanking((Flank Flank, bool Ivs) before, Flank after) => before.Flank != Flank.Whitespace &&
        (before.Flank != Flank.NonCjkPunctuation || after is Flank.Whitespace or Flank.NonCjkPunctuation or Flank.Cjk or Flank.CjkPunctuation);

    private static MarkdownToken? EmStrong(string src, int start, char previous, Dictionary<string, (string, string?)> links)
    {
        var marker = src[start];
        var runEnd = start;
        while (runEnd < src.Length && src[runEnd] == marker) runEnd++;
        var openLength = runEnd - start;
        var before = Before(src, start);
        var next = After(src, runEnd);
        if (!LeftFlanking(before, next)) return null;
        // "_" opens only when it is not also right-flanking, or when a punctuation character precedes it.
        if (marker == '_' && RightFlanking(before, next) && !IsPunctuation(before.Flank)) return null;
        // Find a closing run.
        for (var i = runEnd; i < src.Length; i++)
        {
            if (src[i] == '`') { var code = CodeSpan().Match(src[i..]); if (code.Success) { i += code.Length - 1; continue; } }
            if (src[i] == '\\') { i++; continue; }
            if (src[i] != marker) continue;
            var closeStart = i; var closeEnd = i;
            while (closeEnd < src.Length && src[closeEnd] == marker) closeEnd++;
            var closeBefore = Before(src, closeStart); var closeAfter = After(src, closeEnd);
            var rightFlanking = RightFlanking(closeBefore, closeAfter);
            // "_" closes only when it is not also left-flanking, or when a punctuation character follows it.
            if (marker == '_' && rightFlanking && LeftFlanking(closeBefore, closeAfter) && !IsPunctuation(closeAfter)) rightFlanking = false;
            if (!rightFlanking || closeStart == runEnd) { i = closeEnd - 1; continue; }
            var closeLength = closeEnd - closeStart;
            var use = Math.Min(Math.Min(openLength, closeLength), 3);
            if (use >= 2 && openLength >= 2 && closeLength >= 2)
            {
                if (use == 3)
                {
                    var innerText = src[runEnd..closeStart];
                    var raw = src[(runEnd - 3)..(closeStart + 3)];
                    var strong = new MarkdownToken { Type = "strong", Raw = raw[1..^1], Text = innerText, Tokens = InlineTokens(innerText, links) };
                    return Offset(new() { Type = "em", Raw = raw, Text = raw[1..^1], Tokens = [strong] }, start, runEnd - 3);
                }
                var inner = src[runEnd..closeStart];
                return Offset(new() { Type = "strong", Raw = src[(runEnd - 2)..(closeStart + 2)], Text = inner, Tokens = InlineTokens(inner, links) }, start, runEnd - 2);
            }
            var emInner = src[runEnd..closeStart];
            return Offset(new() { Type = "em", Raw = src[(runEnd - 1)..(closeStart + 1)], Text = emInner, Tokens = InlineTokens(emInner, links) }, start, runEnd - 1);
        }
        return null;

        // Unused opening delimiters before the consumed ones stay literal text.
        static MarkdownToken? Offset(MarkdownToken token, int runStart, int consumedStart) => consumedStart == runStart ? token : null;
    }

    /// <summary>Pi's trimPartialClosingFences: hides a streamed, incomplete closing fence.</summary>
    public static void TrimPartialClosingFences(IReadOnlyList<MarkdownToken> tokens)
    {
        if (tokens.Count == 0) return;
        var token = tokens[^1];
        if (token.Type == "list") { if (token.Items.Count > 0) TrimPartialClosingFences(token.Items[^1].Tokens ?? []); return; }
        if (token.Type == "blockquote") { TrimPartialClosingFences(token.Tokens ?? []); return; }
        if (token.Type != "code") return;
        var marker = Regex.Match(token.Raw, "^(`{3,}|~{3,})");
        var lastLine = token.Raw.Split('\n')[^1];
        if (!marker.Success || lastLine.Length == 0 || lastLine.Length >= marker.Value.Length || lastLine != new string(marker.Value[0], lastLine.Length)) return;
        token.Text = Regex.Replace(token.Text[..Math.Max(0, token.Text.Length - lastLine.Length)], "\n$", "");
    }
}
