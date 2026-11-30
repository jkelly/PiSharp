using System.Text.Json.Nodes;
using PiSharp.Desktop.Services;
using PiSharp.Desktop.ViewModels;
using PiSharp.Desktop.ViewModels.Tasks;
using PiSharp.Desktop.ViewModels.Threads;
using PiSharp.Desktop.ViewModels.Tools;

// Decision 0020's app part (docs/desktop-host-api.md 5.5): the desk client's tool routes and bodies, Settings › Tools & MCP (server states,
// add with secrets, policy PATCH bodies, trust, import, script-tool trust, the outside-clients switch and the masked connect snippets), the
// thread's Tools chip (defaults against an explicit list), the "Always asks" label, the mcp and tools events, and the views' XAML loading.
internal static partial class Program
{
    private const string ServersJson = """
        [{"name":"zeta","scope":"project","projectId":"p1","source":"E:\\repo\\.pisharp\\mcp.json","transport":"stdio","command":"node","args":["server.js","--port 1"],
          "enabled":true,"trusted":false,"exposure":"direct","state":"untrusted","tools":[],"config":{"command":"node","args":["server.js","--port 1"],"env":{"KEY":"•••"}}},
         {"name":"github","scope":"user","source":"C:\\data\\mcp.json","transport":"stdio","command":"npx","args":["-y","@mcp/github"],"enabled":true,"trusted":true,
          "exposure":"deferred","state":"connected",
          "tools":[{"name":"search","toolName":"github__search","description":"Search code","policy":null,"readOnlyHint":true},
                   {"name":"create_issue","toolName":"github__create_issue","description":"","policy":"ask"}],
          "config":{"command":"npx","args":["-y","@mcp/github"],"env":{"GITHUB_TOKEN":"secret:gh","DEBUG":"•••"},"exposure":"deferred","timeout":30}},
         {"name":"docs","scope":"user","transport":"http","url":"https://docs.example/mcp","enabled":false,"trusted":true,"state":"disabled","tools":[],
          "config":{"url":"https://docs.example/mcp"}},
         {"name":"broken","scope":"user","transport":"stdio","command":"nope","enabled":true,"trusted":true,"state":"failed","error":"spawn nope ENOENT","tools":[],
          "config":{"command":"nope"}}]
        """;

    private const string ConnectJson = """
        {"url":"http://127.0.0.1:5000/v1/desk/mcp",
         "claudeCode":"claude mcp add --transport http pisharp-desktop http://127.0.0.1:5000/v1/desk/mcp --header \"Authorization: Bearer fake-token-0123456789\"",
         "json":{"pisharp-desktop":{"type":"http","url":"http://127.0.0.1:5000/v1/desk/mcp","headers":{"Authorization":"Bearer fake-token-0123456789"}}}}
        """;

    private static readonly DeskProject RepoProject = new() { Id = "p1", Name = "repo", Path = @"E:\repo", IsGitRepository = true };

    private static JsonObject ServerJson(string name) =>
        (JsonNode.Parse(ServersJson)!.AsArray().First(node => node!["name"]!.GetValue<string>() == name)!.DeepClone() as JsonObject)!;

    /// <summary>The fake host's answers to the tool routes.</summary>
    private static (int, string) ToolRoutes(SeenRequest request)
    {
        var path = request.Path;
        if (request.Method == "GET" && path == "/v1/desk/mcp/servers") return (200, ServersJson);
        if (path.StartsWith("/v1/desk/mcp/servers/", StringComparison.Ordinal))
        {
            var name = Uri.UnescapeDataString(path["/v1/desk/mcp/servers/".Length..].Split('/')[0]);
            if (path.EndsWith("/logs", StringComparison.Ordinal)) return (200, """{"lines":["one","two"]}""");
            if (request.Method == "DELETE") return (204, "");
            var server = ServerJson(name);
            if (request.Body?["trusted"] is JsonValue trusted)
            {
                server["trusted"] = trusted.GetValue<bool>();
                server["state"] = trusted.GetValue<bool>() ? "idle" : "untrusted";
            }
            if (request.Body?["enabled"] is JsonValue enabled) server["enabled"] = enabled.GetValue<bool>();
            if (request.Body?["toolPolicy"] is JsonObject policies)
                foreach (var tool in server["tools"]!.AsArray().OfType<JsonObject>())
                    if (policies.TryGetPropertyValue(tool["name"]!.GetValue<string>(), out var policy)) tool["policy"] = policy?.DeepClone();
            return (200, server.ToJsonString());
        }
        if (request.Method == "POST" && path == "/v1/desk/mcp/servers")
        {
            var body = request.Body!;
            return (200, new JsonObject
            {
                ["name"] = body["name"]!.GetValue<string>(), ["scope"] = body["scope"]!.GetValue<string>(), ["projectId"] = body["projectId"]?.DeepClone(),
                ["transport"] = body["config"]?["url"] is null ? "stdio" : "http", ["enabled"] = true, ["trusted"] = body["scope"]!.GetValue<string>() == "user",
                ["state"] = "idle", ["tools"] = new JsonArray(), ["config"] = body["config"]!.DeepClone(),
            }.ToJsonString());
        }
        if (path.StartsWith("/v1/desk/mcp/secrets/", StringComparison.Ordinal)) return (204, "");
        if (request.Method == "GET" && path == "/v1/desk/mcp/import")
            return (200, """
                [{"source":"claude-code","path":"C:\\Users\\me\\.claude.json","servers":[{"name":"github","transport":"stdio","summary":"npx -y @mcp/github","exists":true},
                                                                                       {"name":"linear","transport":"http","summary":"https://mcp.linear.app","exists":false}]},
                 {"source":"cursor","path":"E:\\repo\\.cursor\\mcp.json","servers":[{"name":"db","transport":"stdio","summary":"uvx db","exists":false}]},
                 {"source":"vscode","path":"E:\\repo\\.vscode\\mcp.json","servers":[]}]
                """);
        if (request.Method == "POST" && path == "/v1/desk/mcp/import")
            return (200, new JsonArray([.. request.Body!["names"]!.AsArray().Select(name => (JsonNode)new JsonObject
            {
                ["name"] = name!.GetValue<string>(), ["scope"] = request.Body["scope"]!.GetValue<string>(), ["projectId"] = request.Body["projectId"]?.DeepClone(),
                ["transport"] = "stdio", ["enabled"] = true, ["trusted"] = false, ["state"] = "untrusted", ["tools"] = new JsonArray(),
            })]).ToJsonString());
        if (path == "/v1/desk/mcp/connect") return (200, ConnectJson);
        if (path == "/v1/desk/settings/outside-clients")
            return (200, request.Method == "PUT" ? request.Body!.ToJsonString() : """{"allowChanges":false}""");
        if (path == "/v1/desk/skills")
            return (200, """[{"name":"release","description":"How to cut a release","scope":"project","path":"E:\\repo\\.pisharp\\skills\\release\\SKILL.md"}]""");
        if (path == "/v1/desk/script-tools")
            return (200, """
                [{"name":"lint","toolName":"script__lint","description":"Runs the linter","scope":"project","path":"E:\\repo\\.pisharp\\tools\\lint.tool.json","effect":"read","trusted":false},
                 {"name":"deploy","toolName":"script__deploy","scope":"user","path":"C:\\data\\tools\\deploy.tool.json","effect":"exec","trusted":true,"error":"command not found"}]
                """);
        if (path.StartsWith("/v1/desk/script-tools/", StringComparison.Ordinal) && request.Method == "PATCH")
            return (200, $$"""{"name":"lint","toolName":"script__lint","scope":"project","path":"x","effect":"read","trusted":{{(request.Body!["trusted"]!.GetValue<bool>() ? "true" : "false")}}}""");
        if (path == "/v1/desk/script-tools/reload") return (204, "");
        if (path == "/v1/desk/accounts") return (200, "[]");
        if (path.EndsWith("/mcp-servers", StringComparison.Ordinal))
            return (200, request.Method == "PUT" ? request.Body!.ToJsonString() : """{"servers":null}""");
        return (200, "{}");
    }

