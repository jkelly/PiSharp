using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using PiSharp.Cli.Mcp;
using PiSharp.CodingAgent.Configuration;
using PiSharp.Contracts;
using PiSharp.Extensions;
using PiSharp.Extensions.Mcp.Configuration;
using PiSharp.Extensions.Mcp.Runtime;
using PiSharp.Extensions.Mcp.Transport;
using PiSharp.Extensions.Runtime.Mcp;
using PiSharp.Extensions.Runtime.Mcp.Transport;

internal static partial class Program
{
    internal static IEnumerable<(string Id, Func<Task> Run)> Sync180McpCases() =>
    [
        ("sync180.mcp-config-protocol-and-schema", Sync180ConfigAndSchema),
        ("sync180.mcp-stateless-discover-headers-and-retry", Sync180StatelessHttpFlow),
        ("sync180.mcp-stdio-restarts-once-after-initialize-rejected", Sync180StdioRestart),
    ];

    private static Task Sync180ConfigAndSchema()
    {
        var auto = McpConfigurationReader.Validate("s", JsonData.Parse("""{"url":"https://mcp.example.test/mcp","protocol":"auto"}""").Value);
        Check(auto.IsValid && auto.Config!.Protocol == "auto", "protocol auto");
        var stateless = McpConfigurationReader.Validate("s", JsonData.Parse("""{"url":"https://mcp.example.test/mcp","protocol":"2026-07-28"}""").Value);
        Check(stateless.IsValid && stateless.Config!.Protocol == "2026-07-28", "protocol 2026-07-28");
        var bad = McpConfigurationReader.Validate("s", JsonData.Parse("""{"url":"https://mcp.example.test/mcp","protocol":"2025-11-25"}""").Value);
        Equal("server \"s\": protocol must be \"auto\" or \"2026-07-28\"", bad.Error, "invalid protocol message");
        var first = new McpServerEntry("s", auto.Config!, "mcp.json", McpConfigurationScope.Global);
        var second = new McpServerEntry("s", stateless.Config!, "mcp.json", McpConfigurationScope.Global);
        Check(!McpConfigurationReader.SameConnection(first, second), "protocol change opens a new connection");
        Check(PiConfigurationSchemas.Mcp.CheckJson("""{"mcpServers":{"s":{"url":"https://mcp.example.test/mcp","protocol":"2026-07-28"}}}"""), "mcp.schema.json accepts 2026-07-28");
        Check(!PiConfigurationSchemas.Mcp.CheckJson("""{"mcpServers":{"s":{"url":"https://mcp.example.test/mcp","protocol":"bad"}}}"""), "mcp.schema.json rejects unknown protocol");
        return Task.CompletedTask;
    }

    private sealed class StatelessHttpHandler : HttpMessageHandler
    {
        public readonly List<(string Method, Dictionary<string, string> Headers, string Body)> Requests = [];
        public int HeaderMismatchRemaining = 1;
        public int ListenCalls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers) headers[h.Key] = string.Join(", ", h.Value);
            using var doc = JsonDocument.Parse(body);
            var id = doc.RootElement.GetProperty("id").GetRawText();
            var rpcMethod = doc.RootElement.GetProperty("method").GetString()!;
            Requests.Add((rpcMethod, headers, body));

