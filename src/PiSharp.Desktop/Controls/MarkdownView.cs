// Decision 0019 (PiSharp Desktop): Markdown for the transcript. Markdig (already a PiSharp dependency) parses; this file renders the syntax
// tree into a WPF FlowDocument (paragraphs, headings, lists, quotes, fenced code, tables, emphasis, inline code, links) with the theme's
// brushes as dynamic resources, so a theme switch restyles rendered messages. A read-only RichTextBox shows it, which keeps text selectable.
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MdBlock = Markdig.Syntax.Block;
using MdInline = Markdig.Syntax.Inlines.Inline;
using WpfBlock = System.Windows.Documents.Block;
using WpfInline = System.Windows.Documents.Inline;
using WpfTable = System.Windows.Documents.Table;
using WpfTableRow = System.Windows.Documents.TableRow;
using WpfTableCell = System.Windows.Documents.TableCell;

namespace PiSharp.Desktop.Controls;

/// <summary>A selectable Markdown view: set <see cref="Markdown"/>.</summary>
public sealed class MarkdownView : RichTextBox
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(nameof(Markdown), typeof(string), typeof(MarkdownView),
        new FrameworkPropertyMetadata("", (sender, _) => ((MarkdownView)sender).Render()));

    public static readonly DependencyProperty StreamingProperty = DependencyProperty.Register(nameof(Streaming), typeof(bool), typeof(MarkdownView),
        new FrameworkPropertyMetadata(false, (sender, _) => ((MarkdownView)sender).Render()));

    public MarkdownView()
    {
        IsReadOnly = true;
        IsDocumentEnabled = true;
        BorderThickness = new Thickness(0);
        Background = Brushes.Transparent;
        Padding = new Thickness(0);
        Focusable = true;
        IsTabStop = false;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        SetResourceReference(ForegroundProperty, "Text");
        SetResourceReference(CaretBrushProperty, "Text");
        AddHandler(Hyperlink.RequestNavigateEvent, new System.Windows.Navigation.RequestNavigateEventHandler((_, e) =>
        {
            if (e.Uri is { Scheme: "http" or "https" } uri) Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            e.Handled = true;
        }));
    }

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    /// <summary>Appends a cursor while the message streams.</summary>
    public bool Streaming
    {
        get => (bool)GetValue(StreamingProperty);
        set => SetValue(StreamingProperty, value);
    }

    private void Render()
    {
        var document = MarkdownFlow.Render(Markdown ?? "");
        if (Streaming && document.Blocks.LastBlock is Paragraph last) last.Inlines.Add(new Run(" ▍") { Foreground = Brushes.Gray });
        Document = document;
    }
}

