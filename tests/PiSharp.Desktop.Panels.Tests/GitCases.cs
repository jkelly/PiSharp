using PiSharp.Desktop.Panels.Common;
using PiSharp.Desktop.Panels.Git;

// The git panel's service and view model against a local bare remote: branch, upstream, ahead/behind, commit (stage all or staged only),
// push (first push sets the upstream), fetch and pull, recent commits, the confirm gate, worktrees, and the user's hooks on commit.
internal static partial class Program
{
    // A bare remote and a clone of it with one pushed commit on main.
    private static async Task<(string Remote, string Clone)> NewRemote(string name)
    {
        var seed = await NewRepo(name + "-seed");
        var remote = Temp(name + "-remote.git");
        await RunGit(remote, "init", "-q", "--bare", "-b", "main");
        await RunGit(seed, "remote", "add", "origin", remote);
        await RunGit(seed, "push", "-q", "-u", "origin", "main");
        var clone = Temp(name + "-clone");
        await RunGit(clone, "clone", "-q", remote, ".");
        await RunGit(clone, "config", "core.autocrlf", "false");
        return (remote, clone);
    }

    private static GitPanelViewModel Model(string directory, bool answer = true) =>
        new(new GitRepositoryService(Git)) { WorkingDirectory = directory, Confirm = _ => Task.FromResult(answer) };

