// Decision 0019 (P7): one terminal tab: its ConPTY session, a UTF-8 decoder (a character can span two reads), the output not yet sent to
// the page, and a scrollback of recent output so a page that is rebuilt (the WebView2 is recreated after the panel left the visual tree)
// can replay what the tab showed.
using System.Text;
using PiSharp.Desktop.Panels.Common;

namespace PiSharp.Desktop.Panels.Terminal;

/// <summary>A terminal tab.</summary>
public sealed class TerminalTab : Observable
{
    /// <summary>The most characters of output kept for a replay.</summary>
    public const int ScrollbackLimit = 512 * 1024;

    private readonly Decoder decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder pending = new();
    private readonly StringBuilder scrollback = new();
    private readonly object gate = new();
    private string title;
    private bool exited;

    internal TerminalTab(int id, string title, PseudoConsoleSession session)
    {
        Id = id;
        this.title = title;
        Session = session;
    }

    /// <summary>The tab's id in the page.</summary>
    public int Id { get; }

    /// <summary>The tab's text ("pwsh", "pwsh (exited)").</summary>
    public string Title
    {
        get => title;
        internal set => Set(ref title, value);
    }

    /// <summary>Whether the shell has exited.</summary>
    public bool HasExited
    {
        get => exited;
        internal set => Set(ref exited, value);
    }

    /// <summary>The shell.</summary>
    public PseudoConsoleSession Session { get; }

    /// <summary>Decodes output bytes and queues them for the page; true when nothing was queued before (a flush must be scheduled).</summary>
    internal bool Append(ReadOnlySpan<byte> bytes)
    {
        lock (gate)
        {
            var chars = new char[decoder.GetCharCount(bytes, flush: false)];
            var count = decoder.GetChars(bytes, chars, flush: false);
            return Append(chars.AsSpan(0, count));
        }
    }

    /// <summary>Queues text for the page; true when nothing was queued before.</summary>
    internal bool Append(ReadOnlySpan<char> text)
    {
        lock (gate)
        {
            var first = pending.Length == 0;
            pending.Append(text);
            scrollback.Append(text);
            if (scrollback.Length > ScrollbackLimit) scrollback.Remove(0, scrollback.Length - ScrollbackLimit);
            return first && text.Length > 0;
        }
    }

    /// <summary>Takes the queued text.</summary>
    internal string TakePending()
    {
        lock (gate)
        {
            var text = pending.ToString();
            pending.Clear();
            return text;
        }
    }

    /// <summary>Everything kept, without emptying the queue.</summary>
    internal string TakeScrollbackCopy()
    {
        lock (gate) return scrollback.ToString();
    }

    /// <summary>Everything kept, for a replay; the queue is emptied (the replay covers it).</summary>
    internal string TakeScrollback()
    {
        lock (gate)
        {
            pending.Clear();
            return scrollback.ToString();
        }
    }
}
