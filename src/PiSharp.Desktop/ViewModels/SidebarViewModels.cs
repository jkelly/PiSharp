// Decision 0019 (PiSharp Desktop): the sidebar's projects → threads tree. Threads are grouped under their project (a thread whose project is
// gone goes under "Other"), newest first, five shown until "Show N more". A thread's dot is waiting (an approval or question is open),
// running (busy), ok (a finished task run, or a thread marked done) or idle, and its badge counts the host's approvals for that session. A
// thread marked done is dimmed; archived threads sit in a last, collapsed "Archived · N" group. A row's right-click menu marks it done or
// reopens it, archives or restores it, and deletes it.
using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PiSharp.Desktop.Services;

namespace PiSharp.Desktop.ViewModels;

/// <summary>What a sidebar row's menu does (the main window).</summary>
public interface IThreadRowActions
{
    Task SetSettledAsync(string sessionId, bool settled);
    Task SetArchivedAsync(string sessionId, bool archived);
    Task DeleteAsync(string sessionId);
}

/// <summary>A thread in the sidebar.</summary>
public sealed partial class ThreadRowViewModel : ObservableObject
{
    public IThreadRowActions? Actions { get; init; }
    public bool IsSettled => Thread.IsSettled;
    public bool IsArchived => Thread.IsArchived;
    public string SettleLabel => IsSettled ? "Reopen" : "Mark as done";
    public string ArchiveLabel => IsArchived ? "Restore" : "Archive";

    [RelayCommand] private Task ToggleSettled() => Actions?.SetSettledAsync(SessionId, !IsSettled) ?? Task.CompletedTask;
    [RelayCommand] private Task ToggleArchived() => Actions?.SetArchivedAsync(SessionId, !IsArchived) ?? Task.CompletedTask;
    [RelayCommand] private Task Delete() => Actions?.DeleteAsync(SessionId) ?? Task.CompletedTask;
    public required DeskThread Thread { get; init; }
    public string SessionId => Thread.SessionId;
    public string Title => Thread.Name.Length > 0 ? Thread.Name : "New thread";
    /// <summary><c>waiting</c>, <c>running</c>, <c>ok</c> or <c>idle</c>.</summary>
    public required string Status { get; init; }
    public int Approvals { get; init; }
    public bool IsTaskRun => Thread.TaskRunId is not null;
    public bool IsWorktree => Thread.Workspace == "worktree";
    public string? HarnessBadge => Thread.HarnessLabel;
    public string Time { get; init; } = "";
    [ObservableProperty] private bool isActive;
}

/// <summary>A project and its threads.</summary>
public sealed partial class ProjectGroupViewModel : ObservableObject
{
    public const int Visible = 5;

    /// <summary>The key of the Archived group.</summary>
    public const string ArchivedKey = "\u0001archived";

    public required string Key { get; init; }
    public DeskProject? Project { get; init; }
    /// <summary>The Archived group: archived threads of every project, collapsed until opened.</summary>
    public bool IsArchive => Key == ArchivedKey;
    public string Name => IsArchive ? $"Archived · {All.Count.ToString(CultureInfo.InvariantCulture)}" : Project?.Name ?? "Other";
    public string? Path => Project?.Path;
    public List<ThreadRowViewModel> All { get; init; } = [];
    public ObservableCollection<ThreadRowViewModel> Threads { get; } = [];

    [ObservableProperty] private bool isExpanded = true;
    [ObservableProperty] private bool showAll;

    public int Hidden => ShowAll ? 0 : Math.Max(0, All.Count - Visible);
    public string MoreText => $"Show {Hidden.ToString(CultureInfo.InvariantCulture)} more";

    partial void OnShowAllChanged(bool value) => Fill();

    internal void Fill()
    {
        Threads.Clear();
        foreach (var row in ShowAll ? All : All.Take(Visible)) Threads.Add(row);
        OnPropertyChanged(nameof(Hidden));
        OnPropertyChanged(nameof(MoreText));
    }

