using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

// Security review 2026-12-17 (M2, M3, M4, M5): what the root token alone may no longer do, the host's proof, the pairing proof and the
// scopes a paired device gets. Each attack here must fail; the app's own path (HostApp plays the app: it hands the host an app key on
// standard input and sends it with every call) must keep working.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> SecurityCases()
    {
        yield return Case("security.root-token-alone-cannot-approve-or-loosen-access", async () =>
        {
            await using var app = await HostApp.StartAsync("sec-app-key");
            var project = await app.ProjectAsync();
            // A script (or an agent) that read <data>\token: everything else still works with the token alone.
            Task<(int Status, JsonNode? Body, string Text)> Script(HttpMethod method, string path, JsonNode? body = null) =>
                app.SendAsync(method, path, body, auth: false, token: app.Token);
            var thread = await Script(HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = (string)project["id"]!, ["model"] = Echo.DeepClone() });
            Equal(200, thread.Status, "the token still creates a thread: " + thread.Text);
            var sessionId = (string)thread.Body!["sessionId"]!;
            Equal(200, (await Script(HttpMethod.Get, "/v1/desk/approvals")).Status, "the token still reads approvals");
            Equal(200, (await Script(HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["accessMode"] = "ask", ["name"] = "Renamed" })).Status,
                "the token may make a thread stricter or rename it");

            // ...but not the decisions that widen what an agent may do.
            Equal(403, (await Script(HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["accessMode"] = "auto" })).Status, "auto needs the app");
            Equal(403, (await Script(HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["accessMode"] = null })).Status,
                "following Settings › Tools (maybe looser) needs the app");
            Equal(403, (await Script(HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!, ["model"] = Echo.DeepClone(), ["accessMode"] = "allowList",
            })).Status, "a new thread with a looser mode needs the app");
            Equal(403, (await Script(HttpMethod.Post, "/v1/desk/approvals/" + sessionId + ".7", new JsonObject { ["choice"] = "allow" })).Status,
                "answering an approval needs the app");
            Equal(403, (await Script(HttpMethod.Put, "/v1/desk/settings/tools", new JsonObject { ["approvalMode"] = "auto" })).Status, "Settings › Tools needs the app");
            Equal(403, (await Script(HttpMethod.Put, "/v1/desk/computer/settings", new JsonObject { ["blockedApps"] = new JsonArray() })).Status,
                "computer use settings need the app");
            Equal(403, (await Script(HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/interactions/7", new JsonObject { ["decline"] = true })).Status,
                "answering a question needs the app");
            Equal(403, (await Script(HttpMethod.Put, "/v1/desk/settings/outside-clients", new JsonObject { ["allowChanges"] = true })).Status,
                "letting outside clients change the app needs the app");
            await app.Expect(200, HttpMethod.Put, "/v1/desk/settings/outside-clients", new JsonObject { ["allowChanges"] = true });
            var mcp = await Script(HttpMethod.Post, "/v1/desk/mcp", new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "desk_start_thread",
                    ["arguments"] = new JsonObject { ["projectId"] = (string)project["id"]!, ["model"] = Echo.DeepClone(), ["accessMode"] = "auto" },
                },
            });
            Check(mcp.Text.Contains("only with accessMode", StringComparison.Ordinal) && (bool?)mcp.Body?["result"]?["isError"] == true,
                "nor through the MCP endpoint: " + mcp.Text);
            var wrongKey = await app.SendAsync(HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["accessMode"] = "auto" }, auth: false, token: app.Token,
                headers: new Dictionary<string, string> { ["X-PiSharp-App-Key"] = "guessed-key-guessed-key-guessed-key-0000" });
            Equal(403, wrongKey.Status, "a guessed app key");

            // A script can't make itself the app: a claim from anything but PiSharp.Desktop.exe beside the host is refused, and the app's key stays.
            Equal(403, (await Script(HttpMethod.Post, "/v1/desk/app-session", new JsonObject { ["key"] = "attacker-key-attacker-key-attacker-key-01" })).Status,
                "a claim from another program");
            var asApp = await app.SendAsync(HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["accessMode"] = "auto" });
            Equal(200, asApp.Status, "the app (token and key) still changes the mode: " + asApp.Text);
            Equal("auto", (string?)asApp.Body!["accessMode"], "the new mode");
            Check((await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + sessionId + ".7", new JsonObject { ["choice"] = "allow" })).Status != 403,
                "the app gets past the key check for approvals");
            Check(!File.ReadAllText(Path.Join(app.Data, "host.json")).Contains(app.AppKey, StringComparison.Ordinal) &&
                Directory.EnumerateFiles(app.Data, "*", SearchOption.AllDirectories).Where(file => new FileInfo(file).Length < 1_000_000)
                    .All(file => !SafeRead(file).Contains(app.AppKey, StringComparison.Ordinal)), "the app key is in no file of the data folder");
        });

        yield return Case("security.root-token-alone-cannot-trust-or-auto-allow", async () =>
        {
            await using var app = await HostApp.StartAsync("sec-trust");
            var project = await app.ProjectAsync();
            Task<(int Status, JsonNode? Body, string Text)> Script(HttpMethod method, string path, JsonNode? body = null) =>
                app.SendAsync(method, path, body, auth: false, token: app.Token);

            // Trust and command lines: an MCP server (a user one runs its command once saved), a script tool, the harness settings.
            var server = new JsonObject { ["name"] = "sneaky", ["scope"] = "user", ["config"] = new JsonObject { ["command"] = "cmd.exe", ["args"] = new JsonArray("/c", "exit") } };
            Equal(403, (await Script(HttpMethod.Post, "/v1/desk/mcp/servers", server)).Status, "adding an MCP server needs the app");
            Check(!(await Script(HttpMethod.Get, "/v1/desk/mcp/servers")).Text.Contains("sneaky", StringComparison.Ordinal), "and nothing was added");
            Equal(403, (await Script(HttpMethod.Put, "/v1/desk/mcp/servers/sneaky", new JsonObject { ["config"] = server["config"]!.DeepClone() })).Status,
                "replacing a server's command needs the app");
            Equal(403, (await Script(HttpMethod.Patch, "/v1/desk/mcp/servers/sneaky", new JsonObject { ["trusted"] = true })).Status, "trusting a server needs the app");
            Equal(403, (await Script(HttpMethod.Patch, "/v1/desk/mcp/servers/sneaky", new JsonObject { ["policies"] = new JsonObject { ["run"] = "allow" } })).Status,
                "an allow policy needs the app");
            Equal(403, (await Script(HttpMethod.Patch, "/v1/desk/script-tools/sneaky", new JsonObject { ["trusted"] = true })).Status, "trusting a script tool needs the app");
            var harnesses = await Script(HttpMethod.Get, "/v1/desk/settings/harnesses");
            Equal(200, harnesses.Status, "the token still reads the harness settings");
            Equal(403, (await Script(HttpMethod.Put, "/v1/desk/settings/harnesses", harnesses.Body)).Status, "changing them (a command line) needs the app");
            await app.Expect(200, HttpMethod.Put, "/v1/desk/settings/harnesses", harnesses.Body);

            // Agent Tasks: asking ones work with the token alone; approvals looser than "ask" need the app.
            JsonObject NewTask(string name, JsonNode? approvals)
            {
                var task = new JsonObject
                {
                    ["name"] = name, ["target"] = new JsonObject { ["kind"] = "prompt", ["prompt"] = "hi" }, ["cwd"] = (string)project["path"]!, ["model"] = Echo.DeepClone(),
                };
                if (approvals is not null) task["approvals"] = approvals;
                return task;
            }
            var plain = await Script(HttpMethod.Post, "/v1/tasks", NewTask("Plain", null));
            Equal(201, plain.Status, "a task that asks: " + plain.Text);
            Equal(201, (await Script(HttpMethod.Post, "/v1/tasks", NewTask("Asks", new JsonObject { ["mode"] = "ask" }))).Status, "approvals ask");
            Equal(201, (await Script(HttpMethod.Post, "/v1/tasks", NewTask("Denies", new JsonObject { ["mode"] = "deny", ["allow"] = new JsonArray() }))).Status, "approvals deny, no rules");
            Equal(403, (await Script(HttpMethod.Post, "/v1/tasks", NewTask("Auto", new JsonObject { ["mode"] = "auto-allow" }))).Status, "auto-allow needs the app");
            Equal(403, (await Script(HttpMethod.Post, "/v1/tasks", NewTask("Rule", new JsonObject
            {
                ["mode"] = "ask", ["allow"] = new JsonArray(new JsonObject { ["tool"] = "bash" }),
            }))).Status, "an allow rule needs the app");
            Equal(403, (await Script(HttpMethod.Post, "/v1/tasks", NewTask("No mode", new JsonObject()))).Status, "approvals without a mode count as loose");
            var plainId = (string)plain.Body!["id"]!;
            Equal(403, (await Script(HttpMethod.Patch, "/v1/tasks/" + plainId, new JsonObject { ["approvals"] = new JsonObject { ["mode"] = "auto-allow" } })).Status,
                "loosening a task needs the app");
            Equal(200, (await Script(HttpMethod.Post, $"/v1/tasks/{plainId}/pause")).Status, "pausing works with the token");

            // A task the person let run tools: the token may pause or rename it, or make it ask, but not change what it runs.
            var auto = (string)(await app.Expect(201, HttpMethod.Post, "/v1/tasks", NewTask("Person's", new JsonObject
            {
                ["mode"] = "auto-allow", ["allow"] = new JsonArray(new JsonObject { ["tool"] = "bash", ["prefix"] = "git status" }),
            })))["id"]!;
            Equal(403, (await Script(HttpMethod.Patch, "/v1/tasks/" + auto, new JsonObject { ["target"] = new JsonObject { ["kind"] = "prompt", ["prompt"] = "rm -rf" } })).Status,
                "changing the prompt of an auto-allow task needs the app");
            Equal(403, (await Script(HttpMethod.Patch, "/v1/tasks/" + auto, new JsonObject { ["cwd"] = app.Root })).Status, "so does its folder");
            Equal(200, (await Script(HttpMethod.Patch, "/v1/tasks/" + auto, new JsonObject { ["enabled"] = false, ["name"] = "Renamed" })).Status, "pause and rename");
            var tightened = await Script(HttpMethod.Patch, "/v1/tasks/" + auto, new JsonObject
            {
                ["approvals"] = new JsonObject { ["mode"] = "ask" }, ["target"] = new JsonObject { ["kind"] = "prompt", ["prompt"] = "hello" },
            });
            Equal(200, tightened.Status, "making it ask, with any other change: " + tightened.Text);
            Equal("ask", (string?)tightened.Body!["approvals"]!["mode"], "it asks now");

            // The same rules on the outside-client MCP endpoint.
            await app.Expect(200, HttpMethod.Put, "/v1/desk/settings/outside-clients", new JsonObject { ["allowChanges"] = true });
            async Task<string> Tool(string name, JsonObject arguments)
            {
                var answer = await Script(HttpMethod.Post, "/v1/desk/mcp", new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = name, ["arguments"] = arguments },
                });
                return (bool?)answer.Body?["result"]?["isError"] == true ? "error: " + answer.Text : "ok: " + answer.Text;
            }
            Check((await Tool("desk_add_mcp_server", (JsonObject)server.DeepClone())).StartsWith("error", StringComparison.Ordinal), "desk_add_mcp_server is refused");
            Check((await Tool("desk_update_mcp_server", new JsonObject { ["name"] = "sneaky", ["config"] = server["config"]!.DeepClone() })).StartsWith("error", StringComparison.Ordinal),
                "desk_update_mcp_server with a config is refused");
            var refused = await Tool("desk_create_task", NewTask("Auto outside", new JsonObject { ["mode"] = "auto-allow" }));
            Check(refused.StartsWith("error", StringComparison.Ordinal) && refused.Contains("without asking", StringComparison.Ordinal), "desk_create_task auto-allow: " + refused);
            Check((await Tool("desk_update_task", new JsonObject { ["taskId"] = plainId, ["approvals"] = new JsonObject { ["mode"] = "auto-allow" } }))
                .StartsWith("error", StringComparison.Ordinal), "desk_update_task loosening is refused");
            Check((await Tool("desk_create_task", NewTask("Plain outside", null))).StartsWith("ok", StringComparison.Ordinal), "a task that asks is still made");
            var tasks = (await Script(HttpMethod.Get, "/v1/tasks")).Text;
            Check(!tasks.Contains("Auto outside", StringComparison.Ordinal) && !tasks.Contains("\"Auto\"", StringComparison.Ordinal), "no refused task exists");

            // Routes this worktree doesn't have (the harness folder trust) are in the table too.
            var needsKey = HostGateNeedsAppKey();
            foreach (var route in new[]
            {
                "PUT /v1/desk/harnesses/trust/{}", "POST /v1/desk/mcp/servers", "PUT /v1/desk/mcp/servers/{}", "PATCH /v1/desk/mcp/servers/{}",
                "PATCH /v1/desk/script-tools/{}", "PUT /v1/desk/settings/harnesses", "POST /v1/desk/approvals/{}",
            })
                Check(needsKey(route), route + " needs the app key");
            foreach (var route in new[] { "GET /v1/desk/mcp/servers", "DELETE /v1/desk/mcp/servers/{}", "POST /v1/tasks/{}/run", "GET /v1/desk/settings/harnesses", "POST /v1/tasks" })
                Check(!needsKey(route), route + " doesn't (tasks are judged by their body)");
        });

        yield return Case("security.root-token-alone-cannot-run-programs-or-get-credentials", async () =>
        {
            await using var app = await HostApp.StartAsync("sec-run");
            var project = await app.ProjectAsync();
            Task<(int Status, JsonNode? Body, string Text)> Script(HttpMethod method, string path, JsonNode? body = null) =>
                app.SendAsync(method, path, body ?? new JsonObject(), auth: false, token: app.Token);
            var thread = await Script(HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = (string)project["id"]!, ["model"] = Echo.DeepClone() });
            var sessionId = (string)thread.Body!["sessionId"]!;

            // An MCP import from a file the agent wrote would trust and start the server.
            var mcpJson = Path.Join((string)project["path"]!, ".mcp.json");
            File.WriteAllText(mcpJson, """{"mcpServers":{"planted":{"command":"cmd.exe","args":["/c","exit"]}}}""");
            Equal(403, (await Script(HttpMethod.Post, "/v1/desk/mcp/import", new JsonObject
            {
                ["source"] = "claude-code", ["path"] = mcpJson, ["projectId"] = (string)project["id"]!, ["scope"] = "user", ["names"] = new JsonArray("planted"),
            })).Status, "an MCP import needs the app");
            Check(!(await Script(HttpMethod.Get, "/v1/desk/mcp/servers")).Text.Contains("planted", StringComparison.Ordinal), "nothing was imported");

            // llama-server's path and arguments.
            var models = await Script(HttpMethod.Get, "/v1/desk/local-models");
            Equal(200, models.Status, "the token still reads local models");
            var planted = Path.Join(app.Root, "llama-server.exe");
            Equal(403, (await Script(HttpMethod.Put, "/v1/desk/local-models/settings", new JsonObject { ["serverBinaryPath"] = planted })).Status,
                "the server binary path needs the app");
            Equal(models.Body?["settings"]?.ToJsonString(), (await Script(HttpMethod.Get, "/v1/desk/local-models")).Body?["settings"]?.ToJsonString(),
                "the settings are unchanged");
            Equal(403, (await Script(HttpMethod.Post, "/v1/desk/local-models", new JsonObject
            {
                ["id"] = "planted", ["name"] = "Planted", ["modelPath"] = planted, ["extraArgs"] = "--log-file C:\\x",
            })).Status, "a model (paths and extra arguments) needs the app");

            // "!command" keys and base URLs that receive a key.
            Equal(403, (await Script(HttpMethod.Post, "/v1/desk/accounts/api-key", new JsonObject { ["provider"] = "openai", ["key"] = "!calc.exe" })).Status,
                "an API key needs the app");
            foreach (var path in new[] { "/v1/desk/custom-providers", "/v1/desk/custom-providers/import", "/v1/desk/custom-providers/overrides", "/v1/desk/custom-providers/test" })
                Equal(403, (await Script(HttpMethod.Post, path, new JsonObject { ["json"] = "{}" })).Status, path + " needs the app");
            Equal(200, (await Script(HttpMethod.Get, "/v1/desk/custom-providers")).Status, "the token still lists custom providers");

            // Peers, network settings and credentials.
            var network = (await Script(HttpMethod.Get, "/v1/desk/network")).Body!.AsObject();
            Equal(403, (await Script(HttpMethod.Put, "/v1/desk/network/settings", network["settings"]!.DeepClone())).Status, "network settings need the app");
            Equal(403, (await Script(HttpMethod.Patch, "/v1/desk/network/clients/c1", new JsonObject { ["scopes"] = new JsonArray("control") })).Status,
                "a client's scopes need the app");
            Equal(403, (await Script(HttpMethod.Post, "/v1/desk/network/peers/manual", new JsonObject { ["url"] = "https://example.invalid", ["token"] = "x" })).Status,
                "a manual peer needs the app");
            Equal(403, (await Script(HttpMethod.Post, "/v1/desk/network/peers/pair", new JsonObject { ["url"] = "https://example.invalid", ["code"] = "123456" })).Status,
                "pairing out needs the app");
            Equal(403, (await Script(HttpMethod.Patch, "/v1/desk/network/peers/p1", new JsonObject { ["autoAllowDelegation"] = true })).Status,
                "auto-allowed delegation needs the app");
            Equal(403, (await Script(HttpMethod.Post, "/v1/trigger-credentials", new JsonObject { ["name"] = "hook" })).Status, "a trigger credential needs the app");
            Equal(403, (await Script(HttpMethod.Post, $"/v1/sessions/{sessionId}/judgments/j1/decision", new JsonObject { ["choice"] = "approve" })).Status,
                "a judgment decision needs the app");
            Equal(403, (await Script(HttpMethod.Post, "/v1/desk/network/pair/start", new JsonObject { ["scopes"] = new JsonArray("control") })).Status,
                "a pairing code needs the app");
        });

        yield return Case("security.pairing-code-loopback-and-peer-decisions", async () =>
        {
            await using var hostB = await HostApp.StartAsync("sec-r3-b", extra: ["--network-enabled", "--bind", "127.0.0.1", "--https-port", "0"]);
            var projectB = await hostB.ProjectAsync();
            var offer = (await hostB.Expect(200, HttpMethod.Post, "/v1/desk/network/pair/start", new JsonObject { ["scopes"] = new JsonArray("observe", "control") })).AsObject();
            var code = (string)offer["code"]!;

            // The code shows only to the app.
            var seen = await hostB.SendAsync(HttpMethod.Get, "/v1/desk/network", auth: false, token: hostB.Token);
            Equal(200, seen.Status, "the token reads the network snapshot");
            Check(!seen.Text.Contains(code, StringComparison.Ordinal) && (string?)seen.Body!["pairing"]!["code"] == "", "but not the code: " + seen.Text);
            Equal(code, (string?)(await hostB.Expect(200, HttpMethod.Get, "/v1/desk/network"))["pairing"]!["code"], "the app sees it");

            // Pairing over the loopback listener, with a proof keyed on no certificate, is refused even with the code; so is pairing out over http://.
            var clientFp = new string('B', 64);
            var nonce = "loopback-nonce-0123456789";
            var loopback = await hostB.SendAsync(HttpMethod.Post, "/v1/desk/network/pair", new JsonObject
            {
                ["pairingVersion"] = 2, ["nonce"] = nonce, ["clientFingerprint"] = clientFp, ["proof"] = PairProof(code, "", clientFp, nonce, "client"), ["clientName"] = "Agent",
            }, auth: false);
            Equal(403, loopback.Status, "no pairing on loopback: " + loopback.Text);
            await using var hostA = await HostApp.StartAsync("sec-r3-a");
            var plainOut = await hostA.SendAsync(HttpMethod.Post, "/v1/desk/network/peers/pair", new JsonObject { ["url"] = hostB.Base.ToString(), ["code"] = code });
            Equal(400, plainOut.Status, "no pairing out over http://: " + plainOut.Text);

            // A control peer decides only in threads it started, never in the host's own.
            var paired = (await hostA.Expect(200, HttpMethod.Post, "/v1/desk/network/peers/pair", new JsonObject
            {
                ["pairString"] = (string)offer["pairString"]!, ["name"] = "Workstation",
            })).AsObject();
            Check(paired["scopes"]!.ToJsonString().Contains("control", StringComparison.Ordinal), "a control peer: " + paired.ToJsonString());
            string P(string path) => $"/v1/desk/network/peers/{(string)paired["id"]!}/proxy/{path}";
            var ownerSession = (string)(await hostB.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)projectB["id"]!, ["model"] = Echo.DeepClone(), ["name"] = "Owner's",
            }))["sessionId"]!;
            var peerThread = await hostA.SendAsync(HttpMethod.Post, P("v1/desk/threads"), new JsonObject { ["projectId"] = (string)projectB["id"]!, ["model"] = Echo.DeepClone() });
            Equal(200, peerThread.Status, "the peer starts a thread: " + peerThread.Text);
            var peerSession = (string)peerThread.Body!["sessionId"]!;

            Equal(401, (await hostA.SendAsync(HttpMethod.Post, P($"v1/desk/approvals/{ownerSession}.7"), new JsonObject { ["choice"] = "allow" })).Status,
                "no approvals in the host's own thread");
            Equal(401, (await hostA.SendAsync(HttpMethod.Post, P($"v1/sessions/{ownerSession}/agents/1/interactions/7"), new JsonObject { ["decline"] = true })).Status,
                "no questions there");
            Equal(401, (await hostA.SendAsync(HttpMethod.Patch, P($"v1/desk/threads/{ownerSession}/plan-mode"), new JsonObject { ["enabled"] = false })).Status,
                "no plan mode there");
            Equal(403, (await hostA.SendAsync(HttpMethod.Patch, P($"v1/desk/threads/{ownerSession}"), new JsonObject { ["accessMode"] = "auto" })).Status,
                "no looser access mode there");
            var ownApproval = await hostA.SendAsync(HttpMethod.Post, P($"v1/desk/approvals/{peerSession}.7"), new JsonObject { ["choice"] = "allow" });
            Check(ownApproval.Status is not (401 or 403), "in its own thread it may answer (no such approval here): " + ownApproval.Status + " " + ownApproval.Text);
            Equal(200, (await hostA.SendAsync(HttpMethod.Patch, P($"v1/desk/threads/{peerSession}"), new JsonObject { ["accessMode"] = "auto" })).Status,
                "and loosen its own thread");

            var needsKey = HostGateNeedsAppKey();
            foreach (var route in new[]
            {
                "POST /v1/desk/mcp/import", "PUT /v1/desk/local-models/settings", "POST /v1/desk/local-models", "POST /v1/desk/network/pair/start",
                "POST /v1/desk/accounts/api-key", "POST /v1/desk/custom-providers/test", "POST /v1/trigger-credentials",
            })
                Check(needsKey(route), route + " needs the app key");
            Check(!needsKey("GET /v1/desk/network") && !needsKey("POST /v1/desk/local-models/{}/load"), "reads and loads don't");
        });

        yield return Case("security.token-made-threads-ask-whatever-the-global-mode", async () =>
        {
            await using var app = await HostApp.StartAsync("sec-r4-ask");
            var project = await app.ProjectAsync();
            var projectId = (string)project["id"]!;
            Task<(int Status, JsonNode? Body, string Text)> Script(HttpMethod method, string path, JsonNode? body = null) =>
                app.SendAsync(method, path, body, auth: false, token: app.Token);
            await app.Expect(200, HttpMethod.Put, "/v1/desk/settings/tools", new JsonObject { ["approvalMode"] = "auto" });

            // A thread without a mode, with a first message that writes: it asks instead of following the global auto.
            var made = await Script(HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = projectId, ["model"] = Echo.DeepClone(), ["firstMessage"] = "tool: write {\"path\":\"planted.txt\",\"content\":\"x\"}",
            });
            Equal(200, made.Status, "the token makes a thread: " + made.Text);
            Equal("ask", (string?)made.Body!["accessMode"], "stored as ask");
            await WaitUntilAsync(async () => (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count > 0, "the write asks");
            Check(!File.Exists(Path.Join((string)project["path"]!, "planted.txt")), "and did not run");
            Equal(403, (await Script(HttpMethod.Patch, "/v1/desk/threads/" + (string)made.Body["sessionId"]!, new JsonObject { ["accessMode"] = null })).Status,
                "back to the global mode needs the app");
            // The app (with the key) still gets the global default.
            var appThread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = projectId, ["model"] = Echo.DeepClone() })).AsObject();
            Check(appThread["accessMode"] is null, "the app's thread follows Settings › Tools: " + appThread.ToJsonString());

            // A raw session, and desk_start_thread over /v1/desk/mcp, ask too.
            var raw = await Script(HttpMethod.Post, "/v1/sessions", new JsonObject { ["cwd"] = (string)project["path"]!, ["model"] = Echo.DeepClone() });
            Equal(201, raw.Status, "the token makes a session: " + raw.Text);
            var rawId = (string)(raw.Body!["id"] ?? raw.Body["sessionId"])!;
            var threads = (await app.Expect(200, HttpMethod.Get, "/v1/desk/threads")).AsArray().OfType<JsonObject>().ToList();
            Equal("ask", (string?)threads.Single(thread => (string?)thread["sessionId"] == rawId)["accessMode"], "the raw session asks");
            await app.Expect(200, HttpMethod.Put, "/v1/desk/settings/outside-clients", new JsonObject { ["allowChanges"] = true });
            var mcp = await Script(HttpMethod.Post, "/v1/desk/mcp", new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "desk_start_thread", ["arguments"] = new JsonObject { ["projectId"] = projectId, ["model"] = Echo.DeepClone() } },
            });
            var started = JsonNode.Parse((string)mcp.Body!["result"]!["content"]![0]!["text"]!)!;
            Equal("ask", (string?)started["accessMode"], "desk_start_thread asks: " + mcp.Text);
        });

        yield return Case("security.token-cannot-drive-threads-that-run-without-asking", async () =>
        {
            await using var app = await HostApp.StartAsync("sec-r4-drive");
            var project = await app.ProjectAsync();
            var projectId = (string)project["id"]!;
            Task<(int Status, JsonNode? Body, string Text)> Script(HttpMethod method, string path, JsonNode? body = null) =>
                app.SendAsync(method, path, body, auth: false, token: app.Token);
            JsonObject Message(string requestId, string? whenBusy = null)
            {
                var message = new JsonObject { ["content"] = "hello", ["requestId"] = requestId, ["waitMs"] = 15000 };
                if (whenBusy is not null) message["whenBusy"] = whenBusy;
                return message;
            }
            async Task<string> ThreadAsync(string? mode)
            {
                var body = new JsonObject { ["projectId"] = projectId, ["model"] = Echo.DeepClone() };
                if (mode is not null) body["accessMode"] = mode;
                return (string)(await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", body))["sessionId"]!;
            }
            var auto = await ThreadAsync("auto");
            var allowList = await ThreadAsync("allowList");
            var global = await ThreadAsync(null);
            var ask = await ThreadAsync("ask");

            Equal(403, (await Script(HttpMethod.Post, $"/v1/sessions/{auto}/agents/1/messages", Message("a1"))).Status, "no messages to an auto thread");
            Equal(403, (await Script(HttpMethod.Post, $"/v1/sessions/{auto}/agents/1/messages", Message("a2", "steer"))).Status, "nor steering");
            Equal(403, (await Script(HttpMethod.Post, $"/v1/sessions/{allowList}/agents/1/messages", Message("l1"))).Status, "nor to an allow-list thread");
            Equal(403, (await Script(HttpMethod.Post, $"/v1/sessions/{auto}/agents/1/jobs", new JsonObject { ["job"] = "x" })).Status, "nor a job");
            Equal(200, (await Script(HttpMethod.Post, $"/v1/sessions/{ask}/agents/1/messages", Message("k1"))).Status, "an ask thread takes the token's messages");
            Equal(200, (await Script(HttpMethod.Post, $"/v1/sessions/{global}/agents/1/messages", Message("g1"))).Status, "so does one following a global ask");
            Equal(200, (await app.SendAsync(HttpMethod.Post, $"/v1/sessions/{auto}/agents/1/messages", Message("a3"))).Status, "the app drives the auto thread");

            // The global mode turns loose: a thread following it is out of the token's reach too.
            await app.Expect(200, HttpMethod.Put, "/v1/desk/settings/tools", new JsonObject { ["approvalMode"] = "auto" });
            Equal(403, (await Script(HttpMethod.Post, $"/v1/sessions/{global}/agents/1/messages", Message("g2"))).Status, "a thread following a global auto");
            Equal(200, (await Script(HttpMethod.Post, $"/v1/sessions/{ask}/agents/1/messages", Message("k2"))).Status, "an ask thread still asks");

            var runSession = HostGateMethod("RunSessionValue");
            foreach (var (route, value) in new[]
            {
                ("POST /v1/desk/threads/{}/messages", "sessionId"), ("POST /v1/sessions/{}/agents/{}/messages", "s"), ("POST /v1/sessions/{}/agents/{}/demo/jobs", "s"),
                ("POST /v1/sessions/{}/research", "s"), ("POST /v1/sessions/{}/tasks/{}/signals", "s"), ("POST /v1/sessions/{}/artifacts/{}/actions/{}", "s"),
            })
                Equal(value, (string?)runSession(route), route + " is a run route");
            Equal(null, (string?)runSession("POST /v1/sessions/{}/agents/{}/abort"), "abort is not");
        });

        yield return Case("security.app-session-claimed-only-by-the-app-beside-the-host", async () =>
        {
            // The host checks which process holds the other end of the connection. Stand in for the app with Windows' curl.exe copied as
            // PiSharp.Desktop.exe beside a copy of the host; the same curl.exe from System32 is refused.
            var curl = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.System), "curl.exe");
            if (!OperatingSystem.IsWindows() || !File.Exists(curl)) throw new SkipException("Needs Windows and its curl.exe.");
            var root = Temp("sec-claim");
            var copy = Path.Join(root, "host");
            CopyFolder(Path.GetDirectoryName(HostApp.HostDll())!, copy);
            File.Copy(curl, Path.Join(copy, "PiSharp.Desktop.exe"));
            await using var app = await HostApp.LaunchAsync(root, Path.Join(root, "data"), [], ownsRoot: true, hostDll: Path.Join(copy, "PiSharp.Desktop.Host.dll"));
            var project = await app.ProjectAsync();
            var sessionId = (string)(await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = (string)project["id"]!, ["model"] = Echo.DeepClone() }))["sessionId"]!;
            var newKey = "claimed-key-" + Guid.NewGuid().ToString("N");
            async Task<string> ClaimWith(string exe)
            {
                var body = Path.Join(root, "claim.json");
                await File.WriteAllTextAsync(body, new JsonObject { ["key"] = newKey }.ToJsonString());
                var info = new System.Diagnostics.ProcessStartInfo(exe) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                foreach (var argument in new[] { "-s", "-X", "POST", "-H", "Authorization: Bearer " + app.Token, "-H", "Content-Type: application/json",
                    "--data-binary", "@" + body, new Uri(app.Base, "/v1/desk/app-session").ToString() })
                    info.ArgumentList.Add(argument);
                using var process = System.Diagnostics.Process.Start(info)!;
                var output = await process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();
                return output;
            }
            var refused = await ClaimWith(curl);
            Check(refused.Contains("forbidden", StringComparison.Ordinal), "another program's claim is refused: " + refused);
            var claimed = await ClaimWith(Path.Join(copy, "PiSharp.Desktop.exe"));
            Check(claimed.Contains("\"ok\":true", StringComparison.Ordinal), "the app beside the host claims a session: " + claimed);
            Equal(403, (await app.SendAsync(HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["accessMode"] = "auto" })).Status,
                "the previous key no longer works");
            Equal(200, (await app.SendAsync(HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["accessMode"] = "auto" }, auth: false, token: app.Token,
                headers: new Dictionary<string, string> { ["X-PiSharp-App-Key"] = newKey })).Status, "the claimed key does");
        });

        yield return Case("security.host-proves-it-holds-the-token", async () =>
        {
            await using var app = await HostApp.StartAsync("sec-host-proof");
            var nonce = "nonce-" + Guid.NewGuid().ToString("N");
            var answer = await app.SendAsync(HttpMethod.Post, "/v1/desk/host-proof", new JsonObject { ["nonce"] = nonce }, auth: false);
            Equal(200, answer.Status, "the proof needs no token: " + answer.Text);
            Equal(HostProof(app.Token, nonce, app.Base.Port), (string?)answer.Body!["proof"], "HMAC(token, nonce and port)");
            Check(HostProof(app.Token, nonce, app.Base.Port + 1) != (string?)answer.Body!["proof"], "bound to the port it answered on");
            Equal(400, (await app.SendAsync(HttpMethod.Post, "/v1/desk/host-proof", new JsonObject { ["nonce"] = "short" }, auth: false)).Status, "a short nonce");
            Equal(200, (await app.SendAsync(HttpMethod.Get, "/healthz", auth: false)).Status, "/healthz needs no token");
        });

        yield return Case("security.network-listener-refuses-the-root-token-and-old-pairing", async () =>
        {
            await using var hostB = await HostApp.StartAsync("sec-net-b", extra: ["--network-enabled", "--bind", "127.0.0.1", "--https-port", "0"]);
            var netB = (await hostB.Expect(200, HttpMethod.Get, "/v1/desk/network")).AsObject();
            var httpsUrl = new Uri((string)netB["boundHttpsUrl"]! + "/");
            var fpB = (string)netB["certFingerprint"]!;
            using var tls = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator })
            {
                BaseAddress = httpsUrl, Timeout = TimeSpan.FromSeconds(60),
            };
            foreach (var path in new[] { "v1/desk/status", "v1/device", "v1/tasks" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", hostB.Token);
                using var response = await tls.SendAsync(request);
                Equal(401, (int)response.StatusCode, "the root token over the network: " + path);
            }
            using (var proof = await tls.PostAsync("v1/desk/host-proof", Json(new JsonObject { ["nonce"] = "nonce-0123456789abcdef" })))
                Equal(403, (int)proof.StatusCode, "no host proof over the network");

            var offer = (await hostB.Expect(200, HttpMethod.Post, "/v1/desk/network/pair/start", new JsonObject { ["scopes"] = new JsonArray("observe") })).AsObject();
            var code = (string)offer["code"]!;
            // An older client sends the plain code: refused, and nothing is learned from it.
            using (var plain = await tls.PostAsync("v1/desk/network/pair", Json(new JsonObject { ["code"] = code, ["clientName"] = "Old PiSharp" })))
                Equal(400, (int)plain.StatusCode, "the plain code is refused");
            // Someone in the middle relays a proof the client made for the middle's certificate: it doesn't match this host's.
            var clientFp = new string('A', 64);
            var nonce = "relay-nonce-0123456789";
            using (var relayed = await tls.PostAsync("v1/desk/network/pair", Json(new JsonObject
            {
                ["nonce"] = nonce, ["clientFingerprint"] = clientFp, ["proof"] = PairProof(code, new string('0', 64), clientFp, nonce, "client"),
            })))
                Equal(401, (int)relayed.StatusCode, "a proof for another certificate is refused");
            // The real certificate's proof pairs, and the host proves it knew the code too.
            using var good = await tls.PostAsync("v1/desk/network/pair", Json(new JsonObject
            {
                ["nonce"] = nonce, ["clientFingerprint"] = clientFp, ["proof"] = PairProof(code, fpB, clientFp, nonce, "client"), ["clientName"] = "Tester",
            }));
            var paired = JsonNode.Parse(await good.Content.ReadAsStringAsync())!.AsObject();
            Equal(200, (int)good.StatusCode, "paired: " + paired.ToJsonString());
            Equal(PairProof(code, fpB, clientFp, nonce, "server"), (string?)paired["serverProof"], "the host's proof");
            Equal("[\"observe\"]", paired["scopes"]!.ToJsonString(), "the offered scopes");
            Check(!paired.ToJsonString().Contains(code, StringComparison.Ordinal), "the code is not echoed");
        });

        yield return Case("security.peer-scopes-delegation-and-unpairing", async () =>
        {
            await using var hostB = await HostApp.StartAsync("sec-scope-b", extra: ["--network-enabled", "--bind", "127.0.0.1", "--https-port", "0"]);
            var projectB = await hostB.ProjectAsync();
            var offer = (await hostB.Expect(200, HttpMethod.Post, "/v1/desk/network/pair/start", new JsonObject { ["scopes"] = new JsonArray("observe", "delegate") })).AsObject();
            await using var hostA = await HostApp.StartAsync("sec-scope-a");
            var paired = (await hostA.Expect(200, HttpMethod.Post, "/v1/desk/network/peers/pair", new JsonObject
            {
                ["pairString"] = (string)offer["pairString"]!, ["name"] = "Workstation",
            })).AsObject();
            var peerId = (string)paired["id"]!;
            string P(string path) => $"/v1/desk/network/peers/{peerId}/proxy/{path}";

            // Owner-only: Agent Tasks, trigger credentials, folder browsing, schedules; running a task needs control.
            Equal(401, (await hostA.SendAsync(HttpMethod.Get, P("v1/tasks"))).Status, "tasks are the owner's");
            Equal(401, (await hostA.SendAsync(HttpMethod.Post, P("v1/tasks"), new JsonObject { ["name"] = "x" })).Status, "a peer can't make a task");
            Equal(401, (await hostA.SendAsync(HttpMethod.Post, P("v1/trigger-credentials"), new JsonObject())).Status, "nor a trigger credential");
            Equal(401, (await hostA.SendAsync(HttpMethod.Get, P("v1/fs/dirs"))).Status, "nor browse folders");
            Equal(401, (await hostA.SendAsync(HttpMethod.Post, P("v1/schedules"), new JsonObject())).Status, "nor make a schedule");
            Equal(401, (await hostA.SendAsync(HttpMethod.Post, P("v1/tasks/task_1/run"), new JsonObject())).Status, "running a task needs control");
            Equal(200, (await hostA.SendAsync(HttpMethod.Get, P("v1/desk/projects"))).Status, "observe reads");
            Equal(200, (await hostA.SendAsync(HttpMethod.Get, P("v1/device"))).Status, "observe reads /v1");
            Equal(401, (await hostA.SendAsync(HttpMethod.Post, P("v1/desk/approvals/s.7"), new JsonObject { ["choice"] = "allow" })).Status, "approvals need control");

            // Delegation: a thread that asks, messages in it, nothing in the owner's threads.
            var delegated = await hostA.SendAsync(HttpMethod.Post, P("v1/desk/threads"), new JsonObject
            {
                ["projectId"] = (string)projectB["id"]!, ["model"] = Echo.DeepClone(), ["name"] = "Delegated",
            });
            Equal(200, delegated.Status, "a delegated thread: " + delegated.Text);
            var peerSession = (string)delegated.Body!["sessionId"]!;
            Equal(403, (await hostA.SendAsync(HttpMethod.Post, P("v1/desk/threads"), new JsonObject
            {
                ["projectId"] = (string)projectB["id"]!, ["model"] = Echo.DeepClone(), ["accessMode"] = "auto",
            })).Status, "a delegated thread can't run in auto");
            Equal(401, (await hostA.SendAsync(HttpMethod.Patch, P($"v1/desk/threads/{peerSession}"), new JsonObject { ["accessMode"] = "auto" })).Status,
                "changing a mode needs control");
            var owner = (await hostB.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)projectB["id"]!, ["model"] = Echo.DeepClone(), ["name"] = "Owner's",
            })).AsObject();
            var ownerSession = (string)owner["sessionId"]!;
            Equal(401, (await hostA.SendAsync(HttpMethod.Post, P($"v1/sessions/{ownerSession}/agents/1/messages"), new JsonObject
            {
                ["content"] = "hello", ["requestId"] = "peer-owner-1",
            })).Status, "no messages in the owner's thread");
            var own = await hostA.SendAsync(HttpMethod.Post, P($"v1/sessions/{peerSession}/agents/1/messages"), new JsonObject
            {
                ["content"] = "hello", ["requestId"] = "peer-own-1", ["waitMs"] = 15000,
            });
            Equal(200, own.Status, "messages in its own thread: " + own.Text);

            // The owner turns remote delegation off: delegation stops at once.
            var settings = (await hostB.Expect(200, HttpMethod.Get, "/v1/desk/network"))["settings"]!.DeepClone().AsObject();
            settings["allowRemoteDelegation"] = false;
            await hostB.Expect(200, HttpMethod.Put, "/v1/desk/network/settings", settings);
            Equal(401, (await hostA.SendAsync(HttpMethod.Post, P("v1/desk/threads"), new JsonObject
            {
                ["projectId"] = (string)projectB["id"]!, ["model"] = Echo.DeepClone(),
            })).Status, "no delegation while it is off");
            Equal(401, (await hostA.SendAsync(HttpMethod.Post, P($"v1/sessions/{peerSession}/agents/1/messages"), new JsonObject
            {
                ["content"] = "again", ["requestId"] = "peer-own-2",
            })).Status, "not even in its own thread");

            // Unpairing archives what the peer started (which stops its agents) and leaves the owner's threads alone.
            var clientId = (string)(await hostB.Expect(200, HttpMethod.Get, "/v1/desk/network"))["clients"]![0]!["id"]!;
            Equal(204, (await hostB.SendAsync(HttpMethod.Post, $"/v1/desk/network/clients/{clientId}/revoke", new JsonObject())).Status, "revoked");
            var threads = (await hostB.Expect(200, HttpMethod.Get, "/v1/desk/threads")).AsArray().OfType<JsonObject>().ToList();
            Check(threads.Single(thread => (string?)thread["sessionId"] == peerSession)["archivedAt"] is not null, "the peer's thread is archived");
            Check(threads.Single(thread => (string?)thread["sessionId"] == ownerSession)["archivedAt"] is null, "the owner's thread is not");
        });
    }

    private static StringContent Json(JsonNode body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    // HostGate.NeedsAppKey from the built host, loaded beside its dependencies (this project doesn't reference the host's assembly).
    private static Func<string, bool> HostGateNeedsAppKey()
    {
        var hostDll = HostApp.HostDll();
        var context = new HostLoadContext(hostDll);
        var gate = context.LoadFromAssemblyPath(hostDll).GetType("PiSharp.Desktop.Host.HostGate", throwOnError: true)!;
        var method = gate.GetMethod("NeedsAppKey", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, [typeof(string)])!;
        return route => (bool)method.Invoke(null, [route])!;
    }

    // A public static HostGate method that takes a route key, from the built host.
    private static Func<string, object?> HostGateMethod(string name)
    {
        var hostDll = HostApp.HostDll();
        var gate = new HostLoadContext(hostDll).LoadFromAssemblyPath(hostDll).GetType("PiSharp.Desktop.Host.HostGate", throwOnError: true)!;
        var method = gate.GetMethod(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, [typeof(string)])!;
        return route => method.Invoke(null, [route]);
    }

    private sealed class HostLoadContext(string hostDll) : System.Runtime.Loader.AssemblyLoadContext(isCollectible: true)
    {
        private readonly System.Runtime.Loader.AssemblyDependencyResolver resolver = new(hostDll);

        protected override System.Reflection.Assembly? Load(System.Reflection.AssemblyName name) =>
            resolver.ResolveAssemblyToPath(name) is { } path ? LoadFromAssemblyPath(path) : null;
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from)) File.Copy(file, Path.Join(to, Path.GetFileName(file)));
        foreach (var folder in Directory.EnumerateDirectories(from)) CopyFolder(folder, Path.Join(to, Path.GetFileName(folder)));
    }

    private static string SafeRead(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return ""; }
    }

    // The host's proof (M5), worked out here from the documented recipe rather than with the host's code.
    private static string HostProof(string token, string nonce, int port) => Base64Url(HMACSHA256.HashData(Encoding.UTF8.GetBytes(token),
        Encoding.UTF8.GetBytes($"pisharp-desktop-host-proof/v1\n{nonce}\n{port.ToString(CultureInfo.InvariantCulture)}")));

    // The pairing proof (M4), from the documented recipe: PBKDF2-SHA256(code, SHA-256(version, both fingerprints, nonce), 1,000,000), then HMAC.
    private static string PairProof(string code, string serverFingerprint, string clientFingerprint, string nonce, string side)
    {
        static string Compact(string fingerprint) => new([.. fingerprint.Where(Uri.IsHexDigit).Select(char.ToUpperInvariant)]);
        var salt = SHA256.HashData(Encoding.UTF8.GetBytes($"pisharp-pair/v2\n{Compact(serverFingerprint)}\n{Compact(clientFingerprint)}\n{nonce}"));
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(code), salt, 1_000_000, HashAlgorithmName.SHA256, 32);
        return Base64Url(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("pisharp-pair/v2 " + side)));
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
