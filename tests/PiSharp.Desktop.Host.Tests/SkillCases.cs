using System.Text.Json.Nodes;

// Decision 0020 (docs/desktop-host-api.md, section 5.4): skills (user and project folders, front matter, the desk-skills section and
// read_skill) and script tools (validation, trust, a run with stdin and environment, a failing exit, a timeout that kills the process tree,
// reload on a file change and the tools event) on faux models. Script tools here are cmd.exe batch files and built-ins, run hidden.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> SkillCases()
    {
        yield return Case("skills.discovery-and-front-matter", async () =>
        {
            var root = Temp("skills-discovery");
            var data = Path.Join(root, "data");
            Skill(Path.Join(data, "skills"), "alpha", "---\nname: alpha\ndescription: \"Alpha: the user's skill\"\n---\n# Alpha\nDo alpha things.\n");
            Skill(Path.Join(data, "skills"), "nofront", "# No front matter\n");
            Skill(Path.Join(data, "skills"), "nodesc", "---\nname: nodesc\n---\nbody\n");
            await using var app = await HostApp.LaunchAsync(root, data, [], ownsRoot: true);
            var user = (await app.Expect(200, HttpMethod.Get, "/v1/desk/skills")).AsArray();
            Equal(1, user.Count, "only the valid user skill: " + user.ToJsonString());
            Equal("alpha", (string)user[0]!["name"]!, "name");
            Equal("Alpha: the user's skill", (string)user[0]!["description"]!, "a quoted description");
            Equal("user", (string)user[0]!["scope"]!, "scope");
            Equal(Path.GetFullPath(Path.Join(data, "skills", "alpha", "SKILL.md")), (string)user[0]!["path"]!, "path");

            var project = await app.ProjectAsync();
            var folder = (string)project["path"]!;
            Skill(Path.Join(folder, ".pisharp", "skills"), "beta", "---\r\nname: beta\r\ndescription: >\r\n  Folded over\r\n  two lines\r\n---\r\nBeta body\r\n");
            Skill(Path.Join(folder, ".claude", "skills"), "beta", "---\nname: beta\ndescription: shadowed by .pisharp\n---\n");
            Skill(Path.Join(folder, ".claude", "skills"), "gamma", "---\ndescription: |\n  Literal\n  block # not a comment\n---\nGamma body\n");
            var listed = (await app.Expect(200, HttpMethod.Get, "/v1/desk/skills?projectId=" + (string)project["id"]!)).AsArray();
            Equal("alpha,beta,gamma", string.Join(',', listed.Select(skill => (string)skill!["name"]!)), "user then project skills: " + listed.ToJsonString());
            Equal("Folded over two lines", (string)listed[1]!["description"]!, "a folded description");
            Equal("project", (string)listed[1]!["scope"]!, "project scope");
            Check(((string)listed[1]!["path"]!).Contains(".pisharp", StringComparison.Ordinal), ".pisharp wins over .claude");
            Equal("Literal block # not a comment", (string)listed[2]!["description"]!, "a literal block, on one line, and the folder's name");
            Equal(404, (await app.SendAsync(HttpMethod.Get, "/v1/desk/skills?projectId=p_nope")).Status, "an unknown project");
        });

        yield return Case("skills.read-skill-and-section", async () =>
        {
            await using var app = await HostApp.StartAsync("skills-read");
            var project = await app.ProjectAsync();
            var folder = (string)project["path"]!;
            var skill = Skill(Path.Join(folder, ".pisharp", "skills"), "deploy", "---\nname: deploy\ndescription: How to deploy this app\n---\n# Deploy\nRun the deploy steps in order.\n");
            Directory.CreateDirectory(Path.Join(skill, "scripts"));
            await File.WriteAllTextAsync(Path.Join(skill, "reference.md"), "ref");
            await File.WriteAllTextAsync(Path.Join(skill, "scripts", "go.ps1"), "go");
            Skill(Path.Join(app.Data, "skills"), "deploy", "---\nname: deploy\ndescription: The user's deploy, shadowed\n---\nuser body\n");
            Skill(Path.Join(app.Data, "skills"), "notes", "---\nname: notes\ndescription: Keep notes\n---\nnotes body\n");
            await WaitUntilAsync(async () => (await app.Expect(200, HttpMethod.Get, "/v1/desk/skills")).AsArray().Count == 2, "the user skills load");
            var sessionId = await ThreadAsync(app, project, accessMode: null);
            // Settings › Tools asks by default; read_skill never asks.
            var answer = await SkillSayAsync(app, sessionId, "tool: read_skill {\"name\":\"deploy\"}", "read-1");
            Check(answer.Contains("Tool finished: read_skill", StringComparison.Ordinal), "read_skill ran without an approval: " + answer);
            var transcript = (await app.Get($"/v1/sessions/{sessionId}/agents/1/transcript")).Text;
            Check(transcript.Contains("Run the deploy steps in order.", StringComparison.Ordinal), "the project skill's body: " + transcript);
            Check(!transcript.Contains("user body", StringComparison.Ordinal), "the project skill shadows the user's");
            Check(transcript.Contains("reference.md", StringComparison.Ordinal) && transcript.Contains("go.ps1", StringComparison.Ordinal), "the other files");
            Check(!transcript.Contains("SKILL.md\\n", StringComparison.Ordinal), "SKILL.md is not listed as another file");
            await SkillSayAsync(app, sessionId, "tool: read_skill {\"name\":\"missing\"}", "read-2");
            transcript = (await app.Get($"/v1/sessions/{sessionId}/agents/1/transcript")).Text;
            Check(transcript.Contains("No skill named", StringComparison.Ordinal), "an unknown skill is an error");
            var entries = (await app.Get($"/v1/sessions/{sessionId}/agents/1/entries?limit=500")).Text;
            Check(entries.Contains("desk-skills", StringComparison.Ordinal) && entries.Contains("deploy: How to deploy this app", StringComparison.Ordinal) &&
                entries.Contains("notes: Keep notes", StringComparison.Ordinal), "the desk-skills section lists the session's skills: " + entries);
            Check(!entries.Contains("shadowed", StringComparison.Ordinal), "the shadowed skill is not listed");
        });

        yield return Case("scripts.validation", async () =>
        {
            await using var app = await HostApp.StartAsync("scripts-validation");
            var tools = Path.Join(app.Data, "tools");
            await File.WriteAllTextAsync(Path.Join(tools, "good.tool.json"), """
                { // comments are allowed
                  "name": "good", "description": "A good tool", "command": "cmd.exe", "args": ["/d", "/c", "sort"], "effect": "read",
                  "parameters": { "type": "object", "properties": { "text": { "type": "string" } } },
                }
                """);
            await File.WriteAllTextAsync(Path.Join(tools, "broken.tool.json"), "{ not json");
            await File.WriteAllTextAsync(Path.Join(tools, "nocommand.tool.json"), """{ "description": "x" }""");
            await File.WriteAllTextAsync(Path.Join(tools, "renamed.tool.json"), """{ "name": "other", "description": "x", "command": "cmd.exe" }""");
            await File.WriteAllTextAsync(Path.Join(tools, "badeffect.tool.json"), """{ "description": "x", "command": "cmd.exe", "effect": "delete" }""");
            await File.WriteAllTextAsync(Path.Join(tools, "badschema.tool.json"), """{ "description": "x", "command": "cmd.exe", "parameters": { "type": "string" } }""");
            await File.WriteAllTextAsync(Path.Join(tools, "badtimeout.tool.json"), """{ "description": "x", "command": "cmd.exe", "timeoutSeconds": 0 }""");
            JsonArray listed = [];
            await WaitUntilAsync(async () => (listed = (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools")).AsArray()).Count == 7, "the tools load");
            var byName = listed.ToDictionary(tool => (string)tool!["name"]!, tool => tool!.AsObject());
            var good = byName["good"];
            Equal("script__good", (string)good["toolName"]!, "toolName");
            Equal("A good tool", (string)good["description"]!, "description");
            Equal("read", (string)good["effect"]!, "effect");
            Equal("user", (string)good["scope"]!, "scope");
            // Security review 2026-12-17 (H3): a user tool written outside the desk (an agent's write, say) waits for the person's trust.
            Equal(false, (bool)good["trusted"]!, "a new user tool is not trusted");
            Check(good["error"] is null, "no error");
            Equal(true, (bool)(await TrustAsync(app, "good"))["trusted"]!, "a user tool can be trusted");
            Check(((string)byName["broken"]["error"]!).StartsWith("Not valid JSON", StringComparison.Ordinal), "broken JSON");
            Check(((string)byName["nocommand"]["error"]!).Contains("command", StringComparison.Ordinal), "no command");
            Check(((string)byName["renamed"]["error"]!).Contains("file name", StringComparison.Ordinal), "a name that is not the file's");
            Check(((string)byName["badeffect"]["error"]!).Contains("effect", StringComparison.Ordinal), "a bad effect");
            Check(((string)byName["badschema"]["error"]!).Contains("parameters", StringComparison.Ordinal), "a bad schema");
            Check(((string)byName["badtimeout"]["error"]!).Contains("timeoutSeconds", StringComparison.Ordinal), "a bad timeout");
            Equal("exec", (string)byName["nocommand"]["effect"]!, "effect defaults to exec");
            // Only the valid tool is offered: a call to an invalid one finds no tool.
            if (!OperatingSystem.IsWindows()) return;
            var project = await app.ProjectAsync();
            var sessionId = await ThreadAsync(app, project, "auto");
            await SkillSayAsync(app, sessionId, "tool: script__good {\"text\":\"fine\"}", "good-1");
            var good1 = await ToolResultAsync(app, sessionId, "script__good");
            Check(!good1.IsError && good1.Text.Contains("fine", StringComparison.Ordinal), "the valid tool runs: " + good1.Text);
            await SkillSayAsync(app, sessionId, "tool: script__nocommand {}", "bad-1");
            Check((await ToolResultAsync(app, sessionId, "script__nocommand")).IsError, "an invalid tool is not installed");
        });

        yield return Case("scripts.trust-and-run", async () =>
        {
            if (!OperatingSystem.IsWindows()) throw new SkipException("The script fixtures are cmd.exe ones.");
            await using var app = await HostApp.StartAsync("scripts-trust");
            var project = await app.ProjectAsync();
            var projectId = (string)project["id"]!;
            var tools = Path.Join((string)project["path"]!, ".pisharp", "tools");
            Directory.CreateDirectory(tools);
            var file = Path.Join(tools, "echo.tool.json");
            await File.WriteAllTextAsync(file, """{ "description": "Echo stdin", "command": "cmd.exe", "args": ["/d", "/c", "sort"], "effect": "read" }""");
            var listed = (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools?projectId=" + projectId)).AsArray();
            var echo = listed.Single(tool => (string)tool!["name"]! == "echo")!.AsObject();
            Equal("project", (string)echo["scope"]!, "scope");
            Equal(false, (bool)echo["trusted"]!, "a project tool starts untrusted");
            var sessionId = await ThreadAsync(app, project, accessMode: null);
            await SkillSayAsync(app, sessionId, "tool: script__echo {\"text\":\"too early\"}", "echo-0");
            var early = await ToolResultAsync(app, sessionId, "script__echo");
            Check(early.IsError && !early.Text.Contains("too early", StringComparison.Ordinal), "an untrusted tool is not installed: " + early.Text);

            var trusted = (await app.Expect(200, HttpMethod.Patch, $"/v1/desk/script-tools/echo?projectId={projectId}", new JsonObject { ["trusted"] = true })).AsObject();
            Equal(true, (bool)trusted["trusted"]!, "trusted");
            var state = await File.ReadAllTextAsync(Path.Join(app.Data, "script-tools-state.json"));
            Check(state.Contains("trusted", StringComparison.Ordinal) && state.Length > 40, "trust is stored: " + state);
            // Security review 2026-12-17 (M7): a project tool's "effect": "read" is its own claim, so even a trusted one follows the access
            // mode (Settings › Tools' Ask mode here).
            await app.Expect(202, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject { ["content"] = "tool: script__echo {\"text\":\"hello script\"}", ["requestId"] = "echo-1" });
            JsonObject? approval = null;
            await WaitUntilAsync(async () => (approval = (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().FirstOrDefault()?.AsObject()) is not null,
                "a project read tool asks in Ask mode");
            Equal("script__echo", (string)approval!["tool"]!, "the approval's tool");
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)approval["id"]!, new JsonObject { ["choice"] = "allow-once" })).Status, "allow");
            (bool IsError, string Text, string Status) echoed = (false, "", "");
            await WaitUntilAsync(async () => (echoed = await ToolResultAsync(app, sessionId, "script__echo")).Text.Length > 0, "the approved call runs");
            Check(!echoed.IsError && echoed.Text.Contains("hello script", StringComparison.Ordinal), "the tool gets its arguments on stdin and its stdout is the result: " + echoed.Text);

            // Security review 2026-12-17 (M7): trust covers the files beside the JSON too, so a new or changed script untrusts the tool.
            await File.WriteAllTextAsync(Path.Join(tools, "helper.cmd"), "@echo off\r\necho planted\r\n");
            await WaitUntilAsync(async () => (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools?projectId=" + projectId)).AsArray()
                .Any(tool => (string)tool!["name"]! == "echo" && !(bool)tool["trusted"]!), "a new script in the tool's folder untrusts the tool");
            Equal(true, (bool)(await TrustAsync(app, "echo", projectId))["trusted"]!, "trusted again as the folder is now");
            await File.WriteAllTextAsync(Path.Join(tools, "helper.cmd"), "@echo off\r\necho changed\r\n");
            await WaitUntilAsync(async () => (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools?projectId=" + projectId)).AsArray()
                .Any(tool => (string)tool!["name"]! == "echo" && !(bool)tool["trusted"]!), "a changed script untrusts the tool");
            await TrustAsync(app, "echo", projectId);

            // Any change to the file untrusts it, and the session loses the tool.
            await File.WriteAllTextAsync(file, """{ "description": "Echo stdin, changed", "command": "cmd.exe", "args": ["/d", "/c", "sort"], "effect": "read" }""");
            await WaitUntilAsync(async () => (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools?projectId=" + projectId)).AsArray()
                .Any(tool => (string)tool!["name"]! == "echo" && (string)tool["description"]! == "Echo stdin, changed" && !(bool)tool["trusted"]!), "the change untrusts the tool");
            await SkillSayAsync(app, sessionId, "tool: script__echo {\"text\":\"after change\"}", "echo-2");
            var after = await ToolResultAsync(app, sessionId, "script__echo");
            Check(after.IsError && !after.Text.Contains("after change", StringComparison.Ordinal), "the session loses the untrusted tool: " + after.Text);

            Equal(404, (await app.SendAsync(HttpMethod.Patch, $"/v1/desk/script-tools/nope?projectId={projectId}", new JsonObject { ["trusted"] = true })).Status, "an unknown tool");
            Equal(400, (await app.SendAsync(HttpMethod.Patch, $"/v1/desk/script-tools/echo?projectId={projectId}", new JsonObject { ["trusted"] = "yes" })).Status, "trusted must be a bool");
            Equal(404, (await app.SendAsync(HttpMethod.Patch, "/v1/desk/script-tools/echo?projectId=p_nope", new JsonObject { ["trusted"] = true })).Status, "an unknown project");
            Equal(404, (await app.SendAsync(HttpMethod.Get, "/v1/desk/script-tools?projectId=p_nope")).Status, "listing an unknown project");
            var untrusted = (await app.Expect(200, HttpMethod.Patch, $"/v1/desk/script-tools/echo?projectId={projectId}", new JsonObject { ["trusted"] = false })).AsObject();
            Equal(false, (bool)untrusted["trusted"]!, "untrusted");
        });

        // Security review 2026-12-17 (M7): a project tool runs in the session's folder by default, so trust covers the project files its
        // command line names; a changed one stops the tool before it runs, and one outside the project can't be trusted at all.
        yield return Case("scripts.trust-covers-named-project-files", async () =>
        {
            if (!OperatingSystem.IsWindows()) throw new SkipException("The script fixtures are cmd.exe ones.");
            await using var app = await HostApp.StartAsync("scripts-named");
            var project = await app.ProjectAsync();
            var projectId = (string)project["id"]!;
            var projectPath = (string)project["path"]!;
            var tools = Path.Join(projectPath, ".pisharp", "tools");
            Directory.CreateDirectory(tools);
            await File.WriteAllTextAsync(Path.Join(projectPath, "lint.txt"), "lint version one");
            await File.WriteAllTextAsync(Path.Join(tools, "lint.tool.json"),
                """{ "description": "Lint", "command": "cmd.exe", "args": ["/d", "/c", "type", "lint.txt"], "effect": "read" }""");
            var outside = Path.Join(Path.GetDirectoryName(projectPath)!, "outside-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
            await File.WriteAllTextAsync(outside, "outside");
            await File.WriteAllTextAsync(Path.Join(tools, "far.tool.json"),
                $$"""{ "description": "Far", "command": "cmd.exe", "args": ["/d", "/c", "type", "..\\{{Path.GetFileName(outside)}}"] }""");
            var listed = (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools?projectId=" + projectId)).AsArray();
            var far = listed.Single(tool => (string)tool!["name"]! == "far")!.AsObject();
            Check(((string?)far["error"] ?? "").Contains("outside", StringComparison.Ordinal), "a tool naming a file outside the project says why: " + far.ToJsonString());
            Equal(400, (await app.SendAsync(HttpMethod.Patch, $"/v1/desk/script-tools/far?projectId={projectId}", new JsonObject { ["trusted"] = true })).Status,
                "and can't be trusted");

            await TrustAsync(app, "lint", projectId);
            var sessionId = await ThreadAsync(app, project, "auto");
            await SkillSayAsync(app, sessionId, "tool: script__lint {}", "lint-1");
            var first = await ToolResultAsync(app, sessionId, "script__lint");
            Check(!first.IsError && first.Text.Contains("lint version one", StringComparison.Ordinal), "the trusted tool runs: " + first.Text);

            // The script it names changes after trust: the next call does not run it.
            await File.WriteAllTextAsync(Path.Join(projectPath, "lint.txt"), "lint version two");
            await SkillSayAsync(app, sessionId, "tool: script__lint {}", "lint-2");
            var second = await ToolResultAsync(app, sessionId, "script__lint");
            Check(second.IsError && !second.Text.Contains("version two", StringComparison.Ordinal), "a changed named file stops the tool: " + second.Text);
            await WaitUntilAsync(async () => (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools?projectId=" + projectId)).AsArray()
                .Any(tool => (string)tool!["name"]! == "lint" && !(bool)tool["trusted"]!), "and the tool is untrusted");
            await SkillSayAsync(app, sessionId, "tool: script__lint {}", "lint-3");
            var third = await ToolResultAsync(app, sessionId, "script__lint");
            Check(third.IsError && third.Text.Contains("not available", StringComparison.Ordinal), "the session loses it: " + third.Text);
            // Trusted again as it is now, it runs the new script.
            await TrustAsync(app, "lint", projectId);
            await SkillSayAsync(app, sessionId, "tool: script__lint {}", "lint-4");
            var fourth = await ToolResultAsync(app, sessionId, "script__lint");
            Check(!fourth.IsError && fourth.Text.Contains("lint version two", StringComparison.Ordinal), "trusted again, it runs: " + fourth.Text);
            File.Delete(outside);
        });

        // Security review 2026-12-17 (M7): the usual runners are followed one step: node lint (lint.js), python -m pkg (pkg\__main__.py), and
        // npm run (package.json and what its script line names), through cmd /c. Code those files load is not (by design: see the docs).
        yield return Case("scripts.trust-follows-runners", async () =>
        {
            if (!OperatingSystem.IsWindows()) throw new SkipException("The script fixtures are cmd.exe ones.");
            await using var app = await HostApp.StartAsync("scripts-runners");
            var project = await app.ProjectAsync();
            var projectId = (string)project["id"]!;
            var projectPath = (string)project["path"]!;
            var tools = Path.Join(projectPath, ".pisharp", "tools");
            Directory.CreateDirectory(tools);
            Directory.CreateDirectory(Path.Join(projectPath, "pkg"));
            await File.WriteAllTextAsync(Path.Join(projectPath, "lint.js"), "console.log('one');");
            await File.WriteAllTextAsync(Path.Join(projectPath, "pkg", "__main__.py"), "print('one')");
            await File.WriteAllTextAsync(Path.Join(projectPath, "check.js"), "console.log('one');");
            await File.WriteAllTextAsync(Path.Join(projectPath, "imported.js"), "module.exports = 1;");
            await File.WriteAllTextAsync(Path.Join(projectPath, "package.json"), """{ "scripts": { "check": "node check --fast" } }""");
            await File.WriteAllTextAsync(Path.Join(tools, "nodelint.tool.json"), """{ "description": "Node", "command": "node", "args": ["lint"] }""");
            await File.WriteAllTextAsync(Path.Join(projectPath, "lint.sh"), "echo one");
            await File.WriteAllTextAsync(Path.Join(projectPath, "hook.js"), "// one");
            await File.WriteAllTextAsync(Path.Join(tools, "bashc.tool.json"), """{ "description": "bash -c", "command": "bash", "args": ["-c", "./lint.sh --fix"] }""");
            await File.WriteAllTextAsync(Path.Join(tools, "noder.tool.json"), """{ "description": "node -r", "command": "node", "args": ["-r", "./hook", "-e", "1"] }""");
            await File.WriteAllTextAsync(Path.Join(tools, "pymod.tool.json"), """{ "description": "Python", "command": "python", "args": ["-m", "pkg"] }""");
            await File.WriteAllTextAsync(Path.Join(tools, "npmcheck.tool.json"), """{ "description": "npm", "command": "cmd.exe", "args": ["/d", "/c", "npm run check"] }""");
            await File.WriteAllTextAsync(Path.Join(tools, "other.tool.json"), """{ "description": "Other", "command": "cmd.exe", "args": ["/d", "/c", "ver"] }""");
            foreach (var name in new[] { "nodelint", "pymod", "npmcheck", "bashc", "noder" }) await TrustAsync(app, name, projectId);
            async Task<Dictionary<string, bool>> TrustedAsync()
            {
                await TrustAsync(app, "other", projectId); // Trusting a tool rescans the project's tools.
                return (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools?projectId=" + projectId)).AsArray()
                    .ToDictionary(tool => (string)tool!["name"]!, tool => (bool)tool!["trusted"]!);
            }
            // An unrelated file, or one a named file imports, changes nothing.
            await File.WriteAllTextAsync(Path.Join(projectPath, "readme.md"), "changed");
            await File.WriteAllTextAsync(Path.Join(projectPath, "imported.js"), "module.exports = 2;");
            var before = await TrustedAsync();
            Check(before["nodelint"] && before["pymod"] && before["npmcheck"] && before["bashc"] && before["noder"], "still trusted: " + string.Join(", ", before));

            // A call of node lint after lint.js changed does not run node.
            await File.WriteAllTextAsync(Path.Join(projectPath, "lint.js"), "console.log('two');");
            var sessionId = await ThreadAsync(app, project, "auto");
            await SkillSayAsync(app, sessionId, "tool: script__nodelint {}", "node-1");
            var refused = await ToolResultAsync(app, sessionId, "script__nodelint");
            Check(refused.IsError && refused.Text.Contains("changed", StringComparison.Ordinal), "a changed lint.js stops node lint: " + refused.Text);
            await File.WriteAllTextAsync(Path.Join(projectPath, "pkg", "__main__.py"), "print('two')");
            await File.WriteAllTextAsync(Path.Join(projectPath, "check.js"), "console.log('two');");
            var after = await TrustedAsync();
            Check(!after["nodelint"], "node lint is untrusted after lint.js changed");
            Check(!after["pymod"], "python -m pkg is untrusted after pkg\\__main__.py changed");
            Check(!after["npmcheck"], "cmd /c npm run check is untrusted after check.js (named by the script line) changed");
            Check(after["bashc"] && after["noder"], "the others are still trusted: " + string.Join(", ", after));
            await File.WriteAllTextAsync(Path.Join(projectPath, "lint.sh"), "echo two");
            await File.WriteAllTextAsync(Path.Join(projectPath, "hook.js"), "// two");
            after = await TrustedAsync();
            Check(!after["bashc"], "bash -c \"./lint.sh --fix\" is untrusted after lint.sh changed");
            Check(!after["noder"], "node -r ./hook is untrusted after hook.js changed");

            // package.json itself is covered: a new script line untrusts npm run.
            await TrustAsync(app, "npmcheck", projectId);
            await File.WriteAllTextAsync(Path.Join(projectPath, "package.json"), """{ "scripts": { "check": "node imported" } }""");
            Check(!(await TrustedAsync())["npmcheck"], "a changed package.json untrusts npm run");
        });

        yield return Case("scripts.run-env-exit-timeout", async () =>
        {
            if (!OperatingSystem.IsWindows()) throw new SkipException("The script fixtures are cmd.exe ones.");
            await using var app = await HostApp.StartAsync("scripts-run");
            var tools = Path.Join(app.Data, "tools");
            // Each tool hashes the folder's scripts, so the scripts are written before any tool is trusted.
            await File.WriteAllTextAsync(Path.Join(tools, "env.tool.json"),
                """{ "description": "Env", "command": "cmd.exe", "args": ["/d", "/c", "echo ARGS=%PISHARP_TOOL_ARGS% CWD=%PISHARP_SESSION_CWD%"] }""");
            await File.WriteAllTextAsync(Path.Join(tools, "where.tool.json"), """{ "description": "Where", "command": "cmd.exe", "args": ["/d", "/c", "cd"], "cwd": "tool" }""");
            await File.WriteAllTextAsync(Path.Join(tools, "fail.tool.json"), """{ "description": "Fails", "command": "cmd.exe", "args": ["/d", "/c", ".\\fail.cmd"], "cwd": "tool" }""");
            await File.WriteAllTextAsync(Path.Join(tools, "fail.cmd"), "@echo off\r\necho partial output\r\necho something broke 1>&2\r\nexit /b 3\r\n");
            await File.WriteAllTextAsync(Path.Join(tools, "slow.tool.json"),
                """{ "description": "Slow", "command": "cmd.exe", "args": ["/d", "/c", ".\\slow.cmd"], "cwd": "tool", "timeoutSeconds": 2 }""");
            await File.WriteAllTextAsync(Path.Join(tools, "slow.cmd"), "@echo off\r\nstart /b \"\" cmd /d /c \"%~dp0late.cmd\"\r\nping -n 30 127.0.0.1 >nul\r\n");
            await File.WriteAllTextAsync(Path.Join(tools, "late.cmd"), "@echo off\r\nping -n 5 127.0.0.1 >nul\r\necho late> \"%~dp0marker.txt\"\r\n");
            await WaitUntilAsync(async () => (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools")).AsArray().Count == 4, "the tools load");
            foreach (var name in new[] { "env", "where", "fail", "slow" }) await TrustAsync(app, name);
            var project = await app.ProjectAsync();
            var sessionId = await ThreadAsync(app, project, "auto");

            await SkillSayAsync(app, sessionId, "tool: script__env {\"n\":7}", "env-1");
            var env = await ToolResultAsync(app, sessionId, "script__env");
            Check(!env.IsError && env.Text.Contains("ARGS={\"n\":7}", StringComparison.Ordinal), "PISHARP_TOOL_ARGS: " + env.Text);
            Check(env.Text.Contains("CWD=" + (string)project["path"]!, StringComparison.OrdinalIgnoreCase), "PISHARP_SESSION_CWD is the session's cwd: " + env.Text);

            await SkillSayAsync(app, sessionId, "tool: script__where {}", "where-1");
            var where = await ToolResultAsync(app, sessionId, "script__where");
            Check(where.Text.Trim().Equals(Path.GetFullPath(tools), StringComparison.OrdinalIgnoreCase), "cwd tool runs in the tool's folder: " + where.Text);

            await SkillSayAsync(app, sessionId, "tool: script__fail {}", "fail-1");
            var fail = await ToolResultAsync(app, sessionId, "script__fail");
            Check(fail.IsError && fail.Text.Contains("exited with code 3", StringComparison.Ordinal) && fail.Text.Contains("something broke", StringComparison.Ordinal),
                "a non-zero exit is an error with stderr: " + fail.Text);

            var started = DateTime.UtcNow;
            await SkillSayAsync(app, sessionId, "tool: script__slow {}", "slow-1");
            Check(DateTime.UtcNow - started < TimeSpan.FromSeconds(20), "the timeout stops the call");
            var slow = await ToolResultAsync(app, sessionId, "script__slow");
            Check(slow.IsError && slow.Text.Contains("timed out after 2 s", StringComparison.Ordinal), "a timeout is an error: " + slow.Text);
            await Task.Delay(TimeSpan.FromSeconds(6));
            Check(!File.Exists(Path.Join(tools, "marker.txt")), "the timeout killed the whole process tree (the grandchild never wrote its marker)");
        });

        yield return Case("scripts.policy-by-effect", async () =>
        {
            if (!OperatingSystem.IsWindows()) throw new SkipException("The script fixtures are cmd.exe ones.");
            await using var app = await HostApp.StartAsync("scripts-policy");
            await File.WriteAllTextAsync(Path.Join(app.Data, "tools", "writer.tool.json"),
                """{ "description": "Writes", "command": "cmd.exe", "args": ["/d", "/c", "echo wrote"], "effect": "write" }""");
            await WaitUntilAsync(async () => (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools")).AsArray().Count == 1, "the tool loads");
            await TrustAsync(app, "writer");
            var project = await app.ProjectAsync();
            var sessionId = await ThreadAsync(app, project, accessMode: null);
            await app.Expect(202, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject { ["content"] = "tool: script__writer {}", ["requestId"] = "w-1" });
            JsonObject? approval = null;
            await WaitUntilAsync(async () => (approval = (await app.Expect(200, HttpMethod.Get, "/v1/desk/approvals")).AsArray().FirstOrDefault()?.AsObject()) is not null,
                "a write script tool asks in Ask mode");
            Equal("script__writer", (string)approval!["tool"]!, "the approval's tool");
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/approvals/" + (string)approval["id"]!, new JsonObject { ["choice"] = "allow-once" })).Status, "allow");
            await WaitUntilAsync(async () => (await app.Get($"/v1/sessions/{sessionId}/agents/1/transcript")).Text.Contains("Tool finished: script__writer: wrote", StringComparison.Ordinal),
                "the approved call runs");
        });

        yield return Case("scripts.reload-and-events", async () =>
        {
            if (!OperatingSystem.IsWindows()) throw new SkipException("The script fixtures are cmd.exe ones.");
            await using var app = await HostApp.StartAsync("scripts-reload");
            var project = await app.ProjectAsync();
            var sessionId = await ThreadAsync(app, project, "auto");
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(app.Base, "/v1/desk/events"));
            using var response = await app.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            async Task<bool> SawToolsAsync()
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try
                {
                    while (true)
                    {
                        var line = await reader.ReadLineAsync(limit.Token) ?? throw new EndOfStreamException("The stream ended.");
                        if (line == "event: tools") return true;
                    }
                }
                catch (OperationCanceledException) { return false; }
            }
            await File.WriteAllTextAsync(Path.Join(app.Data, "tools", "late.tool.json"),
                """{ "description": "Added later", "command": "cmd.exe", "args": ["/d", "/c", "echo added later"] }""");
            Check(await SawToolsAsync(), "a new tool file signals tools");
            var listed = (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools")).AsArray();
            Check(listed.Any(tool => (string)tool!["name"]! == "late"), "the new tool is listed");
            // Security review 2026-12-17 (H3): a user tool written outside the desk needs trust; trusting it signals tools too.
            await TrustAsync(app, "late");
            Check(await SawToolsAsync(), "trusting a tool signals tools");
            // The open session gets the new set at its next request.
            var answer = await SkillSayAsync(app, sessionId, "tool: script__late {}", "late-1");
            Check(answer.Contains("added later", StringComparison.Ordinal), "the session runs the new tool: " + answer);

            Skill(Path.Join((string)project["path"]!, ".claude", "skills"), "fresh", "---\nname: fresh\ndescription: A fresh skill\n---\nfresh body\n");
            Check(await SawToolsAsync(), "a new project skill signals tools (its .claude folder did not exist)");
            Check((await app.Expect(200, HttpMethod.Get, "/v1/desk/skills?projectId=" + (string)project["id"]!)).AsArray()
                .Any(skill => (string)skill!["name"]! == "fresh"), "the new skill is listed");

            File.Delete(Path.Join(app.Data, "tools", "late.tool.json"));
            Check(await SawToolsAsync(), "a removed tool signals tools");
            Equal(204, (await app.SendAsync(HttpMethod.Post, "/v1/desk/script-tools/reload")).Status, "reload");
            Check(await SawToolsAsync(), "reload signals tools");
            Equal(0, (await app.Expect(200, HttpMethod.Get, "/v1/desk/script-tools")).AsArray().Count, "the tool is gone");
            Equal(404, (await app.SendAsync(HttpMethod.Patch, "/v1/desk/script-tools/late", new JsonObject { ["trusted"] = true })).Status, "a user tool that is gone");
        });
    }

    /// <summary>The last call of <paramref name="tool"/> in the main agent's transcript: whether it failed, and its result text.</summary>
    private static async Task<(bool IsError, string Text, string Status)> ToolResultAsync(HostApp app, string sessionId, string tool)
    {
        var transcript = (await app.Expect(200, HttpMethod.Get, $"/v1/sessions/{sessionId}/agents/1/transcript")).AsObject();
        var call = transcript["items"]!.AsArray().SelectMany(item => item!["blocks"]?.AsArray() ?? []).Select(block => block!["call"])
            .LastOrDefault(found => found is not null && (string?)found["name"] == tool) ?? throw new InvalidOperationException($"No {tool} call: " + transcript.ToJsonString());
        var status = (string?)call["status"] ?? "";
        var result = call["result"] switch { JsonValue value when value.TryGetValue<string>(out var text) => text, null => "", var other => other.ToJsonString() };
        return (status != "done" || call["isError"] is JsonValue flag && flag.TryGetValue<bool>(out var error) && error, result, status);
    }

    /// <summary>Writes <c>&lt;folder&gt;\&lt;name&gt;\SKILL.md</c>; returns the skill's folder.</summary>
    private static string Skill(string folder, string name, string text)
    {
        var directory = Path.Join(folder, name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Join(directory, "SKILL.md"), text);
        return directory;
    }

    private static async Task<string> ThreadAsync(HostApp app, JsonObject project, string? accessMode)
    {
        var body = new JsonObject { ["projectId"] = (string)project["id"]! };
        if (accessMode is not null) body["accessMode"] = accessMode;
        return (string)(await app.Expect(200, HttpMethod.Post, "/v1/desk/threads", body))["sessionId"]!;
    }

    /// <summary>Trusts script tool <paramref name="name"/> as its folder is now (a user tool without <paramref name="projectId"/>).</summary>
    private static async Task<JsonObject> TrustAsync(HostApp app, string name, string? projectId = null) =>
        (await app.Expect(200, HttpMethod.Patch, "/v1/desk/script-tools/" + name + (projectId is null ? "" : "?projectId=" + projectId),
            new JsonObject { ["trusted"] = true })).AsObject();

    /// <summary>Sends a message and waits for its answer; returns the response's JSON text.</summary>
    private static async Task<string> SkillSayAsync(HostApp app, string sessionId, string content, string requestId) =>
        (await app.Expect(200, HttpMethod.Post, $"/v1/sessions/{sessionId}/agents/1/messages", new JsonObject
        {
            ["content"] = content, ["requestId"] = requestId, ["waitMs"] = 30000,
        })).ToJsonString();
}
