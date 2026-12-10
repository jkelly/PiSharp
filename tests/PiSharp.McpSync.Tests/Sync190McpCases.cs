// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): v1.9.0 MCP declarable schema demotion, ServerSummary heading skip,
// dotted Codemode reach, McpContent title, and callback 400 response.
using System.Collections.Immutable;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PiSharp.Cli.Mcp;
using PiSharp.Cli.Mcp.Authentication;
using PiSharp.Contracts;
using PiSharp.Extensions.Mcp.Configuration;
using PiSharp.Extensions.Mcp.Discovery;
using PiSharp.Extensions.Runtime.Mcp.Resources;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> Sync190McpCases() =>
    [
        ("mcp190.input-schema-declarability-and-demotion", Sync190Declarability),
        ("mcp190.server-summary-skips-heading-lines", Sync190ServerSummary),
        ("mcp190.dotted-and-api-codemode-reach", Sync190CodemodeReach),
        ("mcp190.result-schema-title-and-callback-bad-request", Sync190ResultAndCallback),
    ];

    private static Task Sync190Declarability()
    {
        using var goodDoc = JsonDocument.Parse("""{"type":"object","properties":{"valid_key-1.a":{"type":"string"},"nested":{"type":"object","properties":{"ok":{"type":"number"}}}},"const":{"bad key":1}}""");
        Check(McpCatalogPlanner.IsMcpInputSchemaDeclarable(goodDoc.RootElement), "valid names + data keywords ignored");

        using var badDoc = JsonDocument.Parse("""{"type":"object","properties":{"bad key!":{"type":"string"}}}""");
        Check(!McpCatalogPlanner.IsMcpInputSchemaDeclarable(badDoc.RootElement), "invalid property name rejected");

        using var deepBadDoc = JsonDocument.Parse("""{"type":"object","properties":{"ok":{"type":"object","properties":{"space here":{"type":"string"}}}}}""");
        Check(!McpCatalogPlanner.IsMcpInputSchemaDeclarable(deepBadDoc.RootElement), "nested invalid property name rejected");

        using var cfgDoc = JsonDocument.Parse("""{"url":"https://mcp.invalid","exposure":"direct"}""");
        var cfg = McpConfigurationReader.Validate("srv", cfgDoc.RootElement).Config!;
        var entry = new McpServerEntry("srv", cfg, "mcp.json", McpConfigurationScope.Global);
        var demotedTool = new McpOfferedTool("weird", JsonData.FromElement(badDoc.RootElement), "Weird tool");
        var directTool = new McpOfferedTool("normal", JsonData.FromElement(goodDoc.RootElement), "Normal tool");
        Check(McpCatalogPlanner.IsDemoted(cfg, demotedTool), "IsDemoted true");
        Check(!McpCatalogPlanner.IsDemoted(cfg, directTool), "IsDemoted false for valid schema");

        var plan = McpCatalogPlanner.Plan([new McpServerToolSnapshot(entry, [demotedTool, directTool])]);
        var plannedWeird = plan.Tools.Single(t => t.OriginalName == "weird");
        var plannedNormal = plan.Tools.Single(t => t.OriginalName == "normal");
        Equal(ToolExposure.Codemode, plannedWeird.Exposure);
        Equal(McpExposure.Codemode, plannedWeird.McpExposure);
        Equal(ToolExposure.Direct, plannedNormal.Exposure);
        Check(plan.AutoEnableCodemode, "demoted direct tool requires codemode");
        return Task.CompletedTask;
    }

    private static Task Sync190ServerSummary()
    {
        Equal("Use queries cleanly.", McpCatalogPlanner.ServerSummary("Azure MCP server usage rules:\nUse queries cleanly.\nMore", null));
        Equal("Only heading:", McpCatalogPlanner.ServerSummary("Only heading:", null));
        Equal("Second line", McpCatalogPlanner.ServerSummary("  ", "Usage:\nSecond line"));
        return Task.CompletedTask;
    }

    private static Task Sync190CodemodeReach()
    {
        var apiCall = McpDiscoveryToolIdentity.CodemodeReach(JsonData.Parse("""{"code":"return await api('docs');"}"""));
        Check(apiCall.IsAll, "api() call reaches all tools");

        var dottedCall = McpDiscoveryToolIdentity.CodemodeReach(JsonData.Parse("""{"code":"return await tools.mcp.docs.search({});"}"""));
        Check(!dottedCall.IsAll, "dotted call without discovery stays scoped");
        Check(McpCodemode.ReachesServer(dottedCall, "docs"), "tools.mcp.docs.search reaches server docs");
        Check(!McpCodemode.ReachesServer(dottedCall, "other"), "does not reach unrelated server");

        var casedCall = McpDiscoveryToolIdentity.CodemodeReach(JsonData.Parse("""{"code":"return await tools.MCP_Docs__Search({});"}"""));
        Check(McpCodemode.ReachesServer(casedCall, "docs"), "case/punctuation normalized in ReachesServer");
        return Task.CompletedTask;
    }

    private static async Task Sync190ResultAndCallback()
    {
        var schema = McpResultSchema.Create(null);
        Equal("McpContent", schema.Value.GetProperty("properties").GetProperty("content").GetProperty("items").GetProperty("title").GetString());

        await using var callback = McpOAuthCallbackServer.Listen();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", callback.Port);
        await using var stream = tcp.GetStream();
        var raw = Encoding.ASCII.GetBytes("GET http://[invalid HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(raw);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var response = await reader.ReadToEndAsync();
        Check(response.StartsWith("HTTP/1.1 400 ", StringComparison.Ordinal), "malformed callback target returns 400: " + response);
    }
}
