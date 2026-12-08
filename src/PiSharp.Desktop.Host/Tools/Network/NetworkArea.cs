// Tools/Network: DeskTools partial-seam integration for peer_* agent-to-agent delegation & remote GPU tools.
using PiSharp.Desktop.Host.Network;
using PiSharp.Durable;
using PiSharp.Durable.Hosting;
using PiSharp.WebAgent.Chat;

namespace PiSharp.Desktop.Host;

internal static partial class DeskTools
{
    static partial void InstallNetwork(Desk desk, HostedSessionContext context, IRegistry registry)
    {
        registry.Install(NetworkTools.CreateExtension(desk));
    }

    static partial void PolicyNetwork(Desk desk, string sessionId, string tool, ref ToolCallPolicy? policy)
    {
        if (NetworkTools.Reads.Contains(tool))
        {
            policy = ToolCallPolicy.Allow;
            return;
        }
        if (NetworkTools.Delegations.Contains(tool))
        {
            // Ask first by default; auto-allow only when at least one peer exists and every configured peer opted in to AutoAllowDelegation.
            var peers = desk.Network.Document.Peers;
            policy = peers.Count > 0 && peers.All(p => p.AutoAllowDelegation)
                ? ToolCallPolicy.Allow
                : ToolCallPolicy.AlwaysAsk;
        }
    }
}
