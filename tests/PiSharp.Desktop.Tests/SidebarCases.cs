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
    ];
}
