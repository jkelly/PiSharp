// Pi 85d8aa1104042064da11f68c1f77cbd931dbb769 (MIT): v1.9.1 TUI SimpleVisibleWidth (box drawing/block elements),
// MarkdownLexer blank-line paragraph clipping, and LexReusingInline streaming token reuse.
using PiSharp.Tui;
using PiSharp.Tui.Pi;

internal static class Sync191TuiTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> Cases()
    {
        yield return ("sync191.text.simple-visible-width-box-drawing-and-non-ascii", Run(SimpleVisibleWidth));
        yield return ("sync191.markdown.blank-line-clip-and-streaming-lex-reuse", Run(MarkdownStreamingReuse));
    }

    private static Func<Task> Run(Action action) => () => { action(); return Task.CompletedTask; };
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what}: expected <{expected}>, actual <{actual}>.");
    }

    private static string Identity(string value) => value;
    private static readonly MarkdownTheme Theme = new()
    {
        Heading = Identity, Link = Identity, LinkUrl = Identity, Code = Identity, CodeBlock = Identity,
        CodeBlockBorder = Identity, Quote = Identity, QuoteBorder = Identity, Hr = Identity,
        ListBullet = Identity, Bold = Identity, Italic = Identity, Strikethrough = Identity, Underline = Identity
    };

    private static void SimpleVisibleWidth()
    {
        Equal(0, TextUtils.VisibleWidth(""), "empty");
        Equal(5, TextUtils.VisibleWidth("hello"), "ascii");
        Equal(5, TextUtils.VisibleWidth("\x1b[31mhello\x1b[0m"), "ansi sgr ascii");
        // Box drawing (U+2500..U+257F) and block elements (U+2580..U+259F) fast-path as width 1 per char.
        Equal(4, TextUtils.VisibleWidth("┌──┐"), "box drawing");
        Equal(4, TextUtils.VisibleWidth("█▓▒░"), "block elements");
        Equal(9, TextUtils.VisibleWidth("\x1b[36m┌─hi─┐\x1b[0m █░"), "mixed box/ascii/ansi");
        // Non-ASCII outside U+2500..U+259F falls through to grapheme width calculation.
        Equal(4, TextUtils.VisibleWidth("中文"), "wide cjk");
        Equal(2, TextUtils.VisibleWidth("a\u0301b"), "combining mark");
        Equal(2, TextUtils.VisibleWidth("👍"), "emoji cluster");
    }

    private static void MarkdownStreamingReuse()
    {
        // Blank-line paragraph clipping and multi-block incremental streaming equivalence.
        const string full = """
            # Heading

            First paragraph with **bold** and `code`.

            Second paragraph separated by blank lines.

            - item one
            - item two

            ```csharp
            var x = 1;
            ```
            """;

        var streaming = new Markdown("", 0, 0, Theme);
        for (var len = 1; len <= full.Length; len += 5)
        {
            var slice = full[..len];
            streaming.SetText(slice);
            var streamLines = streaming.Render(60);
            var freshLines = new Markdown(slice, 0, 0, Theme).Render(60);
            Equal(string.Join("\n", freshLines), string.Join("\n", streamLines), $"streaming parity at len {len}");
        }

        streaming.SetText(full);
        var finalStream = string.Join("\n", streaming.Render(60));
        var finalFresh = string.Join("\n", new Markdown(full, 0, 0, Theme).Render(60));
        Equal(finalFresh, finalStream, "final full parity");

        // Multi-line paragraph split by blank line does not over-consume past BlankLine.
        var tokens = MarkdownLexer.Lex("first\nsecond\n\nthird");
        Check(tokens.Count >= 2 && tokens[0].Type == "paragraph" && !tokens[0].Raw.Contains("third", StringComparison.Ordinal),
            "BlankLine clips paragraph");

        // Re-rendering after an initial block settles (via Markdown.lexedBlocks) preserves exact rendered lines.
        var reused = new Markdown("## Title\n\nAlpha\n\nBeta", 0, 0, Theme);
        _ = reused.Render(60);
        reused.SetText("## Title\n\nAlpha\n\nBeta updated");
        Equal(string.Join("\n", new Markdown("## Title\n\nAlpha\n\nBeta updated", 0, 0, Theme).Render(60)),
            string.Join("\n", reused.Render(60)), "reused inline lex matches fresh render");
    }
}
