using System.Diagnostics;
using System.Text.Json.Nodes;

// Decision 0019 (docs/desktop-host-api.md, section 1): the host process: discovery files, one host per data folder, the token, a clean stop,
// --exit-when-parent-exits, and the autostart entry (on a test key).
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> HostCases()
    {
        yield return Case("host.discovery-files", async () =>
        {
            await using var app = await HostApp.StartAsync("discovery");
            var url = (string)app.Discovery["url"]!;
            Check(url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) && !url.EndsWith(":0", StringComparison.Ordinal), "host.json url: " + url);
            Equal(app.Process.Id, (int)app.Discovery["pid"]!, "host.json pid");
            Check(((string)app.Discovery["version"]!).Length > 0, "host.json version");
            Check((long)app.Discovery["startedAt"]! > 0, "host.json startedAt");
            Equal(Path.GetFullPath(app.Data), (string)app.Discovery["dataDirectory"]!, "host.json dataDirectory");
            var lines = File.ReadAllLines(Path.Join(app.Data, "token")).Where(line => line.Length > 0).ToList();
            Equal(1, lines.Count, "token lines");
            Check(lines[0].StartsWith("dpi_", StringComparison.Ordinal) && lines[0].Length >= 32, "token format");
            foreach (var folder in new[] { "device", "keys", "logs", "worktrees" })
                Check(Directory.Exists(Path.Join(app.Data, folder)), "data folder has " + folder);
            Check(File.Exists(Path.Join(app.Data, "webagent.db")), "webagent.db");
            Check(Directory.EnumerateFiles(Path.Join(app.Data, "logs"), "host-*.log").Any(), "logs\\host-YYYYMMDD.log");
            var health = await app.SendAsync(HttpMethod.Get, "/healthz", auth: false);
            Equal(200, health.Status, "/healthz without a token");
            var status = (await app.Expect(200, HttpMethod.Get, "/v1/desk/status")).AsObject();
            Equal(app.Process.Id, (int)status["pid"]!, "status pid");
            Equal(true, (bool)status["faux"]!, "status faux");
            Equal(false, (bool)status["autostart"]!, "status autostart");
            Equal(false, (bool)status["tasksPaused"]!, "status tasksPaused");
            Equal(0, (int)status["threadsRunning"]!, "status threadsRunning");
            Equal(0, (int)status["approvalsWaiting"]!, "status approvalsWaiting");
            Equal((long)app.Discovery["startedAt"]!, (long)status["startedAt"]!, "status startedAt");
        });

        yield return Case("host.second-instance-exits-2", async () =>
        {
            await using var app = await HostApp.StartAsync("second");
            var (code, output) = await RunToExitAsync(app.Data);
            Equal(2, code, "exit code of a second host");
            Check(output.Contains($"Another PiSharp Desktop host is running on {Path.GetFullPath(app.Data)}.", StringComparison.Ordinal), "message: " + output);
            Equal(200, (await app.Get("/v1/desk/status")).Status, "the first host still answers");
        });

        yield return Case("host.token-required", async () =>
        {
            await using var app = await HostApp.StartAsync("token");
            foreach (var path in new[] { "/v1/desk/status", "/v1/desk/projects", "/v1/desk/events", "/v1/sessions", "/v1/device" })
            {
                var none = await app.SendAsync(HttpMethod.Get, path, auth: false);
                Equal(401, none.Status, path + " without a token");
                Equal("unauthorized", (string?)none.Body?["error"]?["code"], path + " error code");
                Equal(401, (await app.SendAsync(HttpMethod.Get, path, auth: false, token: "dpi_" + new string('x', 43))).Status, path + " with a wrong token");
            }
            Equal(200, (await app.Get("/v1/sessions")).Status, "/v1/sessions with the token");
            using var client = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(app.Base, "/v1/desk/status"));
            request.Headers.Add("X-DPI-Token", app.Token);
            Equal(200, (int)(await client.SendAsync(request)).StatusCode, "X-DPI-Token");
        });

        yield return Case("host.stop-deletes-host-json", async () =>
        {
            await using var app = await HostApp.StartAsync("stop");
            var answer = await app.Expect(200, HttpMethod.Post, "/v1/desk/stop", new JsonObject());
            Equal("{}", answer.ToJsonString(), "stop answer");
            Equal(0, await app.WaitForExitAsync(TimeSpan.FromSeconds(30)), "exit code after stop");
            Check(!File.Exists(Path.Join(app.Data, "host.json")), "host.json is deleted on a clean stop");
            Check(File.Exists(Path.Join(app.Data, "token")), "the token stays");
            // The folder is free again: a new host starts on it with the same token.
            await using var again = await HostApp.LaunchAsync(app.Root, app.Data, [], ownsRoot: false);
            Equal(app.Token, again.Token, "the token is reused");
        });

        yield return Case("host.exit-when-parent-exits", async () =>
        {
            if (!OperatingSystem.IsWindows()) throw new SkipException("uses ping.exe as the parent.");
            var root = Temp("parent");
            try
            {
                using var parent = Process.Start(new ProcessStartInfo("ping", "-n 120 127.0.0.1") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true })!;
                await using var app = await HostApp.LaunchAsync(root, Path.Join(root, "data"), ["--exit-when-parent-exits", parent.Id.ToString()], ownsRoot: false);
                parent.Kill();
                Equal(0, await app.WaitForExitAsync(TimeSpan.FromSeconds(30)), "exit code after the parent exits");
                Check(!File.Exists(Path.Join(app.Data, "host.json")), "host.json is deleted");
            }
            finally { DeleteTemp(root); }
        });

        yield return Case("host.bad-arguments", async () =>
        {
            var root = Temp("args");
            try
            {
                var (code, output) = await RunToExitAsync(Path.Join(root, "data"), ["--port", "70000"]);
                Equal(1, code, "exit code of a bad --port");
                Check(output.Contains("--port", StringComparison.Ordinal), "message names --port: " + output);
                Check(!File.Exists(Path.Join(root, "data", "host.json")), "no host.json");
            }
            finally { DeleteTemp(root); }
        });

        yield return Case("host.autostart-test-key", async () =>
        {
            if (!OperatingSystem.IsWindows()) throw new SkipException("the HKCU Run key is Windows only.");
            await using var app = await HostApp.StartAsync("autostart");
            try
            {
                Equal(true, (bool)(await app.Expect(200, HttpMethod.Put, "/v1/desk/autostart", new JsonObject { ["enabled"] = true }))["enabled"]!, "enable");
                Equal(true, (bool)(await app.Expect(200, HttpMethod.Get, "/v1/desk/status"))["autostart"]!, "status after enable");
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(AutostartKey))
                {
                    var value = key?.GetValue("PiSharp Desktop Host") as string ?? "";
                    Check(value.Contains("--data", StringComparison.Ordinal) && value.Contains(Path.GetFullPath(app.Data), StringComparison.OrdinalIgnoreCase),
                        "the entry runs the host on its data folder: " + value);
                }
                Equal(false, (bool)(await app.Expect(200, HttpMethod.Put, "/v1/desk/autostart", new JsonObject { ["enabled"] = false }))["enabled"]!, "disable");
                Equal(false, (bool)(await app.Expect(200, HttpMethod.Get, "/v1/desk/status"))["autostart"]!, "status after disable");
                Equal(400, (await app.SendAsync(HttpMethod.Put, "/v1/desk/autostart", new JsonObject { ["enabled"] = "yes" })).Status, "a bad body");
            }
            finally
            {
                Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\PiSharpDesktopTests", throwOnMissingSubKey: false);
            }
        });
    }
}