    private static async Task<(FakeHost Host, AppServices Services, NullShell Shell)> ToolsHostAsync()
    {
        var host = await FakeHost.StartAsync();
        host.Respond = ToolRoutes;
        var shell = new NullShell();
        var connected = await host.ServicesAsync();
        return (host, new AppServices { Host = connected.Host, Ui = connected.Ui, Shell = shell }, shell);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        // The view models change their collections off the test thread (there is no dispatcher here), so a read can meet a change in
        // progress: that read counts as "not yet".
        bool Holds()
        {
            try { return condition(); }
            catch (InvalidOperationException) { return false; }
        }
        for (var i = 0; i < 250 && !Holds(); i++) await Task.Delay(20);
        Check(Holds(), what);
    }

    private static IReadOnlyList<SeenRequest> CallsTo(FakeHost host, string method, string pathPrefix) =>
        [.. host.Calls.Where(call => call.Method == method && call.Path.StartsWith(pathPrefix, StringComparison.Ordinal))];

    private static IEnumerable<(string, Func<Task>)> ToolCases() =>
    [
        Case("tools.client-sends-each-route", async () =>
        {
            var (host, services, _) = await ToolsHostAsync();
            await using var _host = host;
            var desk = services.Host.Desk;
            Equal(false, await desk.OutsideClientsAsync(), "outside clients off");
            Equal(true, await desk.SetOutsideClientsAsync(true), "the switch's answer");
            Equal(4, (await desk.McpServersAsync("p 1")).Count, "four servers");
            await desk.AddMcpServerAsync("new", "project", "p1", new JsonObject { ["command"] = "x" });
            await desk.ReplaceMcpServerAsync("github", null, new JsonObject { ["command"] = "npx" });
            await desk.UpdateMcpServerAsync("github", "p1", enabled: false, toolPolicy: new Dictionary<string, string?> { ["search"] = null, ["create_issue"] = "deny" });
            await desk.RemoveMcpServerAsync("a b", "p1");
            await desk.RestartMcpServerAsync("github", "p1");
            Equal("one,two", string.Join(",", await desk.McpLogsAsync("github", "p1", 50)), "log lines");
            await desk.SetMcpSecretAsync("mcp.user.x", "v");
            await desk.RemoveMcpSecretAsync("mcp.user.x");
            Equal(3, (await desk.McpImportSourcesAsync("p1")).Count, "import sources");
            await desk.ImportMcpAsync("cursor", @"E:\repo\.cursor\mcp.json", ["db"], "user", null);
            Equal(null, await desk.ThreadMcpServersAsync("s 1"), "the default set");
            await desk.SetThreadMcpServersAsync("s 1", null);
            Equal("github", string.Join(",", (await desk.SetThreadMcpServersAsync("s 1", ["github"]))!), "the thread's list");
            Equal("release", (await desk.SkillsAsync("p1")).Single().Name, "a skill");
            Equal(2, (await desk.ScriptToolsAsync()).Count, "script tools");
            await desk.SetScriptToolTrustAsync("lint", "p1", true);
            await desk.ReloadScriptToolsAsync();
            var connect = await desk.McpConnectAsync();
            Check(connect.JsonText.Contains("\"Authorization\"", StringComparison.Ordinal), "the JSON entry as indented text");

            string Line(SeenRequest call) => $"{call.Method} {call.Path}{call.Query} {call.Body?.ToJsonString() ?? ""}".TrimEnd();
            var lines = host.Calls.Select(Line).ToList();
            string[] expected =
            [
                "GET /v1/desk/settings/outside-clients",
                """PUT /v1/desk/settings/outside-clients {"allowChanges":true}""",
                "GET /v1/desk/mcp/servers?projectId=p%201",
                """POST /v1/desk/mcp/servers {"name":"new","scope":"project","projectId":"p1","config":{"command":"x"}}""",
                """PUT /v1/desk/mcp/servers/github {"config":{"command":"npx"}}""",
                """PATCH /v1/desk/mcp/servers/github?projectId=p1 {"enabled":false,"toolPolicy":{"search":null,"create_issue":"deny"}}""",
                "DELETE /v1/desk/mcp/servers/a%20b?projectId=p1",
                "POST /v1/desk/mcp/servers/github/restart?projectId=p1 {}",
                "GET /v1/desk/mcp/servers/github/logs?projectId=p1&tail=50",
                """PUT /v1/desk/mcp/secrets/mcp.user.x {"value":"v"}""",
                "DELETE /v1/desk/mcp/secrets/mcp.user.x",
                "GET /v1/desk/mcp/import?projectId=p1",
                """POST /v1/desk/mcp/import {"source":"cursor","path":"E:\\repo\\.cursor\\mcp.json","names":["db"],"scope":"user"}""",
                "GET /v1/desk/threads/s%201/mcp-servers",
                """PUT /v1/desk/threads/s%201/mcp-servers {"servers":null}""",
                """PUT /v1/desk/threads/s%201/mcp-servers {"servers":["github"]}""",
                "GET /v1/desk/skills?projectId=p1",
                "GET /v1/desk/script-tools",
                """PATCH /v1/desk/script-tools/lint?projectId=p1 {"trusted":true}""",
                "POST /v1/desk/script-tools/reload {}",
                "GET /v1/desk/mcp/connect",
            ];
            Equal(expected.Length, lines.Count, "one request per call: " + string.Join(" | ", lines));
            for (var i = 0; i < expected.Length; i++) Equal(expected[i], lines[i], "request " + i);
        }),

        Case("tools.page-shows-server-states-skills-and-scripts", async () =>
        {
            var (host, services, shell) = await ToolsHostAsync();
            await using var _host = host;
            var page = new ToolsPageViewModel(services, [RepoProject]);
            Equal("p1", page.ProjectId, "the first project is shown with the user's servers");
            await page.LoadAsync();
            Check(page.Loaded && page.Error is null, "loaded: " + page.Error);
            Equal("?projectId=p1", CallsTo(host, "GET", "/v1/desk/mcp/servers").Single().Query, "the project's servers too");
            Equal("broken,docs,github,zeta", string.Join(",", page.Servers.Select(row => row.Name)), "user servers first, by name");
            var rows = page.Servers.ToDictionary(row => row.Name);
            Equal("ok", rows["github"].Dot, "connected is green");
            Equal("Connected", rows["github"].StateText, "connected");
            Equal("2 tools", rows["github"].ToolsText, "two tools");
            Equal("npx -y @mcp/github", rows["github"].Summary, "the command line");
            Equal("Default", rows["github"].Tools[0].PolicyLabel, "no policy");
            Check(rows["github"].Tools[0].IsReadOnly, "the read-only hint");
            Equal("Ask", rows["github"].Tools[1].PolicyLabel, "ask");
            Equal("idle", rows["docs"].Dot, "disabled is hollow");
            Equal("Off", rows["docs"].StateText, "off");
            Check(!rows["docs"].IsEnabled, "the switch is off");
            Equal("https://docs.example/mcp", rows["docs"].Summary, "the URL");
            Equal("failed", rows["broken"].Dot, "failed is red");
            Equal("spawn nope ENOENT", rows["broken"].Error, "the error");
            Equal("waiting", rows["zeta"].Dot, "untrusted waits");
            Check(rows["zeta"].NeedsTrust && !rows["github"].NeedsTrust, "only the project server needs trust");
            Equal("Project · repo", rows["zeta"].ScopeLabel, "the project's name");
            Equal("node server.js \"--port 1\"", rows["zeta"].Summary, "quoted arguments");

            Equal("release", page.Skills.Single().Name, "the skill");
            Equal("Project", page.Skills.Single().ScopeLabel, "its scope");
            Equal(0, shell.Opened.Count, "nothing opens on load");
            page.Skills.Single().OpenFolderCommand.Execute(null);
            Equal(@"E:\repo\.pisharp\skills\release", shell.Opened.Single(), "the skill's folder opens on a click");

            var scripts = page.ScriptTools.ToDictionary(row => row.Name);
            Check(scripts["lint"].IsProject && !scripts["lint"].IsTrusted, "an untrusted project tool");
            Equal("ok", scripts["lint"].EffectTone, "read is green");
            Equal("warn", scripts["deploy"].EffectTone, "exec is amber");
            Equal("command not found", scripts["deploy"].Error, "its error");

            Equal(16, page.AppTools.Count, "the desk tools and search_app_docs");
            Equal(8, page.AppTools.Count(tool => tool.AlwaysAsks), "eight always ask");

            page.SelectedScope = page.Scopes[0];
            await Until(() => CallsTo(host, "GET", "/v1/desk/mcp/servers").Count == 2, "a scope change reloads");
            Equal("", CallsTo(host, "GET", "/v1/desk/mcp/servers")[1].Query, "the user's servers only");
        }),

        Case("tools.add-server-stores-secrets-then-sends-refs", async () =>
        {
            var (host, services, _) = await ToolsHostAsync();
            await using var _host = host;
            var page = new ToolsPageViewModel(services, [RepoProject]);
            OverlayViewModel? shown = null;
            page.ShowDialog = dialog => shown = dialog;
            page.AddServerCommand.Execute(null);
            var editor = (McpServerEditorViewModel)shown!;
            Check(editor.CanUseProject && !editor.IsEdit, "a new server can go in the project");
            await editor.Save();
            Check(editor.Error!.Contains("name", StringComparison.Ordinal) && editor.Error.Contains("command", StringComparison.Ordinal), "name and command are required: " + editor.Error);

            editor.Name = "git hub";
            editor.Command = "npx";
            editor.ArgsText = "-y\r\n\n  @mcp/github  \n";
            editor.Cwd = "";
            editor.AddEnvCommand.Execute(null);
            editor.Env[0].Key = "GITHUB_TOKEN";
            editor.Env[0].Value = "ghp_secret";
            editor.Env[0].IsSecret = true;
            editor.AddEnvCommand.Execute(null);
            editor.Env[1].Key = "DEBUG";
            editor.Env[1].Value = "1";
            editor.AddHeaderCommand.Execute(null);
            editor.Headers[0].Key = "Ignored";
            editor.Headers[0].Value = "x";
            editor.SetScopeCommand.Execute("project");
            Equal(0, editor.Validate().Count, "valid: " + string.Join(" ", editor.Validate()));
            await editor.Save();
            Check(editor.Error is null, "saved: " + editor.Error);

            var calls = host.Calls.ToList();
            Equal(2, calls.Count, "a secret PUT, then the POST");
            Equal("PUT", calls[0].Method, "the secret first");
            Equal("/v1/desk/mcp/secrets/mcp.p-p1.git_hub.env.GITHUB_TOKEN", calls[0].Path, "the secret's key");
            Equal("""{"value":"ghp_secret"}""", calls[0].Body!.ToJsonString(), "the typed value");
            Equal("POST", calls[1].Method, "then the server");
            Equal("""{"name":"git hub","scope":"project","projectId":"p1","config":{"command":"npx","args":["-y","@mcp/github"],"env":{"GITHUB_TOKEN":"secret:mcp.p-p1.git_hub.env.GITHUB_TOKEN","DEBUG":"1"}}}""",
                calls[1].Body!.ToJsonString(), "the config refers to the secret; headers are left out of a stdio server");
            Check(page.Servers.Any(row => row.Name == "git hub"), "the new server is listed");
            Check(page.Notice!.Contains("Trust it", StringComparison.Ordinal), "a project server must be trusted: " + page.Notice);

            // An HTTP server with a secret header.
            page.AddServerCommand.Execute(null);
            var http = (McpServerEditorViewModel)shown!;
            http.Name = "linear";
            http.SetTransportCommand.Execute("http");
            http.Url = "ftp://nope";
            Check(http.Validate().Any(problem => problem.Contains("https://", StringComparison.Ordinal)), "an http URL is required");
            http.Url = "https://mcp.linear.app/mcp";
            http.AddHeaderCommand.Execute(null);
            http.Headers[0].Key = "Authorization";
            http.Headers[0].IsSecret = true;
            Check(http.Validate().Any(problem => problem.Contains("without a value", StringComparison.Ordinal)), "a new secret needs a value");
            http.Headers[0].Value = "Bearer lin_123";
            await http.Save();
            var post = CallsTo(host, "POST", "/v1/desk/mcp/servers").Last();
            Equal("""{"name":"linear","scope":"user","config":{"url":"https://mcp.linear.app/mcp","headers":{"Authorization":"secret:mcp.user.linear.header.Authorization"}}}""",
                post.Body!.ToJsonString(), "an HTTP entry with its header as a secret");
        }),

        Case("tools.edit-server-keeps-stored-and-masked-values", async () =>
        {
            var (host, services, _) = await ToolsHostAsync();
            await using var _host = host;
            var page = new ToolsPageViewModel(services, [RepoProject]);
            OverlayViewModel? shown = null;
            page.ShowDialog = dialog => shown = dialog;
            await page.LoadAsync();
            page.Servers.First(row => row.Name == "github").EditCommand.Execute(null);
            var editor = (McpServerEditorViewModel)shown!;
            Check(editor.IsEdit && !editor.CanUseProject, "an edit keeps its scope");
            Equal("-y\n@mcp/github", editor.ArgsText, "args one per line");
            var token = editor.Env.First(row => row.Key == "GITHUB_TOKEN");
            Check(token.IsSecret && token.StoredSecret == "gh" && token.ShowsStored, "a stored secret");
            var debug = editor.Env.First(row => row.Key == "DEBUG");
            Equal(McpValueRow.Masked, debug.Value, "a masked value");
            debug.IsSecret = true;
            Check(editor.Validate().Any(problem => problem.Contains("again", StringComparison.Ordinal)), "a masked value must be typed again to become a secret");
            debug.IsSecret = false;
            host.Respond = ToolRoutes;
            var before = host.Calls.Count;
            await editor.Save();
            Check(editor.Error is null, "saved: " + editor.Error);
            var calls = host.Calls.Skip(before).ToList();
            Equal(1, calls.Count, "no secret is stored when none was typed");
            Equal("PUT", calls[0].Method, "a replace");
            Equal("/v1/desk/mcp/servers/github", calls[0].Path, "the user server, no project");
            var expected = JsonNode.Parse("""{"config":{"exposure":"deferred","timeout":30,"command":"npx","args":["-y","@mcp/github"],"env":{"GITHUB_TOKEN":"secret:gh","DEBUG":"•••"}}}""");
            Check(JsonNode.DeepEquals(expected, calls[0].Body), "other fields kept, the secret ref and the masked value sent back: " + calls[0].Body!.ToJsonString());
            Equal("exposure,timeout,command,args,env", string.Join(",", calls[0].Body!["config"]!.AsObject().Select(pair => pair.Key)), "the entry's own fields first");

            page.Servers.First(row => row.Name == "github").EditCommand.Execute(null);
            var again = (McpServerEditorViewModel)shown!;
            again.Env.First(row => row.Key == "GITHUB_TOKEN").Value = "ghp_new";
            before = host.Calls.Count;
            await again.Save();
            var replaced = host.Calls.Skip(before).ToList();
            Equal("/v1/desk/mcp/secrets/gh", replaced[0].Path, "a typed value replaces the stored secret under its key");
            Check(replaced[1].Body!["config"]!["env"]!["GITHUB_TOKEN"]!.GetValue<string>() == "secret:gh", "the ref stays");
        }),

        Case("tools.policy-menu-sends-patch-bodies", async () =>
        {
            var (host, services, _) = await ToolsHostAsync();
            await using var _host = host;
            var page = new ToolsPageViewModel(services, [RepoProject]);
            await page.LoadAsync();
            var github = page.Servers.First(row => row.Name == "github");
            github.IsExpanded = true;
            await github.Tools[0].SetPolicyCommand.ExecuteAsync("deny");
            var patch = CallsTo(host, "PATCH", "/v1/desk/mcp/servers/github").Single();
            Equal("""{"toolPolicy":{"search":"deny"}}""", patch.Body!.ToJsonString(), "deny");
            var updated = page.Servers.First(row => row.Name == "github");
            Equal("Deny", updated.Tools[0].PolicyLabel, "the row shows the host's answer");
            Check(updated.IsExpanded, "the row stays open");
            await updated.Tools[1].SetPolicyCommand.ExecuteAsync("default");
            Equal("""{"toolPolicy":{"create_issue":null}}""", CallsTo(host, "PATCH", "/v1/desk/mcp/servers/github").Last().Body!.ToJsonString(), "default is null");
            Equal("Default", page.Servers.First(row => row.Name == "github").Tools[1].PolicyLabel, "back to the access mode");
        }),

        Case("tools.trust-enable-and-remove", async () =>
        {
            var (host, services, shell) = await ToolsHostAsync();
            await using var _host = host;
            var page = new ToolsPageViewModel(services, [RepoProject]);
            await page.LoadAsync();
            var zeta = page.Servers.First(row => row.Name == "zeta");
            var warning = ToolsPageViewModel.TrustWarning(zeta.Server);
            Check(warning.Contains("on this PC", StringComparison.Ordinal) && warning.Contains("node server.js --port 1", StringComparison.Ordinal), "the warning names the command: " + warning);
            shell.Confirms = false;
            await zeta.TrustCommand.ExecuteAsync(null);
            Equal(0, CallsTo(host, "PATCH", "/v1/desk/mcp/servers").Count, "declined: nothing sent");
            Equal("Trust zeta?", shell.Confirmed.Last(), "asked first");
            shell.Confirms = true;
            await zeta.TrustCommand.ExecuteAsync(null);
            var trust = CallsTo(host, "PATCH", "/v1/desk/mcp/servers/zeta").Single();
            Equal("?projectId=p1", trust.Query, "the project's server");
            Equal("""{"trusted":true}""", trust.Body!.ToJsonString(), "trusted");
            var trusted = page.Servers.First(row => row.Name == "zeta");
            Check(!trusted.NeedsTrust && trusted.CanUntrust, "now trusted");
            await trusted.UntrustCommand.ExecuteAsync(null);
            Equal("""{"trusted":false}""", CallsTo(host, "PATCH", "/v1/desk/mcp/servers/zeta").Last().Body!.ToJsonString(), "stop trusting");

            var github = page.Servers.First(row => row.Name == "github");
            github.IsEnabled = false;
            await Until(() => CallsTo(host, "PATCH", "/v1/desk/mcp/servers/github").Count == 1, "the switch sends a PATCH");
            Equal("""{"enabled":false}""", CallsTo(host, "PATCH", "/v1/desk/mcp/servers/github").Single().Body!.ToJsonString(), "enabled false");
            await Until(() => !page.Servers.First(row => row.Name == "github").IsEnabled, "the answer replaces the row");

            host.Respond = request => request.Method == "PATCH" ? (409, """{"error":{"code":"conflict","message":"Busy."}}""") : ToolRoutes(request);
            var broken = page.Servers.First(row => row.Name == "broken");
            broken.IsEnabled = false;
            await Until(() => page.Error == "Busy.", "the error shows");
            Check(broken.IsEnabled, "a failed switch flips back");
            host.Respond = ToolRoutes;

            await page.Servers.First(row => row.Name == "docs").RemoveCommand.ExecuteAsync(null);
            Equal("/v1/desk/mcp/servers/docs", CallsTo(host, "DELETE", "/v1/desk/mcp/servers").Single().Path, "removed after a confirmation");
            Check(page.Servers.All(row => row.Name != "docs"), "the row is gone");

            await page.Servers.First(row => row.Name == "github").RestartCommand.ExecuteAsync(null);
            Equal(1, CallsTo(host, "POST", "/v1/desk/mcp/servers/github/restart").Count, "restart");
            OverlayViewModel? shown = null;
            page.ShowDialog = dialog => shown = dialog;
            await page.Servers.First(row => row.Name == "github").LogsCommand.ExecuteAsync(null);
            Equal("one\ntwo", ((McpLogsViewModel)shown!).Text, "the log's lines");
            Equal("?tail=200", CallsTo(host, "GET", "/v1/desk/mcp/servers/github/logs").Single().Query, "the last 200 lines");

            var lint = page.ScriptTools.First(row => row.Name == "lint");
            shell.Confirms = false;
            lint.IsTrusted = true;
            Check(!lint.IsTrusted, "a declined trust flips back");
            Equal(0, CallsTo(host, "PATCH", "/v1/desk/script-tools").Count, "nothing sent");
            shell.Confirms = true;
            lint.IsTrusted = true;
            await Until(() => CallsTo(host, "PATCH", "/v1/desk/script-tools/lint").Count == 1, "the script tool's trust");
            Equal("""{"trusted":true}""", CallsTo(host, "PATCH", "/v1/desk/script-tools/lint").Single().Body!.ToJsonString(), "trusted");
            await Until(() => page.ScriptTools.First(row => row.Name == "lint").IsTrusted, "the host's answer");
            await page.ReloadScriptsCommand.ExecuteAsync(null);
            Equal(1, CallsTo(host, "POST", "/v1/desk/script-tools/reload").Count, "reload");
        }),

        Case("tools.oauth-sign-in-opens-the-browser-paste-and-sign-out", async () =>
        {
            var (host, services, shell) = await ToolsHostAsync();
            await using var _host = host;
            ToolsPageViewModel.SignInPoll = TimeSpan.FromMilliseconds(10);
            var signedIn = false;
            var polls = 0;
            var pasted = false;
            JsonObject Linear() => new()
            {
                ["name"] = "linear", ["scope"] = "user", ["transport"] = "http", ["url"] = "https://mcp.linear.app/mcp", ["enabled"] = true, ["trusted"] = true,
                ["state"] = signedIn ? "connected" : "needs-auth", ["auth"] = "oauth", ["signedIn"] = signedIn, ["tools"] = new JsonArray(),
                ["config"] = new JsonObject { ["url"] = "https://mcp.linear.app/mcp" },
            };
            // The third poll finds the browser done; in the paste phase, only the paste finishes it.
            string Poll()
            {
                if (!pasted && ++polls < 3) return """{"id":"si_1","name":"linear","state":"pending","url":"https://linear.app/oauth/authorize?x=1"}""";
                signedIn = true;
                return """{"id":"si_1","name":"linear","state":"done"}""";
            }
            string SignOut()
            {
                signedIn = false;
                return Linear().ToJsonString();
            }
            host.Respond = request => (request.Method, request.Path) switch
            {
                ("GET", "/v1/desk/mcp/servers") => (200, new JsonArray(Linear()).ToJsonString()),
                ("POST", "/v1/desk/mcp/servers/linear/sign-in") => (200, """{"id":"si_1","name":"linear","state":"pending","url":"https://linear.app/oauth/authorize?x=1"}"""),
                ("GET", "/v1/desk/mcp/sign-ins/si_1") => (200, Poll()),
                ("POST", "/v1/desk/mcp/sign-ins/si_1/redirect") => (200, """{"id":"si_1","name":"linear","state":"done"}"""),
                ("POST", "/v1/desk/mcp/servers/linear/sign-out") => (200, SignOut()),
                _ => ToolRoutes(request),
            };
            var page = new ToolsPageViewModel(services, [RepoProject]);
            await page.LoadAsync();
            var row = page.Servers.Single(server => server.Name == "linear");
            Check(row.UsesOAuth && row.CanSignIn && !row.CanSignOut, "an OAuth server that isn't signed in offers Sign in");
            Equal("Needs sign-in", row.StateText, "the state");
            await row.SignInCommand.ExecuteAsync(null);
            Equal("https://linear.app/oauth/authorize?x=1", shell.Opened.Single(), "the authorization URL opens in the browser");
            Equal("Signed in to linear.", page.Notice, "the notice");
            var after = page.Servers.Single(server => server.Name == "linear");
            Check(after.CanSignOut && !after.CanSignIn && !after.IsSigningIn, "signed in: Sign out is offered");

            await after.SignOutCommand.ExecuteAsync(null);
            Equal(1, CallsTo(host, "POST", "/v1/desk/mcp/servers/linear/sign-out").Count, "sign out after a confirmation");
            Check(page.Servers.Single(server => server.Name == "linear").CanSignIn, "signed out");

            // The pasted redirect URL: the sign-in waits until the clipboard's address is posted.
            polls = int.MinValue;
            var running = page.Servers.Single(server => server.Name == "linear").SignInCommand.ExecuteAsync(null);
            await Until(() => page.Servers.Single(server => server.Name == "linear").IsSigningIn, "the row shows the running sign-in");
            var signing = page.Servers.Single(server => server.Name == "linear");
            Check(!signing.CanSignIn, "no second Sign in while one runs");
            shell.Clipboard = "not a url";
            await signing.PasteRedirectCommand.ExecuteAsync(null);
            Equal(0, CallsTo(host, "POST", "/v1/desk/mcp/sign-ins/si_1/redirect").Count, "a clipboard without a URL sends nothing");
            Check(page.Error?.Contains("address bar", StringComparison.Ordinal) == true, "the error says what to copy: " + page.Error);
            shell.Clipboard = " http://127.0.0.1:5123/callback?code=c&state=s ";
            await signing.PasteRedirectCommand.ExecuteAsync(null);
            Equal("http://127.0.0.1:5123/callback?code=c&state=s", (string?)CallsTo(host, "POST", "/v1/desk/mcp/sign-ins/si_1/redirect").Single().Body!["url"],
                "the trimmed redirect URL");
            pasted = true;
            await running.WaitAsync(TimeSpan.FromSeconds(10));
            Check(page.Servers.Single(server => server.Name == "linear").CanSignOut, "signed in after the paste");
        }),

        Case("tools.import-sends-the-checked-servers", async () =>
        {
            var (host, services, _) = await ToolsHostAsync();
            await using var _host = host;
            var page = new ToolsPageViewModel(services, [RepoProject]);
            OverlayViewModel? shown = null;
            page.ShowDialog = dialog => shown = dialog;
            await page.ImportServersCommand.ExecuteAsync(null);
            var import = (McpImportViewModel)shown!;
            Equal("?projectId=p1", CallsTo(host, "GET", "/v1/desk/mcp/import").Single().Query, "the project's files too");
            Equal("Claude Code,Cursor", string.Join(",", import.Groups.Select(group => group.Label)), "files with servers only");
            var github = import.Groups[0].Servers[0];
            Check(github.Exists && !github.IsSelected, "an existing name starts unchecked");
            Check(github.ExistsText.Contains("already exists", StringComparison.Ordinal), "with a warning");
            Check(import.Groups[0].Servers[1].IsSelected && import.Groups[1].Servers[0].IsSelected, "new names start checked");
            import.Groups[1].Servers[0].IsSelected = false;
            import.SetScopeCommand.Execute("project");
            await import.Import();
            var posts = CallsTo(host, "POST", "/v1/desk/mcp/import");
            Equal(1, posts.Count, "one file with checked servers");
            Equal("""{"source":"claude-code","path":"C:\\Users\\me\\.claude.json","names":["linear"],"scope":"project","projectId":"p1"}""",
                posts[0].Body!.ToJsonString(), "the checked server into the project");
            Check(page.Servers.Any(row => row.Name == "linear"), "the imported server is listed");
            Check(page.Notice!.Contains("secret", StringComparison.Ordinal), "the app offers to move values into secrets: " + page.Notice);

            await page.ImportServersCommand.ExecuteAsync(null);
            var none = (McpImportViewModel)shown!;
            foreach (var row in none.Groups.SelectMany(group => group.Servers)) row.IsSelected = false;
            await none.Import();
            Equal("Check the servers to import.", none.Error, "nothing checked");
        }),

        Case("tools.thread-chip-defaults-and-own-list", async () =>
        {
            var (host, services, _) = await ToolsHostAsync();
            await using var _host = host;
            var chip = new ThreadToolsViewModel(services, "s-1", "p1");
            Equal("Tools", chip.Label, "before loading");
            chip.IsOpen = true;
            await Until(() => chip.Loaded, "opening the popup loads");
            Equal("?projectId=p1", CallsTo(host, "GET", "/v1/desk/mcp/servers").Single().Query, "the thread's project");
            Equal(1, CallsTo(host, "GET", "/v1/desk/threads/s-1/mcp-servers").Count, "the thread's choice");
            Check(chip.UsesDefaults, "null is the default set");
            Equal("broken,github", string.Join(",", chip.Checked()), "every enabled, trusted server");
            var rows = chip.Servers.ToDictionary(row => row.Name);
            Check(!rows["zeta"].IsAvailable && rows["zeta"].Note == "not trusted", "an untrusted server can't be picked");
            Check(!rows["docs"].IsAvailable && rows["docs"].Note == "off", "an off server can't be picked");
            Equal("Tools · 2", chip.Label, "the count");

            rows["broken"].IsChecked = false;
            await Until(() => CallsTo(host, "PUT", "/v1/desk/threads/s-1/mcp-servers").Count == 1, "a change saves");
            Equal("""{"servers":["github"]}""", CallsTo(host, "PUT", "/v1/desk/threads/s-1/mcp-servers").Single().Body!.ToJsonString(), "an explicit list");
            await Until(() => !chip.UsesDefaults, "the thread's own choice");
            Equal("Tools · 1", chip.Label, "one server");

            await chip.UseDefaults();
            Equal("""{"servers":null}""", CallsTo(host, "PUT", "/v1/desk/threads/s-1/mcp-servers").Last().Body!.ToJsonString(), "null for the defaults");
            Check(chip.UsesDefaults, "defaults again");
            Equal("broken,github", string.Join(",", chip.Checked()), "the default set is checked again");
            Equal(2, CallsTo(host, "PUT", "/v1/desk/threads/s-1/mcp-servers").Count, "Use defaults saves once, not once per box");

            chip.Show(DeskJson.Read<List<McpServerInfo>>(JsonNode.Parse(ServersJson))!, ["docs"]);
            Check(!chip.UsesDefaults, "an explicit list");
            Equal("docs", string.Join(",", chip.Checked()), "only the thread's own names, even an off one");
        }),

        Case("tools.outside-clients-switch-and-masked-snippets", async () =>
        {
            var (host, services, shell) = await ToolsHostAsync();
            await using var _host = host;
            var page = new ToolsPageViewModel(services, []);
            await page.LoadAsync();
            Check(!page.AllowOutsideChanges, "off by default");
            Equal(0, CallsTo(host, "PUT", "/v1/desk/settings/outside-clients").Count, "loading sends nothing");
            Check(!page.ClaudeCodeText.Contains(FakeHost.Token, StringComparison.Ordinal) && page.ClaudeCodeText.Contains("Bearer ••••••••", StringComparison.Ordinal),
                "the command is masked: " + page.ClaudeCodeText);
            Check(!page.JsonText.Contains(FakeHost.Token, StringComparison.Ordinal), "the JSON is masked");
            page.ToggleRevealCommand.Execute(null);
            Check(page.ClaudeCodeText.Contains(FakeHost.Token, StringComparison.Ordinal), "revealed");
            page.ToggleRevealCommand.Execute(null);
            page.CopyClaudeCodeCommand.Execute(null);
            page.CopyJsonCommand.Execute(null);
            Check(shell.Copied.Count == 2 && shell.Copied.All(text => text.Contains(FakeHost.Token, StringComparison.Ordinal)), "copies hold the token");

            shell.Confirms = false;
            page.AllowOutsideChanges = true;
            await Until(() => !page.AllowOutsideChanges, "declined: the switch flips back");
            Equal(0, CallsTo(host, "PUT", "/v1/desk/settings/outside-clients").Count, "nothing sent");
            shell.Confirms = true;
            page.AllowOutsideChanges = true;
            await Until(() => CallsTo(host, "PUT", "/v1/desk/settings/outside-clients").Count == 1, "turning it on");
            Equal("""{"allowChanges":true}""", CallsTo(host, "PUT", "/v1/desk/settings/outside-clients").Single().Body!.ToJsonString(), "the body");
            var asked = shell.Confirmed.Count;
            page.AllowOutsideChanges = false;
            await Until(() => CallsTo(host, "PUT", "/v1/desk/settings/outside-clients").Count == 2, "turning it off");
            Equal(asked, shell.Confirmed.Count, "turning it off doesn't ask");
            Equal("""{"allowChanges":false}""", CallsTo(host, "PUT", "/v1/desk/settings/outside-clients").Last().Body!.ToJsonString(), "off");
        }),

        Case("tools.always-asks-label-on-approvals", async () =>
        {
            await using var host = await FakeHost.StartAsync();
            var services = await host.ServicesAsync();
            var thread = new ThreadViewModel(services, new DeskThread { SessionId = "s-1", AgentId = 1 }, null, new DeskModelCatalog());
            DeskApproval Make(string tool, string kind = "thread") => new() { Id = "s-1." + tool, SessionId = "s-1", Tool = tool, Arguments = new JsonObject(), Source = new ApprovalSource { Kind = kind } };
            foreach (var tool in DeskToolCatalog.AlwaysAsk)
                Check(new ApprovalRow(Make(tool), thread).IsAlwaysAsk, tool + " always asks in the thread");
            Check(!new ApprovalRow(Make("bash"), thread).IsAlwaysAsk, "bash does not");
            Check(!new ApprovalRow(Make("desk_status"), thread).IsAlwaysAsk, "a read tool does not");
            var navigation = new FakeNavigation();
            Check(new InboxApprovalViewModel(services, navigation, Make("desk_run_task", "task-run"), null, null, DateTimeOffset.Now).IsAlwaysAsk, "and in the Inbox");
            Check(!new InboxApprovalViewModel(services, navigation, Make("github__search"), null, null, DateTimeOffset.Now).IsAlwaysAsk, "an MCP tool does not");
            Equal(8, DeskToolCatalog.AlwaysAsk.Count, "section 5.1's eight tools");
        }),

        Case("tools.desk-events-refetch", async () =>
        {
            var (host, services, _) = await ToolsHostAsync();
            await using var _host = host;
            var main = new MainViewModel(services);
            main.Navigate("settings");
            var settings = (SettingsViewModel)main.CurrentPage;
            main.Handle(new DeskEvent("mcp", new JsonObject()));
            main.Handle(new DeskEvent("tools", null));
            await Task.Delay(100);
            Equal(0, CallsTo(host, "GET", "/v1/desk/mcp/servers").Count, "nothing is fetched before the page is shown");
            settings.Section = SettingsViewModel.ToolsAndMcp;
            await Until(() => settings.ToolsPage.Loaded, "showing the section loads it");
            Equal(1, CallsTo(host, "GET", "/v1/desk/mcp/servers").Count, "one load");
            main.Handle(new DeskEvent("mcp", new JsonObject { ["name"] = "github" }));
            await Until(() => CallsTo(host, "GET", "/v1/desk/mcp/servers").Count == 2, "an mcp event re-reads the servers");
            main.Handle(new DeskEvent("mcp", new JsonObject { ["name"] = "x", ["projectId"] = "other" }));
            main.Handle(new DeskEvent("tools", null));
            await Until(() => CallsTo(host, "GET", "/v1/desk/skills").Count == 2 && CallsTo(host, "GET", "/v1/desk/script-tools").Count == 2, "a tools event re-reads skills and scripts");
            Equal(2, CallsTo(host, "GET", "/v1/desk/mcp/servers").Count, "another project's change is skipped");
        }),

        Case("tools.views-load-their-xaml", () => OnSta(() =>
        {
            // Builds the views without a window: StaticResource keys, templates and bindings' paths are checked by WPF's loader.
            var bindings = new BindingErrors();
            System.Diagnostics.PresentationTraceSources.Refresh();
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Add(bindings);
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Switch.Level = System.Diagnostics.SourceLevels.Error;
            var app = System.Windows.Application.Current ?? new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            foreach (var source in new[] { "PiSharp.Desktop;component/Themes/Dark.xaml", "PiSharp.Desktop.Panels;component/Themes/PanelBrushes.xaml", "PiSharp.Desktop;component/Themes/Styles.xaml", "PiSharp.Desktop;component/Views/Templates.xaml" })
                app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/" + source) });
            var services = new AppServices { Host = new HostConnection(new HostConnectionOptions { DataDirectory = Temp("views") }), Ui = new InlineDispatcher() };
            var page = new ToolsPageViewModel(services, [RepoProject]);
            var servers = DeskJson.Read<List<McpServerInfo>>(JsonNode.Parse(ServersJson))!;
            foreach (var server in servers) page.Replace(server);
            page.Servers[1].IsExpanded = true;
            foreach (var tab in new[] { "mcp", "skills", "scripts", "app" })
            {
                page.Tab = tab;
                var view = new PiSharp.Desktop.Views.Tools.ToolsSettingsView { DataContext = page };
                Layout(view);
                if (tab == "mcp") Equal(4, Descendants<System.Windows.Shapes.Ellipse>(view).Count(dot => dot.IsVisible || dot.Tag is string), "a state dot per server row");
                if (tab == "app") Check(Descendants<System.Windows.Controls.TextBlock>(view).Any(text => text.Text == "desk_create_task"), "the app tools are drawn");
            }
            var editor = new McpServerEditorViewModel(services, page, servers[1], null, null);
            Layout(new PiSharp.Desktop.Views.Tools.McpServerDialog { DataContext = editor });
            Layout(new PiSharp.Desktop.Views.Tools.McpImportDialog { DataContext = new McpImportViewModel(services, page, "p1", "repo") });
            Layout(new PiSharp.Desktop.Views.Tools.McpLogsDialog { DataContext = new McpLogsViewModel(services, "github", null) });
            Layout(new PiSharp.Desktop.Views.SettingsView { DataContext = new SettingsViewModel(services, new DeskModelCatalog(), _ => { }, [RepoProject]) { Section = SettingsViewModel.ToolsAndMcp } });
            Check(bindings.Lines.Count == 0, "no binding errors: " + string.Join(" | ", bindings.Lines));

            // The thread header's Tools chip and the approval cards' "Always asks" label.
            var thread = new ThreadViewModel(services, new DeskThread { SessionId = "s-1", AgentId = 1, ProjectId = "p1" }, RepoProject, new DeskModelCatalog());
            thread.Tools.Show(servers, null);
            thread.UpdateApprovals([new DeskApproval { Id = "s-1.1", SessionId = "s-1", Tool = "desk_create_task", Arguments = new JsonObject() }]);
            var threadView = new PiSharp.Desktop.Views.ThreadView { DataContext = thread };
            Layout(threadView);
            Check(Descendants<System.Windows.Controls.TextBlock>(threadView).Any(text => text.Text == "Always asks"), "the thread's approval card says Always asks");
            var navigation = new FakeNavigation { Approvals = [new DeskApproval { Id = "s-1.2", SessionId = "s-1", Tool = "desk_run_task", Arguments = new JsonObject() }] };
            var inbox = new InboxViewModel(services, navigation);
            inbox.Refresh();
            var inboxView = new PiSharp.Desktop.Views.Tasks.InboxView { DataContext = inbox };
            Layout(inboxView);
            Check(Descendants<System.Windows.Controls.TextBlock>(inboxView).Any(text => text.Text == "Always asks"), "the Inbox says Always asks");
            var mine = bindings.Lines.Where(line => line.Contains("Tools", StringComparison.Ordinal) || line.Contains("AlwaysAsk", StringComparison.Ordinal)).ToList();
            Check(mine.Count == 0, "no binding errors in the chip or the labels: " + string.Join(" | ", mine));
            bindings.Lines.Clear();
            var probe = new System.Windows.Controls.TextBlock { DataContext = page };
            probe.SetBinding(System.Windows.Controls.TextBlock.TextProperty, "NoSuchProperty");
            Layout(probe);
            System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Remove(bindings);
            Check(bindings.Lines.Any(line => line.Contains("NoSuchProperty", StringComparison.Ordinal)), "the listener sees binding errors");
        })),
    ];

    private static IEnumerable<T> Descendants<T>(System.Windows.DependencyObject root) where T : System.Windows.DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    /// <summary>Collects WPF binding errors (a path that names no property).</summary>
    private sealed class BindingErrors : System.Diagnostics.TraceListener
    {
        private readonly System.Text.StringBuilder line = new();
        public List<string> Lines { get; } = [];
        public override void Write(string? message) => line.Append(message);
        public override void WriteLine(string? message)
        {
            line.Append(message);
            Lines.Add(line.ToString());
            line.Clear();
        }
    }

    private static void Layout(System.Windows.FrameworkElement element)
    {
        element.Measure(new System.Windows.Size(1200, 900));
        element.Arrange(new System.Windows.Rect(0, 0, 1200, 900));
        element.UpdateLayout();
    }

    private static Task OnSta(Action work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                work();
                done.SetResult();
            }
            catch (Exception failure) { done.SetException(failure); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task;
    }
}
