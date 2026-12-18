using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;

// Decision 0020 (docs/desktop-host-api.md, section 5.3): the host's MCP servers (Tools/Mcp) against a tiny stdio MCP server
// (tests/PiSharp.Desktop.Host.McpFixture, run as `dotnet <dll>`): config files and the trust of project servers, connecting and listing
// tools, a faux thread calling an MCP tool, per-tool allow/ask/deny policies, a thread's own server choice, secrets (masking and secret:
// values), notifications/tools/list_changed, importing other apps' files from a fake home and app-data folder, and a restart after a crash.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> McpCases()
    {
        yield return Case("mcp.config-and-trust", async () =>
        {
            await using var app = await HostApp.StartAsync("mcp-config");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/mcp/servers")).AsArray().Count, "no servers at first");
            var added = (await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers", new JsonObject
            {
                ["name"] = "fix", ["scope"] = "user",
                ["config"] = FixtureConfig(new JsonObject { ["PLAIN"] = "visible-value", ["TOKEN"] = "secret:fix-token" }),
            })).AsObject();
            Equal("fix", (string)added["name"]!, "name");
            Equal("user", (string)added["scope"]!, "scope");
            Equal("stdio", (string)added["transport"]!, "transport");
            Equal("dotnet", (string)added["command"]!, "command");
            Equal(true, (bool)added["enabled"]! && (bool)added["trusted"]!, "a user server is enabled and trusted");
            Equal("direct", (string)added["exposure"]!, "exposure");
            Equal("•••", (string)added["config"]!["env"]!["PLAIN"]!, "a plain env value is masked");
            Equal("secret:fix-token", (string)added["config"]!["env"]!["TOKEN"]!, "a secret reference is shown");
            Check(File.ReadAllText(Path.Join(app.Data, "mcp.json")).Contains("visible-value", StringComparison.Ordinal), "the user file keeps the value");
            Equal(409, (await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp/servers", new JsonObject
            {
                ["name"] = "fix", ["scope"] = "user", ["config"] = FixtureConfig(),
            })).Status, "the name exists in that scope");
            Equal(400, (await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp/servers", new JsonObject
            {
                ["name"] = "bad", ["scope"] = "user", ["config"] = new JsonObject { ["args"] = new JsonArray("x") },
            })).Status, "an entry without command or url");
            Equal(400, (await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp/servers", new JsonObject
            {
                ["name"] = "has space", ["scope"] = "user", ["config"] = FixtureConfig(),
            })).Status, "a bad name");
            // Security review 2026-12-17 (H3): a user server needs trust too; one the person added through the desk has it.
            var untrustedUser = (await app.Expect(200, HttpMethod.Patch, "/v1/desk/mcp/servers/fix", new JsonObject { ["trusted"] = false })).AsObject();
            Equal(false, (bool)untrustedUser["trusted"]!, "a user server can be untrusted");
            Equal("untrusted", (string)untrustedUser["state"]!, "an untrusted user server does not connect");
            Equal(true, (bool)(await app.Expect(200, HttpMethod.Patch, "/v1/desk/mcp/servers/fix", new JsonObject { ["trusted"] = true })).AsObject()["trusted"]!,
                "and trusted again");
            // One written to <data>\mcp.json outside the desk (an agent's write, say) waits for trust.
            var userFile = JsonNode.Parse(File.ReadAllText(Path.Join(app.Data, "mcp.json")))!.AsObject();
            userFile["mcpServers"]!["planted"] = FixtureConfig();
            await File.WriteAllTextAsync(Path.Join(app.Data, "mcp.json"), userFile.ToJsonString());
            var planted = await ServerAsync(app, "planted", null);
            Equal(false, (bool)planted["trusted"]!, "a user server added outside the desk is not trusted");
            Equal("untrusted", (string)planted["state"]!, "and does not connect");
            Equal(204, (await app.SendAsync(HttpMethod.Delete, "/v1/desk/mcp/servers/planted")).Status, "remove the planted server");

            // A project server, written to <project>\.pisharp\mcp.json outside the desk, is off until it is trusted.
            var project = await app.ProjectAsync();
            var projectId = (string)project["id"]!;
            var file = Path.Join((string)project["path"]!, ".pisharp", "mcp.json");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, new JsonObject { ["mcpServers"] = new JsonObject { ["proj"] = FixtureConfig() } }.ToJsonString());
            var listed = (await app.Expect(200, HttpMethod.Get, "/v1/desk/mcp/servers?projectId=" + projectId)).AsArray();
            Equal(2, listed.Count, "the user server and the project's");
            var proj = listed.Single(server => (string)server!["name"]! == "proj")!.AsObject();
            Equal("project", (string)proj["scope"]!, "project scope");
            Equal(projectId, (string)proj["projectId"]!, "projectId");
            Equal(false, (bool)proj["trusted"]!, "not trusted");
            Equal("untrusted", (string)proj["state"]!, "untrusted state");
            Equal(1, (await app.Expect(200, HttpMethod.Get, "/v1/desk/mcp/servers")).AsArray().Count, "without projectId: the user servers");
            var trusted = (await app.Expect(200, HttpMethod.Patch, $"/v1/desk/mcp/servers/proj?projectId={projectId}", new JsonObject { ["trusted"] = true })).AsObject();
            Equal(true, (bool)trusted["trusted"]!, "trusted");
            Check((string)trusted["state"]! is "idle" or "connecting" or "connected", "a trusted server may connect: " + trusted["state"]);
            Check(File.ReadAllText(Path.Join(app.Data, "mcp-state.json")).Contains(projectId + "/proj", StringComparison.Ordinal), "trust is in mcp-state.json");
            // Turning it off and on keeps the trust; changing its config drops it.
            await app.Expect(200, HttpMethod.Patch, $"/v1/desk/mcp/servers/proj?projectId={projectId}", new JsonObject { ["enabled"] = false });
            Equal("disabled", (string)(await ServerAsync(app, "proj", projectId))["state"]!, "disabled");
            var enabled = (await app.Expect(200, HttpMethod.Patch, $"/v1/desk/mcp/servers/proj?projectId={projectId}", new JsonObject { ["enabled"] = true })).AsObject();
            Equal(true, (bool)enabled["trusted"]!, "still trusted after off and on");
            var changed = FixtureConfig();
            changed["description"] = "changed";
            await File.WriteAllTextAsync(file, new JsonObject { ["mcpServers"] = new JsonObject { ["proj"] = changed } }.ToJsonString());
            var untrusted = await ServerAsync(app, "proj", projectId);
            Equal(false, (bool)untrusted["trusted"]!, "a changed config is untrusted again");
            Equal("untrusted", (string)untrusted["state"]!, "untrusted again");

            Equal(204, (await app.SendAsync(HttpMethod.Delete, $"/v1/desk/mcp/servers/proj?projectId={projectId}")).Status, "delete");
            Equal(404, (await app.SendAsync(HttpMethod.Delete, $"/v1/desk/mcp/servers/proj?projectId={projectId}")).Status, "delete again");
            Equal(404, (await app.SendAsync(HttpMethod.Get, "/v1/desk/mcp/servers?projectId=p_missing")).Status, "an unknown project");
        });

        yield return Case("mcp.connect-tools-and-logs", async () =>
        {
            await using var app = await HostApp.StartAsync("mcp-connect");
            await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers", new JsonObject { ["name"] = "fix", ["scope"] = "user", ["config"] = FixtureConfig() });
            Equal("idle", (string)(await ServerAsync(app, "fix"))["state"]!, "no session uses it yet: idle");
            var restarted = (await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers/fix/restart")).AsObject();
            Equal("connected", (string)restarted["state"]!, "restart connects: " + restarted.ToJsonString());
            var tools = restarted["tools"]!.AsArray();
            var echo = tools.Single(tool => (string)tool!["name"]! == "echo")!.AsObject();
            Equal("fix__echo", (string)echo["toolName"]!, "the model's name");
            Equal("Echoes text.", (string)echo["description"]!, "description");
            Equal(true, (bool?)echo["readOnlyHint"], "readOnlyHint");
            Check(tools.Count == 7, "seven tools: " + tools.ToJsonString());
            await WaitUntilAsync(async () =>
            {
                var lines = (await app.Expect(200, HttpMethod.Get, "/v1/desk/mcp/servers/fix/logs?tail=50"))["lines"]!.AsArray().Select(line => (string)line!).ToList();
                return lines.Any(line => line.Contains("stderr: fixture started", StringComparison.Ordinal)) &&
                    lines.Any(line => line.Contains("server: info: initialized", StringComparison.Ordinal));
            }, "stderr and notifications/message reach the log");
            Check(File.Exists(Path.Join(app.Data, "logs", "mcp-user-fix.log")), "the log file");
            Equal(400, (await app.SendAsync(HttpMethod.Get, "/v1/desk/mcp/servers/fix/logs?tail=zero")).Status, "a bad tail");
            Equal(404, (await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp/servers/none/restart")).Status, "restart of an unknown server");
            await app.Expect(200, HttpMethod.Patch, "/v1/desk/mcp/servers/fix", new JsonObject { ["enabled"] = false });
            Equal(409, (await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp/servers/fix/restart")).Status, "restart of a disabled server");
        });

        yield return Case("mcp.thread-calls-and-policies", async () =>
        {
            await using var app = await HostApp.StartAsync("mcp-thread");
            var calls = Path.Join(app.Root, "calls.log");
            await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers", new JsonObject
            {
                ["name"] = "fix", ["scope"] = "user", ["config"] = FixtureConfig(new JsonObject { ["FIXTURE_LOG"] = calls }),
            });
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = (string)project["id"]! })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            // A session that uses the server opens its connection.
            await WaitConnectedAsync(app, "fix");

            // No policy, Settings › Tools asks: an MCP tool is a writer, so it asks.
            await app.Expect(202, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: fix__echo {\"text\":\"first call\"}", ["requestId"] = "mcp-1",
            });
            var approval = await NextApprovalAsync(app);
            Equal("fix__echo", (string)approval["tool"]!, "the approval names the MCP tool");
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)approval["id"]!, new JsonObject { ["choice"] = "allow-once" })).Status, "allow");
            await WaitTranscriptAsync(app, sessionId, "Tool finished: fix__echo: echo: first call");

            // allow: never asks.
            await app.Expect(200, HttpMethod.Patch, "/v1/desk/mcp/servers/fix", new JsonObject { ["toolPolicy"] = new JsonObject { ["echo"] = "allow" } });
            Equal("allow", (string?)(await ServerAsync(app, "fix"))["tools"]!.AsArray().Single(tool => (string)tool!["name"]! == "echo")!["policy"], "the policy is listed");
            var allowed = await SayAsync(app, sessionId, "tool: fix__echo {\"text\":\"allowed call\"}", "mcp-2");
            Check(allowed.Contains("echo: allowed call", StringComparison.Ordinal), "allowed without asking: " + allowed);

            // ask: asks even in auto mode.
            await app.Expect(200, HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["accessMode"] = "auto" });
            await app.Expect(200, HttpMethod.Patch, "/v1/desk/mcp/servers/fix", new JsonObject { ["toolPolicy"] = new JsonObject { ["write_note"] = "ask" } });
            await app.Expect(202, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: fix__write_note {\"text\":\"n1\"}", ["requestId"] = "mcp-3",
            });
            var asked = await NextApprovalAsync(app);
            Equal("fix__write_note", (string)asked["tool"]!, "ask asks in auto mode");
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)asked["id"]!, new JsonObject { ["choice"] = "deny", ["reason"] = "no notes" })).Status, "deny");
            await WaitTranscriptAsync(app, sessionId, "no notes");
            // Without a policy, auto mode doesn't ask.
            var auto = await SayAsync(app, sessionId, "tool: fix__pid {}", "mcp-4");
            Check(auto.Contains("pid=", StringComparison.Ordinal), "auto runs a tool without a policy: " + auto);

            // deny: the tool isn't offered, and the server never sees a call.
            await app.Expect(200, HttpMethod.Patch, "/v1/desk/mcp/servers/fix", new JsonObject { ["toolPolicy"] = new JsonObject { ["fail"] = "deny" } });
            var denied = await SayAsync(app, sessionId, "tool: fix__fail {}", "mcp-5");
            Check(denied.Contains("Tool finished: fix__fail", StringComparison.Ordinal) && !denied.Contains("it failed", StringComparison.Ordinal),
                "a denied tool doesn't run: " + denied);
            Check(!File.ReadAllText(calls).Contains("call fail", StringComparison.Ordinal), "the server got no call of a denied tool");
            // Back to no policy: an error result is a tool error.
            await app.Expect(200, HttpMethod.Patch, "/v1/desk/mcp/servers/fix", new JsonObject { ["toolPolicy"] = new JsonObject { ["fail"] = null } });
            var failed = await SayAsync(app, sessionId, "tool: fix__fail {}", "mcp-6");
            Check(failed.Contains("it failed", StringComparison.Ordinal), "an isError result reaches the model: " + failed);

            // The thread's own choice: no servers, then the default set again.
            Check((await app.Expect(200, HttpMethod.Get, $"/v1/desk/threads/{sessionId}/mcp-servers"))["servers"] is null, "the default set");
            var none = (await app.Expect(200, HttpMethod.Put, $"/v1/desk/threads/{sessionId}/mcp-servers", new JsonObject { ["servers"] = new JsonArray() })).AsObject();
            Equal(0, none["servers"]!.AsArray().Count, "no servers");
            var without = await SayAsync(app, sessionId, "tool: fix__echo {\"text\":\"not offered\"}", "mcp-7");
            Check(!without.Contains("echo: not offered", StringComparison.Ordinal), "a thread without the server doesn't get its tools: " + without);
            await app.Expect(200, HttpMethod.Put, $"/v1/desk/threads/{sessionId}/mcp-servers", new JsonObject { ["servers"] = null });
            var back = await SayAsync(app, sessionId, "tool: fix__echo {\"text\":\"offered again\"}", "mcp-8");
            Check(back.Contains("echo: offered again", StringComparison.Ordinal), "the default set again: " + back);
            Equal(400, (await app.SendAsync(HttpMethod.Put, $"/v1/desk/threads/{sessionId}/mcp-servers", new JsonObject { ["servers"] = "fix" })).Status, "a bad choice");
            Equal(404, (await app.SendAsync(HttpMethod.Get, "/v1/desk/threads/s_missing/mcp-servers")).Status, "an unknown thread");

            // Disabling the server takes its tools away.
            await app.Expect(200, HttpMethod.Patch, "/v1/desk/mcp/servers/fix", new JsonObject { ["enabled"] = false });
            var disabled = await SayAsync(app, sessionId, "tool: fix__echo {\"text\":\"disabled\"}", "mcp-9");
            Check(!disabled.Contains("echo: disabled", StringComparison.Ordinal), "a disabled server's tools are gone: " + disabled);
        });

        yield return Case("mcp.secrets", async () =>
        {
            await using var app = await HostApp.StartAsync("mcp-secrets");
            await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers", new JsonObject
            {
                ["name"] = "fix", ["scope"] = "user",
                ["config"] = FixtureConfig(new JsonObject { ["PLAIN"] = "visible-value", ["TOKEN"] = "secret:fix-token" }),
            });
            // The secret isn't set: connecting fails and says which.
            var missing = (await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers/fix/restart")).AsObject();
            Check((string)missing["state"]! is "connecting" or "failed" && ((string?)missing["error"] ?? "").Contains("fix-token", StringComparison.Ordinal),
                "a missing secret: " + missing.ToJsonString());
            Equal(400, (await app.SendAsync(HttpMethod.Put, "/v1/desk/mcp/secrets/bad key", new JsonObject { ["value"] = "x" })).Status, "a bad key");
            Equal(400, (await app.SendAsync(HttpMethod.Put, "/v1/desk/mcp/secrets/fix-token", new JsonObject())).Status, "no value");
            Equal(204, (await app.SendAsync(HttpMethod.Put, "/v1/desk/mcp/secrets/fix-token", new JsonObject { ["value"] = "s3cr3t-value" })).Status, "set");
            var stored = await File.ReadAllTextAsync(Path.Join(app.Data, "mcp-secrets.json"));
            Check(stored.Contains("fix-token", StringComparison.Ordinal) && !stored.Contains("s3cr3t-value", StringComparison.Ordinal), "the value is protected");
            Equal("connected", (string)(await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers/fix/restart"))["state"]!, "connects with the secret");

            // PUT with masked values keeps the stored values.
            var view = await ServerAsync(app, "fix");
            var config = view["config"]!.AsObject().DeepClone().AsObject();
            Equal("•••", (string)config["env"]!["PLAIN"]!, "masked");
            config["description"] = "with a description";
            var replaced = (await app.Expect(200, HttpMethod.Put, "/v1/desk/mcp/servers/fix", new JsonObject { ["config"] = config })).AsObject();
            Equal("with a description", (string)replaced["config"]!["description"]!, "replaced");
            var file = await File.ReadAllTextAsync(Path.Join(app.Data, "mcp.json"));
            Check(file.Contains("visible-value", StringComparison.Ordinal) && !file.Contains("•••", StringComparison.Ordinal), "the masked value kept its stored value: " + file);
            var noStored = config.DeepClone().AsObject();
            noStored["env"]!["NEW"] = "•••";
            Equal(400, (await app.SendAsync(HttpMethod.Put, "/v1/desk/mcp/servers/fix", new JsonObject { ["config"] = noStored })).Status, "a mask with no stored value");

            // A thread reads both values through the server.
            await app.Expect(200, HttpMethod.Patch, "/v1/desk/mcp/servers/fix", new JsonObject { ["toolPolicy"] = new JsonObject { ["env"] = "allow" } });
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = (string)project["id"]! })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            await WaitConnectedAsync(app, "fix");
            var token = await SayAsync(app, sessionId, "tool: fix__env {\"name\":\"TOKEN\"}", "env-1");
            Check(token.Contains("s3cr3t-value", StringComparison.Ordinal), "secret: values reach the server: " + token);
            var plain = await SayAsync(app, sessionId, "tool: fix__env {\"name\":\"PLAIN\"}", "env-2");
            Check(plain.Contains("visible-value", StringComparison.Ordinal), "plain values reach the server: " + plain);
            Equal(204, (await app.SendAsync(HttpMethod.Delete, "/v1/desk/mcp/secrets/fix-token")).Status, "delete");
            Check(!File.ReadAllText(Path.Join(app.Data, "mcp-secrets.json")).Contains("fix-token", StringComparison.Ordinal), "deleted");
        });

        yield return Case("mcp.tools-list-changed", async () =>
        {
            await using var app = await HostApp.StartAsync("mcp-changed");
            var config = FixtureConfig();
            await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers", new JsonObject { ["name"] = "fix", ["scope"] = "user", ["config"] = config });
            await app.Expect(200, HttpMethod.Patch, "/v1/desk/mcp/servers/fix", new JsonObject
            {
                ["toolPolicy"] = new JsonObject { ["grow"] = "allow", ["extra"] = "allow" },
            });
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = (string)project["id"]! })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            await WaitConnectedAsync(app, "fix");
            Check(!(await ServerAsync(app, "fix"))["tools"]!.AsArray().Any(tool => (string)tool!["name"]! == "extra"), "no extra tool yet");
            var grown = await SayAsync(app, sessionId, "tool: fix__grow {}", "grow-1");
            Check(grown.Contains("grown", StringComparison.Ordinal), "grow ran: " + grown);
            await WaitUntilAsync(async () => (await ServerAsync(app, "fix"))["tools"]!.AsArray().Any(tool => (string)tool!["name"]! == "extra"),
                "tools/list_changed refreshes the tools");
            await Task.Delay(300);
            var extra = await SayAsync(app, sessionId, "tool: fix__extra {}", "extra-1");
            Check(extra.Contains("extra ran", StringComparison.Ordinal), "the session gets the new tool at its next request: " + extra);
        });

        yield return Case("mcp.import", async () =>
        {
            var home = Temp("mcp-home");
            var appData = Temp("mcp-appdata");
            try
            {
                await File.WriteAllTextAsync(Path.Join(home, ".claude.json"),
                    """{"numStartups":3,"mcpServers":{"alpha":{"command":"npx","args":["-y","alpha-server"],"env":{"KEY":"raw-key"}}}}""");
                Directory.CreateDirectory(Path.Join(appData, "Claude"));
                await File.WriteAllTextAsync(Path.Join(appData, "Claude", "claude_desktop_config.json"),
                    """{"mcpServers":{"beta":{"url":"https://example.invalid/mcp","headers":{"Authorization":"Bearer x"}}}}""");
                Directory.CreateDirectory(Path.Join(home, ".cursor"));
                await File.WriteAllTextAsync(Path.Join(home, ".cursor", "mcp.json"), """{"mcpServers":{"gamma":{"command":"gamma"}}}""");
                await using var app = await HostApp.StartAsync("mcp-import", environment: new Dictionary<string, string>
                {
                    ["PISHARP_DESKTOP_MCP_HOME"] = home, ["PISHARP_DESKTOP_MCP_APPDATA"] = appData,
                });
                var project = await app.ProjectAsync();
                var projectId = (string)project["id"]!;
                var folder = (string)project["path"]!;
                Directory.CreateDirectory(Path.Join(folder, ".vscode"));
                await File.WriteAllTextAsync(Path.Join(folder, ".vscode", "mcp.json"), """{"servers":{"delta":{"type":"stdio","command":"delta","args":["--x"]}}}""");
                Directory.CreateDirectory(Path.Join(folder, ".pi"));
                await File.WriteAllTextAsync(Path.Join(folder, ".pi", "mcp.json"), """{"mcpServers":{"epsilon":{"url":"http://127.0.0.1:9/mcp"}}}""");

                var user = (await app.Expect(200, HttpMethod.Get, "/v1/desk/mcp/import")).AsArray();
                Equal("claude-code,claude-desktop,cursor", string.Join(',', user.Select(source => (string)source!["source"]!)), "user files only, where they exist");
                var sources = (await app.Expect(200, HttpMethod.Get, "/v1/desk/mcp/import?projectId=" + projectId)).AsArray();
                Equal("claude-code,claude-desktop,vscode,cursor,pi", string.Join(',', sources.Select(source => (string)source!["source"]!)), "with the project's files");
                var claude = sources[0]!.AsObject();
                Equal(Path.Join(home, ".claude.json"), (string)claude["path"]!, "path");
                var alpha = claude["servers"]!.AsArray().Single()!.AsObject();
                Equal("alpha", (string)alpha["name"]!, "name");
                Equal("stdio", (string)alpha["transport"]!, "transport");
                Equal("npx -y alpha-server", (string)alpha["summary"]!, "summary");
                Equal(false, (bool)alpha["exists"]!, "not imported yet");
                var beta = sources[1]!["servers"]!.AsArray().Single()!.AsObject();
                Equal("http", (string)beta["transport"]!, "an http server");
                Equal("https://example.invalid/mcp", (string)beta["summary"]!, "its url");
                Equal("delta", (string)sources[2]!["servers"]![0]!["name"]!, "vscode's servers key");

                var imported = (await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/import", new JsonObject
                {
                    ["source"] = "claude-code", ["path"] = (string)claude["path"]!, ["names"] = new JsonArray("alpha"), ["scope"] = "user",
                })).AsArray();
                Equal("alpha", (string)imported.Single()!["name"]!, "imported");
                Check(File.ReadAllText(Path.Join(app.Data, "mcp.json")).Contains("raw-key", StringComparison.Ordinal), "copied as written");
                Equal(true, (bool)(await app.Expect(200, HttpMethod.Get, "/v1/desk/mcp/import"))[0]!["servers"]![0]!["exists"]!, "now it exists");
                Equal(409, (await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp/import", new JsonObject
                {
                    ["source"] = "claude-code", ["path"] = (string)claude["path"]!, ["names"] = new JsonArray("alpha"), ["scope"] = "user",
                })).Status, "importing it again");
                var delta = (await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/import", new JsonObject
                {
                    ["source"] = "vscode", ["path"] = (string)sources[2]!["path"]!, ["names"] = new JsonArray("delta"), ["scope"] = "project", ["projectId"] = projectId,
                })).AsArray().Single()!.AsObject();
                Equal("project", (string)delta["scope"]!, "into the project");
                Equal(false, (bool)delta["trusted"]!, "an imported project server still needs trust");
                Equal(400, (await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp/import", new JsonObject
                {
                    ["source"] = "claude-code", ["path"] = Path.Join(app.Data, "mcp.json"), ["names"] = new JsonArray("alpha"), ["scope"] = "user",
                })).Status, "a path the listing doesn't offer");
                Equal(404, (await app.SendAsync(HttpMethod.Post, "/v1/desk/mcp/import", new JsonObject
                {
                    ["source"] = "cursor", ["path"] = Path.Join(home, ".cursor", "mcp.json"), ["names"] = new JsonArray("nope"), ["scope"] = "user",
                })).Status, "a name the file doesn't have");
            }
            finally
            {
                DeleteTemp(home);
                DeleteTemp(appData);
            }
        });

        yield return Case("mcp.restart-after-crash", async () =>
        {
            await using var app = await HostApp.StartAsync("mcp-crash");
            await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers", new JsonObject { ["name"] = "fix", ["scope"] = "user", ["config"] = FixtureConfig() });
            await app.Expect(200, HttpMethod.Patch, "/v1/desk/mcp/servers/fix", new JsonObject
            {
                ["toolPolicy"] = new JsonObject { ["pid"] = "allow", ["crash"] = "allow" },
            });
            Equal("connected", (string)(await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers/fix/restart"))["state"]!, "connected");
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = (string)project["id"]! })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            await Task.Delay(300);
            var first = Pid(await SayAsync(app, sessionId, "tool: fix__pid {}", "pid-1"));
            // The server dies in the middle of a call: the call is an error, never sent again.
            var crashed = await SayAsync(app, sessionId, "tool: fix__crash {}", "crash-1");
            Check(crashed.Contains("Tool finished: fix__crash", StringComparison.Ordinal), "the crash is the call's error: " + crashed);
            await WaitUntilAsync(() => Task.FromResult(!Running(first)), "the server process is gone");
            var restarted = (await app.Expect(200, HttpMethod.Post, "/v1/desk/mcp/servers/fix/restart")).AsObject();
            Equal("connected", (string)restarted["state"]!, "restart connects again: " + restarted.ToJsonString());
            await Task.Delay(300);
            var second = Pid(await SayAsync(app, sessionId, "tool: fix__pid {}", "pid-2"));
            Check(second != first, $"a new server process ({first} then {second})");
            // A server killed from outside: the next call fails, the one after reconnects by itself.
            Process.GetProcessById(second).Kill();
            await WaitUntilAsync(() => Task.FromResult(!Running(second)), "the killed server is gone");
            await SayAsync(app, sessionId, "tool: fix__pid {}", "pid-3");
            var third = await SayAsync(app, sessionId, "tool: fix__pid {}", "pid-4");
            Check(third.Contains("pid=", StringComparison.Ordinal) && Pid(third) != second, "the runtime reconnects on a later call: " + third);
        });
    }

    // ─── Helpers ────────────────────────────────────────────────────────────

    /// <summary>The built fixture: <c>tests/PiSharp.Desktop.Host.McpFixture/bin/&lt;configuration&gt;/net10.0/…McpFixture.dll</c>.</summary>
    private static string FixtureDll()
    {
        var metadata = typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(a => a.Key, a => a.Value);
        return Path.GetFullPath(Path.Join(metadata["McpFixtureProject"]!, "bin", metadata["Configuration"]!, "net10.0", "PiSharp.Desktop.Host.McpFixture.dll"));
    }

    /// <summary>An entry that runs the fixture, with direct tools.</summary>
    private static JsonObject FixtureConfig(JsonObject? env = null)
    {
        var config = new JsonObject { ["command"] = "dotnet", ["args"] = new JsonArray(FixtureDll()), ["exposure"] = "direct" };
        if (env is not null) config["env"] = env;
        return config;
    }

    private static async Task<JsonObject> ServerAsync(HostApp app, string name, string? projectId = null)
    {
        var list = (await app.Expect(200, HttpMethod.Get, "/v1/desk/mcp/servers" + (projectId is null ? "" : "?projectId=" + projectId))).AsArray();
        return list.Single(server => (string)server!["name"]! == name && (string?)server["projectId"] == projectId)!.AsObject();
    }

    /// <summary>Waits until a server is connected and its tools are installed in the sessions that use it.</summary>
    private static async Task WaitConnectedAsync(HostApp app, string name, string? projectId = null)
    {
        await WaitUntilAsync(async () => (string)(await ServerAsync(app, name, projectId))["state"]! == "connected", $"{name} connects", TimeSpan.FromSeconds(60));
        await Task.Delay(300);
    }

    private static async Task<JsonObject> NextApprovalAsync(HostApp app)
    {
        JsonObject? found = null;
        await WaitUntilAsync(async () =>
        {
            found = (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().FirstOrDefault()?.AsObject();
            return found is not null;
        }, "an approval");
        return found!;
    }

    private static Task WaitTranscriptAsync(HostApp app, string sessionId, string text) =>
        WaitUntilAsync(async () => (await app.Get($"/v1/sessions/{sessionId}/agents/1/transcript")).Text.Contains(text, StringComparison.Ordinal),
            "the transcript shows " + text, TimeSpan.FromSeconds(60));

    /// <summary>Sends a message and returns the answer's JSON text once the turn ends.</summary>
    private static async Task<string> SayAsync(HostApp app, string sessionId, string content, string requestId) =>
        (await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
        {
            ["content"] = content, ["requestId"] = requestId, ["waitMs"] = 30000,
        })).ToJsonString();

    private static int Pid(string text)
    {
        var at = text.IndexOf("pid=", StringComparison.Ordinal);
        Check(at >= 0, "a pid in " + text);
        var digits = new string([.. text[(at + 4)..].TakeWhile(char.IsAsciiDigit)]);
        return int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool Running(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }
}
