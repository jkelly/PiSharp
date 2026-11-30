// Decision 0019 (docs/desktop-host-api.md, section 3): the seams of the Agent Tasks wiring. Tasks/TaskWiring.cs implements them against
// PiSharp.Durable.Hosting's Agent Tasks; without it (the file excluded from compilation) every seam is a no-op: the host runs no tasks, has no
// task-run sessions, and reports tasksPaused false.
using PiSharp.Durable;
using PiSharp.Durable.Hosting;
using PiSharp.WebAgent.Chat;
using PiSharp.WebAgent.Contracts;

namespace PiSharp.Desktop.Host;

/// <summary>The Agent Tasks seams (no-ops without Tasks/TaskWiring.cs).</summary>
internal static partial class DeskTasks
{
    /// <summary>Wraps the device's models (the per-run budget).</summary>
    static partial void Models(Desk desk, ref IDurableModels models);

    /// <summary>Changes the device options: <c>RunTasks</c>, the workspace, changes, waiting, stop and cost hooks, <c>OnTaskRunChanged</c>.</summary>
    static partial void Configure(Desk desk, ref DurableDeviceOptions options);

    /// <summary>Runs once the device is open.</summary>
    static partial void Attach(Desk desk, DurableDeviceHost host);

    /// <summary>Runs as the device closes.</summary>
    static partial void Detach(Desk desk);

    /// <summary>The approval override of an active task run's session.</summary>
    static partial void Override(Desk desk, string sessionId, ref ApprovalOverride? over);

    /// <summary>The task run a session belongs to (active or ended).</summary>
    static partial void Link(Desk desk, string sessionId, ref TaskLink? link);

    /// <summary>The task run a session belongs to while that run is active (queued, running or waiting).</summary>
    static partial void Active(Desk desk, string sessionId, ref TaskLink? link);

    /// <summary>"Always" on an active task run's approval: a grant for the task instead of the thread (null: not handled).</summary>
    static partial void Always(Desk desk, string sessionId, IReadOnlyList<ToolAllowRule> rules, ref Task<bool>? handled);

    /// <summary>Whether tasks are paused.</summary>
    static partial void Paused(Desk desk, ref bool paused);

    public static IDurableModels WrapModels(Desk desk, IDurableModels models)
    {
        Models(desk, ref models);
        return models;
    }

    public static DurableDeviceOptions ConfigureOptions(Desk desk, DurableDeviceOptions options)
    {
        Configure(desk, ref options);
        return options;
    }

    public static void AttachHost(Desk desk, DurableDeviceHost host) => Attach(desk, host);

    public static void DetachHost(Desk desk) => Detach(desk);

    public static ApprovalOverride? OverrideFor(Desk desk, string sessionId)
    {
        ApprovalOverride? over = null;
        Override(desk, sessionId, ref over);
        return over;
    }

    public static TaskLink? LinkOf(Desk desk, string sessionId)
    {
        TaskLink? link = null;
        Link(desk, sessionId, ref link);
        return link;
    }

    public static TaskLink? ActiveLinkOf(Desk desk, string sessionId)
    {
        TaskLink? link = null;
        Active(desk, sessionId, ref link);
        return link;
    }

    public static Task<bool> GrantForTaskAsync(Desk desk, string sessionId, IReadOnlyList<ToolAllowRule> rules)
    {
        Task<bool>? handled = null;
        Always(desk, sessionId, rules, ref handled);
        return handled ?? Task.FromResult(false);
    }

    public static bool IsPaused(Desk desk)
    {
        var paused = false;
        Paused(desk, ref paused);
        return paused;
    }
}
