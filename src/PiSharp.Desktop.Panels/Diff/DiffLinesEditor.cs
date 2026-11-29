// Decision 0019 (P7): an AvalonEdit TextEditor that shows diff rows: one document line per row (so AvalonEdit virtualizes, selects and
// copies as usual), a background renderer that paints each line by its kind (added, removed, hunk header, filler), a colorizer for
// hunk headers and notes, and a margin with the old and new line numbers and the +/− marker, like the mockups' .dl rows. The brushes are
// PanelBrushes resources bound through SetResourceReference, so a theme change repaints. Read-only.
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;
using PiSharp.Desktop.Panels.Themes;

namespace PiSharp.Desktop.Panels.Diff;

/// <summary>One line the editor shows.</summary>
/// <param name="Kind">What the line is.</param>
/// <param name="OldLine">The left number column (unified: old; side by side: this side's number).</param>
/// <param name="NewLine">The right number column (unified only).</param>
/// <param name="Text">The text.</param>
public readonly record struct DiffEditorLine(DiffRowKind Kind, int? OldLine, int? NewLine, string Text);

/// <summary>A read-only diff view.</summary>
public sealed class DiffLinesEditor : TextEditor
{
    /// <summary>Added-line background.</summary>
    public static readonly DependencyProperty AddedBackgroundProperty = Brush(nameof(AddedBackground));

    /// <summary>Removed-line background.</summary>
    public static readonly DependencyProperty RemovedBackgroundProperty = Brush(nameof(RemovedBackground));

    /// <summary>Added marker colour.</summary>
    public static readonly DependencyProperty AddedTextProperty = Brush(nameof(AddedText));

    /// <summary>Removed marker colour.</summary>
    public static readonly DependencyProperty RemovedTextProperty = Brush(nameof(RemovedText));

    /// <summary>Hunk header text.</summary>
    public static readonly DependencyProperty HunkTextProperty = Brush(nameof(HunkText));

    /// <summary>Hunk header background.</summary>
    public static readonly DependencyProperty HunkBackgroundProperty = Brush(nameof(HunkBackground));

    /// <summary>Filler background.</summary>
    public static readonly DependencyProperty FillerBackgroundProperty = Brush(nameof(FillerBackground));

    /// <summary>Line numbers.</summary>
    public static readonly DependencyProperty NumberForegroundProperty = Brush(nameof(NumberForeground));

    private readonly NumberMargin margin;
    private IReadOnlyList<DiffEditorLine> lines = [];

    /// <summary>An empty view.</summary>
    public DiffLinesEditor()
    {
        IsReadOnly = true;
        ShowLineNumbers = false;
        WordWrap = false;
        FontSize = 12;
        HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto;
        VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto;
        Options.EnableHyperlinks = false;
        Options.EnableEmailHyperlinks = false;
        Options.HighlightCurrentLine = false;
        Options.AllowScrollBelowDocument = false;
        Padding = new Thickness(0);
        SetResourceReference(BackgroundProperty, PanelBrushes.CodeBackground);
        SetResourceReference(ForegroundProperty, PanelBrushes.Text);
        SetResourceReference(FontFamilyProperty, PanelBrushes.MonoFont);
        SetResourceReference(AddedBackgroundProperty, PanelBrushes.DiffAddedBackground);
        SetResourceReference(RemovedBackgroundProperty, PanelBrushes.DiffRemovedBackground);
        SetResourceReference(AddedTextProperty, PanelBrushes.DiffAddedText);
        SetResourceReference(RemovedTextProperty, PanelBrushes.DiffRemovedText);
        SetResourceReference(HunkTextProperty, PanelBrushes.Info);
        SetResourceReference(HunkBackgroundProperty, PanelBrushes.InfoBackground);
        SetResourceReference(FillerBackgroundProperty, PanelBrushes.DiffEmptySide);
        SetResourceReference(NumberForegroundProperty, PanelBrushes.Faint);
        TextArea.SetResourceReference(TextArea.SelectionBrushProperty, PanelBrushes.Selected);
        TextArea.SelectionBorder = null;
        TextArea.SelectionForeground = null;
        TextArea.TextView.BackgroundRenderers.Add(new LineBackground(this));
        TextArea.TextView.LineTransformers.Add(new LineColorizer(this));
        margin = new NumberMargin(this);
        TextArea.LeftMargins.Insert(0, margin);
    }