/// <summary>Markdig to FlowDocument.</summary>
public static class MarkdownFlow
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseEmphasisExtras().UseAutoLinks().UseTaskLists().Build();

    /// <summary>The document of <paramref name="markdown"/>.</summary>
    public static FlowDocument Render(string markdown)
    {
        var document = new FlowDocument
        {
            PagePadding = new Thickness(0),
            FontSize = 14,
            LineHeight = 22,
            TextAlignment = TextAlignment.Left,
        };
        document.SetResourceReference(FlowDocument.FontFamilyProperty, "FontUi");
        document.SetResourceReference(FlowDocument.ForegroundProperty, "Text");
        var parsed = Markdig.Markdown.Parse(markdown, Pipeline);
        foreach (var block in parsed) if (Block(block) is { } rendered) document.Blocks.Add(rendered);
        if (document.Blocks.LastBlock is { } tail) tail.Margin = new Thickness(tail.Margin.Left, tail.Margin.Top, tail.Margin.Right, 0);
        return document;
    }

    private static WpfBlock? Block(MdBlock block)
    {
        switch (block)
        {
            case HeadingBlock heading:
            {
                var paragraph = new Paragraph { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 8) };
                paragraph.FontSize = heading.Level switch { 1 => 20, 2 => 17, 3 => 15, _ => 14 };
                AddInlines(paragraph.Inlines, heading.Inline);
                return paragraph;
            }
            case ParagraphBlock text:
            {
                var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 10) };
                AddInlines(paragraph.Inlines, text.Inline);
                return paragraph;
            }
            case FencedCodeBlock or CodeBlock:
            {
                var code = (LeafBlock)block;
                var lines = code.Lines.ToString().TrimEnd('\n', '\r');
                var paragraph = new Paragraph(new Run(lines))
                {
                    Margin = new Thickness(0, 0, 0, 10),
                    Padding = new Thickness(12, 10, 12, 10),
                    FontSize = 12.5,
                    LineHeight = 19,
                };
                paragraph.SetResourceReference(TextElement.FontFamilyProperty, "FontMono");
                paragraph.SetResourceReference(TextElement.BackgroundProperty, "CodeBg");
                paragraph.SetResourceReference(TextElement.ForegroundProperty, "Text2");
                paragraph.SetResourceReference(Paragraph.BorderBrushProperty, "Border");
                paragraph.BorderThickness = new Thickness(1);
                return paragraph;
            }
            case ListBlock list:
            {
                var rendered = new List
                {
                    MarkerStyle = list.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                    Margin = new Thickness(0, 0, 0, 10),
                    Padding = new Thickness(22, 0, 0, 0),
                };
                if (list.IsOrdered && int.TryParse(list.OrderedStart, out var start)) rendered.StartIndex = start;
                foreach (var item in list.OfType<ListItemBlock>())
                {
                    var listItem = new ListItem();
                    foreach (var child in item) if (Block(child) is { } part) { part.Margin = new Thickness(0, 0, 0, 4); listItem.Blocks.Add(part); }
                    rendered.ListItems.Add(listItem);
                }
                return rendered;
            }
            case QuoteBlock quote:
            {
                var section = new Section { Margin = new Thickness(0, 0, 0, 10), Padding = new Thickness(12, 0, 0, 0), BorderThickness = new Thickness(3, 0, 0, 0) };
                section.SetResourceReference(Section.BorderBrushProperty, "BorderStrong");
                section.SetResourceReference(TextElement.ForegroundProperty, "Muted");
                foreach (var child in quote) if (Block(child) is { } part) section.Blocks.Add(part);
                return section;
            }
            case ThematicBreakBlock:
            {
                var line = new Paragraph { Margin = new Thickness(0, 4, 0, 12), BorderThickness = new Thickness(0, 1, 0, 0), FontSize = 2 };
                line.SetResourceReference(Paragraph.BorderBrushProperty, "Border");
                return line;
            }
            case Markdig.Extensions.Tables.Table table:
                return Table(table);
            case HtmlBlock html:
                return new Paragraph(new Run(html.Lines.ToString())) { Margin = new Thickness(0, 0, 0, 10) };
            case ContainerBlock container:
            {
                var section = new Section();
                foreach (var child in container) if (Block(child) is { } part) section.Blocks.Add(part);
                return section;
            }
            default:
                return null;
        }
    }

    private static WpfTable Table(Markdig.Extensions.Tables.Table table)
    {
        var rendered = new WpfTable { CellSpacing = 0, Margin = new Thickness(0, 0, 0, 10), BorderThickness = new Thickness(1) };
        rendered.SetResourceReference(WpfTable.BorderBrushProperty, "Border");
        var columns = table.OfType<Markdig.Extensions.Tables.TableRow>().Select(row => row.Count).DefaultIfEmpty(0).Max();
        for (var i = 0; i < columns; i++) rendered.Columns.Add(new TableColumn());
        var group = new TableRowGroup();
        foreach (var row in table.OfType<Markdig.Extensions.Tables.TableRow>())
        {
            var renderedRow = new WpfTableRow();
            if (row.IsHeader) renderedRow.FontWeight = FontWeights.SemiBold;
            foreach (var cell in row.OfType<Markdig.Extensions.Tables.TableCell>())
            {
                var renderedCell = new WpfTableCell { Padding = new Thickness(8, 4, 8, 4), BorderThickness = new Thickness(0, 0, 0, 1) };
                renderedCell.SetResourceReference(WpfTableCell.BorderBrushProperty, "Border");
                foreach (var child in cell) if (Block(child) is { } part) { part.Margin = new Thickness(0); renderedCell.Blocks.Add(part); }
                renderedRow.Cells.Add(renderedCell);
            }
            group.Rows.Add(renderedRow);
        }
        rendered.RowGroups.Add(group);
        return rendered;
    }

    private static void AddInlines(InlineCollection target, ContainerInline? container)
    {
        if (container is null) return;
        foreach (var inline in container) if (Inline(inline) is { } rendered) target.Add(rendered);
    }

    private static WpfInline? Inline(MdInline inline)
    {
        switch (inline)
        {
            case LiteralInline literal:
                return new Run(literal.Content.ToString());
            case CodeInline code:
            {
                var run = new Run(code.Content) { FontSize = 12.5 };
                run.SetResourceReference(TextElement.FontFamilyProperty, "FontMono");
                run.SetResourceReference(TextElement.BackgroundProperty, "Surface3");
                return run;
            }
            case EmphasisInline emphasis:
            {
                var span = emphasis.DelimiterChar == '~' ? new Span { TextDecorations = TextDecorations.Strikethrough }
                    : emphasis.DelimiterCount >= 2 ? new Bold() : (Span)new Italic();
                foreach (var child in emphasis) if (Inline(child) is { } part) span.Inlines.Add(part);
                return span;
            }
            case LinkInline { IsImage: true } image:
                return new Run("[image: " + (image.Url ?? "") + "]");
            case LinkInline link:
            {
                var hyperlink = new Hyperlink();
                if (Uri.TryCreate(link.Url, UriKind.Absolute, out var uri)) hyperlink.NavigateUri = uri;
                hyperlink.SetResourceReference(TextElement.ForegroundProperty, "Info");
                foreach (var child in link) if (Inline(child) is { } part) hyperlink.Inlines.Add(part);
                if (hyperlink.Inlines.Count == 0) hyperlink.Inlines.Add(new Run(link.Url));
                return hyperlink;
            }
            case AutolinkInline auto:
            {
                var hyperlink = new Hyperlink(new Run(auto.Url));
                if (Uri.TryCreate(auto.Url, UriKind.Absolute, out var uri)) hyperlink.NavigateUri = uri;
                hyperlink.SetResourceReference(TextElement.ForegroundProperty, "Info");
                return hyperlink;
            }
            case LineBreakInline lineBreak:
                return lineBreak.IsHard ? new LineBreak() : new Run(" ");
            case HtmlInline html:
                return new Run(html.Tag);
            case HtmlEntityInline entity:
                return new Run(entity.Transcoded.ToString());
            case ContainerInline container:
            {
                var span = new Span();
                foreach (var child in container) if (Inline(child) is { } part) span.Inlines.Add(part);
                return span;
            }
            default:
                return null;
        }
    }
}