    [RelayCommand] private void ToggleExpanded() => IsExpanded = !IsExpanded;
    [RelayCommand] private void ShowMore() => ShowAll = true;
}

/// <summary>Builds the sidebar groups.</summary>
public static class SidebarGrouping
{
    /// <summary>Projects in the host's order, each with its threads newest first; threads of unknown projects last under "Other".</summary>
    public static List<ProjectGroupViewModel> Group(IReadOnlyList<DeskProject> projects, IReadOnlyList<DeskThread> threads,
        IReadOnlyList<DeskApproval> approvals, DateTimeOffset now, IThreadRowActions? actions = null)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(threads);
        ArgumentNullException.ThrowIfNull(approvals);
        var archived = threads.Where(thread => thread.IsArchived).OrderByDescending(thread => thread.ArchivedAt).ToList();
        threads = [.. threads.Where(thread => !thread.IsArchived)];
        var counts = approvals.GroupBy(approval => approval.SessionId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var known = projects.Select(project => project.Id).ToHashSet(StringComparer.Ordinal);
        ThreadRowViewModel Row(DeskThread thread)
        {
            counts.TryGetValue(thread.SessionId, out var waiting);
            return new ThreadRowViewModel
            {
                Thread = thread,
                Status = StatusOf(thread, waiting),
                Approvals = waiting,
                Time = Ago(thread.CreatedAt, now),
                Actions = actions,
            };
        }
        var groups = new List<ProjectGroupViewModel>();
        foreach (var project in projects)
        {
            var group = new ProjectGroupViewModel
            {
                Key = project.Id,
                Project = project,
                All = [.. threads.Where(thread => thread.ProjectId == project.Id).OrderByDescending(thread => thread.CreatedAt).Select(Row)],
            };
            group.Fill();
            groups.Add(group);
        }
        var orphans = threads.Where(thread => thread.ProjectId is null || !known.Contains(thread.ProjectId)).OrderByDescending(thread => thread.CreatedAt).ToList();
        if (orphans.Count > 0)
        {
            var other = new ProjectGroupViewModel { Key = "", All = [.. orphans.Select(Row)] };
            other.Fill();
            groups.Add(other);
        }
        if (archived.Count > 0)
        {
            var box = new ProjectGroupViewModel { Key = ProjectGroupViewModel.ArchivedKey, All = [.. archived.Select(Row)], IsExpanded = false };
            box.Fill();
            groups.Add(box);
        }
        return groups;
    }

    /// <summary>The status dot of a thread.</summary>
    public static string StatusOf(DeskThread thread, int approvals)
    {
        ArgumentNullException.ThrowIfNull(thread);
        if (thread.Waiting || approvals > 0) return "waiting";
        if (thread.Busy) return "running";
        if (thread.IsSettled || thread.TaskRunId is not null) return "ok";
        return "idle";
    }

    /// <summary>"now", "2m", "1h", "Tue", "Oct 30": how long ago, as the sidebar shows it.</summary>
    public static string Ago(double unixMs, DateTimeOffset now)
    {
        if (unixMs <= 0) return "";
        var at = DateTimeOffset.FromUnixTimeMilliseconds((long)unixMs);
        var span = now - at;
        if (span < TimeSpan.FromMinutes(1)) return "now";
        if (span < TimeSpan.FromHours(1)) return ((int)span.TotalMinutes).ToString(CultureInfo.InvariantCulture) + "m";
        if (span < TimeSpan.FromDays(1)) return ((int)span.TotalHours).ToString(CultureInfo.InvariantCulture) + "h";
        var local = at.ToLocalTime();
        if (span < TimeSpan.FromDays(7)) return local.ToString("ddd", CultureInfo.CurrentCulture);
        return local.ToString("MMM d", CultureInfo.CurrentCulture);
    }
}