    /// <summary>Added-line background.</summary>
    public Brush? AddedBackground { get => (Brush?)GetValue(AddedBackgroundProperty); set => SetValue(AddedBackgroundProperty, value); }

    /// <summary>Removed-line background.</summary>
    public Brush? RemovedBackground { get => (Brush?)GetValue(RemovedBackgroundProperty); set => SetValue(RemovedBackgroundProperty, value); }

    /// <summary>Added marker colour.</summary>
    public Brush? AddedText { get => (Brush?)GetValue(AddedTextProperty); set => SetValue(AddedTextProperty, value); }

    /// <summary>Removed marker colour.</summary>
    public Brush? RemovedText { get => (Brush?)GetValue(RemovedTextProperty); set => SetValue(RemovedTextProperty, value); }

    /// <summary>Hunk header text.</summary>
    public Brush? HunkText { get => (Brush?)GetValue(HunkTextProperty); set => SetValue(HunkTextProperty, value); }

    /// <summary>Hunk header background.</summary>
    public Brush? HunkBackground { get => (Brush?)GetValue(HunkBackgroundProperty); set => SetValue(HunkBackgroundProperty, value); }

    /// <summary>Filler background.</summary>
    public Brush? FillerBackground { get => (Brush?)GetValue(FillerBackgroundProperty); set => SetValue(FillerBackgroundProperty, value); }

    /// <summary>Line numbers.</summary>
    public Brush? NumberForeground { get => (Brush?)GetValue(NumberForegroundProperty); set => SetValue(NumberForegroundProperty, value); }

    /// <summary>Two number columns (unified) or one (a side of the side-by-side view).</summary>
    public bool TwoNumberColumns { get; set; } = true;

    /// <summary>The lines shown.</summary>
    public IReadOnlyList<DiffEditorLine> Lines => lines;

    /// <summary>Shows <paramref name="rows"/>.</summary>
    public void Show(IReadOnlyList<DiffEditorLine> rows)
    {
        lines = rows ?? [];
        Document = new TextDocument(string.Join("\n", lines.Select(line => line.Text.Replace('\t', ' ').ReplaceLineEndings(" "))));
        margin.InvalidateMeasure();
        TextArea.TextView.Redraw();
        ScrollToHome();
    }

    /// <summary>The unified lines of <paramref name="rows"/>.</summary>
    public static IReadOnlyList<DiffEditorLine> FromUnified(IEnumerable<UnifiedRow> rows) =>
        [.. rows.Select(row => new DiffEditorLine(row.Kind, row.OldLine, row.NewLine, row.Text))];

    /// <summary>One side of <paramref name="rows"/>.</summary>
    public static IReadOnlyList<DiffEditorLine> FromSide(IEnumerable<SplitRow> rows, bool left) =>
        [.. rows.Select(row => left ? row.Left : row.Right).Select(cell => new DiffEditorLine(cell.Kind, cell.Line, null, cell.Text))];

    internal DiffRowKind KindOf(int lineNumber) => lineNumber >= 1 && lineNumber <= lines.Count ? lines[lineNumber - 1].Kind : DiffRowKind.Context;

    internal DiffEditorLine? LineOf(int lineNumber) => lineNumber >= 1 && lineNumber <= lines.Count ? lines[lineNumber - 1] : null;

    private static DependencyProperty Brush(string name) => DependencyProperty.Register(name, typeof(Brush), typeof(DiffLinesEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (owner, _) => ((DiffLinesEditor)owner).Repaint()));

    private void Repaint()
    {
        TextArea?.TextView.Redraw();
        margin?.InvalidateVisual();
    }

