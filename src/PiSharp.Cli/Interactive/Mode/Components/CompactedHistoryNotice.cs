// Pi v1.12.0 (MIT): coding-agent/src/modes/interactive/components/compacted-history-notice.ts.
using System.Globalization;
using PiSharp.Tui.Pi;
using static PiSharp.Cli.Interactive.Mode.ThemeGlobals;

namespace PiSharp.Cli.Interactive.Mode.Components;

/// <summary>
/// Box at the top of a chat redrawn after a live compaction, saying the earlier messages are gone.
/// Styled like the compaction summary it points to, so the two read as a pair.
/// </summary>
internal sealed class CompactedHistoryNoticeComponent : Box
{
    public CompactedHistoryNoticeComponent(double tokensBefore, int outputPad = 1)
        : base(outputPad, 1, t => theme.Bg("customMessageBg", t))
    {
        var tokens = tokensBefore.ToString("N0", CultureInfo.CurrentCulture);
        AddChild(new ThemedText(() => theme.Fg("customMessageLabel", "\u001b[1m[earlier messages compacted]\u001b[22m"), 0, 0));
        AddChild(new Spacer(1));
        AddChild(new ThemedText(() =>
            theme.Fg("customMessageText", $"Messages before this point ({tokens} tokens) were compacted into the summary below. ") +
            theme.Fg("dim", "/tree shows the full history."), 0, 0));
    }

    public void SetOutputPad(int outputPad) => SetPaddingX(outputPad);
}
