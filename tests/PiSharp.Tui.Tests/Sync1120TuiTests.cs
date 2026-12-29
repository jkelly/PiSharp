// Pi v1.12.0 (MIT): TUI scroll-anchor resize preservation, ShowLinkUrls markdown rendering, and AutocompleteTokens @-quoted trigger.
using PiSharp.Tui;
using PiSharp.Tui.Pi;

internal static class Sync1120TuiTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> Cases()
    {
        yield return ("sync1120.tui.scroll-view-anchor-preserves-position-on-resize", () =>
        {
            var container = new Container();
            for (var i = 0; i < 40; i++) container.AddChild(new Text($"line-{i:00} " + new string('x', 30), 0, 0));
            var view = new ScrollView(container, new ScrollViewOptions { Follow = ScrollViewFollow.End });
            _ = LayoutFrameRender(view, 50, 10);
            view.ScrollTo(15);
            _ = LayoutFrameRender(view, 50, 10);
            var anchoredTop = view.ScrollTop;
            Check(anchoredTop == 15, $"expected scrolled to 15, got {anchoredTop}");
            _ = LayoutFrameRender(view, 25, 10);
            Check(!view.IsFollowingEnd && view.ScrollTop > 15, $"expected scroll offset to shift with narrower wrapping while staying unfollowed, got {view.ScrollTop}");
            return Task.CompletedTask;
        });
        yield return ("sync1120.tui.markdown-show-link-urls", () =>
        {
            var theme = new MarkdownTheme
            {
                Heading = s => s, Link = s => s, LinkUrl = s => s, Code = s => s, CodeBlock = s => s,
                CodeBlockBorder = s => s, Quote = s => s, QuoteBorder = s => s, Hr = s => s, ListBullet = s => s,
                Bold = s => s, Italic = s => s, Strikethrough = s => s, Underline = s => s,
                ShowLinkUrls = true
            };
            var md = new Markdown("[Open Pi](https://pi.dev)", 0, 0, theme);
            var rendered = string.Join("\n", md.Render(80));
            Check(rendered.Contains("(https://pi.dev)", StringComparison.Ordinal), $"expected visible URL suffix in: {rendered}");
            return Task.CompletedTask;
        });
        yield return ("sync1120.tui.autocomplete-tokens-trigger-with-wrappers", () =>
        {
            Check(AutocompleteTokens.MatchesTrigger("(@\"my file", ["@"]), "matches wrapper + quoted @ trigger");
            Check(!AutocompleteTokens.MatchesTrigger("user@example.com", ["@"]), "does not match mid-word @");
            return Task.CompletedTask;
        });
    }

    private static IReadOnlyList<string> LayoutFrameRender(ScrollView view, int width, int height)
    {
        var lines = view.Render(width);
        view.UpdateLayout(lines.Count, height, () => { });
        return lines;
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