    private sealed class LineBackground(DiffLinesEditor owner) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView textView, DrawingContext drawingContext)
        {
            if (!textView.VisualLinesValid) return;
            var width = textView.ActualWidth; // drawn in view coordinates: the visible width is the whole row
            foreach (var line in textView.VisualLines)
            {
                var brush = owner.KindOf(line.FirstDocumentLine.LineNumber) switch
                {
                    DiffRowKind.Added => owner.AddedBackground,
                    DiffRowKind.Removed => owner.RemovedBackground,
                    DiffRowKind.Hunk => owner.HunkBackground,
                    DiffRowKind.Filler => owner.FillerBackground,
                    _ => null,
                };
                if (brush is null) continue;
                drawingContext.DrawRectangle(brush, null, new Rect(0, line.VisualTop - textView.ScrollOffset.Y, width, line.Height));
            }
        }
    }

    private sealed class LineColorizer(DiffLinesEditor owner) : DocumentColorizingTransformer
    {
        protected override void ColorizeLine(DocumentLine line)
        {
            var kind = owner.KindOf(line.LineNumber);
            if (kind is not (DiffRowKind.Hunk or DiffRowKind.Note) || line.Length == 0) return;
            var brush = kind == DiffRowKind.Hunk ? owner.HunkText : owner.NumberForeground;
            if (brush is null) return;
            ChangeLinePart(line.Offset, line.EndOffset, element => element.TextRunProperties.SetForegroundBrush(brush));
        }
    }

    // The mockups' 38px number columns, then the marker.
    private sealed class NumberMargin(DiffLinesEditor owner) : AbstractMargin
    {
        private const double Column = 38;
        private const double Marker = 14;

        protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
        {
            if (oldTextView is not null) oldTextView.VisualLinesChanged -= Changed;
            base.OnTextViewChanged(oldTextView, newTextView);
            if (newTextView is not null) newTextView.VisualLinesChanged += Changed;
            InvalidateVisual();
        }

        protected override Size MeasureOverride(Size availableSize) => new((owner.TwoNumberColumns ? 2 * Column : Column) + Marker, 0);

        protected override void OnRender(DrawingContext drawingContext)
        {
            var view = TextView;
            if (view is null || !view.VisualLinesValid) return;
            var typeface = new Typeface(owner.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var size = owner.FontSize - 0.5;
            var faint = owner.NumberForeground ?? Brushes.Gray;
            foreach (var visual in view.VisualLines)
            {
                if (owner.LineOf(visual.FirstDocumentLine.LineNumber) is not { } line) continue;
                var top = visual.VisualTop - view.ScrollOffset.Y;
                var background = line.Kind switch
                {
                    DiffRowKind.Added => owner.AddedBackground,
                    DiffRowKind.Removed => owner.RemovedBackground,
                    DiffRowKind.Hunk => owner.HunkBackground,
                    DiffRowKind.Filler => owner.FillerBackground,
                    _ => null,
                };
                if (background is not null) drawingContext.DrawRectangle(background, null, new Rect(0, top, ActualWidth, visual.Height));
                Number(line.OldLine, 0);
                if (owner.TwoNumberColumns) Number(line.NewLine, Column);
                var marker = line.Kind switch { DiffRowKind.Added => "+", DiffRowKind.Removed => "-", _ => null };
                if (marker is not null)
                {
                    var text = Text(marker, line.Kind == DiffRowKind.Added ? owner.AddedText ?? faint : owner.RemovedText ?? faint);
                    drawingContext.DrawText(text, new Point(ActualWidth - Marker + 3, top + (visual.Height - text.Height) / 2));
                }

                void Number(int? value, double left)
                {
                    if (value is null) return;
                    var text = Text(value.Value.ToString(CultureInfo.InvariantCulture), faint);
                    drawingContext.DrawText(text, new Point(left + Column - 8 - text.Width, top + (visual.Height - text.Height) / 2));
                }
            }

            FormattedText Text(string value, Brush brush) =>
                new(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, brush, dpi);
        }

        private void Changed(object? sender, EventArgs e) => InvalidateVisual();
    }
}
