using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using PiSharp.Cli.Commands;
using PiSharp.Cli.Mcp;
using PiSharp.Contracts;
using PiSharp.Extensions.Mcp.Authentication;
using PiSharp.Extensions.Mcp.Runtime;
using PiSharp.Extensions.Runtime.Mcp.Authentication;

// MCP in production sessions: RpcSessionCommand with an McpSessionHost over a temp agent directory, the live Anthropic route
// against a fake endpoint, and fake MCP servers. Upstream: packages/coding-agent/src/extensions/mcp/index.ts (session start,
// background connection, reportProblems/describeState), runtime.ts (createDefaultTransport, OAuth) and config.ts (loadMcpConfig).
// Authored expectations; no network, no real agent directory or environment.
internal static partial class Program
{
    /// <summary>A fake MCP server behind a channel: one tool, optional instructions, or an initialize failure.</summary>
    private sealed class FakeMcpChannel(string tool, string? instructions = null, Exception? failure = null, TaskCompletionSource? listed = null) : IMcpAdmittedRequestChannel
    {
        public int Lists, Closes;
        public ValueTask StartAsync(CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask ConfigureRootsAsync(JsonData roots, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask NotifyAsync(string method, JsonData? parameters, CancellationToken token) => ValueTask.CompletedTask;
        public ValueTask<JsonData> RequestAsync(string method, JsonData? parameters, McpRequestOptions options, CancellationToken token)
        {
            if (method == "initialize")
                return failure is not null ? ValueTask.FromException<JsonData>(failure) : ValueTask.FromResult(JsonData.Parse(
                    "{\"protocolVersion\":\"2025-11-25\",\"serverInfo\":{\"name\":\"fixture\",\"version\":\"1\"},\"capabilities\":{\"tools\":{}}" +
                    (instructions is null ? "" : ",\"instructions\":" + JsonSerializer.Serialize(instructions)) + "}"));
            if (method == "tools/list")
            {
                Interlocked.Increment(ref Lists); listed?.TrySetResult();
                return ValueTask.FromResult(JsonData.Parse("{\"tools\":[{\"name\":\"" + tool + "\",\"description\":\"Fixture tool.\",\"inputSchema\":{\"type\":\"object\"}}]}"));
            }
            return ValueTask.FromException<JsonData>(new IOException("No tool execution admitted."));
        }
        public Task CloseAsync() { Interlocked.Increment(ref Closes); return Task.CompletedTask; }
    }

    private static string[] McpDiagnostics(string error) => [.. error.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Trim()).Where(line => line.StartsWith('{'))
        .Select(line => JsonDocument.Parse(line).RootElement).Where(json => json.TryGetProperty("type", out var type) && type.GetString() == "mcp_diagnostic")
        .Select(json => json.GetProperty("message").GetString()!)];

    private static string[] ToolNames(Seen request) =>
        JsonDocument.Parse(request.Body!).RootElement.TryGetProperty("tools", out var tools)
            ? [.. tools.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()!)] : [];

    // Continuations inherit declarations only from a response this fake server actually returned.
    // A full create resets the declaration set; absent tools alone never imply inheritance.
    private static string[][] EffectiveAnthropicTools(Seen[] requests, IReadOnlyList<string> replyIds)
    {
        Equal(requests.Length, replyIds.Count, "one completed fake response per request");
        var result = new List<string[]>();
        for (var index = 0; index < requests.Length; index++)
        {
            using var document = JsonDocument.Parse(requests[index].Body!);
            var body = document.RootElement;
            if (body.TryGetProperty("thread", out var thread) && thread.GetProperty("type").GetString() == "continue")
            {
                Check(index > 0, "continuation has no completed parent");
                Equal(replyIds[index - 1], thread.GetProperty("previous_message_id").GetString(), "continuation parent is the preceding completed response");
                Check(!body.TryGetProperty("tools", out _) && !body.TryGetProperty("system", out _), "continuation inherits unchanged tools and system");
                result.Add(result[index - 1]);
            }
            else
            {
                if (body.TryGetProperty("thread", out thread)) Equal("create", thread.GetProperty("type").GetString(), "full request creates a thread");
                result.Add(ToolNames(requests[index]));
            }
        }
        return [.. result];
    }

