// Decision 0019 (P7): the panels' colour and font keys. They are ComponentResourceKeys, so a panel finds the app's value first (the app
// merges Themes/PanelBrushes.xaml or PanelBrushes.Light.xaml, or defines any key itself, in its resources) and this assembly's theme
// dictionary (Themes/Generic.xaml, the dark defaults of PanelBrushes.xaml) last. Every panel uses them through DynamicResource, so swapping
// the app's dictionary re-themes open panels. The colours are the approved mockups' tokens (assets/desktop.css: --surface-2, --add, ...).
using System.Windows;

namespace PiSharp.Desktop.Panels.Themes;

/// <summary>The panels' resource keys. In XAML: <c>{DynamicResource {x:Static themes:PanelBrushes.Background}}</c>.</summary>
public static class PanelBrushes
{
    /// <summary>The panel background (--surface-2).</summary>
    public static ComponentResourceKey Background { get; } = Key(nameof(Background));

    /// <summary>A raised surface: inputs, cards (--surface).</summary>
    public static ComponentResourceKey Surface { get; } = Key(nameof(Surface));

    /// <summary>An active segment, a popup (--elevated).</summary>
    public static ComponentResourceKey Elevated { get; } = Key(nameof(Elevated));

    /// <summary>A row or button under the mouse (--hover).</summary>
    public static ComponentResourceKey Hover { get; } = Key(nameof(Hover));

    /// <summary>A selected row, a segment track (--surface-3).</summary>
    public static ComponentResourceKey Selected { get; } = Key(nameof(Selected));

    /// <summary>Dividers (--border).</summary>
    public static ComponentResourceKey Border { get; } = Key(nameof(Border));

    /// <summary>Button and input outlines (--border-strong).</summary>
    public static ComponentResourceKey BorderStrong { get; } = Key(nameof(BorderStrong));

    /// <summary>Body text (--text).</summary>
    public static ComponentResourceKey Text { get; } = Key(nameof(Text));

    /// <summary>Secondary text (--muted).</summary>
    public static ComponentResourceKey Muted { get; } = Key(nameof(Muted));

    /// <summary>Hints and line numbers (--faint).</summary>
    public static ComponentResourceKey Faint { get; } = Key(nameof(Faint));

    /// <summary>The primary button (--accent).</summary>
    public static ComponentResourceKey Accent { get; } = Key(nameof(Accent));

    /// <summary>Text on the primary button (--on-accent).</summary>
    public static ComponentResourceKey OnAccent { get; } = Key(nameof(OnAccent));

    /// <summary>Success, an added file's letter (--ok).</summary>
    public static ComponentResourceKey Ok { get; } = Key(nameof(Ok));

    /// <summary>Warnings, a modified file's letter (--warn).</summary>
    public static ComponentResourceKey Warn { get; } = Key(nameof(Warn));

    /// <summary>Errors, destructive buttons, a deleted file's letter (--danger).</summary>
    public static ComponentResourceKey Danger { get; } = Key(nameof(Danger));

    /// <summary>Hunk headers, links (--info).</summary>
    public static ComponentResourceKey Info { get; } = Key(nameof(Info));

    /// <summary>A hunk header's background (--info-bg).</summary>
    public static ComponentResourceKey InfoBackground { get; } = Key(nameof(InfoBackground));

    /// <summary>An added line's background (--add).</summary>
    public static ComponentResourceKey DiffAddedBackground { get; } = Key(nameof(DiffAddedBackground));

    /// <summary>An added line's marker and the "+N" counts (--add-text).</summary>
    public static ComponentResourceKey DiffAddedText { get; } = Key(nameof(DiffAddedText));

    /// <summary>A removed line's background (--del).</summary>
    public static ComponentResourceKey DiffRemovedBackground { get; } = Key(nameof(DiffRemovedBackground));

    /// <summary>A removed line's marker and the "−N" counts (--del-text).</summary>
    public static ComponentResourceKey DiffRemovedText { get; } = Key(nameof(DiffRemovedText));

    /// <summary>The side that has no line in the side-by-side view.</summary>
    public static ComponentResourceKey DiffEmptySide { get; } = Key(nameof(DiffEmptySide));

    /// <summary>The diff text area (--code-bg).</summary>
    public static ComponentResourceKey CodeBackground { get; } = Key(nameof(CodeBackground));

    /// <summary>A file's header bar above its diff (--code-bar).</summary>
    public static ComponentResourceKey CodeBar { get; } = Key(nameof(CodeBar));

    /// <summary>The terminal's background.</summary>
    public static ComponentResourceKey TerminalBackground { get; } = Key(nameof(TerminalBackground));

    /// <summary>The terminal's text and cursor.</summary>
    public static ComponentResourceKey TerminalForeground { get; } = Key(nameof(TerminalForeground));

    /// <summary>The terminal's selection.</summary>
    public static ComponentResourceKey TerminalSelection { get; } = Key(nameof(TerminalSelection));

    /// <summary>The monospace font (a FontFamily: Cascadia Mono, Consolas).</summary>
    public static ComponentResourceKey MonoFont { get; } = Key(nameof(MonoFont));

    /// <summary>The UI font (a FontFamily: Segoe UI Variable Text, Segoe UI).</summary>
    public static ComponentResourceKey UiFont { get; } = Key(nameof(UiFont));

    /// <summary>The icon font (a FontFamily: Segoe Fluent Icons, Segoe MDL2 Assets).</summary>
    public static ComponentResourceKey IconFont { get; } = Key(nameof(IconFont));

    /// <summary>Every key, for checks that a dictionary defines them all.</summary>
    public static IReadOnlyList<ComponentResourceKey> All { get; } =
    [
        Background, Surface, Elevated, Hover, Selected, Border, BorderStrong, Text, Muted, Faint, Accent, OnAccent, Ok, Warn, Danger, Info, InfoBackground,
        DiffAddedBackground, DiffAddedText, DiffRemovedBackground, DiffRemovedText, DiffEmptySide, CodeBackground, CodeBar,
        TerminalBackground, TerminalForeground, TerminalSelection, MonoFont, UiFont, IconFont,
    ];

    /// <summary>The pack URI of the dark dictionary (the defaults).</summary>
    public static Uri DarkDictionary { get; } = new("pack://application:,,,/PiSharp.Desktop.Panels;component/Themes/PanelBrushes.xaml", UriKind.Absolute);

    /// <summary>The pack URI of the light dictionary.</summary>
    public static Uri LightDictionary { get; } = new("pack://application:,,,/PiSharp.Desktop.Panels;component/Themes/PanelBrushes.Light.xaml", UriKind.Absolute);

    private static ComponentResourceKey Key(string id) => new(typeof(PanelBrushes), id);
}
