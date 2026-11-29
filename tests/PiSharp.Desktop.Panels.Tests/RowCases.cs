using PiSharp.Desktop.Panels.Common;
using PiSharp.Desktop.Panels.Diff;
using PiSharp.WebAgent.AgentCompare.Workspaces;

// Diff rows (unified numbering, side-by-side pairing), the changed-file tree, and the watcher's filter and debounce.
internal static partial class Program
{
    private static WorkspaceFileDiff FileDiff(string header, params (char Marker, string Text)[] lines) => new()
    {
        Path = "f.cs",
        Change = WorkspaceFileChange.Modified,
        Hunks =
        [
            new WorkspaceDiffHunk(header, [.. lines.Select(line => new WorkspaceDiffLine(line.Marker switch
            {
                '+' => WorkspaceDiffLineKind.Added,
                '-' => WorkspaceDiffLineKind.Removed,
                '\\' => WorkspaceDiffLineKind.Note,
                _ => WorkspaceDiffLineKind.Context,
            }, line.Text))]),
        ],
    };

    private static ChangedFile Changed(string path, int added = 1, int removed = 0) => new()
    {
        Path = path,
        Diff = new WorkspaceFileDiff { Path = path, Change = WorkspaceFileChange.Modified, Added = added, Removed = removed },
    };

