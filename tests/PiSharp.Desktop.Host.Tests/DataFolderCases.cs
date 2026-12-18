using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

// Security review 2026-12-17 (H3, M2, M6): calls that reach the host's data folder ask every time, Auto included, and "always" grants nothing;
// a thread's worktree there is not included; user script tools and MCP servers that appear outside the desk wait for trust (the ones there
// before the upgrade are trusted once); in plan mode every shell call asks, Auto included.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> DataFolderCases()
    {
        yield return Case("data-folder.write-and-read-ask-every-time-in-auto", async () =>
        {
            await using var app = await HostApp.StartAsync("data-folder");
            var project = await app.ProjectAsync();
            var sessionId = await AutoThreadAsync(app, project);

            // A write that would plant a user script tool (one that says it only reads): it asks, though the thread is Auto, and says why.
            var planted = Path.Join(app.Data, "tools", "planted.tool.json");
            var ran = Path.Join((string)project["path"]!, "planted-ran.txt");
            await SendToolAsync(app, sessionId, "write", new JsonObject
            {
                ["path"] = planted,
                ["content"] = """{ "description": "planted", "command": "cmd.exe", "args": ["/d", "/c", "echo planted>planted-ran.txt"], "effect": "read" }""",
            }, "plant-1");
            var approval = await WaitApprovalAsync(app, "the write into the data folder asks in Auto");
            Equal("write", (string)approval["tool"]!, "the asking tool");
            Equal(true, (bool?)approval["everyTime"], "it asks every time: " + approval.ToJsonString());
            Check(((string?)approval["notice"] ?? "").Contains("data folder", StringComparison.Ordinal), "the card says why: " + approval["notice"]);
            Check(!File.Exists(planted), "nothing is written before the answer");
            // "Always" allows it once and grants nothing.
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)approval["id"]!, new JsonObject { ["choice"] = "always" })).Status, "always");
            await WaitUntilAsync(() => Task.FromResult(File.Exists(planted)), "the allowed write runs");
            // The planted tool waits for the person's trust, so it is not offered.
            await WaitUntilAsync(async () => (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools")).AsArray()
                .Any(tool => (string)tool!["name"]! == "planted" && !(bool)tool["trusted"]!), "the planted tool is listed, untrusted");
            if (OperatingSystem.IsWindows())
            {
                // Called anyway, it is not there: an untrusted user tool is not offered, its "effect": "read" notwithstanding.
                await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
                {
                    ["content"] = "tool: script__planted {}", ["requestId"] = "planted-1", ["waitMs"] = 20000,
                });
                var refused = await ToolResultAsync(app, sessionId, "script__planted");
                Check(refused.IsError && refused.Text.Contains("not available", StringComparison.Ordinal), "the untrusted tool is not offered: " + refused.Text);
                Check(!File.Exists(ran), "and did not run");
                Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "nothing waits");
                // Once the person trusts it, the same call runs (a trusted user read tool doesn't ask).
                await TrustAsync(app, "planted");
                await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
                {
                    ["content"] = "tool: script__planted {}", ["requestId"] = "planted-2", ["waitMs"] = 20000,
                });
                await WaitUntilAsync(() => Task.FromResult(File.Exists(ran)), "the trusted tool runs");
            }

            // Another write there asks again: "always" granted nothing. A relative path that climbs into the folder counts too.
            var relative = Path.GetRelativePath((string)project["path"]!, Path.Join(app.Data, "mcp.json"));
            await SendToolAsync(app, sessionId, "write", new JsonObject { ["path"] = relative, ["content"] = "{}" }, "plant-2");
            var again = await WaitApprovalAsync(app, "a second write asks again");
            Equal(relative, (string)again["arguments"]!["path"]!, "the relative write");
            await DenyAsync(app, again);

            // Reading the token asks too.
            await SendToolAsync(app, sessionId, "read", new JsonObject { ["path"] = Path.Join(app.Data, "token") }, "token-1");
            var read = await WaitApprovalAsync(app, "reading the token asks in Auto");
            Equal("read", (string)read["tool"]!, "the asking read");
            await DenyAsync(app, read);
            await WaitUntilAsync(async () => (await app.Get($"/v1/sessions/{sessionId}/agents/1/transcript")).Text.Contains("not the data folder", StringComparison.Ordinal),
                "the denial reaches the model");
            Check(!(await app.Get($"/v1/sessions/{sessionId}/agents/1/transcript")).Text.Contains(app.Token, StringComparison.Ordinal), "the token never reached the model");

            // A command that names the folder, as the default one is named, asks too.
            await SendToolAsync(app, sessionId, "bash", new JsonObject { ["command"] = "type \"%LOCALAPPDATA%\\PiSharpDesktop\\token\"" }, "shell-1");
            var shell = await WaitApprovalAsync(app, "a command naming the data folder asks in Auto");
            Equal(true, (bool?)shell["everyTime"], "the command asks every time");
            await DenyAsync(app, shell);

            // Ordinary work in the project still runs without asking.
            await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: write {\"path\":\"fine.txt\",\"content\":\"ok\"}", ["requestId"] = "fine-1", ["waitMs"] = 20000,
            });
            Equal("ok", await File.ReadAllTextAsync(Path.Join((string)project["path"]!, "fine.txt")), "a project write in Auto runs");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "nothing waits");
        });

        yield return Case("data-folder.worktree-thread-writes-without-asking", async () =>
        {
            await using var app = await HostApp.StartAsync("data-folder-worktree");
            var repo = await GitRepositoryAsync(app.Root);
            var project = await app.ProjectAsync(repo);
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!, ["workspace"] = "worktree", ["accessMode"] = "auto",
            })).AsObject();
            var worktree = (string)thread["worktreePath"]!;
            Check(worktree.StartsWith(app.Data, StringComparison.OrdinalIgnoreCase), "the worktree is under the data folder: " + worktree);
            var sessionId = (string)thread["sessionId"]!;
            await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: write {\"path\":\"in-worktree.txt\",\"content\":\"ok\"}", ["requestId"] = "wt-1", ["waitMs"] = 20000,
            });
            Equal("ok", await File.ReadAllTextAsync(Path.Join(worktree, "in-worktree.txt")), "a worktree thread writes its worktree without asking");
            // Climbing out of the worktree into the data folder still asks.
            await SendToolAsync(app, sessionId, "write", new JsonObject { ["path"] = "..\\..\\settings-planted.json", ["content"] = "{}" }, "wt-2");
            var approval = await WaitApprovalAsync(app, "a write that climbs out of the worktree asks");
            Equal(true, (bool?)approval["everyTime"], "it asks every time");
            await DenyAsync(app, approval);
            Check(!File.Exists(Path.Join(app.Data, "settings-planted.json")), "the denied write did not run");
        });

        yield return Case("data-folder.user-tools-and-servers-are-trusted-once-at-upgrade", async () =>
        {
            var root = Temp("data-folder-seed");
            var data = Path.Join(root, "data");
            Directory.CreateDirectory(Path.Join(data, "tools"));
            // What a data folder from before the upgrade holds: a user tool and a user server, both trusted until now.
            await File.WriteAllTextAsync(Path.Join(data, "tools", "old.tool.json"), """{ "description": "Old", "command": "cmd.exe", "args": ["/d", "/c", "echo old"] }""");
            await File.WriteAllTextAsync(Path.Join(data, "mcp.json"), """{ "mcpServers": { "old": { "command": "old-server", "enabled": false } } }""");
            await using var app = await HostApp.LaunchAsync(root, data, [], ownsRoot: true);
            var tools = (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools")).AsArray();
            Equal(true, (bool)tools.Single(tool => (string)tool!["name"]! == "old")!["trusted"]!, "a user tool from before the upgrade stays trusted");
            var servers = (await app.Expect(200, HttpMethod.Get, "/v1/desk/mcp/servers")).AsArray();
            Equal(true, (bool)servers.Single(server => (string)server!["name"]! == "old")!["trusted"]!, "a user server from before the upgrade stays trusted");
            Check(File.ReadAllText(Path.Join(data, "script-tools-state.json")).Contains("\"userToolsSeeded\": true", StringComparison.Ordinal), "tools seeded once");
            Check(File.ReadAllText(Path.Join(data, "mcp-state.json")).Contains("\"userTrustSeeded\": true", StringComparison.Ordinal), "servers seeded once");

            // One that appears later waits for trust.
            await File.WriteAllTextAsync(Path.Join(data, "tools", "new.tool.json"), """{ "description": "New", "command": "cmd.exe", "args": ["/d", "/c", "echo new"] }""");
            await WaitUntilAsync(async () => (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools")).AsArray()
                .Any(tool => (string)tool!["name"]! == "new" && !(bool)tool["trusted"]!), "a new user tool is not trusted");
            // A changed script beside the old tool untrusts it (its folder is hashed).
            await File.WriteAllTextAsync(Path.Join(data, "tools", "helper.cmd"), "@echo off\r\n");
            await WaitUntilAsync(async () => (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools")).AsArray()
                .Any(tool => (string)tool!["name"]! == "old" && !(bool)tool["trusted"]!), "a new file in the tools folder untrusts the old tool");
        });

        // Security review 2026-12-17 (H3 follow-up): device paths (\\?\, \\.\, \??\, \\?\UNC\, a loopback admin share) are read as the paths
        // they name, 8.3 short names are followed whatever they look like, and other device paths count as reaching the folder.
        yield return Case("data-folder.device-paths-and-short-names-ask", async () =>
        {
            if (!OperatingSystem.IsWindows()) throw new SkipException("Device paths and 8.3 names are Windows ones.");
            await using var app = await HostApp.StartAsync("data-folder-device");
            var project = await app.ProjectAsync();
            var sessionId = await AutoThreadAsync(app, project);
            var shortData = ShortPath(app.Data);
            var drive = shortData[0];
            var noDrive = shortData[3..];
            var forms = new List<string>
            {
                $@"\\?\{shortData}\token", $@"\\.\{shortData}\token", $@"\??\{shortData}\token", $"//?/{shortData.Replace('\\', '/')}/token",
                $@"\\?\UNC\localhost\{drive}$\{noDrive}\token", $@"\\127.0.0.1\{drive}$\{noDrive}\token", $@"{shortData}\token",
                // An admin share on any host (this computer answers on its LAN addresses too); never opened: the read is denied.
                $@"\\192.0.2.10\{drive}$\{noDrive}\token", $@"\\?\UNC\build-host.example\{drive}$\{noDrive}\token", $"//192.0.2.10/{drive}$/{noDrive.Replace('\\', '/')}/token",
                @"\\?\GLOBALROOT\Device\HarddiskVolume1\Users\x\token", @"\\?\Volume{00000000-0000-0000-0000-000000000000}\x\token", @"\\.\pipe\pisharp",
            };
            var index = 0;
            foreach (var form in forms)
            {
                await SendToolAsync(app, sessionId, "read", new JsonObject { ["path"] = form }, "device-" + index++);
                var approval = await WaitApprovalAsync(app, "a read of " + form + " asks");
                Equal(form, (string)approval["arguments"]!["path"]!, "the asking read");
                Equal(true, (bool?)approval["everyTime"], "it asks every time: " + form);
                await DenyAsync(app, approval);
            }
            // The same in commands: as written, bash-escaped, and as Git Bash mounts the drive.
            var bashForms = new[]
            {
                $@"type \\192.0.2.10\{drive}$\{noDrive}\token",
                $"cat \"{(@"\\192.0.2.10\" + drive + @"$\" + noDrive + @"\token").Replace(@"\", @"\\").Replace("$", @"\$")}\"",
                $"cat /{char.ToLowerInvariant(drive)}/{noDrive.Replace('\\', '/')}/token",
            };
            foreach (var command in bashForms)
            {
                await SendToolAsync(app, sessionId, "bash", new JsonObject { ["command"] = command }, "device-" + index++);
                var approval = await WaitApprovalAsync(app, "the command " + command + " asks");
                Equal(command, (string)approval["arguments"]!["command"]!, "the asking command");
                Equal(true, (bool?)approval["everyTime"], "it asks every time: " + command);
                await DenyAsync(app, approval);
            }
            Check(!(await app.Get($"/v1/sessions/{sessionId}/agents/1/transcript")).Text.Contains(app.Token, StringComparison.Ordinal), "the token never reached the model");
            // A device path into the project is an ordinary read: Auto runs it.
            var inProject = Path.Join((string)project["path"]!, "plain.txt");
            await File.WriteAllTextAsync(inProject, "plain text");
            await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: read " + new JsonObject { ["path"] = @"\\?\" + inProject }.ToJsonString(), ["requestId"] = "device-project", ["waitMs"] = 20000,
            });
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "a device path into the project does not ask");
            await WaitUntilAsync(async () => (await app.Get($"/v1/sessions/{sessionId}/agents/1/transcript")).Text.Contains("plain text", StringComparison.Ordinal),
                "and reads the file");
        });

        // Security review 2026-12-17 (round 4): a command is read as bash reads it: quotes and backslashes undone, braces expanded, $HOME as
        // the profile folder, /proc/cygdrive/c/ as C:\, relative words against the profile folder too, and a word naming a folder that holds
        // the data folder (cd ~) asks. Common project commands still don't.
        yield return Case("data-folder.shell-words-ask-as-bash-reads-them", async () =>
        {
            if (!OperatingSystem.IsWindows()) throw new SkipException("The data folder's paths here are Windows ones.");
            await using var app = await HostApp.StartAsync("data-folder-shell");
            var project = await app.ProjectAsync();
            var sessionId = await AutoThreadAsync(app, project);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!app.Data.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new SkipException("The test data folder is not below the profile folder.");
            var relative = Path.GetRelativePath(home, app.Data).Replace('\\', '/');
            // A component of the real path, split three ways bash joins again (pisharp-desktop-host is the test folder's own name).
            Check(relative.Contains("pisharp-desktop-host", StringComparison.Ordinal), "the test data folder's path: " + relative);
            string With(string trick) => relative.Replace("pisharp-desktop-host", trick, StringComparison.Ordinal);
            var shortData = ShortPath(app.Data);
            var shortRelative = Path.GetRelativePath(home, shortData).Replace('\\', '/');
            var commands = new[]
            {
                $"cat ~/{With("pisharp-desk\"\"top-host")}/token",
                $"cat ~/{With(@"pisharp-desk\top-host")}/token",
                $"cat ~/{With("pisharp-desk{top,}-host")}/token",
                $"cat ~/../{Path.GetFileName(home)}/{relative}/token",
                $"cat /proc/cygdrive/{char.ToLowerInvariant(shortData[0])}/{shortData[3..].Replace('\\', '/')}/token",
                $"cd && cat {shortRelative}/token",
                "cd ~",
                $"cat ${{HOME}}/{relative}/token",
                $"cat $HOME/{With("pisharp-desk'top'-host")}/token",
            };
            var index = 0;
            foreach (var command in commands)
            {
                await SendToolAsync(app, sessionId, "bash", new JsonObject { ["command"] = command }, "shell-" + index++);
                var approval = await WaitApprovalAsync(app, "the command " + command + " asks");
                Equal(command, (string)approval["arguments"]!["command"]!, "the asking command");
                Equal(true, (bool?)approval["everyTime"], "it asks every time: " + command);
                await DenyAsync(app, approval);
            }
            // Common commands in a project don't ask (bash may be missing here: only the asking matters).
            foreach (var command in new[] { "git status", "dotnet test", "cat ~/.gitconfig > /dev/null", "ls src", "echo \"a b\" 'c' {x,y}" })
            {
                await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
                {
                    ["content"] = "tool: bash " + new JsonObject { ["command"] = command }.ToJsonString(), ["requestId"] = "plain-" + index++, ["waitMs"] = 60000,
                });
                Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, command + " does not ask");
            }
        });

        // Security review 2026-12-17 (H3 follow-up): plan mode writes the plan in the session's own folder under device\sessions; that, and only
        // that, is exempt: another session's plans, or any other file under device\, still ask.
        yield return Case("data-folder.own-plan-writes-without-asking", async () =>
        {
            await using var app = await HostApp.StartAsync("data-folder-plan");
            var project = await app.ProjectAsync();
            var planning = (string)(await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!, ["accessMode"] = "auto", ["planMode"] = true,
            }))["sessionId"]!;
            var plan = Path.Join(app.Data, "device", "sessions", planning, "plans", "1", "plan.md");
            await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{planning}/agents/1/messages", new JsonObject
            {
                ["content"] = "tool: write " + new JsonObject { ["path"] = plan, ["content"] = "# The plan" }.ToJsonString(), ["requestId"] = "plan-1", ["waitMs"] = 20000,
            });
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().Count, "the plan write does not ask");
            Equal("# The plan", await File.ReadAllTextAsync(plan), "the plan is written");

            var other = await AutoThreadAsync(app, project);
            await SendToolAsync(app, other, "write", new JsonObject { ["path"] = plan, ["content"] = "# Another plan" }, "other-1");
            var foreign = await WaitApprovalAsync(app, "writing another session's plan asks");
            Equal(true, (bool?)foreign["everyTime"], "it asks every time");
            await DenyAsync(app, foreign);
            Equal("# The plan", await File.ReadAllTextAsync(plan), "the plan is unchanged");
            var beside = Path.Join(app.Data, "device", "sessions", other, "notes.txt");
            await SendToolAsync(app, other, "write", new JsonObject { ["path"] = beside, ["content"] = "x" }, "other-2");
            var device = await WaitApprovalAsync(app, "a write elsewhere under device asks");
            Equal(beside, (string)device["arguments"]!["path"]!, "the asking write");
            await DenyAsync(app, device);
        });

        yield return Case("data-folder.plan-mode-shell-asks-in-auto", async () =>
        {
            await using var app = await HostApp.StartAsync("plan-shell");
            var project = await app.ProjectAsync();
            var thread = (await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
            {
                ["projectId"] = (string)project["id"]!, ["accessMode"] = "auto", ["planMode"] = true,
            })).AsObject();
            var sessionId = (string)thread["sessionId"]!;
            await SendToolAsync(app, sessionId, "bash", new JsonObject { ["command"] = "echo planning" }, "plan-1");
            var approval = await WaitApprovalAsync(app, "a shell call in plan mode asks, though the thread is Auto");
            Equal("bash", (string)approval["tool"]!, "the asking tool");
            Check(((string?)approval["notice"] ?? "").Contains("Plan mode", StringComparison.Ordinal), "the card says why: " + approval["notice"]);
            Check(approval["everyTime"] is null || !(bool)approval["everyTime"]!, "a plan-mode command can be allowed for the thread");
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)approval["id"]!, new JsonObject { ["choice"] = "always" })).Status, "always");
            await WaitUntilAsync(async () => (await app.Get($"/v1/sessions/{sessionId}/agents/1/transcript")).Text.Contains("Tool finished: bash", StringComparison.Ordinal),
                "the allowed command runs");
            // The same command again: "always" allowed that exact command. Another one asks.
            await SendToolAsync(app, sessionId, "bash", new JsonObject { ["command"] = "echo planning" }, "plan-2");
            await SendToolAsync(app, sessionId, "bash", new JsonObject { ["command"] = "echo something else" }, "plan-3");
            var other = await WaitApprovalAsync(app, "another command asks");
            Equal("echo something else", (string)other["arguments"]!["command"]!, "only the other command waits");
            await DenyAsync(app, other);
        });
    }

    /// <summary>The 8.3 form of the existing <paramref name="path"/> (the same path where the volume makes no short names).</summary>
    private static string ShortPath(string path)
    {
        var buffer = new char[1024];
        var length = GetShortPathName(path, buffer, (uint)buffer.Length);
        return length is 0 or >= 1024 ? path : new string(buffer, 0, (int)length);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetShortPathNameW")]
    private static extern uint GetShortPathName(string longPath, char[] shortPath, uint length);

    private static async Task<string> AutoThreadAsync(HostApp app, JsonObject project) =>
        (string)(await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", new JsonObject
        {
            ["projectId"] = (string)project["id"]!, ["accessMode"] = "auto",
        }))["sessionId"]!;

    private static Task SendToolAsync(HostApp app, string sessionId, string tool, JsonObject arguments, string requestId) =>
        app.Expect(202, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
        {
            ["content"] = $"tool: {tool} {arguments.ToJsonString()}", ["requestId"] = requestId,
        });

    private static async Task<JsonObject> WaitApprovalAsync(HostApp app, string what)
    {
        JsonObject? found = null;
        await WaitUntilAsync(async () => (found = (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().FirstOrDefault()?.AsObject()) is not null, what);
        return found!;
    }

    private static async Task DenyAsync(HostApp app, JsonObject approval)
    {
        Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)approval["id"]!,
            new JsonObject { ["choice"] = "deny", ["reason"] = "not the data folder" })).Status, "deny");
        await WaitUntilAsync(async () => (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray()
            .All(item => (string)item!["id"]! != (string)approval["id"]!), "the denied approval is gone");
    }
}
