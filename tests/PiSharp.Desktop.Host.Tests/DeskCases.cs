using System.Text.Json.Nodes;

// Decision 0019 (docs/desktop-host-api.md, section 2): the /v1/desk routes on faux models: projects, threads in place and in a worktree, a
// message that finishes, a writing tool's approval in ask mode, the events stream, models, tools settings and accounts.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> DeskCases()
    {
        yield return Case("desk.projects-crud", async () =>
        {
            await using var app = await HostApp.StartAsync("projects");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/projects")).AsArray().Count, "no projects at first");
            var missing = await app.SendAsync(HttpMethod.Post, "/v1/desk/projects", new JsonObject { ["path"] = Path.Join(app.Root, "nowhere") });
            Equal(400, missing.Status, "a folder that does not exist");
            Equal(400, (await app.SendAsync(HttpMethod.Post, "/v1/desk/projects", new JsonObject())).Status, "no path");
            var folder = Path.Join(app.Root, "My Project");
            Directory.CreateDirectory(folder);
            var project = (await app.Expect(200, HttpMethod.Post, "/v1/desk/projects", new JsonObject { ["path"] = folder })).AsObject();
            Equal("My Project", (string)project["name"]!, "default name");
            Equal(Path.GetFullPath(folder), (string)project["path"]!, "path");
            Equal(false, (bool)project["isGitRepository"]!, "a plain folder");
            Check(project["branch"] is null, "no branch");
            var named = (await app.Expect(200, HttpMethod.Post, "/v1/desk/projects", new JsonObject { ["path"] = folder, ["name"] = "Other" })).AsObject();
            Equal((string)project["id"]!, (string)named["id"]!, "the same folder is the same project");
            var list = (await app.Expect(200, HttpMethod.Get, "/v1/desk/projects")).AsArray();
            Equal(1, list.Count, "one project");
            Equal(204, (await app.SendAsync(HttpMethod.Delete, "/v1/desk/projects/" + (string)project["id"]!)).Status, "delete");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/projects")).AsArray().Count, "deleted");
            Equal(404, (await app.SendAsync(HttpMethod.Delete, "/v1/desk/projects/" + (string)project["id"]!)).Status, "delete again");
            Check(File.Exists(Path.Join(app.Data, "desk.json")), "projects are kept in desk.json");
        });

        yield return Case("desk.thread-in-place", async () =>
        {
            await using var app = await HostApp.StartAsync("in-place");
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!,
                ["workspace"] = "in-place",
                ["model"] = new JsonObject { ["provider"] = "faux", ["modelId"] = "echo" },
                ["name"] = "First thread",
            })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            Equal((string)project["id"]!, (string)thread["projectId"]!, "projectId");
            Equal((string)project["path"]!, (string)thread["cwd"]!, "cwd is the project folder");
            Equal("in-place", (string)thread["workspace"]!, "workspace");
            Equal("First thread", (string)thread["name"]!, "name");
            Equal(1L, (long)thread["agentId"]!, "agentId");
            Equal("echo", (string)thread["model"]!["modelId"]!, "model");
            Check(thread["worktreePath"] is null && thread["taskRunId"] is null, "no worktree, no task run");
            Equal(false, (bool)thread["waiting"]!, "not waiting");
            // The thread is a durable session: the device API knows it.
            Equal(200, (await app.Get("/v1/sessions/" + sessionId)).Status, "the session");
            var renamed = (await app.Expect(200, HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["name"] = "Renamed" })).AsObject();
            Equal("Renamed", (string)renamed["name"]!, "renamed");
            var second = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = (string)project["id"]! })).AsObject();
            Equal("faux", (string)second["model"]!["provider"]!, "the default model is the first connected one");
            var threads = (await app.Expect(200, HttpMethod.Get, "/v1/desk/threads")).AsArray();
            Equal(2, threads.Count, "two threads");
            Equal((string)second["sessionId"]!, (string)threads[0]!["sessionId"]!, "newest first");
            Equal(404, (await app.SendAsync(HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = "p_missing" })).Status, "unknown project");
            Equal(400, (await app.SendAsync(HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!, ["accessMode"] = "sometimes",
            })).Status, "bad access mode");
            Equal(204, (await app.SendAsync(HttpMethod.Delete, "/v1/desk/threads/" + sessionId)).Status, "delete");
            Equal(1, (await app.Expect(200, HttpMethod.Get, "/v1/desk/threads")).AsArray().Count, "one left");
            Check(Directory.Exists((string)project["path"]!), "an in-place thread's folder stays");
        });

        yield return Case("desk.thread-worktree", async () =>
        {
            await using var app = await HostApp.StartAsync("worktree");
            var repo = await GitRepositoryAsync(app.Root);
            var project = await app.ProjectAsync(repo);
            Equal(true, (bool)project["isGitRepository"]!, "a git repository");
            Equal("main", (string?)project["branch"], "its branch");
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!,
                ["workspace"] = "worktree",
                ["branch"] = "feature/desk-test",
            })).AsObject();
            var worktree = (string)thread["worktreePath"]!;
            Equal("worktree", (string)thread["workspace"]!, "workspace");
            Equal(worktree, (string)thread["cwd"]!, "cwd is the worktree");
            Check(worktree.StartsWith(Path.Join(app.Data, "worktrees") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "under <data>\\worktrees: " + worktree);
            Check(File.Exists(Path.Join(worktree, "README.md")), "the worktree has the commit's files");
            Equal("feature/desk-test", (string)thread["branch"]!, "branch");
            Equal("main", (string)thread["baseBranch"]!, "baseBranch");
            var defaulted = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!, ["workspace"] = "worktree",
            })).AsObject();
            Check(((string)defaulted["branch"]!).StartsWith("desk/", StringComparison.Ordinal), "default branch desk/<name>: " + defaulted["branch"]);
            Equal(400, (await app.SendAsync(HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!, ["workspace"] = "worktree", ["baseBranch"] = "no-such-branch",
            })).Status, "an unknown base branch");
            Equal(204, (await app.SendAsync(HttpMethod.Delete, $"/v1/desk/threads/{(string)thread["sessionId"]!}?removeWorktree=true")).Status, "delete");
            Check(!Directory.Exists(worktree), "the worktree is removed");
            Equal(0, await GitAsync(repo, "rev-parse", "--verify", "--quiet", "feature/desk-test"), "the branch is kept");
            var plain = await app.ProjectAsync();
            Equal(400, (await app.SendAsync(HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)plain["id"]!, ["workspace"] = "worktree",
            })).Status, "a worktree of a folder that is not git");
        });

        yield return Case("desk.message-finishes", async () =>
        {
            await using var app = await HostApp.StartAsync("message");
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!, ["firstMessage"] = "first words",
            })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            await WaitUntilAsync(async () => (await app.Get($"/v1/sessions/{sessionId}/agents/1/transcript")).Text.Contains("Echo: first words", StringComparison.Ordinal),
                "the first message is answered");
            var sent = (await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "hello desk", ["requestId"] = "test-1", ["waitMs"] = 20000,
            })).AsObject();
            Check(sent.ToJsonString().Contains("Echo: hello desk", StringComparison.Ordinal), "the answer: " + sent.ToJsonString());
            await WaitUntilAsync(async () => (await app.Expect(200, HttpMethod.Get, "/v1/desk/threads")).AsArray()
                .Any(item => (string)item!["sessionId"]! == sessionId && !(bool)item["busy"]!), "the thread is idle");
        });

        yield return Case("desk.approval-ask-then-allow", async () =>
        {
            await using var app = await HostApp.StartAsync("approval");
            var tools = (await app.Expect(200, HttpMethod.Get, "/v1/desk/settings/tools")).AsObject();
            Equal("ask", (string)tools["approvalMode"]!, "Settings › Tools asks by default");
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = (string)project["id"]! })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            var target = Path.Join((string)project["path"]!, "approved.txt");
            await app.Expect(202, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: write {\"path\":\"approved.txt\",\"content\":\"written\"}", ["requestId"] = "write-1",
            });
            JsonObject? approval = null;
            await WaitUntilAsync(async () =>
            {
                approval = (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().FirstOrDefault()?.AsObject();
                return approval is not null;
            }, "the write waits for approval");
            Equal("write", (string)approval!["tool"]!, "tool");
            Equal(sessionId, (string)approval["sessionId"]!, "sessionId");
            Equal("approved.txt", (string)approval["arguments"]!["path"]!, "arguments");
            Equal("thread", (string)approval["source"]!["kind"]!, "source");
            Check((long)approval["createdAt"]! > 0 && ((string)approval["callId"]!).Length > 0, "createdAt and callId");
            Check(!File.Exists(target), "nothing is written before the answer");
            var waiting = (await app.Expect(200, HttpMethod.Get, "/v1/desk/threads")).AsArray().Single()!.AsObject();
            Equal(true, (bool)waiting["waiting"]!, "the thread is waiting");
            Equal(1, (int)(await app.Expect(200, HttpMethod.Get, "/v1/desk/status"))["approvalsWaiting"]!, "status approvalsWaiting");
            Equal(400, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)approval["id"]!, new JsonObject { ["choice"] = "maybe" })).Status, "a bad choice");
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)approval["id"]!, new JsonObject { ["choice"] = "allow-once" })).Status, "allow once");
            await WaitUntilAsync(() => Task.FromResult(File.Exists(target)), "the write runs");
            Equal("written", await File.ReadAllTextAsync(target), "what was written");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "no approval left");
            var again = await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)approval["id"]!, new JsonObject { ["choice"] = "deny" });
            Check(again.Status is 404 or 409, "answering again: " + again.Status);
            Equal(404, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/nope", new JsonObject { ["choice"] = "deny" })).Status, "an unknown approval");
        });

        yield return Case("desk.approval-deny-and-always", async () =>
        {
            await using var app = await HostApp.StartAsync("approval-deny");
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = (string)project["id"]! })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            async Task<JsonObject> NextApprovalAsync()
            {
                JsonObject? found = null;
                await WaitUntilAsync(async () =>
                {
                    found = (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().FirstOrDefault()?.AsObject();
                    return found is not null;
                }, "an approval");
                return found!;
            }
            await app.Expect(202, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: write {\"path\":\"denied.txt\",\"content\":\"no\"}", ["requestId"] = "deny-1",
            });
            var first = await NextApprovalAsync();
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)first["id"]!,
                new JsonObject { ["choice"] = "deny", ["reason"] = "not now" })).Status, "deny");
            await WaitUntilAsync(async () => (await app.Get($"/v1/sessions/{sessionId}/agents/1/transcript")).Text.Contains("not now", StringComparison.Ordinal),
                "the model gets the reason");
            Check(!File.Exists(Path.Join((string)project["path"]!, "denied.txt")), "a denied write does not run");
            await app.Expect(202, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: write {\"path\":\"always.txt\",\"content\":\"one\"}", ["requestId"] = "always-1",
            });
            var second = await NextApprovalAsync();
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)second["id"]!, new JsonObject { ["choice"] = "always" })).Status, "always");
            await WaitUntilAsync(() => Task.FromResult(File.Exists(Path.Join((string)project["path"]!, "always.txt"))), "the always write runs");
            // The grant covers this thread's later write calls: no approval appears for the next one.
            await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: write {\"path\":\"always.txt\",\"content\":\"two\"}", ["requestId"] = "always-2", ["waitMs"] = 20000,
            });
            Equal("two", await File.ReadAllTextAsync(Path.Join((string)project["path"]!, "always.txt")), "the granted write ran without asking");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "no approval");
        });

        yield return Case("desk.thread-access-mode-auto", async () =>
        {
            await using var app = await HostApp.StartAsync("access-auto");
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!, ["accessMode"] = "auto",
            })).AsObject();
            Equal("auto", (string?)thread["accessMode"], "the thread's access mode");
            await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{(string)thread["sessionId"]!}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: write {\"path\":\"auto.txt\",\"content\":\"auto\"}", ["requestId"] = "auto-1", ["waitMs"] = 20000,
            });
            Equal("auto", await File.ReadAllTextAsync(Path.Join((string)project["path"]!, "auto.txt")), "an auto thread writes without asking");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "no approval");
        });

        yield return Case("desk.events-snapshot", async () =>
        {
            await using var app = await HostApp.StartAsync("events");
            var project = await app.ProjectAsync();
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(app.Base, "/v1/desk/events"));
            using var response = await app.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            Equal(200, (int)response.StatusCode, "events status");
            Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType, "content type");
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            async Task<(string Kind, JsonNode Data)> NextAsync()
            {
                string? kind = null;
                while (true)
                {
                    var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)) ?? throw new EndOfStreamException("The stream ended.");
                    if (line.StartsWith("event: ", StringComparison.Ordinal)) kind = line[7..];
                    else if (line.StartsWith("data: ", StringComparison.Ordinal) && kind is not null) return (kind, JsonNode.Parse(line[6..])!);
                }
            }
            var snapshot = new List<string>();
            for (var index = 0; index < 4; index++)
            {
                var (kind, data) = await NextAsync();
                snapshot.Add(kind);
                if (kind == "status") Equal(true, (bool)data["faux"]!, "status snapshot");
                if (kind is "approvals" or "threads") Equal(0, data.AsArray().Count, kind + " snapshot is empty");
            }
            Equal("approvals,threads,status,tasks", string.Join(',', snapshot), "one snapshot of each on connect");
            var created = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = (string)project["id"]! })).AsObject();
            while (true)
            {
                var (kind, data) = await NextAsync();
                if (kind == "threads" && data.AsArray().Any(item => (string)item!["sessionId"]! == (string)created["sessionId"]!)) break;
            }
        });

        yield return Case("desk.models-and-tools-settings", async () =>
        {
            await using var app = await HostApp.StartAsync("models");
            var models = (await app.Expect(200, HttpMethod.Get, "/v1/desk/models")).AsObject();
            var providers = models["providers"]!.AsArray();
            Equal(1, providers.Count, "only the faux provider with --faux");
            var faux = providers[0]!.AsObject();
            Equal("faux", (string)faux["id"]!, "provider id");
            Equal(true, (bool)faux["connected"]!, "faux needs no account");
            Check(faux["models"]!.AsArray().Any(model => (string)model!["id"]! == "echo" && (int)model["contextWindow"]! > 0), "echo is listed");
            var echoModel = faux["models"]!.AsArray().OfType<JsonObject>().Single(m => (string)m["id"]! == "echo");
            Equal("off", string.Join(",", echoModel["thinkingLevels"]!.AsArray().Select(n => n!.GetValue<string>())), "echo thinkingLevels");
            var thinkingModel = faux["models"]!.AsArray().OfType<JsonObject>().Single(m => (string)m["id"]! == "echo-thinking");
            Equal(true, (bool)thinkingModel["reasoning"]!, "a reasoning model");
            Equal("off,minimal,low,medium,high", string.Join(",", thinkingModel["thinkingLevels"]!.AsArray().Select(n => n!.GetValue<string>())), "echo-thinking thinkingLevels");
            Equal("faux", (string)models["default"]!["provider"]!, "default provider");
            var tools = (await app.Expect(200, HttpMethod.Get, "/v1/desk/settings/tools")).AsObject();
            Check(tools["workingDirectory"] is not null && tools["allowList"] is JsonArray, "tools settings shape: " + tools.ToJsonString());
            var saved = (await app.Expect(200, HttpMethod.Put, "/v1/desk/settings/tools", new JsonObject
            {
                ["workingDirectory"] = app.Root, ["approvalMode"] = "allowList",
                ["allowList"] = new JsonArray(new JsonObject { ["tool"] = "bash", ["command"] = "dotnet test *" }),
            })).AsObject();
            Equal("allowList", (string)saved["approvalMode"]!, "saved mode");
            var read = (await app.Expect(200, HttpMethod.Get, "/v1/desk/settings/tools")).AsObject();
            Equal("dotnet test *", (string)read["allowList"]![0]!["command"]!, "saved allow-list");
            Equal(400, (await app.SendAsync(HttpMethod.Put, "/v1/desk/settings/tools", new JsonObject { ["workingDirectory"] = "relative" })).Status,
                "a relative working directory");
            Equal(400, (await app.SendAsync(HttpMethod.Put, "/v1/desk/settings/tools", new JsonObject { ["approvalMode"] = "sometimes" })).Status, "a bad mode");
        });

        yield return Case("desk.accounts", async () =>
        {
            await using var app = await HostApp.StartAsync("accounts");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/accounts")).AsArray().Count, "no accounts, and no environment accounts with --faux");
            const string key = "sk-desk-test-0123456789abcdefghijklmnop";
            var account = (await app.Expect(200, HttpMethod.Post, "/v1/desk/accounts/api-key", new JsonObject
            {
                ["provider"] = "openai", ["key"] = key, ["label"] = "Test key",
            })).AsObject();
            Equal("openai", (string)account["provider"]!, "provider");
            Equal("apiKey", (string)account["kind"]!, "kind");
            Equal("connected", (string)account["status"]!, "status");
            Equal("Test key", (string)account["label"]!, "label");
            Check(!account.ToJsonString().Contains(key, StringComparison.Ordinal), "the key is never sent back");
            var list = (await app.Expect(200, HttpMethod.Get, "/v1/desk/accounts")).AsArray();
            Equal(1, list.Count, "one account");
            Check(!list.ToJsonString().Contains(key, StringComparison.Ordinal), "nor listed");
            Check(!File.ReadAllText(Path.Join(app.Data, "credentials.json")).Contains(key, StringComparison.Ordinal), "credentials.json holds it encrypted");
            Equal(400, (await app.SendAsync(HttpMethod.Post, "/v1/desk/accounts/api-key", new JsonObject { ["provider"] = "openai" })).Status, "no key");
            Equal(204, (await app.SendAsync(HttpMethod.Delete, "/v1/desk/accounts/" + (string)account["id"]!)).Status, "delete");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/accounts")).AsArray().Count, "deleted");
            Equal(404, (await app.SendAsync(HttpMethod.Delete, "/v1/desk/accounts/" + (string)account["id"]!)).Status, "delete again");
            var signIn = await app.SendAsync(HttpMethod.Post, "/v1/desk/accounts/sign-in", new JsonObject { ["provider"] = "github-copilot", ["method"] = "deviceCode" });
            Equal(400, signIn.Status, "no sign-in offline (--faux)");
            Equal(400, (await app.SendAsync(HttpMethod.Post, "/v1/desk/accounts/sign-in", new JsonObject { ["provider"] = "openai-codex", ["method"] = "fax" })).Status,
                "a bad method");
            Equal(404, (await app.SendAsync(HttpMethod.Get, "/v1/desk/accounts/sign-in/nope")).Status, "an unknown flow");
        });

        yield return Case("desk.thinking-levels-including-max-and-clamping", async () =>
        {
            await using var app = await HostApp.StartAsync("thinking-levels");
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!,
                ["model"] = new JsonObject { ["provider"] = "faux", ["modelId"] = "echo-thinking" },
                ["thinkingLevel"] = "max",
            })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            var agent = (await app.Expect(200, HttpMethod.Get, $"/v1/sessions/{sessionId}/agents/1")).AsObject();
            Equal("high", (string)agent["config"]!["thinkingLevel"]!, "max clamps to echo-thinking's highest supported level (high)");

            foreach (var level in new[] { "off", "minimal", "low", "medium", "high", "xhigh", "max" })
            {
                var updated = (await app.Expect(200, HttpMethod.Patch, $"/v1/sessions/{sessionId}/agents/1/config",
                    new JsonObject { ["thinkingLevel"] = level })).AsObject();
                Equal(level, (string)updated["thinkingLevel"]!, $"PATCH config accepts {level}");
            }
            Equal(400, (await app.SendAsync(HttpMethod.Patch, $"/v1/sessions/{sessionId}/agents/1/config",
                new JsonObject { ["thinkingLevel"] = "turbo" })).Status, "unknown level is rejected with 400");
        });
    }
}
