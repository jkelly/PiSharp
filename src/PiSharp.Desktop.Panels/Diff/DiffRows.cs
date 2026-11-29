// Decision 0019 (P7): a file's hunks as the rows the diff views draw. Unified: one row per line with its old and new line numbers (from
// the hunk header, "@@ -a,b +c,d @@"). Side by side: context lines on both sides; a run of removed lines and the run of added lines right
// after it are paired row by row, and the shorter side is padded with filler rows, so a changed line sits beside its replacement.
using System.Globalization;
using PiSharp.WebAgent.AgentCompare.Workspaces;

namespace PiSharp.Desktop.Panels.Diff;

/// <summary>What a row is.</summary>
public enum DiffRowKind
{
    /// <summary>A hunk header (<c>@@ … @@</c>).</summary>
    Hunk,

    /// <summary>An unchanged line.</summary>
    Context,

    /// <summary>An added line.</summary>
    Added,

    /// <summary>A removed line.</summary>
    Removed,

    /// <summary>A note such as "No newline at end of file".</summary>
    Note,

    /// <summary>Padding on the side that has no line (side by side only).</summary>
    Filler,
}

/// <summary>One row of the unified view.</summary>
/// <param name="Kind">What the row is.</param>
/// <param name="OldLine">The line number in the old file, if the row has one.</param>
/// <param name="NewLine">The line number in the new file, if the row has one.</param>
/// <param name="Text">The line without its marker (the header for a hunk row).</param>
public sealed record UnifiedRow(DiffRowKind Kind, int? OldLine, int? NewLine, string Text);

/// <summary>One side of a side-by-side row.</summary>
/// <param name="Kind">What the cell is.</param>
/// <param name="Line">Its line number on that side.</param>
/// <param name="Text">Its text.</param>
public sealed record SideCell(DiffRowKind Kind, int? Line, string Text)
{
    /// <summary>An empty filler cell.</summary>
    public static SideCell Filler { get; } = new(DiffRowKind.Filler, null, "");
}

/// <summary>One row of the side-by-side view.</summary>
/// <param name="Left">The old side.</param>
/// <param name="Right">The new side.</param>
public sealed record SplitRow(SideCell Left, SideCell Right);

/// <summary>Turns hunks into rows.</summary>
public static class DiffRows
{
    /// <summary>The unified rows of <paramref name="file"/>.</summary>
    public static IReadOnlyList<UnifiedRow> Unified(WorkspaceFileDiff file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var rows = new List<UnifiedRow>();
        foreach (var hunk in file.Hunks)
        {
            var (oldLine, newLine) = Start(hunk.Header);
            rows.Add(new UnifiedRow(DiffRowKind.Hunk, null, null, hunk.Header));
            foreach (var line in hunk.Lines)
            {
                switch (line.Kind)
                {
                    case WorkspaceDiffLineKind.Context: rows.Add(new UnifiedRow(DiffRowKind.Context, oldLine++, newLine++, line.Text)); break;
                    case WorkspaceDiffLineKind.Removed: rows.Add(new UnifiedRow(DiffRowKind.Removed, oldLine++, null, line.Text)); break;
                    case WorkspaceDiffLineKind.Added: rows.Add(new UnifiedRow(DiffRowKind.Added, null, newLine++, line.Text)); break;
                    default: rows.Add(new UnifiedRow(DiffRowKind.Note, null, null, line.Text)); break;
                }
            }
        }
        return rows;
    }

    /// <summary>The side-by-side rows of <paramref name="file"/>.</summary>
    public static IReadOnlyList<SplitRow> SideBySide(WorkspaceFileDiff file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var rows = new List<SplitRow>();
        foreach (var hunk in file.Hunks)
        {
            var (oldLine, newLine) = Start(hunk.Header);
            var header = new SideCell(DiffRowKind.Hunk, null, hunk.Header);
            rows.Add(new SplitRow(header, header));
            var removed = new List<SideCell>();
            var added = new List<SideCell>();
            foreach (var line in hunk.Lines)
            {
                switch (line.Kind)
                {
                    case WorkspaceDiffLineKind.Removed:
                        if (added.Count > 0) Flush(); // a removal after additions starts a new change block
                        removed.Add(new SideCell(DiffRowKind.Removed, oldLine++, line.Text));
                        break;
                    case WorkspaceDiffLineKind.Added:
                        added.Add(new SideCell(DiffRowKind.Added, newLine++, line.Text));
                        break;
                    case WorkspaceDiffLineKind.Context:
                        Flush();
                        rows.Add(new SplitRow(new SideCell(DiffRowKind.Context, oldLine++, line.Text), new SideCell(DiffRowKind.Context, newLine++, line.Text)));
                        break;
                    default:
                        Flush();
                        var note = new SideCell(DiffRowKind.Note, null, line.Text);
                        rows.Add(new SplitRow(note, note));
                        break;
                }
            }
            Flush();

            void Flush()
            {
                for (var index = 0; index < Math.Max(removed.Count, added.Count); index++)
                    rows.Add(new SplitRow(index < removed.Count ? removed[index] : SideCell.Filler, index < added.Count ? added[index] : SideCell.Filler));
                removed.Clear();
                added.Clear();
            }
        }
        return rows;
    }

    /// <summary>The first old and new line numbers of a hunk header (<c>@@ -a[,b] +c[,d] @@</c>); 1 when unreadable.</summary>
    public static (int OldStart, int NewStart) Start(string header)
    {
        ArgumentNullException.ThrowIfNull(header);
        var parts = header.Split(' ');
        return (Number(parts.ElementAtOrDefault(1), '-'), Number(parts.ElementAtOrDefault(2), '+'));

        static int Number(string? range, char sign)
        {
            if (range is null || range.Length < 2 || range[0] != sign) return 1;
            var comma = range.IndexOf(',');
            var digits = comma < 0 ? range.AsSpan(1) : range.AsSpan(1, comma - 1);
            // "-0,0" (a new file) starts before line 1; its first line, if any, is 1.
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? Math.Max(1, value) : 1;
        }
    }
}
