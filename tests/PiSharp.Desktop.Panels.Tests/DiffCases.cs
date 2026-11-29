using System.Security.Cryptography;
using PiSharp.Desktop.Panels.Common;
using PiSharp.Desktop.Panels.Diff;
using PiSharp.WebAgent.AgentCompare.Workspaces;

// The diff service and view model on temp repositories: changed files and counts against HEAD, the index and a base branch; the user's
// index untouched by a load; revert (modified, new, staged new, deleted) and stage/unstage; the view model's confirm gate and selection.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> DiffCases() =>
    [
        Case("diff.head.files-and-counts", async () =>
        {
            var root = await NewRepo("diff-head");
            Write(root, "a.txt", "one\nTWO\nthree\nfour\n");      // -1 +2
            File.Delete(Path.Join(root, "docs/c.md"));            // -1
            Write(root, "src/new.txt", "x\ny\n");                 // untracked, +2
            var snapshot = await new DiffService(Git).LoadAsync(root, DiffBase.Head);
            Check(snapshot.IsRepository, "a repository");
            Equal("a.txt|docs/c.md|src/new.txt", string.Join('|', snapshot.Files.Select(file => file.Path)), "paths in order");
            var a = snapshot.Files[0];
            Equal("M", a.Letter, "a letter");
            Equal(2, a.Added, "a added");
            Equal(1, a.Removed, "a removed");
            Equal("D", snapshot.Files[1].Letter, "c letter");
            Equal(1, snapshot.Files[1].Removed, "c removed");
            var created = snapshot.Files[2];
            Equal("A", created.Letter, "new letter");
            Check(created.Untracked, "new file is untracked");
            Equal(2, created.Added, "new added");
            Equal(4, snapshot.Added, "total added");
            Equal(2, snapshot.Removed, "total removed");
        }),
        Case("diff.head.index-untouched", async () =>
        {
            var root = await NewRepo("diff-index-untouched");
            Write(root, "a.txt", "changed\n");
            Write(root, "fresh.txt", "new\n");
            var index = Path.Join(root, ".git", "index");
            var before = SHA256.HashData(File.ReadAllBytes(index));
            await new DiffService(Git).LoadAsync(root, DiffBase.Head);
            await new DiffService(Git).LoadAsync(root, DiffBase.Index);
            Check(before.SequenceEqual(SHA256.HashData(File.ReadAllBytes(index))), "the user's index is unchanged by a load");
            var status = await RunGit(root, "status", "--porcelain");
            Check(status.Contains("?? fresh.txt", StringComparison.Ordinal), "fresh.txt is still untracked: " + status);
        }),
        Case("diff.staged-flags-and-index-base", async () =>
        {
            var root = await NewRepo("diff-staged");
            Write(root, "a.txt", "one\ntwo\nthree\nstaged\n");
            await RunGit(root, "add", "a.txt");
            Write(root, "src/b.txt", "1\n2\n3\n4\n5\n6\n");
            await RunGit(root, "add", "src/b.txt");
            Write(root, "src/b.txt", "1\n2\n3\n4\n5\n6\n7\n"); // partly staged
            Write(root, "u.txt", "u\n");
            var service = new DiffService(Git);
            var head = await service.LoadAsync(root, DiffBase.Head);
            var a = head.Files.Single(file => file.Path == "a.txt");
            var b = head.Files.Single(file => file.Path == "src/b.txt");
            Check(a.Staged && !a.PartlyStaged, "a is fully staged");
            Check(!b.Staged && b.PartlyStaged, "b is partly staged");
            Equal(2, b.Added, "b vs HEAD has both added lines");
            var index = await service.LoadAsync(root, DiffBase.Index);
            Equal("src/b.txt|u.txt", string.Join('|', index.Files.Select(file => file.Path)), "only unstaged changes against the index");
            Equal(1, index.Files[0].Added, "b vs index has the one unstaged line");
            Equal("A", index.Files[1].Letter, "untracked shows as added against the index");
        }),
        Case("diff.branch-base", async () =>
        {
            var root = await NewRepo("diff-branch");
            await RunGit(root, "switch", "-q", "-c", "feature");
            Write(root, "a.txt", "one\ntwo\nthree\nfeature commit\n");
            await RunGit(root, "commit", "-q", "-am", "on feature");
            await RunGit(root, "switch", "-q", "main");
            Write(root, "docs/c.md", "# c\nmain moved on\n");
            await RunGit(root, "commit", "-q", "-am", "on main");
            await RunGit(root, "switch", "-q", "feature");
            Write(root, "src/b.txt", "1\n2\n3\n4\n5\nwip\n");
            var service = new DiffService(Git);
            var head = await service.LoadAsync(root, DiffBase.Head);
            Equal("src/b.txt", string.Join('|', head.Files.Select(file => file.Path)), "HEAD base: only the uncommitted change");
            var branch = await service.LoadAsync(root, DiffBase.Branch("main"));
            Equal("a.txt|src/b.txt", string.Join('|', branch.Files.Select(file => file.Path)), "branch base: the commit and the change, not main's later commit");
            var error = await ThrowsAsync<WorkspaceException>(() => service.LoadAsync(root, DiffBase.Branch("nope")), "unknown base");
            Equal(WorkspaceException.NotFound, error.Code, "unknown base code");
        }),
        Case("diff.no-repository-and-unborn", async () =>
        {
            var plain = Temp("diff-plain");
            var none = await new DiffService(Git).LoadAsync(plain, DiffBase.Head);
            Check(!none.IsRepository && none.Files.Count == 0, "a plain folder has no repository");
            var missing = await new DiffService(Git).LoadAsync(Path.Join(plain, "gone"), DiffBase.Head);
            Check(!missing.IsRepository, "a missing folder has no repository");
            var unborn = Temp("diff-unborn");
            await RunGit(unborn, "init", "-q", "-b", "main");
            Write(unborn, "first.txt", "hello\n");
            var snapshot = await new DiffService(Git).LoadAsync(unborn, DiffBase.Head);
            Equal(DiffService.EmptyTree, snapshot.BaseCommit, "an unborn branch is compared with the empty tree");
            Equal("first.txt", snapshot.Files.Single().Path, "the first file");
        }),
        Case("diff.revert", async () =>
        {
            var root = await NewRepo("diff-revert");
            var service = new DiffService(Git);
            Write(root, "a.txt", "changed\n");
            await RunGit(root, "add", "a.txt");                  // staged modification
            Write(root, "src/new.txt", "new\n");                  // untracked
            Write(root, "staged-new.txt", "s\n");
            await RunGit(root, "add", "staged-new.txt");          // staged new file
            File.Delete(Path.Join(root, "docs/c.md"));            // deletion
            await service.RevertAsync(root, "a.txt", DiffBase.Head);
            Equal("one\ntwo\nthree\n", Read(root, "a.txt"), "a is back to HEAD");
            await service.RevertAsync(root, "src/new.txt", DiffBase.Head);
            Check(!File.Exists(Path.Join(root, "src/new.txt")), "the untracked file is deleted");
            await service.RevertAsync(root, "staged-new.txt", DiffBase.Head);
            Check(!File.Exists(Path.Join(root, "staged-new.txt")), "the staged new file is deleted");
            await service.RevertAsync(root, "docs/c.md", DiffBase.Head);
            Equal("# c\n", Read(root, "docs/c.md"), "the deleted file is restored");
            Equal("", (await RunGit(root, "status", "--porcelain")).Trim(), "clean afterwards");
            await ThrowsAsync<WorkspaceException>(() => service.RevertAsync(root, "../outside.txt", DiffBase.Head), "a path outside the root");
        }),
        Case("diff.revert-index-base-keeps-staged", async () =>
        {
            var root = await NewRepo("diff-revert-index");
            Write(root, "a.txt", "one\ntwo\nthree\nstaged\n");
            await RunGit(root, "add", "a.txt");
            Write(root, "a.txt", "one\ntwo\nthree\nstaged\nunstaged\n");
            await new DiffService(Git).RevertAsync(root, "a.txt", DiffBase.Index);
            Equal("one\ntwo\nthree\nstaged\n", Read(root, "a.txt"), "only the unstaged line is discarded");
        }),
        Case("diff.stage-and-unstage", async () =>
        {
            var root = await NewRepo("diff-stage");
            var service = new DiffService(Git);
            Write(root, "a.txt", "changed\n");
            Write(root, "n.txt", "n\n");
            File.Delete(Path.Join(root, "docs/c.md"));
            await service.StageAsync(root, "a.txt");
            await service.StageAsync(root, "n.txt");
            await service.StageAsync(root, "docs/c.md");
            var staged = (await RunGit(root, "diff", "--cached", "--name-status")).Replace("\t", " ").Trim().Split('\n').Select(line => line.Trim()).ToList();
            Equal("M a.txt|D docs/c.md|A n.txt", string.Join('|', staged), "all three staged");
            var snapshot = await service.LoadAsync(root, DiffBase.Head);
            Check(snapshot.Files.All(file => file.Staged), "every file reads as staged");
            await service.UnstageAsync(root, "a.txt");
            await service.UnstageAsync(root, "n.txt");
            var after = (await RunGit(root, "diff", "--cached", "--name-only")).Trim();
            Equal("docs/c.md", after, "only the deletion stays staged");
            Check(File.Exists(Path.Join(root, "n.txt")), "unstage keeps the file");
        }),
        Case("diff.special-paths", async () =>
        {
            var root = await NewRepo("diff-paths");
            Write(root, "dir with space/a&b $x [1].txt", "x\n");
            Write(root, "ünïcødé.txt", "u\n");
            var service = new DiffService(Git);
            var snapshot = await service.LoadAsync(root, DiffBase.Head);
            Equal("dir with space/a&b $x [1].txt|ünïcødé.txt", string.Join('|', snapshot.Files.Select(file => file.Path)), "paths survive");
            await service.StageAsync(root, "dir with space/a&b $x [1].txt");
            await service.RevertAsync(root, "ünïcødé.txt", DiffBase.Head);
            Check(!File.Exists(Path.Join(root, "ünïcødé.txt")), "unicode file reverted");
            var staged = await service.LoadAsync(root, DiffBase.Head);
            Check(staged.Files.Single().Staged, "the bracketed path is staged (literal pathspec)");
        }),
        Case("diff.view-model", async () =>
        {
            var root = await NewRepo("diff-vm");
            Write(root, "a.txt", "changed\n");
            Write(root, "src/z.txt", "z\n");
            var model = new DiffPanelViewModel(new DiffService(Git)) { WorkingDirectory = root };
            ConfirmRequestEventArgs? asked = null;
            model.Confirm = request => { asked = request; return Task.FromResult(false); };
            await model.RefreshAsync();
            Equal(2, model.FileCount, "two files");
            Equal("a.txt", model.SelectedFile?.Path, "the first file is selected");
            Equal("2 files · +2 −3", model.Summary, "summary");
            Equal(2, model.Tree.Count, "tree: src folder and a.txt");
            model.SelectedFile = model.Files.Single(file => file.Path == "src/z.txt");
            Check(!await model.RevertAsync(model.SelectedFile), "a no keeps the file");
            Equal(PanelAction.RevertFile, asked?.Action, "revert asked");
            Check(asked!.IsDestructive, "revert is destructive");
            Check(File.Exists(Path.Join(root, "src/z.txt")), "not reverted after a no");
            await model.RefreshAsync();
            Equal("src/z.txt", model.SelectedFile?.Path, "the selection is kept across a refresh");
            model.Confirm = _ => Task.FromResult(true);
            Check(await model.RevertAllAsync(), "revert all after a yes");
            Equal(0, model.FileCount, "nothing left");
            Equal(null, model.SelectedFile, "no selection");
            model.BaseBranch = "main";
            Equal(3, model.Bases.Count, "the base branch is offered");
            Equal(DiffBaseKind.Branch, model.SelectedBase.Kind, "and selected");
            model.BaseBranch = null;
            Equal(DiffBaseKind.Head, model.SelectedBase.Kind, "back to HEAD");
        }),
        Case("diff.view-model.concurrent-refresh", async () =>
        {
            var root = await NewRepo("diff-vm-concurrent");
            Write(root, "a.txt", "x\n");
            var model = new DiffPanelViewModel(new DiffService(Git)) { WorkingDirectory = root };
            var loads = 0;
            model.Loaded += (_, _) => Interlocked.Increment(ref loads);
            await Task.WhenAll(model.RefreshAsync(), model.RefreshAsync(), model.RefreshAsync());
            Check(loads is >= 1 and <= 2, "three overlapping refreshes fold into one or two loads, got " + loads);
        }),
    ];

    internal static async Task<T> ThrowsAsync<T>(Func<Task> run, string what) where T : Exception
    {
        try { await run(); } catch (T error) { return error; }
        throw new InvalidOperationException(what + ": expected " + typeof(T).Name + ".");
    }
}