    // mcp.exposure-and-prompt + mcp.oauth: the global mcp.json is read at session start. The direct server's tool reaches the first
    // request; a failing direct server is reported and left out (the session still starts); a codemode server connects in the
    // background with a supplied or the built-in codemode implementation (PiSharp.Codemode.Tests; deferred servers connect with the
    // built-in tool_search, see PiSharp.ToolSearch.Tests); disabled servers are not connected, and the project file of an untrusted
    // project is not read (silently, as upstream; IMPL-H, see PiSharp.McpParity.Tests for trusted projects); --no-mcp connects nothing.
    // Every server connects in the background; the first prompt waits for the direct one, and problems are reported once settled.
    private static Task McpProductionSession() => WithLiveRoot("mcp-session", async root =>
    {
        var agent = Path.Combine(root, "agent"); Directory.CreateDirectory(agent);
        await File.WriteAllTextAsync(Path.Combine(agent, "mcp.json"), """
            {"mcpServers":{
              "docs":{"command":"docs-server","exposure":"direct"},
              "broken":{"command":"broken-server","exposure":"direct"},
              "later":{"command":"later-server"},
              "off":{"command":"off-server","exposure":"direct","enabled":false}}}
            """);
        Directory.CreateDirectory(Path.Combine(root, ".pi"));
        await File.WriteAllTextAsync(Path.Combine(root, ".pi", "mcp.json"), """{"mcpServers":{"project":{"command":"project-server","exposure":"direct"}}}""");
        var channels = new ConcurrentDictionary<string, ConcurrentBag<FakeMcpChannel>>();
        var laterConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        McpSessionHost Host(bool discovery) => new(agent, Path.Combine(root, "home"), () => [KeyValuePair.Create("PATH", root)])
        {
            CreateChannel = entry => (actual, token) =>
            {
                var channel = actual.Name switch
                {
                    "docs" => new FakeMcpChannel("search"),
                    "broken" => new FakeMcpChannel("never", failure: new IOException("initialize refused\nsecond line")),
                    "later" => new FakeMcpChannel("lookup", "Looks things up."),
                    _ => throw new InvalidOperationException("Unexpected MCP server " + actual.Name)
                };
                channels.GetOrAdd(actual.Name, _ => []).Add(channel);
                return ValueTask.FromResult<IMcpAdmittedRequestChannel>(channel);
            },
            ObserveBackgroundConnection = report => { if (report.Entry.Name == "later" && report.Failure is null) laterConnected.TrySetResult(); },
            Discovery = discovery ? _ => [McpDiscoveryExecutableDefinition.CreateCodemode("sync-codemode", "Fixture codemode",
                (_, _, _) => ValueTask.FromResult(JsonData.Parse("{\"content\":[]}")))] : null
        };
        async Task<(Seen[] Requests, string[][] Tools, string Error)> Session(McpSessionHost host, params string[] extra)
        {
            var replies = new List<string>();
            var provider = new LiveEndpoint(seen =>
            {
                Equal(MessagesUrl, seen.Url, "MCP provider URL");
                var id = "mcp-response-" + replies.Count;
                replies.Add(id);
                return AnthropicStream(id);
            });
            await using var rpc = new LiveRpc([.. LiveArgs(root, "anthropic", "claude-opus-4-5"), .. extra],
                new(Env(("ANTHROPIC_API_KEY", "env-key")), () => provider), host);
            await rpc.Prompt("first", "first");
            // The background server connected and its tools were published at an idle boundary before the next prompt.
            if (!extra.Contains("--no-mcp")) await laterConnected.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await rpc.Prompt("second", "second");
            Equal(0, await rpc.Finish(), "exit code; " + rpc.Error);
            var requests = provider.Snapshot();
            Equal(2, requests.Length, "both MCP prompts reach the provider");
            Check(ToolNames(requests[0]).Length > 0, "initial request carries full declarations");
            return (requests, EffectiveAnthropicTools(requests, replies), rpc.Error.ToString());
        }

        var (requests, tools, error) = await Session(Host(discovery: true));
        var unknownParent = requests[1] with { Body = """{"messages":[],"thread":{"type":"continue","previous_message_id":"unknown-response"}}""" };
        Throws<InvalidOperationException>(() => EffectiveAnthropicTools([requests[0], unknownParent], ["mcp-response-0", "mcp-response-1"]), "unknown parent cannot inherit MCP declarations");
        Throws<InvalidOperationException>(() => EffectiveAnthropicTools([unknownParent], ["mcp-response-0"]), "initial continuation cannot inherit MCP declarations");
        var reset = requests[1] with { Body = """{"messages":[],"thread":{"type":"create"}}""" };
        Names([], EffectiveAnthropicTools([requests[0], reset], ["mcp-response-0", "mcp-response-1"])[1], "new thread cannot inherit stale MCP declarations");
        foreach (var names in tools) Check(names.Contains("mcp__docs__search"), "direct MCP tool declared: " + string.Join(",", names));
        Check(!tools.SelectMany(names => names).Any(name => name.Contains("broken", StringComparison.Ordinal) || name.Contains("off", StringComparison.Ordinal)),
            "failed and disabled servers declare nothing");
        Names(["MCP servers need attention:\n  broken: failed: initialize refused"], McpDiagnostics(error), "startup report with discovery");
        Equal(1, channels["later"].Single().Lists, "background server listed its tools");
        Check(channels.Values.SelectMany(bag => bag).All(channel => channel.Closes == 1), "every MCP channel closed with the session");
        Check(!channels.ContainsKey("off"), "disabled server not connected");

        // PiSharp 1.1.0.3: without a supplied implementation the production codemode tool is registered, so the codemode server
        // connects in the background as well and nothing but the failing server is reported.
        channels.Clear();
        laterConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (requests, tools, error) = await Session(Host(discovery: false));
        Check(tools.All(names => names.Contains("mcp__docs__search")), "direct tool without discovery");
        Check(tools.All(names => names.Contains("codemode")), "built-in codemode declared");
        Names(["MCP servers need attention:\n  broken: failed: initialize refused"], McpDiagnostics(error), "startup report without discovery");
        Equal(1, channels["later"].Single().Lists, "codemode server connected with the built-in codemode");

        // --no-mcp: nothing is read or connected.
        channels.Clear();
        (requests, tools, error) = await Session(Host(discovery: true), "--no-mcp");
        Check(channels.IsEmpty && McpDiagnostics(error).Length == 0, "--no-mcp connects nothing");
        Check(!tools.SelectMany(names => names).Any(name => name.StartsWith("mcp__", StringComparison.Ordinal)), "--no-mcp declares no MCP tool");
    });