    private static IEnumerable<(string, Func<Task>)> RowCases() =>
    [
        Case("rows.unified-numbers", () =>
        {
            var file = FileDiff("@@ -41,4 +41,5 @@ class X", (' ', "a"), ('-', "b"), ('+', "B1"), ('+', "B2"), (' ', "c"), ('\\', "No newline at end of file"));
            var rows = DiffRows.Unified(file);
            Equal(DiffRowKind.Hunk, rows[0].Kind, "hunk row first");
            Equal("@@ -41,4 +41,5 @@ class X", rows[0].Text, "hunk text");
            Equal((41, 41), (rows[1].OldLine!.Value, rows[1].NewLine!.Value), "context numbers");
            Equal((42, (int?)null), (rows[2].OldLine!.Value, rows[2].NewLine), "removed has an old number only");
            Equal(((int?)null, 42), (rows[3].OldLine, rows[3].NewLine!.Value), "added has a new number only");
            Equal(43, rows[4].NewLine, "second added");
            Equal((43, 44), (rows[5].OldLine!.Value, rows[5].NewLine!.Value), "context after the change");
            Equal(DiffRowKind.Note, rows[6].Kind, "note row");
        }),
        Case("rows.side-by-side-pairing", () =>
        {
            var file = FileDiff("@@ -1,5 +1,5 @@", (' ', "keep"), ('-', "old1"), ('-', "old2"), ('+', "new1"), ('+', "new2"), ('+', "new3"), (' ', "end"), ('-', "gone"));
            var rows = DiffRows.SideBySide(file);
            Equal(7, rows.Count, "hunk + keep + 3 paired + end + gone");
            Equal(DiffRowKind.Hunk, rows[0].Left.Kind, "hunk");
            Equal(("keep", "keep"), (rows[1].Left.Text, rows[1].Right.Text), "context on both sides");
            Equal(("old1", "new1"), (rows[2].Left.Text, rows[2].Right.Text), "first pair");
            Equal(("old2", "new2"), (rows[3].Left.Text, rows[3].Right.Text), "second pair");
            Equal((DiffRowKind.Filler, "new3"), (rows[4].Left.Kind, rows[4].Right.Text), "left padded");
            Equal(((int?)2, (int?)2), (rows[2].Left.Line, rows[2].Right.Line), "pair numbers");
            Equal((int?)4, rows[4].Right.Line, "third added number");
            Equal(((int?)4, (int?)5), (rows[5].Left.Line, rows[5].Right.Line), "end numbers");
            Equal((DiffRowKind.Removed, DiffRowKind.Filler), (rows[6].Left.Kind, rows[6].Right.Kind), "a trailing removal is padded on the right");
        }),
        Case("rows.add-after-add-then-remove", () =>
        {
            // + then - : the removal starts a new block, so the added line is not paired with a later removal.
            var file = FileDiff("@@ -1,2 +1,2 @@", ('+', "added"), ('-', "removed"), (' ', "c"));
            var rows = DiffRows.SideBySide(file);
            Equal((DiffRowKind.Filler, DiffRowKind.Added), (rows[1].Left.Kind, rows[1].Right.Kind), "the addition alone");
            Equal((DiffRowKind.Removed, DiffRowKind.Filler), (rows[2].Left.Kind, rows[2].Right.Kind), "then the removal alone");
        }),
        Case("rows.hunk-start", () =>
        {
            Equal((41, 43), DiffRows.Start("@@ -41,12 +43,20 @@ x"), "with counts");
            Equal((7, 9), DiffRows.Start("@@ -7 +9 @@"), "without counts");
            Equal((1, 1), DiffRows.Start("@@ -0,0 +1,3 @@"), "a new file");
            Equal((1, 1), DiffRows.Start("garbage"), "unreadable");
        }),
        Case("rows.from-real-diff", async () =>
        {
            var root = await NewRepo("rows-real");
            Write(root, "src/b.txt", "1\n2\nTHREE\n4\n5\n6\n");
            var file = (await new DiffService(Git).LoadAsync(root, DiffBase.Head)).Files.Single();
            var unified = DiffRows.Unified(file.Diff);
            Check(unified.Any(row => row is { Kind: DiffRowKind.Removed, OldLine: 3, Text: "3" }), "line 3 removed");
            Check(unified.Any(row => row is { Kind: DiffRowKind.Added, NewLine: 3, Text: "THREE" }), "line 3 added");
            Check(unified.Any(row => row is { Kind: DiffRowKind.Added, NewLine: 6, Text: "6" }), "line 6 added");
            var split = DiffRows.SideBySide(file.Diff);
            Check(split.Any(row => row.Left.Text == "3" && row.Right.Text == "THREE"), "the changed line is paired with its replacement");
        }),
        Case("tree.compact-folders-and-order", () =>
        {
            var tree = FileTreeNode.Build([Changed("src/a/b/x.cs", 2, 1), Changed("src/a/b/y.cs", 3), Changed("README.md"), Changed("src/z.cs"), Changed("Docs/q.md")]);
            Equal("Docs|src|README.md", string.Join('|', tree.Select(node => node.Name)), "folders first, then files, by name");
            var src = tree[1];
            Equal("a/b|z.cs", string.Join('|', src.Children.Select(node => node.Name)), "a/b is compacted");
            Equal("src/a/b", src.Children[0].Path, "the compacted folder's path");
            Equal(6, src.Added, "src adds its files");
            Equal(1, src.Removed, "src removed");
            Equal(3, src.Files().Count(), "src has three files");
            Check(tree[2] is { IsFolder: false, File.Path: "README.md" }, "a file row");
        }),
        Case("watcher.filter", () =>
        {
            Check(DebouncedWatcher.Matters("src/a.cs"), "a source file");
            Check(DebouncedWatcher.Matters(".git\\index"), "the index");
            Check(DebouncedWatcher.Matters(".git/HEAD"), "HEAD");
            Check(DebouncedWatcher.Matters(".git/refs/heads/main"), "a ref");
            Check(!DebouncedWatcher.Matters(".git/objects/ab/cdef"), "objects");
            Check(!DebouncedWatcher.Matters(".git/index.lock"), "a lock file");
            Check(!DebouncedWatcher.Matters(".git/logs/HEAD"), "reflogs");
            Check(!DebouncedWatcher.Matters("sub/.git/objects/x"), "a nested repository's objects");
        }),
        Case("watcher.debounce", async () =>
        {
            var root = Temp("watcher");
            using var watcher = new DebouncedWatcher(root, TimeSpan.FromMilliseconds(300));
            var count = 0;
            watcher.Changed += (_, _) => Interlocked.Increment(ref count);
            for (var index = 0; index < 5; index++)
            {
                Write(root, $"f{index}.txt", "x");
                await Task.Delay(30);
            }
            await Task.Delay(1200);
            Equal(1, count, "a burst raises one change");
            Write(root, "again.txt", "y");
            var limit = DateTime.UtcNow.AddSeconds(5);
            while (Volatile.Read(ref count) < 2 && DateTime.UtcNow < limit) await Task.Delay(50);
            Equal(2, count, "a later change raises another");
        }),
        Case("converters.ago", () =>
        {
            var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
            Equal("just now", PanelConverters.AgoText(now.AddSeconds(-5), now), "seconds");
            Equal("5 min ago", PanelConverters.AgoText(now.AddMinutes(-5), now), "minutes");
            Equal("3 h ago", PanelConverters.AgoText(now.AddHours(-3), now), "hours");
            Equal("2 d ago", PanelConverters.AgoText(now.AddDays(-2), now), "days");
        }),
    ];
}
