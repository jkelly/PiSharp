using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// Decision 0020 (docs/desktop-host-api.md, section 5.2): the app's own tools on faux models. The desk-context section of a thread and of a
// chained task run (read back from the session's system entries), each desk read tool and search_app_docs' ranking (through the host's MCP
// endpoint, which runs the same tools), a read tool in an Ask thread that never asks, a tool that changes the app in an auto thread that
// waits for approval and runs after "allow once", and the MCP endpoint itself: initialize, notifications, tools/list with and without the
// outside-clients switch, tools/call, 401 without the token, 405 on GET and DELETE, and the connect snippets.
internal static partial class Program
{
    private static readonly string[] DeskReadTools =
        ["desk_status", "desk_list_projects", "desk_list_threads", "desk_read_thread", "desk_list_tasks", "desk_task_runs", "desk_list_mcp_servers", "search_app_docs"];

    private static readonly string[] DeskWriteTools =
    [
        "desk_create_task", "desk_update_task", "desk_run_task", "desk_pause_task", "desk_start_thread", "desk_add_mcp_server", "desk_update_mcp_server",
        "desk_remove_mcp_server",
    ];

    private static IEnumerable<(string, Func<Task>)> SelfCases()
    {
        yield return Case("self.section-thread", async () =>
        {
            await using var app = await HostApp.StartAsync("self-section");
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!, ["model"] = Echo.DeepClone(), ["name"] = "Context thread", ["accessMode"] = "allowList",
            })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "hello section", ["requestId"] = "section-1", ["waitMs"] = 20000,
            });
            var section = await SectionAsync(app, sessionId, 1);
            var version = (string)(await app.Expect(200, HttpMethod.Get, "/v1/desk/status"))["version"]!;
            Check(section.Contains($"PiSharp Desktop {version}.", StringComparison.Ordinal), "the version: " + section);
            Check(section.Contains("on the user's Windows PC, through its per-user host process", StringComparison.Ordinal), "where it runs: " + section);
            Check(section.Contains($"Project: {(string)project["name"]!} ({(string)project["path"]!})", StringComparison.Ordinal), "the project: " + section);
            Check(section.Contains("Thread: Context thread", StringComparison.Ordinal), "the thread's name: " + section);
            Check(section.Contains("Access mode: allowList (this thread's own)", StringComparison.Ordinal), "the access mode: " + section);
            Check(section.Contains($"Workspace: in-place ({(string)thread["cwd"]!})", StringComparison.Ordinal), "the workspace: " + section);
            Check(section.Contains("desk_* tools", StringComparison.Ordinal) && section.Contains("search_app_docs", StringComparison.Ordinal), "the tools line: " + section);
            Check(!section.Contains("Task run:", StringComparison.Ordinal), "no task run in a thread");
            Check(!section.Contains(app.Token, StringComparison.Ordinal), "no token in the section");
        });

        yield return Case("self.section-task-run", async () =>
        {
            await using var app = await HostApp.StartAsync("self-section-task");
            var project = await app.ProjectAsync();
            var first = await NewTaskAsync(app, project, "First", "alpha");
            var second = await NewTaskAsync(app, project, "Second", "beta", extra: new JsonObject
            {
                ["chain"] = new JsonObject { ["afterTaskId"] = (string)first["id"]!, ["on"] = "success" },
                ["approvals"] = new JsonObject { ["mode"] = "auto-allow", ["allow"] = new JsonArray() },
            });
            var runA = (await app.Expect(200, HttpMethod.Post, $"/v1/tasks/{(string)first["id"]!}/run")).AsObject();
            var doneA = await RunEndsAsync(app, (string)runA["id"]!);
            Equal("succeeded", (string)doneA["status"]!, "A succeeded");
            var sectionA = await SectionAsync(app, (string)doneA["sessionId"]!, (long)doneA["agentId"]!);
            Check(sectionA.Contains($"Task run: run {(string)runA["id"]!} of the Agent Task \"First\" ({(string)first["id"]!}), fired by manual.", StringComparison.Ordinal),
                "A's run: " + sectionA);
            Check(sectionA.Contains("Access mode: ask (the Agent Task's approval policy, while this run is active)", StringComparison.Ordinal), "A's policy: " + sectionA);
            Check(sectionA.Contains($"Project: {(string)project["name"]!}", StringComparison.Ordinal), "A's project: " + sectionA);
            JsonObject? runB = null;
            await WaitUntilAsync(async () =>
            {
                runB = (await app.Expect(200, HttpMethod.Get, $"/v1/tasks/{(string)second["id"]!}/runs")).AsArray().FirstOrDefault()?.AsObject();
                return runB is not null && (string)runB["status"]! is "succeeded" or "failed";
            }, "B runs after A", TimeSpan.FromSeconds(30));
            var sectionB = await SectionAsync(app, (string)runB!["sessionId"]!, (long)runB["agentId"]!);
            Check(sectionB.Contains($"Task run: run {(string)runB["id"]!} of the Agent Task \"Second\" ({(string)second["id"]!}), fired by chain.", StringComparison.Ordinal),
                "B's run: " + sectionB);
            Check(sectionB.Contains($"Previous run: {(string)runA["id"]!} of \"First\", succeeded. Its summary: Echo: alpha", StringComparison.Ordinal),
                "B sees A's run: " + sectionB);
            Check(sectionB.Contains("Access mode: auto-allow (the Agent Task's approval policy", StringComparison.Ordinal), "B's policy: " + sectionB);
        });

        yield return Case("self.read-tools", async () =>
        {
            await using var app = await HostApp.StartAsync("self-read");
            var project = await app.ProjectAsync();
            var other = await app.ProjectAsync();
            var projectId = (string)project["id"]!;
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = projectId, ["model"] = Echo.DeepClone() })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "hello desk", ["requestId"] = "read-1", ["waitMs"] = 20000,
            });
            await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = (string)other["id"]!, ["model"] = Echo.DeepClone() });
            var task = await NewTaskAsync(app, project, "Listed", "listed");
            var run = (await app.Expect(200, HttpMethod.Post, $"/v1/tasks/{(string)task["id"]!}/run")).AsObject();
            await RunEndsAsync(app, (string)run["id"]!);

            var status = (await CallToolAsync(app, "desk_status", [])).AsObject();
            Equal((string)(await app.Expect(200, HttpMethod.Get, "/v1/desk/status"))["version"]!, (string)status["version"]!, "desk_status version");
            Check(status["tasksPaused"] is not null && status["approvalsWaiting"] is not null, "desk_status fields: " + status.ToJsonString());

            var projects = (await CallToolAsync(app, "desk_list_projects", [])).AsArray();
            Equal(2, projects.Count, "desk_list_projects");
            Check(projects.Any(item => (string)item!["id"]! == projectId && (string)item["path"]! == (string)project["path"]!), "the project is listed");

            var mine = (await CallToolAsync(app, "desk_list_threads", new JsonObject { ["projectId"] = projectId })).AsArray();
            Check(mine.Count >= 2 && mine.All(item => (string?)item!["projectId"] == projectId), "desk_list_threads by project: " + mine.ToJsonString());
            Check(mine.Any(item => (string)item!["sessionId"]! == sessionId), "the thread is listed");
            Equal(1, (await CallToolAsync(app, "desk_list_threads", new JsonObject { ["limit"] = 1 })).AsArray().Count, "desk_list_threads limit");

            var read = (await CallToolAsync(app, "desk_read_thread", new JsonObject { ["sessionId"] = sessionId })).AsObject();
            Equal(sessionId, (string)read["thread"]!["sessionId"]!, "desk_read_thread thread");
            var messages = read["messages"]!.AsArray();
            Check(messages.Any(item => (string)item!["role"]! == "user" && (string)item["text"]! == "hello desk"), "the user message: " + messages.ToJsonString());
            Check(messages.Any(item => (string)item!["role"]! == "assistant" && (string)item["text"]! == "Echo: hello desk"), "the answer: " + messages.ToJsonString());
            var lastOne = (await CallToolAsync(app, "desk_read_thread", new JsonObject { ["sessionId"] = sessionId, ["last"] = 1 }))["messages"]!.AsArray();
            Equal(1, lastOne.Count, "desk_read_thread last");
            Equal("Echo: hello desk", (string)lastOne[0]!["text"]!, "the last message");
            var missing = await CallAsync(app, "tools/call", new JsonObject { ["name"] = "desk_read_thread", ["arguments"] = new JsonObject { ["sessionId"] = "nope" } });
            Equal(true, (bool)missing["result"]!["isError"]!, "an unknown thread is a tool error");

            var tasks = (await CallToolAsync(app, "desk_list_tasks", [])).AsArray();
            Check(tasks.Any(item => (string)item!["id"]! == (string)task["id"]!), "desk_list_tasks: " + tasks.ToJsonString());
            var runs = (await CallToolAsync(app, "desk_task_runs", new JsonObject { ["taskId"] = (string)task["id"]! })).AsArray();
            Equal((string)run["id"]!, (string)runs.Single()!["id"]!, "desk_task_runs");
            var noTask = await CallAsync(app, "tools/call", new JsonObject { ["name"] = "desk_task_runs", ["arguments"] = new JsonObject { ["taskId"] = "t_000000000000" } });
            Equal(true, (bool)noTask["result"]!["isError"]!, "runs of an unknown task are a tool error");

            // Without the MCP area the tool answers its "unavailable" error; with it, a list.
            var servers = await CallAsync(app, "tools/call", new JsonObject { ["name"] = "desk_list_mcp_servers", ["arguments"] = new JsonObject() });
            var text = (string)servers["result"]!["content"]![0]!["text"]!;
            Check((bool)servers["result"]!["isError"]! ? text.Contains("not part of this host", StringComparison.Ordinal) : text.StartsWith('['),
                "desk_list_mcp_servers: " + text);
        });

        yield return Case("self.search-app-docs", async () =>
        {
            await using var app = await HostApp.StartAsync("self-docs");
            var found = (await CallToolAsync(app, "search_app_docs", new JsonObject { ["query"] = "Connecting Claude Code" })).AsArray();
            Check(found.Count is > 0 and <= 5, "at most five sections: " + found.Count);
            Equal("desktop-tools.md", (string)found[0]!["doc"]!, "the best section's doc");
            Equal("Connecting Claude Code or another agent", (string)found[0]!["heading"]!, "the heading match ranks first");
            // The order follows the score: whole-word matches in the text count 1, in the heading 2.
            var words = new[] { "connecting", "claude", "code" };
            var scores = found.Select(item => Score((string)item!["heading"]!, (string)item["text"]!, words)).ToList();
            Check(scores.Zip(scores.Skip(1)).All(pair => pair.First >= pair.Second), "ranked by score: " + string.Join(", ", scores));
            Equal(2, (await CallToolAsync(app, "search_app_docs", new JsonObject { ["query"] = "approval", ["limit"] = 2 })).AsArray().Count, "limit");
            Equal(0, (await CallToolAsync(app, "search_app_docs", new JsonObject { ["query"] = "zzqxv" })).AsArray().Count, "nothing matches");
            var tasks = (await CallToolAsync(app, "search_app_docs", new JsonObject { ["query"] = "AgentTaskRun" })).AsArray();
            Check(tasks.Any(item => (string)item!["doc"]! == "desktop-host-api.md" && (string)item["heading"]! == "AgentTaskRun"), "the host API is searched: " + tasks.ToJsonString());
        });

        yield return Case("self.read-tool-never-asks", async () =>
        {
            await using var app = await HostApp.StartAsync("self-read-ask");
            var project = await app.ProjectAsync();
            // Settings › Tools asks by default, and so does a thread of its own in Ask mode: a desk read tool still runs without asking.
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!, ["model"] = Echo.DeepClone(), ["accessMode"] = "ask",
            })).AsObject();
            var sent = (await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{(string)thread["sessionId"]!}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: desk_list_projects {}", ["requestId"] = "never-asks", ["waitMs"] = 20000,
            })).AsObject();
            Check(sent.ToJsonString().Contains("Tool finished: desk_list_projects", StringComparison.Ordinal), "the read tool ran: " + sent.ToJsonString());
            Check(sent.ToJsonString().Contains((string)project["id"]!, StringComparison.Ordinal), "its result: " + sent.ToJsonString());
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "no approval");
        });

        yield return Case("self.write-tool-always-asks", async () =>
        {
            await using var app = await HostApp.StartAsync("self-write-auto");
            var project = await app.ProjectAsync();
            var task = await NewTaskAsync(app, project, "To pause", "pause me");
            var taskId = (string)task["id"]!;
            // Settings › Tools' allow-list names the tool, and the thread asks nothing: the tool still asks.
            var tools = (await app.Expect(200, HttpMethod.Get, "/v1/desk/settings/tools")).AsObject();
            tools["allowList"] = new JsonArray(new JsonObject { ["tool"] = "desk_pause_task" });
            await app.Expect(200, HttpMethod.Put, "/v1/desk/settings/tools", tools);
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!, ["model"] = Echo.DeepClone(), ["accessMode"] = "auto",
            })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            await app.Expect(202, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: desk_pause_task {\"taskId\":\"" + taskId + "\",\"paused\":true}", ["requestId"] = "pause-1",
            });
            JsonObject? approval = null;
            await WaitUntilAsync(async () =>
            {
                approval = (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().FirstOrDefault()?.AsObject();
                return approval is not null;
            }, "the change waits for approval in an auto thread");
            Equal("desk_pause_task", (string)approval!["tool"]!, "the tool");
            Equal(sessionId, (string)approval["sessionId"]!, "the thread");
            Equal(true, (bool)(await app.Expect(200, HttpMethod.Get, "/v1/tasks/" + taskId))["enabled"]!, "nothing changed before the answer");
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)approval["id"]!, new JsonObject { ["choice"] = "allow-once" })).Status, "allow once");
            await WaitUntilAsync(async () => (bool)(await app.Expect(200, HttpMethod.Get, "/v1/tasks/" + taskId))["enabled"]! == false, "the task is paused");
            await WaitUntilAsync(async () => (await app.Get($"/v1/sessions/{sessionId}/agents/1/transcript")).Text.Contains("Tool finished: desk_pause_task", StringComparison.Ordinal),
                "the model gets the result");

            // A second call of the same tool in the same thread asks again: allow-once covers one call only.
            await app.Expect(202, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: desk_pause_task {\"taskId\":\"" + taskId + "\",\"paused\":false}", ["requestId"] = "pause-2",
            });
            JsonObject? second = null;
            await WaitUntilAsync(async () =>
            {
                second = (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().FirstOrDefault()?.AsObject();
                return second is not null;
            }, "the second call waits for approval too");
            Check((string)second!["id"]! != (string)approval["id"]!, "a new approval");
            Equal(false, (bool)(await app.Expect(200, HttpMethod.Get, "/v1/tasks/" + taskId))["enabled"]!, "still paused before the second answer");
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)second["id"]!, new JsonObject { ["choice"] = "allow-once" })).Status, "allow once again");
            await WaitUntilAsync(async () => (bool)(await app.Expect(200, HttpMethod.Get, "/v1/tasks/" + taskId))["enabled"]!, "the task is resumed");
        });

        yield return Case("self.mcp-endpoint", async () =>
        {
            await using var app = await HostApp.StartAsync("self-mcp");
            var project = await app.ProjectAsync();
            var task = await NewTaskAsync(app, project, "Outside", "outside");
            var taskId = (string)task["id"]!;

            var init = await CallAsync(app, "initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "tests", ["version"] = "1" },
            });
            Equal("2025-06-18", (string)init["result"]!["protocolVersion"]!, "protocol");
            Equal("pisharp-desktop", (string)init["result"]!["serverInfo"]!["name"]!, "server name");
            Check(init["result"]!["capabilities"]!["tools"] is JsonObject, "tools capability");
            var notified = await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp", new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
            Equal(202, notified.Status, "a notification is accepted");
            Equal(0, (await CallAsync(app, "ping", [])).AsObject()["result"]!.AsObject().Count, "ping");
            Equal(-32601, (int)(await CallAsync(app, "nope/nope", []))["error"]!["code"]!, "an unknown method");
            using (var broken = await app.Http.PostAsync(new Uri(app.Base, "/v1/desk/mcp"), new StringContent("{not json", System.Text.Encoding.UTF8, "application/json")))
                Equal(-32700, (int)JsonNode.Parse(await broken.Content.ReadAsStringAsync())!["error"]!["code"]!, "not JSON");
            Equal(-32600, (int)(await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp", new JsonArray(1)))
                .Body!["error"]!["code"]!, "not one request object");

            // Off by default: only the read tools.
            Equal(false, (bool)(await app.Expect(200, HttpMethod.Get, "/v1/desk/settings/outside-clients"))["allowChanges"]!, "the switch is off by default");
            var listed = await ToolNamesAsync(app);
            Check(DeskReadTools.All(listed.Contains), "the read tools: " + string.Join(", ", listed));
            Check(!DeskWriteTools.Any(listed.Contains), "no write tools while off: " + string.Join(", ", listed));
            var refused = await CallAsync(app, "tools/call", new JsonObject { ["name"] = "desk_pause_task", ["arguments"] = new JsonObject { ["taskId"] = taskId, ["paused"] = true } });
            Equal(true, (bool)refused["result"]!["isError"]!, "a write while off is refused");
            Equal(true, (bool)(await app.Expect(200, HttpMethod.Get, "/v1/tasks/" + taskId))["enabled"]!, "nothing changed");
            Equal(-32602, (int)(await CallAsync(app, "tools/call", new JsonObject { ["name"] = "desk_nothing" }))["error"]!["code"]!, "an unknown tool");

            Equal(400, (await app.SendAsync(HttpMethod.Put, "/v1/desk/settings/outside-clients", new JsonObject { ["allowChanges"] = "yes" })).Status, "a bad switch");
            Equal(true, (bool)(await app.Expect(200, HttpMethod.Put, "/v1/desk/settings/outside-clients", new JsonObject { ["allowChanges"] = true }))["allowChanges"]!, "on");
            Check(File.ReadAllText(Path.Join(app.Data, "outside-clients.json")).Contains("true", StringComparison.Ordinal), "kept in outside-clients.json");
            listed = await ToolNamesAsync(app);
            Check(DeskWriteTools.All(listed.Contains), "the write tools while on: " + string.Join(", ", listed));
            var paused = (await CallToolAsync(app, "desk_pause_task", new JsonObject { ["taskId"] = taskId, ["paused"] = true })).AsObject();
            Equal(false, (bool)paused["enabled"]!, "the outside write ran without asking");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "no approval for an outside client");
            var created = (await CallToolAsync(app, "desk_create_task", new JsonObject
            {
                ["name"] = "Made outside", ["target"] = new JsonObject { ["kind"] = "prompt", ["prompt"] = "hi" }, ["cwd"] = (string)project["path"]!, ["model"] = Echo.DeepClone(),
            })).AsObject();
            Equal("Made outside", (string)(await app.Expect(200, HttpMethod.Get, "/v1/tasks/" + (string)created["id"]!))["name"]!, "desk_create_task");
            var bad = await CallAsync(app, "tools/call", new JsonObject { ["name"] = "desk_run_task", ["arguments"] = new JsonObject { ["taskId"] = "t_000000000000" } });
            Equal(true, (bool)bad["result"]!["isError"]!, "a desk error is a tool error");
            await app.Expect(200, HttpMethod.Put, "/v1/desk/settings/outside-clients", new JsonObject { ["allowChanges"] = false });
            Check(!DeskWriteTools.Any((await ToolNamesAsync(app)).Contains), "off again");

            // The token, and POST only.
            var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "ping" };
            Equal(401, (await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp", body, auth: false)).Status, "no token");
            Equal(401, (await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp", body, auth: false, token: "wrong")).Status, "a wrong token");
            Equal(405, (await app.SendAsync(HttpMethod.Get, "/v1/desk/mcp")).Status, "GET");
            Equal(405, (await app.SendAsync(HttpMethod.Delete, "/v1/desk/mcp")).Status, "DELETE");
            Equal(403, (await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp", body, headers: new Dictionary<string, string> { ["Origin"] = "https://example.com" })).Status,
                "a web page's origin");

            var connect = (await app.Expect(200, HttpMethod.Get, "/v1/desk/mcp/connect")).AsObject();
            var url = (string)app.Discovery["url"]! + "/v1/desk/mcp";
            Equal(url, (string)connect["url"]!, "connect url");
            Equal($"claude mcp add --transport http pisharp-desktop {url} --header \"Authorization: Bearer {app.Token}\"", (string)connect["claudeCode"]!, "the Claude Code line");
            var entry = JsonNode.Parse((string)connect["json"]!)!["mcpServers"]!["pisharp-desktop"]!;
            Equal("http", (string)entry["type"]!, "entry type");
            Equal(url, (string)entry["url"]!, "entry url");
            Equal("Bearer " + app.Token, (string)entry["headers"]!["Authorization"]!, "entry header");
        });
    }

    /// <summary>The desk-context section of an agent, read back from its system entries.</summary>
    private static async Task<string> SectionAsync(HostApp app, string sessionId, long agentId)
    {
        string? section = null;
        await WaitUntilAsync(async () =>
        {
            var entries = (await app.Expect(200, HttpMethod.Get, $"/v1/sessions/{sessionId}/agents/{agentId}/entries?scope=active"))["items"]!.AsArray();
            // Each section's text is one string of a pi.system entry; the newest one wins.
            section = entries.OfType<JsonObject>().Where(entry => (string?)entry["kind"] == "pi.system").SelectMany(entry => Strings(entry))
                .LastOrDefault(text => text.Contains("You are an agent running inside PiSharp Desktop", StringComparison.Ordinal));
            return section is not null;
        }, "the desk-context section is in the session");
        return section!;
    }

    private static IEnumerable<string> Strings(JsonNode? node) => node switch
    {
        JsonObject json => json.SelectMany(pair => Strings(pair.Value)),
        JsonArray items => items.SelectMany(Strings),
        JsonValue value when value.TryGetValue<string>(out var text) => [text],
        _ => [],
    };

    private static int requestIds;

    /// <summary>One JSON-RPC call to the host's MCP endpoint.</summary>
    private static async Task<JsonObject> CallAsync(HostApp app, string method, JsonObject parameters)
    {
        var (status, body, text) = await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp", new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = Interlocked.Increment(ref requestIds), ["method"] = method, ["params"] = parameters,
        });
        Equal(200, status, $"{method}: {text}");
        return body!.AsObject();
    }

    /// <summary>A tool's JSON answer through tools/call; a tool error fails.</summary>
    private static async Task<JsonNode> CallToolAsync(HostApp app, string name, JsonObject arguments)
    {
        var answer = await CallAsync(app, "tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments });
        var result = answer["result"] ?? throw new InvalidOperationException($"{name}: " + answer.ToJsonString());
        var text = (string)result["content"]![0]!["text"]!;
        if ((bool)result["isError"]!) throw new InvalidOperationException($"{name} failed: {text}");
        return JsonNode.Parse(text)!;
    }

    private static async Task<List<string>> ToolNamesAsync(HostApp app) =>
        [.. (await CallAsync(app, "tools/list", []))["result"]!["tools"]!.AsArray().Select(tool => (string)tool!["name"]!)];

    private static int Score(string heading, string text, IReadOnlyList<string> words)
    {
        static int Count(string where, string word) => Regex.Matches(where, @"[\p{L}\p{N}_]+").Count(match => match.Value.Equals(word, StringComparison.OrdinalIgnoreCase));
        return words.Sum(word => Count(text, word) + 2 * Count(heading, word));
    }
}