    // mcp.oauth: an HTTP server without an Authorization header uses OAuth; the session reads the stored token from the durable
    // mcp-auth.json store in the agent directory (where `mcp login` saved it) and sends it as Bearer on every MCP request.
    private static Task McpOAuthServerUsesStoredTokens() => WithLiveRoot("mcp-oauth", async root =>
    {
        var agent = Path.Combine(root, "agent"); Directory.CreateDirectory(agent);
        var url = new Uri("https://mcp.example/mcp");
        await File.WriteAllTextAsync(Path.Combine(agent, "mcp.json"), """{"mcpServers":{"remote":{"url":"https://mcp.example/mcp","exposure":"direct"}}}""");
        var store = new McpOAuthCredentialStore(McpOAuthFileCredentialBackend.InAgentDirectory(agent)).ForServer("remote", url);
        await store.SaveAsync(new McpOAuthState(url.AbsoluteUri, Tokens: new McpOAuthTokens("stored-access", "Bearer")));
        var methods = new ConcurrentQueue<(string Method, string? Authorization)>();
        var mcp = new LiveEndpoint(seen =>
        {
            if (seen.Method == "GET") return new(HttpStatusCode.MethodNotAllowed);
            if (seen.Method == "DELETE") return new(HttpStatusCode.OK);
            using var body = JsonDocument.Parse(seen.Body!);
            var method = body.RootElement.GetProperty("method").GetString()!;
            methods.Enqueue((method, seen.Headers.TryGetValue("Authorization", out var authorization) ? authorization : null));
            if (!body.RootElement.TryGetProperty("id", out var id)) return new(HttpStatusCode.Accepted);
            var result = method switch
            {
                "initialize" => """{"protocolVersion":"2025-11-25","serverInfo":{"name":"remote","version":"1"},"capabilities":{"tools":{}}}""",
                "tools/list" => """{"tools":[{"name":"fetch","description":"Fetches.","inputSchema":{"type":"object"}}]}""",
                _ => throw new InvalidOperationException("Unexpected MCP method " + method)
            };
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":" + id.GetRawText() + ",\"result\":" + result + "}", Encoding.UTF8, "application/json") };
            if (method == "initialize") response.Headers.Add("Mcp-Session-Id", "session-1");
            return response;
        });
        var provider = new LiveEndpoint(seen => seen.Url == MessagesUrl ? AnthropicStream() : throw new InvalidOperationException("Unexpected URL " + seen.Url));
        var host = new McpSessionHost(agent, Path.Combine(root, "home"), () => []) { CreateHttpHandler = () => mcp };
        await using (var rpc = new LiveRpc(LiveArgs(root, "anthropic", "claude-opus-4-5"), new(Env(("ANTHROPIC_API_KEY", "env-key")), () => provider), host))
            await RunPrompts(rpc, "hello");
        Check(ToolNames(provider.Snapshot().Single()).Contains("mcp__remote__fetch"), "OAuth server tool declared");
        Names(["initialize", "notifications/initialized", "tools/list"], methods.Select(row => row.Method).Distinct(), "MCP methods");
        Check(methods.All(row => row.Authorization == "Bearer stored-access"), "stored token sent on every MCP request");
        Check(mcp.Snapshot().Any(seen => seen.Method == "DELETE" && seen.Headers.TryGetValue("Mcp-Session-Id", out var session) && session == "session-1"),
            "session deleted on close");
    });

    // cross-spawn on Windows: .exe files run directly; other commands (npm .cmd shims) run through cmd.exe with escaping.
    private static Task McpStdioWindowsCommand() => WithLiveRoot("mcp-stdio", async root =>
    {
        var bin = Path.Combine(root, "bin"); var shimDirectory = Path.Combine(root, "node_modules", ".bin");
        Directory.CreateDirectory(bin); Directory.CreateDirectory(shimDirectory);
        await File.WriteAllTextAsync(Path.Combine(bin, "server.exe"), ""); await File.WriteAllTextAsync(Path.Combine(bin, "npx.cmd"), "");
        await File.WriteAllTextAsync(Path.Combine(shimDirectory, "tool.cmd"), "");
        var environment = new Dictionary<string, string> { ["Path"] = bin + ";" + shimDirectory, ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD", ["ComSpec"] = @"C:\Windows\System32\cmd.exe" };
        var direct = WindowsCommand.Resolve("server", ["--flag", "a b"], root, environment);
        Equal(Path.Combine(bin, "server.EXE"), direct.Executable, "PATH resolution with the PATHEXT spelling (node-which)");
        Names(["--flag", "a b"], direct.Arguments, "direct arguments");
        Equal(null, direct.VerbatimArguments, "no shell for .exe");
        // Security review 2026-12-17 (H2): cmd.exe gets the resolved absolute path (caret-escaped), never the bare name it would look up
        // in its working folder first.
        static string Caret(string path) => System.Text.RegularExpressions.Regex.Replace(path, @"([()\][%!^""`<>&|;, *?])", "^$1");
        var npx = WindowsCommand.Resolve("npx", ["-y", "@scope/server", "a&b", "say \"hi\""], root, environment);
        Equal(@"C:\Windows\System32\cmd.exe", npx.Executable, "batch files run through ComSpec");
        Equal("1", npx.Environment.GetValueOrDefault(WindowsCommand.NoCurrentDirectoryVariable), "cmd.exe (and the shim's node) never looks in the working folder");
        Check(!direct.Environment.ContainsKey(WindowsCommand.NoCurrentDirectoryVariable), "an .exe runs with the environment as given");
        Equal($"/d /s /c \"{Caret(Path.Combine(bin, "npx.CMD"))} ^\"-y^\" ^\"@scope/server^\" ^\"a^&b^\" ^\"say^ \\^\"hi\\^\"^\"\"", npx.VerbatimArguments, "cmd escaping");
        var shim = WindowsCommand.Resolve("tool", ["x y"], root, environment);
        Equal($"/d /s /c \"{Caret(Path.Combine(shimDirectory, "tool.CMD"))} ^^^\"x^^^ y^^^\"\"", shim.VerbatimArguments, "npm shims are escaped twice");
        Equal(null, WindowsCommand.Which("missing", root, environment), "unresolved command");
        Equal(Path.Combine(bin, "npx.CMD"), WindowsCommand.Which(@".\bin\npx", root, environment), "relative path resolves against the cwd");
    });

    // Security review 2026-12-17 (H2): node-which looks in the working folder before PATH, so a repository's npx.cmd or server.exe would
    // run when an MCP server (or npm, git) is started there. A bare name is found on PATH only, relative PATH entries are skipped, an
    // unresolved name fails with ENOENT instead of reaching cmd.exe, and cmd.exe itself is never started by a bare name.
    private static Task McpStdioWindowsCommandIgnoresTheWorkingFolder() => WithLiveRoot("mcp-stdio-cwd", async root =>
    {
        var bin = Path.Combine(root, "bin"); Directory.CreateDirectory(bin);
        await File.WriteAllTextAsync(Path.Combine(root, "npx.cmd"), "@echo planted");
        await File.WriteAllTextAsync(Path.Combine(root, "server.exe"), "planted");
        await File.WriteAllTextAsync(Path.Combine(bin, "server.exe"), "");
        var environment = new Dictionary<string, string> { ["Path"] = bin, ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD", ["ComSpec"] = @"C:\Windows\System32\cmd.exe" };
        Equal(null, WindowsCommand.Which("npx", root, environment), "npx.cmd in the working folder is not found");
        var missing = Throws<FileNotFoundException>(() => WindowsCommand.Resolve("npx", ["-y", "x"], root, environment), "npx");
        Equal("spawn npx ENOENT", missing.Message, "unresolved: no cmd.exe fallback");
        Equal(Path.Combine(bin, "server.EXE"), WindowsCommand.Resolve("server", [], root, environment).Executable, "PATH wins over the working folder");
        Equal(null, WindowsCommand.Which("npx", root, new Dictionary<string, string> { ["Path"] = ".;bin", ["PATHEXT"] = ".CMD" }), "relative PATH entries are skipped");
        Equal(Path.Combine(root, "npx.CMD"), WindowsCommand.Which(@".\npx", root, environment), "an explicit relative path still works");
        Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), WindowsCommand.CommandShell("cmd.exe"), "a bare ComSpec is not trusted");
        Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"), WindowsCommand.CommandShell(null), "no ComSpec");
        Equal(@"D:\tools\cmd.exe", WindowsCommand.CommandShell(@"D:\tools\cmd.exe"), "a fully qualified ComSpec is used");
    });

    // Security review 2026-12-17 (H2): the PATH-only lookup that PiSharp.Tui, PiSharp.CodingAgent, PiSharp.Durable.Hosting and
    // PiSharp.Chord.Hosting share (CodingAgent's copy here), and the gh runner of /share that uses it. A gh.exe in the current (project)
    // folder must not run in place of the real one.
    private static Task BareProgramNamesNeverComeFromTheCurrentFolder() => WithLiveRoot("bare-program", async root =>
    {
        var bin = Path.Combine(root, "bin"); var project = Path.Combine(root, "project");
        Directory.CreateDirectory(bin); Directory.CreateDirectory(project);
        var suffix = OperatingSystem.IsWindows() ? ".exe" : "";
        await File.WriteAllTextAsync(Path.Combine(project, "pi-h2-gh" + suffix), "planted");
        await File.WriteAllTextAsync(Path.Combine(bin, "pi-h2-tool" + suffix), "");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(project, "pi-h2-gh"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(Path.Combine(bin, "pi-h2-tool"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        string? Env(string name) => name == "PATH" ? string.Join(Path.PathSeparator, ".", "project", "", bin) : null;
        var previous = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = project;
            Equal(null, PiSharp.Internal.ExecutablePath.Find("pi-h2-gh", Env), "neither the current folder nor a relative PATH entry");
            Equal(Path.Combine(bin, "pi-h2-tool" + suffix), PiSharp.Internal.ExecutablePath.Find("pi-h2-tool", Env), "the first absolute PATH entry");
            Equal("./pi-h2-gh", PiSharp.Internal.ExecutablePath.Find("./pi-h2-gh", Env), "an explicit path is kept as given");
            var share = await new PiSharp.CodingAgent.Export.SystemShareProcessRunner().RunAsync("pi-h2-gh", ["auth", "status"], CancellationToken.None);
            Equal(null, share.ExitCode, "gh did not start");
            Equal("spawn pi-h2-gh ENOENT", share.Stderr, "the planted gh.exe was not run");
        }
        finally { Environment.CurrentDirectory = previous; }
    });
}