            HttpResponseMessage JsonReply(HttpStatusCode status, object payload) => new(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            if (rpcMethod == "initialize")
            {
                return JsonReply(HttpStatusCode.BadRequest, new { jsonrpc = "2.0", id = JsonElementId(doc.RootElement), error = new { code = -32022, message = "stateless only" } });
            }
            if (rpcMethod == "server/discover")
            {
                return JsonReply(HttpStatusCode.OK, new
                {
                    jsonrpc = "2.0",
                    id = JsonElementId(doc.RootElement),
                    result = new
                    {
                        supportedVersions = new[] { "2026-07-28" },
                        capabilities = new { tools = new { listChanged = true }, resources = new { } },
                        instructions = "Stateless server.",
                        _meta = new Dictionary<string, object> { ["io.modelcontextprotocol/serverInfo"] = new { name = "stateless-srv", version = "1.0" } }
                    }
                });
            }
            if (rpcMethod == "tools/list")
            {
                return JsonReply(HttpStatusCode.OK, new
                {
                    jsonrpc = "2.0",
                    id = JsonElementId(doc.RootElement),
                    result = new
                    {
                        tools = new object[]
                        {
                            new
                            {
                                name = "greet",
                                inputSchema = new
                                {
                                    type = "object",
                                    properties = new
                                    {
                                        who = new Dictionary<string, object> { ["type"] = "string", ["x-mcp-header"] = "User" },
                                        flag = new Dictionary<string, object> { ["type"] = "boolean", ["x-mcp-header"] = "Flag" },
                                        utf = new Dictionary<string, object> { ["type"] = "string", ["x-mcp-header"] = "Utf" }
                                    }
                                }
                            },
                            new
                            {
                                name = "broken",
                                inputSchema = new
                                {
                                    type = "object",
                                    properties = new { obj = new Dictionary<string, object> { ["type"] = "object", ["x-mcp-header"] = "Bad" } }
                                }
                            }
                        }
                    }
                });
            }
            if (rpcMethod == "tools/call")
            {
                if (HeaderMismatchRemaining > 0)
                {
                    HeaderMismatchRemaining--;
                    return JsonReply(HttpStatusCode.BadRequest, new { jsonrpc = "2.0", id = JsonElementId(doc.RootElement), error = new { code = -32020, message = "header mismatch" } });
                }
                var paramsEl = doc.RootElement.GetProperty("params");
                if (!paramsEl.TryGetProperty("inputResponses", out _))
                {
                    return JsonReply(HttpStatusCode.OK, new
                    {
                        jsonrpc = "2.0",
                        id = JsonElementId(doc.RootElement),
                        result = new
                        {
                            resultType = "input_required",
                            requestState = "st-1",
                            inputRequests = new { r = new { method = "roots/list" } }
                        }
                    });
                }
                return JsonReply(HttpStatusCode.OK, new
                {
                    jsonrpc = "2.0",
                    id = JsonElementId(doc.RootElement),
                    result = new { resultType = "complete", content = new[] { new { type = "text", text = "hi from stateless" } } }
                });
            }
            if (rpcMethod == "subscriptions/listen")
            {
                ListenCalls++;
                var reqId = doc.RootElement.GetProperty("id").GetInt64();
                var sse =
                    $"event: message\ndata: {JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "notifications/subscriptions/acknowledged", @params = new { notifications = new { toolsListChanged = true }, _meta = new Dictionary<string, object> { ["io.modelcontextprotocol/subscriptionId"] = reqId } } })}\n\n" +
                    $"event: message\ndata: {JsonSerializer.Serialize(new { jsonrpc = "2.0", id = reqId, result = new { } })}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
            }
            throw new InvalidOperationException("Unexpected RPC method: " + rpcMethod);
        }
        private static object JsonElementId(JsonElement el) => el.GetProperty("id").ValueKind == JsonValueKind.Number ? el.GetProperty("id").GetInt64() : el.GetProperty("id").GetString()!;
    }

    private sealed class DummyInvocationContext180 : IExtensionToolInvocationContext
    {
        public string OwnerId => "ext";
        public long OwnerGeneration => 1;
        public long SessionGeneration => 1;
        public string ToolCallId => "tc-1";
        public string? ParentToolCallId => null;
        public CancellationToken OperationCancellationToken => CancellationToken.None;
        public CancellationToken SessionCancellationToken => CancellationToken.None;
        public CancellationToken ExtensionLifetimeCancellationToken => CancellationToken.None;
        public ValueTask ReportUpdateAsync(JsonData update, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private static async Task Sync180StatelessHttpFlow()
    {
        var handler = new StatelessHttpHandler();
        using var client = new HttpClient(handler);
        var entry = new McpServerEntry("srv", McpConfigurationReader.Validate("srv", JsonData.Parse("""{"url":"https://mcp.example.test/mcp"}""").Value).Config!, "mcp.json", McpConfigurationScope.Global);
        var roots = JsonData.Parse("""[{"uri":"file:///w","name":"w"}]""");
        var excludedErrors = new ConcurrentBag<string>();
        var options = new McpRuntimeOptions(1, "1.8.0", roots) { LogLevel = "info", OnError = err => excludedErrors.Add(err.Message) };
        var channelFactory = AdmittedMcpHttpChannelFactory.Create(entry, new(new("https://mcp.example.test/mcp"), ImmutableDictionary<string, string>.Empty, new McpHttpProfile(OpenGetStream: false, DeleteSessionOnClose: true)), client, options);
        var runtime = new McpServerRuntime(entry, options, channelFactory, (pub, _) => ValueTask.FromResult(new McpCatalogPublicationReceipt(pub.Current.Generation, pub.Current.Revision, true)));
        try
        {
            var snap = await runtime.ConnectAsync();
            Equal("2026-07-28", snap.InitializeResult!.Value.GetProperty("protocolVersion").GetString(), "stateless version via initialize fallback");
            Names(["greet"], snap.Catalog.Tools.Select(t => t.Name), "excluded invalid header tool");
            Check(excludedErrors.Any(m => m.Contains("broken", StringComparison.Ordinal)), "OnError reported excluded tool");

            var callRes = await runtime.CallToolAsync("greet", JsonData.Parse("""{"who":"alice","flag":true,"utf":"café"}"""), new DummyInvocationContext180());
            Equal("hi from stateless", callRes.Value.GetProperty("content")[0].GetProperty("text").GetString(), "input_required + -32020 retry");

            var callReq = handler.Requests.First(r => r.Method == "tools/call");
            Equal("tools/call", callReq.Headers["Mcp-Method"], "Mcp-Method");
            Equal("greet", callReq.Headers["Mcp-Name"], "Mcp-Name");
            Equal("alice", callReq.Headers["Mcp-Param-User"], "string header");
            Equal("true", callReq.Headers["Mcp-Param-Flag"], "boolean header");
            Check(callReq.Headers["Mcp-Param-Utf"].StartsWith("=?base64?", StringComparison.Ordinal), "non-ASCII base64 header");
            Check(callReq.Body.Contains("io.modelcontextprotocol/logLevel", StringComparison.Ordinal), "stateless _meta carries logLevel");
            await runtime.PingAsync();
            Check(handler.Requests.Count(r => r.Method == "server/discover") >= 2, "ping routes to server/discover");
        }
        finally { await runtime.CloseAsync(); }
    }

    private static async Task Sync180StdioRestart()
    {
        var attempts = 0;
        var seen = new List<string>();
        var entry = new McpServerEntry("stdio", McpConfigurationReader.Validate("stdio", JsonData.Parse("""{"command":"fake-stdio-mcp"}""").Value).Config!, "mcp.json", McpConfigurationScope.Global);
        var options = new McpRuntimeOptions(1, "1.8.0", JsonData.Parse("[]")) { LogLevel = "info" };
        var runtime = new McpServerRuntime(entry, options, (_, _) => ValueTask.FromResult<IMcpAdmittedRequestChannel>(new TrackingChannel(++attempts, seen)),
            (pub, _) => ValueTask.FromResult(new McpCatalogPublicationReceipt(pub.Current.Generation, pub.Current.Revision, true)));
        try
        {
            var snap = await runtime.ConnectAsync();
            Equal(2, attempts, "restarted stdio channel once after initialize rejected");
            Equal("2026-07-28", snap.InitializeResult!.Value.GetProperty("protocolVersion").GetString(), "stateless version after restart");
            Names(["initialize", "server/discover", "server/discover", "tools/list"], seen, "call sequence across restart");
        }
        finally
        {
            await runtime.CloseAsync();
        }
    }

    private sealed class TrackingChannel(int attempt, List<string> seen) : IMcpAdmittedRequestChannel
    {
        public ValueTask StartAsync(CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask ConfigureRootsAsync(JsonData roots, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask<JsonData> RequestAsync(string method, JsonData? parameters, McpRequestOptions options, CancellationToken token)
        {
            seen.Add(method);
            if (attempt == 1)
            {
                if (method == "initialize") throw new McpRemoteErrorException(-32601, "no initialize");
                throw new McpRuntimeDisconnectedException("exited");
            }
            return method switch
            {
                "server/discover" => ValueTask.FromResult(JsonData.Parse("""{"supportedVersions":["2026-07-28"],"capabilities":{"tools":{}}}""")),
                "tools/list" => ValueTask.FromResult(JsonData.Parse("""{"tools":[]}""")),
                "prompts/list" => ValueTask.FromResult(JsonData.Parse("""{"prompts":[]}""")),
                "resources/list" => ValueTask.FromResult(JsonData.Parse("""{"resources":[]}""")),
                _ => throw new InvalidOperationException("unexpected " + method),
            };
        }
        public ValueTask NotifyAsync(string method, JsonData? parameters, CancellationToken token) => ValueTask.CompletedTask;
        public Task CloseAsync() => Task.CompletedTask;
    }
}
