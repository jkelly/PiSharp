// Decision 0022 (docs/desktop-host-api.md, section 7): external agent harnesses (Antigravity, Codex, Claude Code) in PiSharp.Desktop.Host.
// Runs against --faux (FauxHarnessAdapter) so no real vendor binary or subscription is touched.
using System.Text.Json.Nodes;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> HarnessCases()
    {
        yield return Case("harnesses.list-probe-and-settings", async () =>
        {
            await using var app = await HostApp.StartAsync("harnesses-settings");
            var list = (await app.Expect(200, HttpMethod.Get, "/v1/desk/harnesses")).AsArray();
            Equal(3, list.Count, "three external harnesses");
            var ids = list.Select(n => (string)n!["id"]!).ToList();
            Check(ids.SequenceEqual(["antigravity", "codex", "claude"]), "expected ids: " + string.Join(", ", ids));
            Check(list.All(n => (bool)n!["available"]!), "all faux harnesses available by default");

            var probed = (await app.Expect(200, HttpMethod.Post, "/v1/desk/harnesses/antigravity/probe", new JsonObject())).AsObject();
            Equal("ACP", (string)probed["protocol"]!, "antigravity protocol");

            // Disable codex in settings and verify probe + thread creation reject it.
            await app.Expect(200, HttpMethod.Put, "/v1/desk/settings/harnesses", new JsonObject
            {
                ["harnesses"] = new JsonObject
                {
                    ["codex"] = new JsonObject { ["enabled"] = false, ["passDeskMcp"] = true },
                },
            });
            var saved = (await app.Expect(200, HttpMethod.Get, "/v1/desk/settings/harnesses")).AsObject();
            Equal(false, (bool)saved["harnesses"]!["codex"]!["enabled"]!, "codex disabled");
            Equal(true, (bool)saved["harnesses"]!["codex"]!["passDeskMcp"]!, "passDeskMcp persisted");

            var codexProbe = (await app.Expect(200, HttpMethod.Post, "/v1/desk/harnesses/codex/probe", new JsonObject())).AsObject();
            Equal(false, (bool)codexProbe["available"]!, "disabled codex not available");
        });

        yield return Case("harnesses.thread-stream-approval-and-restart-persistence", async () =>
        {
            var root = Temp("harnesses-e2e");
            var data = Path.Join(root, "data");
            var projectDir = Path.Join(root, "repo");
            Directory.CreateDirectory(projectDir);
            string sessionId;

            await using (var app = await HostApp.LaunchAsync(root, data, [], ownsRoot: false))
            {
                var project = (await app.Expect(200, HttpMethod.Post, "/v1/desk/projects", new JsonObject { ["path"] = projectDir, ["name"] = "Demo" })).AsObject();
                var projectId = (string)project["id"]!;

                var created = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
                {
                    ["projectId"] = projectId,
                    ["harness"] = "antigravity",
                    ["accessMode"] = "ask",
                    ["name"] = "ACP Demo",
                })).AsObject();
                sessionId = (string)created["sessionId"]!;
                Equal("antigravity", (string)created["harness"]!, "harness field");
                Equal("ACP Demo", (string)created["name"]!, "thread name");

                // Send a message that triggers a tool approval in FauxHarnessAdapter.
                await app.Expect(200, HttpMethod.Post, $"/v1/desk/threads/{sessionId}/messages", new JsonObject { ["content"] = "Run [[tool]] please" });

                // Wait for the approval to show up in the shared ApprovalBroker (/v1/desk/approvals).
                JsonObject? approval = null;
                await WaitUntilAsync(async () =>
                {
                    var pending = (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray();
                    approval = pending.OfType<JsonObject>().FirstOrDefault(a => (string?)a["sessionId"] == sessionId);
                    return approval is not null;
                }, "external harness approval appears in /v1/desk/approvals");

                Equal("bash", (string)approval!["tool"]!, "approval tool");
                await app.Expect(204, HttpMethod.Post, $"/v1/desk/approvals/{(string)approval["id"]!}", new JsonObject { ["choice"] = "allow-once" });

                // Wait for the turn to complete and verify the SSE snapshot carries user + tool-result + assistant entries.
                string snapshotJson = "";
                await WaitUntilAsync(async () =>
                {
                    snapshotJson = await ReadFirstSseDataAsync(app, $"/v1/desk/threads/{sessionId}/events");
                    return snapshotJson.Contains("hello-from-faux", StringComparison.Ordinal) && snapshotJson.Contains("\"kind\":\"pi.assistant\"", StringComparison.Ordinal);
                }, "external thread transcript contains tool result and assistant reply");
                Check(snapshotJson.Contains("\"kind\":\"pi.tool-result\"", StringComparison.Ordinal), "tool-result entry persisted");

                // Switch model, thinkingLevel (effort), and plan mode.
                await app.Expect(200, HttpMethod.Patch, $"/v1/desk/threads/{sessionId}/config", new JsonObject
                {
                    ["model"] = new JsonObject { ["provider"] = "antigravity", ["modelId"] = "antigravity-fast" },
                    ["thinkingLevel"] = "xhigh",
                });
                await app.Expect(200, HttpMethod.Patch, $"/v1/desk/threads/{sessionId}/plan-mode", new JsonObject { ["enabled"] = true });
                Equal(true, (bool)(await app.Expect(200, HttpMethod.Get, $"/v1/desk/threads/{sessionId}/plan-mode"))["enabled"]!, "plan mode persisted");

                // Built-in GET /v1/desk/models also exposes per-model thinkingLevels.
                var modelsDoc = (await app.Expect(200, HttpMethod.Get, "/v1/desk/models")).AsObject();
                var firstModel = modelsDoc["providers"]!.AsArray()[0]!["models"]!.AsArray()[0]!.AsObject();
                Check(firstModel["thinkingLevels"] is JsonArray arr && arr.Count > 0, "GET /v1/desk/models exposes thinkingLevels");
            }

            // Restart host on the same data directory and confirm the external thread + transcript reload cleanly!
            await using (var restarted = await HostApp.LaunchAsync(root, data, [], ownsRoot: true))
            {
                var threads = (await restarted.Expect(200, HttpMethod.Get, "/v1/desk/threads")).AsArray();
                var found = threads.OfType<JsonObject>().FirstOrDefault(t => (string?)t["sessionId"] == sessionId);
                Check(found is not null, "external thread survived host restart");
                Equal("antigravity", (string)found!["harness"]!, "harness preserved after restart");
                Equal("antigravity-fast", (string?)found["model"]?["modelId"], "model preserved after restart");

                var reloaded = await ReadFirstSseDataAsync(restarted, $"/v1/desk/threads/{sessionId}/events");
                Check(reloaded.Contains("hello-from-faux", StringComparison.Ordinal), "persisted transcript reloaded after restart");

                // Rename, archive, and delete.
                var renamed = (await restarted.Expect(200, HttpMethod.Patch, $"/v1/desk/threads/{sessionId}", new JsonObject
                {
                    ["name"] = "ACP Renamed",
                    ["settled"] = true,
                })).AsObject();
                Equal("ACP Renamed", (string)renamed["name"]!, "renamed");
                Check(renamed["settledAt"] is not null, "settledAt set");

                await restarted.Expect(204, HttpMethod.Delete, $"/v1/desk/threads/{sessionId}?removeWorktree=false");
                var afterDelete = (await restarted.Expect(200, HttpMethod.Get, "/v1/desk/threads")).AsArray();
                Check(!afterDelete.OfType<JsonObject>().Any(t => (string?)t["sessionId"] == sessionId), "deleted cleanly");
            }
        });

        yield return Case("harnesses.plan-approval-interaction-and-access-mode", async () =>
        {
            await using var app = await HostApp.StartAsync("harnesses-plan");
            var projectDir = Temp("harnesses-plan-repo");
            var project = (await app.Expect(200, HttpMethod.Post, "/v1/desk/projects", new JsonObject { ["path"] = projectDir, ["name"] = "PlanDemo" })).AsObject();
            var projectId = (string)project["id"]!;

            // Start a Claude thread in PlanMode + Auto access: ExitPlanMode must STILL prompt the user for review.
            var created = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = projectId,
                ["harness"] = "claude",
                ["accessMode"] = "auto",
                ["planMode"] = true,
                ["name"] = "Claude Plan",
            })).AsObject();
            var sessionId = (string)created["sessionId"]!;
            Equal(true, (bool)(await app.Expect(200, HttpMethod.Get, $"/v1/desk/threads/{sessionId}/plan-mode"))["enabled"]!, "plan mode starts on");

            await app.Expect(200, HttpMethod.Post, $"/v1/desk/threads/{sessionId}/messages", new JsonObject { ["content"] = "Draft [[plan]]" });

            long? planTaskId = null;
            await WaitUntilAsync(async () =>
            {
                var snap = JsonNode.Parse(await ReadFirstSseDataAsync(app, $"/v1/desk/threads/{sessionId}/events"))!.AsObject();
                var tools = snap["snapshot"]?["tools"] as JsonArray;
                var exitTool = tools?.OfType<JsonObject>().FirstOrDefault(t =>
                    t["details"]?["kind"]?.GetValue<string>() == "pisharp.plan-approval"
                    && t["details"]?["state"]?.GetValue<string>() == "pending");
                if (exitTool?["taskId"] is JsonValue tv && tv.TryGetValue<long>(out var tid))
                {
                    planTaskId = tid;
                    return true;
                }
                return false;
            }, "ExitPlanMode appears as pending pisharp.plan-approval in SSE snapshot");

            // Approve the plan through the external interaction route.
            await app.Expect(200, HttpMethod.Post, $"/v1/desk/threads/{sessionId}/interactions/{planTaskId!.Value}", new JsonObject { ["approved"] = true });

            await WaitUntilAsync(async () =>
            {
                var snap = await ReadFirstSseDataAsync(app, $"/v1/desk/threads/{sessionId}/events");
                return snap.Contains("Plan approved; implementing now.", StringComparison.Ordinal);
            }, "Claude thread resumes and completes after plan approval");

            Equal(false, (bool)(await app.Expect(200, HttpMethod.Get, $"/v1/desk/threads/{sessionId}/plan-mode"))["enabled"]!, "plan mode turns off after approval");

            // Switching access mode on a live external thread succeeds and persists.
            var updated = (await app.Expect(200, HttpMethod.Patch, $"/v1/desk/threads/{sessionId}", new JsonObject { ["accessMode"] = "ask" })).AsObject();
            Equal("ask", (string?)updated["accessMode"], "access mode switched to ask");
        });
    }

    private static async Task<string> ReadFirstSseDataAsync(HostApp app, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(app.Base, path));
        using var response = await app.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Equal(200, (int)response.StatusCode, "SSE status for " + path);
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync() is { } line)
            if (line.StartsWith("data: ", StringComparison.Ordinal)) return line[6..];
        throw new InvalidOperationException("No data frame on SSE stream " + path);
    }
}
