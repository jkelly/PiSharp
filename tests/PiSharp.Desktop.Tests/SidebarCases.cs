using PiSharp.Desktop.Services;
using PiSharp.Desktop.ViewModels;

// The sidebar: projects in the host's order, threads newest first, orphans under "Other", status dots, "Show N more" and times.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> SidebarCases() =>
    [
        Case("sidebar.groups-threads-by-project", () =>
        {
            var now = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);
            double Ago(TimeSpan span) => (now - span).ToUnixTimeMilliseconds();
            DeskProject[] projects =
            [
                new() { Id = "p1", Name = "PiSharp", Path = @"E:\PiSharp" },
                new() { Id = "p2", Name = "Empty", Path = @"E:\Empty" },
            ];
            DeskThread[] threads =
            [
                new() { SessionId = "old", ProjectId = "p1", Name = "Old", CreatedAt = Ago(TimeSpan.FromHours(3)) },
                new() { SessionId = "new", ProjectId = "p1", Name = "New", CreatedAt = Ago(TimeSpan.FromSeconds(10)), Busy = true },
                new() { SessionId = "mid", ProjectId = "p1", Name = "", CreatedAt = Ago(TimeSpan.FromMinutes(5)), TaskRunId = "r1", Workspace = "worktree" },
                new() { SessionId = "lost", ProjectId = "gone", Name = "Lost", CreatedAt = Ago(TimeSpan.FromDays(2)) },
                new() { SessionId = "cli", ProjectId = null, Name = "From the CLI", CreatedAt = Ago(TimeSpan.FromDays(30)), Waiting = true },
            ];
            DeskApproval[] approvals = [new() { Id = "old.1", SessionId = "old" }, new() { Id = "old.2", SessionId = "old" }];
            var groups = SidebarGrouping.Group(projects, threads, approvals, now);
            Equal("PiSharp,Empty,Other", string.Join(",", groups.Select(group => group.Name)), "projects in order, then Other");
            Equal("new,mid,old", string.Join(",", groups[0].Threads.Select(row => row.SessionId)), "newest first");
            Equal(0, groups[1].Threads.Count, "an empty project");
            Equal("", groups[2].Key, "Other's key");
            Equal("lost,cli", string.Join(",", groups[2].Threads.Select(row => row.SessionId)), "unknown and null projects under Other");
            var rows = groups.SelectMany(group => group.Threads).ToDictionary(row => row.SessionId);
            Equal("running", rows["new"].Status, "busy");
            Equal("ok", rows["mid"].Status, "a task run");
            Equal("waiting", rows["old"].Status, "approvals waiting");
            Equal(2, rows["old"].Approvals, "the approval badge");
            Equal("waiting", rows["cli"].Status, "a question waiting");
            Equal("idle", rows["lost"].Status, "idle");
            Equal("New thread", rows["mid"].Title, "an unnamed thread");
            Check(rows["mid"].IsTaskRun && rows["mid"].IsWorktree, "task and worktree tags");
            Equal("now", rows["new"].Time, "seconds ago");
            Equal("5m", rows["mid"].Time, "minutes");
            Equal("3h", rows["old"].Time, "hours");
        }),

        Case("sidebar.shows-five-then-more", () =>
        {
            var projects = new[] { new DeskProject { Id = "p", Name = "P", Path = "C:\\p" } };
            var threads = Enumerable.Range(1, 8).Select(i => new DeskThread { SessionId = "t" + i, ProjectId = "p", CreatedAt = i }).ToArray();
            var group = SidebarGrouping.Group(projects, threads, [], DateTimeOffset.UtcNow).Single();
            Equal(5, group.Threads.Count, "five shown");
            Equal(3, group.Hidden, "three hidden");
            Equal("Show 3 more", group.MoreText, "the link");
            group.ShowMoreCommand.Execute(null);
            Equal(8, group.Threads.Count, "all shown");
            Equal(0, group.Hidden, "none hidden");
            group.ToggleExpandedCommand.Execute(null);
            Check(!group.IsExpanded, "collapsed");
        }),

        Case("sidebar.done-and-archived-threads", async () =>
        {
            var projects = new[] { new DeskProject { Id = "p", Name = "P", Path = "C:\\p" } };
            DeskThread[] threads =
            [
                new() { SessionId = "open", ProjectId = "p", CreatedAt = 3 },
                new() { SessionId = "done", ProjectId = "p", CreatedAt = 2, SettledAt = 10 },
                new() { SessionId = "old", ProjectId = "p", CreatedAt = 1, ArchivedAt = 20 },
                new() { SessionId = "older", ProjectId = null, CreatedAt = 0, ArchivedAt = 30, Waiting = true },
            ];
            var actions = new RecordingRowActions();
            var groups = SidebarGrouping.Group(projects, threads, [], DateTimeOffset.UtcNow, actions);
            Equal("P,Archived · 2", string.Join(",", groups.Select(group => group.Name)), "archived threads leave their project for the last group");
            Equal("open,done", string.Join(",", groups[0].All.Select(row => row.SessionId)), "the project keeps the rest");
            var archive = groups[1];
            Check(archive.IsArchive && !archive.IsExpanded, "the Archived group starts collapsed");
            Equal("older,old", string.Join(",", archive.All.Select(row => row.SessionId)), "most recently archived first");
            var done = groups[0].All[1];
            Equal("ok", done.Status, "a thread marked done shows done");
            Equal("Reopen", done.SettleLabel, "its menu reopens it");
            Equal("Mark as done", groups[0].All[0].SettleLabel, "an open thread's menu");
            Equal("Restore", archive.All[0].ArchiveLabel, "an archived thread's menu");
            await done.ToggleSettledCommand.ExecuteAsync(null);
            await archive.All[0].ToggleArchivedCommand.ExecuteAsync(null);
            await groups[0].All[0].DeleteCommand.ExecuteAsync(null);
            Equal("settled done False;archived older False;delete open", string.Join(";", actions.Calls), "the menu's commands");
        }),
    ];

    private sealed class RecordingRowActions : IThreadRowActions
    {
        public List<string> Calls { get; } = [];

        public Task SetSettledAsync(string sessionId, bool settled)
        {
            Calls.Add($"settled {sessionId} {settled}");
            return Task.CompletedTask;
        }

        public Task SetArchivedAsync(string sessionId, bool archived)
        {
            Calls.Add($"archived {sessionId} {archived}");
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string sessionId)
        {
            Calls.Add("delete " + sessionId);
            return Task.CompletedTask;
        }
    }
}