    private static IEnumerable<(string, Func<Task>)> GitCases() =>
    [
        Case("git.state.branch-upstream-changes", async () =>
        {
            var (_, clone) = await NewRemote("git-state");
            Write(clone, "a.txt", "changed\n");
            Write(clone, "new.txt", "n\n");
            var model = Model(clone);
            await model.RefreshAsync();
            Check(model.IsRepository, "a repository");
            Equal("main", model.Branch, "branch");
            Equal("origin/main", model.Upstream, "upstream");
            Equal((0, 0), (model.Ahead, model.Behind), "in sync");
            Equal("up to date with origin/main", model.SyncText, "sync text");
            Equal("a.txt:M|new.txt:A", string.Join('|', model.Changes.Select(change => change.Path + ":" + change.Letter)), "changes");
            Equal("2 changed files", model.ChangesText, "changes text");
            Equal("first", model.RecentCommits.Single().Subject, "recent commits");
            Equal("Panel Tests", model.RecentCommits[0].Author, "author");
            Check(!model.IsWorktree, "the main worktree");
        }),
        Case("git.commit-ahead-push", async () =>
        {
            var (remote, clone) = await NewRemote("git-push");
            var model = Model(clone);
            await model.RefreshAsync();
            Write(clone, "a.txt", "changed\n");
            model.CommitMessage = "Change a\n\nWith a body.";
            Check(model.CommitCommand.CanExecute(null), "commit is enabled with a message");
            Check(await model.CommitAsync(push: false), "commit: " + model.Message);
            Equal("", model.CommitMessage, "the box is cleared");
            Equal(1, model.Ahead, "one ahead after the commit");
            Equal("1 ahead origin/main", model.SyncText, "sync text");
            Equal("Change a", model.RecentCommits[0].Subject, "newest commit first");
            var body = await RunGit(clone, "log", "-1", "--format=%B");
            Check(body.Contains("With a body.", StringComparison.Ordinal), "the body is kept");
            Check(await model.PushAsync(), "push: " + model.Message);
            Equal(0, model.Ahead, "nothing ahead after the push");
            var remoteHead = (await RunGit(remote, "rev-parse", "main")).Trim();
            Equal(model.RecentCommits[0].Sha, remoteHead, "the remote has the commit");
        }),
        Case("git.first-push-sets-upstream", async () =>
        {
            var (remote, clone) = await NewRemote("git-first-push");
            await RunGit(clone, "switch", "-q", "-c", "desk/feature");
            Write(clone, "f.txt", "f\n");
            var model = Model(clone);
            await model.RefreshAsync();
            Equal(null, model.Upstream, "no upstream yet");
            Equal("not pushed", model.SyncText, "not pushed");
            model.CommitMessage = "Feature";
            Check(await model.CommitAsync(push: true), "commit and push: " + model.Message);
            Equal("origin/desk/feature", model.Upstream, "the upstream is set");
            Equal(0, model.Ahead, "in sync");
            Check((await RunGit(remote, "branch", "--list", "desk/feature")).Contains("desk/feature", StringComparison.Ordinal), "the branch is on the remote");
        }),
        Case("git.fetch-behind-pull", async () =>
        {
            var (remote, clone) = await NewRemote("git-pull");
            var other = Temp("git-pull-other");
            await RunGit(other, "clone", "-q", remote, ".");
            Write(other, "docs/c.md", "# c\nfrom the other clone\n");
            await RunGit(other, "commit", "-q", "-am", "Other");
            await RunGit(other, "push", "-q");
            var model = Model(clone);
            await model.RefreshAsync();
            Equal(0, model.Behind, "not fetched yet");
            Check(model.FetchCommand.CanExecute(null), "fetch is enabled");
            Check(await model.FetchAsync(), "fetch: " + model.Message);
            Equal(1, model.Behind, "one behind after fetching");
            Check(await model.PullAsync(), "pull: " + model.Message);
            Equal(0, model.Behind, "nothing behind after the pull");
            Equal("# c\nfrom the other clone\n", Read(clone, "docs/c.md"), "the file is updated");
        }),
        Case("git.commit-staged-only", async () =>
        {
            var root = await NewRepo("git-staged-only");
            Write(root, "a.txt", "staged\n");
            Write(root, "src/b.txt", "not staged\n");
            await RunGit(root, "add", "a.txt");
            var model = Model(root);
            await model.RefreshAsync();
            model.StageAll = false;
            model.CommitMessage = "Only a";
            Check(await model.CommitAsync(push: false), "commit: " + model.Message);
            var files = (await RunGit(root, "show", "--name-only", "--format=", "HEAD")).Trim();
            Equal("a.txt", files, "only the staged file is committed");
            Equal("src/b.txt", model.Changes.Single().Path, "b is still a change");
        }),
        Case("git.confirm-no-does-nothing", async () =>
        {
            var (remote, clone) = await NewRemote("git-no");
            Write(clone, "a.txt", "changed\n");
            var asked = new List<PanelAction>();
            var model = new GitPanelViewModel(new GitRepositoryService(Git))
            {
                WorkingDirectory = clone,
                Confirm = request => { asked.Add(request.Action); return Task.FromResult(false); },
            };
            await model.RefreshAsync();
            model.CommitMessage = "Nope";
            Check(!await model.CommitAsync(push: false), "commit refused");
            Check(!await model.PushAsync(), "push refused");
            Equal("Commit|Push", string.Join('|', asked), "both asked");
            Equal("first", (await RunGit(clone, "log", "-1", "--format=%s")).Trim(), "no commit was made");
            Equal("Nope", model.CommitMessage, "the message is kept");
            Check(model.Changes.Count == 1, "the change is still there");
            _ = remote;
        }),
        Case("git.empty-message-and-nothing-to-commit", async () =>
        {
            var root = await NewRepo("git-nothing");
            var model = Model(root);
            await model.RefreshAsync();
            Check(!model.CommitCommand.CanExecute(null), "commit is disabled without a message");
            model.CommitMessage = "Nothing";
            Check(!await model.CommitAsync(push: false), "nothing to commit fails");
            Check(model.HasError, "an error is shown");
            Check(model.Message!.Contains("nothing", StringComparison.OrdinalIgnoreCase), "git says why: " + model.Message);
        }),
        Case("git.worktree-and-not-a-repo", async () =>
        {
            var root = await NewRepo("git-worktree");
            var tree = Path.Join(Temp("git-worktree-slot"), "wt");
            await RunGit(root, "worktree", "add", "-q", "-b", "desk/wt", tree);
            var model = Model(tree);
            await model.RefreshAsync();
            Check(model.IsWorktree, "a linked worktree");
            Equal("desk/wt", model.Branch, "its branch");
            Check(model.SyncText.StartsWith("Worktree", StringComparison.Ordinal), "sync text says worktree: " + model.SyncText);
            var plain = Model(Temp("git-plain"));
            await plain.RefreshAsync();
            Check(!plain.IsRepository, "a plain folder");
            Equal("Not a git repository", plain.SyncText, "plain sync text");
            Check(!plain.PushCommand.CanExecute(null), "push disabled");
        }),
        Case("git.user-hooks-run-on-commit", async () =>
        {
            var root = await NewRepo("git-hooks");
            var hooks = Path.Join(root, ".git", "hooks");
            Directory.CreateDirectory(hooks);
            File.WriteAllText(Path.Join(hooks, "pre-commit"), "#!/bin/sh\necho blocked by hook >&2\nexit 1\n");
            Write(root, "a.txt", "changed\n");
            var model = Model(root);
            await model.RefreshAsync(); // reading the repository runs no hook
            model.CommitMessage = "Blocked";
            Check(!await model.CommitAsync(push: false), "the pre-commit hook stops the commit");
            Check(model.Message!.Contains("blocked by hook", StringComparison.Ordinal) || model.HasError, "the hook's output or an error: " + model.Message);
            Equal("first", (await RunGit(root, "log", "-1", "--format=%s")).Trim(), "no commit");
        }),
        Case("git.log-parse", () =>
        {
            var commits = GitRepositoryService.ParseLog("abc1234567\u001fAda\u001f1700000000\u001fSubject one\u001e\ndef7654321\u001fBob\u001f1700000100\u001fTwo\u001e\n");
            Equal(2, commits.Count, "two commits");
            Equal("abc1234", commits[0].ShortSha, "short sha");
            Equal(DateTimeOffset.FromUnixTimeSeconds(1700000100), commits[1].When, "time");
        }),
        Case("git.gh-gate", () =>
        {
            var without = new GitPanelViewModel(new GitRepositoryService(Git) { GhExecutable = null });
            Check(!without.GhAvailable, "no gh");
            Check(!without.CreatePullRequestCommand.CanExecute(null), "create PR disabled without gh");
            Check(without.CreatePullRequestTip.Contains("Install", StringComparison.Ordinal), "the tooltip says why");
        }),
    ];
}
