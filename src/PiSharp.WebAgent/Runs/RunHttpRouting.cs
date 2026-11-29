// Decision 0019 (P2): the account router moved to PiSharp.Agents.Workbench, which has no run engine, so it asks a hook whether the current
// provider call needs HTTP (RunHttpContext.NeedsHttp). This assembly sets the hook as soon as it loads, before any run or chat call can set
// RunHttpScope.Current, so the router chooses Codex's SSE transport exactly as it did when it read RunHttpScope itself.
using System.Runtime.CompilerServices;
using PiSharp.WebAgent.Routing;

namespace PiSharp.WebAgent.Runs;

internal static class RunHttpRouting
{
    [ModuleInitializer]
    internal static void Install() => AccountRouter.NeedsHttpTransport = static () => RunHttpScope.Current is { NeedsHttp: true };
}
