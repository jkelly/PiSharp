using System.Text.Json.Nodes;

// Decision 0019 (docs/desktop-host-api.md, section 2): a thread's lifecycle on faux models. Marking a thread done and reopening it, archiving
// it (which stops its work and drops its approvals) and restoring it, the flags' checks, and DELETE, which removes the session for good.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> ThreadStateCases()
    {
        yield return Case("desk.thread-settle-archive-restore", async () =>
        {
            await using var app = await HostApp.StartAsync("thread-state");
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = (string)project["id"]! })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            Check(thread["settledAt"] is null && thread["archivedAt"] is null, "a new thread is open");

            var settled = (await app.Expect(200, HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["settled"] = true })).AsObject();
            var settledAt = (long)settled["settledAt"]!;
            Check(settledAt > 0 && settled["archivedAt"] is null, "marked done");
            var again = (await app.Expect(200, HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["settled"] = true })).AsObject();
            Equal(settledAt, (long)again["settledAt"]!, "marking it done again keeps the first time");

            var archived = (await app.Expect(200, HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["archived"] = true, ["name"] = "Old work" })).AsObject();
            Check((long)archived["archivedAt"]! > 0, "archived");
            Equal(settledAt, (long)archived["settledAt"]!, "archiving leaves done as it was");
            Equal("Old work", (string)archived["name"]!, "a rename in the same request");
            var listed = (await app.Expect(200, HttpMethod.Get, "/v1/desk/threads")).AsArray().Single()!.AsObject();
            Check(listed["archivedAt"] is not null, "GET lists archived threads with their flag");
            Equal(200, (await app.Get("/v1/sessions/" + sessionId)).Status, "an archived thread keeps its session");

            var restored = (await app.Expect(200, HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["archived"] = false, ["settled"] = false })).AsObject();
            Check(restored["archivedAt"] is null && restored["settledAt"] is null, "restored and reopened");
            Equal(400, (await app.SendAsync(HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["settled"] = "yes" })).Status, "settled must be a bool");
            Equal(404, (await app.SendAsync(HttpMethod.Patch, "/v1/desk/threads/s_missing", new JsonObject { ["archived"] = true })).Status, "an unknown thread");
            // desk.json keeps the flags across a restart.
            await app.Expect(200, HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["settled"] = true });
            Check(File.ReadAllText(Path.Join(app.Data, "desk.json")).Contains("\"settledAt\"", StringComparison.Ordinal), "desk.json has the flag");
        });

        yield return Case("desk.thread-archive-stops-its-work", async () =>
        {
            await using var screen = FakeScreen.Create("thread-archive-stop");
            await using var app = await HostApp.StartAsync("thread-archive-stop", environment: screen.Environment);
            var sessionId = await ComputerThreadAsync(app, "auto", enabled: true);
            await PostAsync(app, sessionId, "tool: computer_screenshot {}", "look-1");
            await ApprovalAsync(app, "the screenshot asks");
            var archived = (await app.Expect(200, HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["archived"] = true })).AsObject();
            Check(archived["archivedAt"] is not null, "archived");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "its approval is dropped");
            await WaitUntilAsync(async () => !(bool)(await app.Expect(200, HttpMethod.Get, "/v1/desk/threads")).AsArray().Single()!["busy"]!,
                "its run is stopped");
            Check(screen.Actions().All(action => (string?)action["action"] != "capture"), "the screen was never read");
        });

        yield return Case("desk.thread-delete-is-permanent", async () =>
        {
            await using var app = await HostApp.StartAsync("thread-delete");
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject { ["projectId"] = (string)project["id"]! })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            await app.Expect(200, HttpMethod.Patch, "/v1/desk/threads/" + sessionId, new JsonObject { ["archived"] = true });
            Equal(204, (await app.SendAsync(HttpMethod.Delete, "/v1/desk/threads/" + sessionId)).Status, "delete");
            Equal(404, (await app.Get("/v1/sessions/" + sessionId)).Status, "the session is gone");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/threads")).AsArray().Count, "no threads");
            var archive = Path.Join(app.Data, "archive");
            Check(!Directory.Exists(archive) || !Directory.EnumerateFileSystemEntries(archive).Any(entry => Path.GetFileName(entry).StartsWith(sessionId, StringComparison.Ordinal)),
                "nothing of it is left in the archive");
            Check(!File.ReadAllText(Path.Join(app.Data, "desk.json")).Contains(sessionId, StringComparison.Ordinal), "its desk record is gone");
            Equal(404, (await app.SendAsync(HttpMethod.Delete, "/v1/desk/threads/" + sessionId)).Status, "deleting it again");
        });
    }
}
