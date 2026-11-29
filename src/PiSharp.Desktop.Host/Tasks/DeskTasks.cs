// Decision 0019 (docs/desktop-host-api.md, section 3): the seams of the Agent Tasks wiring. Agent Tasks are being added to
// PiSharp.Durable.Hosting separately; until they merge, Tasks/TaskWiring.cs (which implements these partial methods against the contract's
// Hosting API) is excluded from compilation and every seam below is a no-op: the host runs no tasks, has no task-run sessions, and reports
// tasksPaused false. Enabling it is one line in the project file.
using PiSharp.Durable.Hosting;
using PiSharp.WebAgent.Chat;
using PiSharp.WebAgent.Contracts;

namespace PiSharp.Desktop.Host;

/// <summary>The Agent Tasks seams (no-ops without Tasks/TaskWiring.cs).</summary>
internal static partial class DeskTasks
{
    /// <summary>Changes the device options: <c>RunTasks</c>, <c>PrepareTaskWorkspace</c>, <c>OnTaskRunChanged</c>.</summary>
    static partial void Configure(Desk desk, ref DurableDeviceOptions options);

    /// <summary>Runs once the device is open.</summary>
    static partial void Attach(Desk desk, DurableDeviceHost host);

    /// <summary>The approval override of a task run's session.</summary>
    static partial void Override(Desk desk, string sessionId, ref ApprovalOverride? over);

    /// <summary>The task run a session belongs to.</summary>
    static partial void Link(Desk desk, string sessionId, ref TaskLink? link);

    /// <summary>"Always" on a task run's approval: a grant for the task instead of the thread.</summary>
    static partial void Always(Desk desk, string sessionId, IReadOnlyList<ToolAllowRule> rules, ref bool handled);

    /// <summary>Whether tasks are paused.</summary>
    static partial void Paused(Desk desk, ref bool paused);

    public static DurableDeviceOptions ConfigureOptions(Desk desk, DurableDeviceOptions options)
    {
        Configure(desk, ref options);
        return options;
    }

    public static void AttachHost(Desk desk, DurableDeviceHost host) => Attach(desk, host);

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

    public static bool GrantForTask(Desk desk, string sessionId, IReadOnlyList<ToolAllowRule> rules)
    {
        var handled = false;
        Always(desk, sessionId, rules, ref handled);
        return handled;
    }

    public static bool IsPaused(Desk desk)
    {
        var paused = false;
        Paused(desk, ref paused);
        return paused;
    }
}
